using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;
using Vortice.WIC;
using AlphaMode = Vortice.DCommon.AlphaMode;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace Pentra;

// Draws the wallpaper on every monitor with Direct3D 11 and Direct2D, on one background thread.
// Each wallpaper is decoded once (videos by Media Foundation on the GPU) and drawn through
// blur -> brightness/opacity -> Fill/Fit/Stretch on each monitor's swap chain. A new wallpaper
// crossfades in over 1.5 seconds, like the macOS app. Nothing is drawn while nothing changes.
sealed class Renderer : IDisposable
{
    const double TransitionSeconds = 1.5;

    readonly ConcurrentQueue<Action> commands = new();
    readonly AutoResetEvent wake = new(false);
    readonly Thread thread;
    readonly Stopwatch clock = Stopwatch.StartNew();
    volatile bool stopping;

    // Render-thread state.
    ID3D11Device? device;
    IDXGIFactory2? dxgiFactory;
    ID2D1Factory1? d2dFactory;
    ID2D1Device? d2dDevice;
    ID2D1DeviceContext? context;
    IMFDXGIDeviceManager? dxgiManager;
    IWICImagingFactory? wic;
    readonly List<Surface> surfaces = [];
    readonly List<Layer> layers = [];
    Settings options = new();
    bool redraw;

    // Raised on the render thread.
    public event Action<string>? Failed;
    public event Action? DeviceLost;

    public Renderer()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "Pentra renderer" };
        thread.Start();
    }

    // Replaces the monitor windows. Waits, so the caller can destroy the old windows afterwards.
    public void SetSurfaces(IReadOnlyList<(IntPtr Hwnd, int Width, int Height)> windows) => Invoke(() =>
    {
        foreach (var surface in surfaces) surface.Dispose();
        surfaces.Clear();
        foreach (var (hwnd, width, height) in windows) surfaces.Add(new Surface(this, hwnd, width, height));
        redraw = true;
    });

    public void Show(string path) => Post(() =>
    {
        WallpaperSource source;
        try
        {
            source = WallpaperSource.Open(path, device!, context!, wic!, dxgiManager!, LargestSurface(),
                message => Failed?.Invoke($"Could not play {Path.GetFileName(path)}: {message}"));
        }
        catch (Exception e) // any decoder error from a user file is reported, not fatal
        {
            Failed?.Invoke($"Could not open {Path.GetFileName(path)}: {e.Message}");
            return;
        }
        // Like macOS: a switch during a running transition first drops everything but the newest layer.
        while (layers.Count > 1) RemoveLayer(0);
        source.Apply(options);
        layers.Add(new Layer(source, context!, clock.Elapsed.TotalSeconds));
    });

    // Drops every wallpaper, so the next Show fades in from black instead of from an old wallpaper.
    public void Clear() => Post(() =>
    {
        while (layers.Count > 0) RemoveLayer(0);
        redraw = true;
    });

    public void Apply(Settings settings) => Post(() =>
    {
        options = settings;
        foreach (var layer in layers) layer.Source.Apply(settings);
        redraw = true;
    });

    // Draws again, for example after Windows asked the window to repaint.
    public void Invalidate() => Post(() => redraw = true);

    void Post(Action command)
    {
        commands.Enqueue(command);
        wake.Set();
    }

    void Invoke(Action command)
    {
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            try { command(); }
            finally { done.Set(); }
        });
        done.Wait(TimeSpan.FromSeconds(5));
    }

    void Run()
    {
        try
        {
            CreateDevice();
        }
        catch (Exception e)
        {
            App.LogError(e);
            Failed?.Invoke($"Could not start Direct3D: {e.Message}");
            return;
        }

        while (!stopping)
        {
            try
            {
                while (commands.TryDequeue(out var command)) command();
                var now = clock.Elapsed.TotalSeconds;

                var changed = redraw;
                redraw = false;
                foreach (var layer in layers) changed |= layer.Source.Update(now);
                var inTransition = layers.Count > 0 && now - layers[^1].Start < TransitionSeconds;
                if (changed || inTransition) Draw(now);
                if (!inTransition)
                    while (layers.Count > 1) RemoveLayer(0);

                var animating = inTransition || layers.Any(l => l.Source.IsAnimating);
                wake.WaitOne(animating ? 8 : Timeout.Infinite);
            }
            catch (DeviceLostException)
            {
                DeviceLost?.Invoke();
                break;
            }
            catch (Exception e)
            {
                App.LogError(e);
                Failed?.Invoke($"Rendering failed: {e.Message}");
                wake.WaitOne(1000); // avoid a tight error loop
            }
        }
        ReleaseAll();
    }

    void CreateDevice()
    {
        MediaFactory.MFStartup().CheckError();
        D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
            out device).CheckError();
        // Media Foundation decodes on its own threads with the same device.
        using (var multithread = device!.QueryInterface<ID3D11Multithread>())
            multithread.SetMultithreadProtected(true);

        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        dxgiFactory = adapter.GetParent<IDXGIFactory2>();

        d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
        context = d2dDevice.CreateDeviceContext(DeviceContextOptions.None);

        dxgiManager = MediaFactory.MFCreateDXGIDeviceManager();
        dxgiManager.ResetDevice(device).CheckError();
        wic = new IWICImagingFactory();
    }

    void Draw(double now)
    {
        var newest = layers.Count > 0 ? layers[^1] : null;
        var progress = newest == null ? 1 : Ease(Math.Min(1, (now - newest.Start) / TransitionSeconds));

        for (var i = 0; i < surfaces.Count; i++)
        {
            var surface = surfaces[i];
            context!.Target = surface.Target;
            context.BeginDraw();
            context.Clear(new Color4(0, 0, 0, 1));
            foreach (var layer in layers)
                DrawLayer(layer, surface, layer == newest ? progress : 1 - progress);
            var drawResult = context.EndDraw();
            context.Target = null;
            CheckDevice(drawResult);
            // Only the first monitor waits for vertical sync, so several monitors do not add up the wait.
            CheckDevice(surface.SwapChain.Present(i == 0 ? 1u : 0u));
        }
    }

    void DrawLayer(Layer layer, Surface surface, double opacity)
    {
        var frame = layer.Source.Frame;
        if (frame == null || opacity <= 0) return;
        var size = frame.PixelSize;
        var (scaleX, scaleY) = ScaleFor(options.ScaleMode, size.Width, size.Height, surface.Width, surface.Height);
        var offsetX = (surface.Width - size.Width * scaleX) / 2;
        var offsetY = (surface.Height - size.Height * scaleY) / 2;

        ID2D1Image input = frame;
        if (options.Blur > 0)
        {
            // The blur runs before scaling, so convert the radius from screen pixels to source pixels.
            layer.Blur.SetInput(0, input, true);
            layer.Blur.StandardDeviation = (float)(options.Blur * 2 / (scaleX + scaleY));
            input = layer.Blur.Output;
        }
        var b = (float)options.Brightness;
        layer.Color.SetInput(0, input, true);
        // Multiplying RGB by the brightness equals the macOS black overlay with opacity 1 - brightness.
        layer.Color.Matrix = new Matrix5x4(b, 0, 0, 0, 0, b, 0, 0, 0, 0, b, 0, 0, 0, 0, (float)opacity, 0, 0, 0, 0);

        context!.Transform = Matrix3x2.CreateScale(scaleX, scaleY) * Matrix3x2.CreateTranslation(offsetX, offsetY);
        context.DrawImage(layer.Color, InterpolationMode.Linear, CompositeMode.SourceOver);
        context.Transform = Matrix3x2.Identity;
    }

    // Fill crops, Fit letterboxes, Stretch distorts. Same modes and order as the macOS Scale Mode picker.
    public static (float X, float Y) ScaleFor(int mode, float sourceW, float sourceH, float targetW, float targetH)
    {
        var x = targetW / sourceW;
        var y = targetH / sourceH;
        return mode switch
        {
            1 => (Math.Min(x, y), Math.Min(x, y)),
            2 => (x, y),
            _ => (Math.Max(x, y), Math.Max(x, y)),
        };
    }

    // Smoothstep, close to SwiftUI's easeInOut.
    static double Ease(double t) => t * t * (3 - 2 * t);

    (int Width, int Height) LargestSurface() => surfaces.Count == 0
        ? (1920, 1080)
        : (surfaces.Max(s => s.Width), surfaces.Max(s => s.Height));

    void RemoveLayer(int index)
    {
        layers[index].Dispose();
        layers.RemoveAt(index);
    }

    static void CheckDevice(SharpGen.Runtime.Result result)
    {
        // DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET, D2DERR_RECREATE_TARGET
        if (result.Code is unchecked((int)0x887A0005) or unchecked((int)0x887A0007) or unchecked((int)0x8899000C))
            throw new DeviceLostException();
        result.CheckError();
    }

    void ReleaseAll()
    {
        foreach (var layer in layers) layer.Dispose();
        layers.Clear();
        foreach (var surface in surfaces) surface.Dispose();
        surfaces.Clear();
        wic?.Dispose();
        dxgiManager?.Dispose();
        context?.Dispose();
        d2dDevice?.Dispose();
        d2dFactory?.Dispose();
        dxgiFactory?.Dispose();
        device?.Dispose();
        MediaFactory.MFShutdown();
    }

    public void Dispose()
    {
        stopping = true;
        wake.Set();
        thread.Join(TimeSpan.FromSeconds(3));
    }

    sealed class DeviceLostException : Exception;

    // One wallpaper being shown, with its own effects so layers in a crossfade do not share them.
    sealed class Layer(WallpaperSource source, ID2D1DeviceContext context, double start) : IDisposable
    {
        public WallpaperSource Source { get; } = source;
        public double Start { get; } = start;
        public GaussianBlur Blur { get; } = new(context) { BorderMode = BorderMode.Hard };
        public ColorMatrix Color { get; } = new(context);

        public void Dispose()
        {
            Blur.Dispose();
            Color.Dispose();
            Source.Dispose();
        }
    }

    // A monitor window's swap chain and the Direct2D target that draws into it.
    sealed class Surface : IDisposable
    {
        public int Width { get; }
        public int Height { get; }
        public IDXGISwapChain1 SwapChain { get; }
        public ID2D1Bitmap1 Target { get; }

        public Surface(Renderer renderer, IntPtr hwnd, int width, int height)
        {
            (Width, Height) = (width, height);
            // Bit-block transfer model: works in a child window of another process (Explorer's WorkerW).
            var description = new SwapChainDescription1((uint)width, (uint)height, Format.B8G8R8A8_UNorm, false,
                Usage.RenderTargetOutput, 1, Scaling.Stretch, SwapEffect.Discard, Vortice.DXGI.AlphaMode.Ignore,
                SwapChainFlags.None);
            SwapChain = renderer.dxgiFactory!.CreateSwapChainForHwnd(renderer.device!, hwnd, description, null, null);
            renderer.dxgiFactory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
            using var buffer = SwapChain.GetBuffer<IDXGISurface>(0);
            Target = renderer.context!.CreateBitmapFromDxgiSurface(buffer, new BitmapProperties1(
                new D2DPixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Ignore), 96, 96,
                BitmapOptions.Target | BitmapOptions.CannotDraw));
        }

        public void Dispose()
        {
            Target.Dispose();
            SwapChain.Dispose();
        }
    }
}
