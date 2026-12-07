using System.IO;
using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;
using Vortice.WIC;
using AlphaMode = Vortice.DCommon.AlphaMode;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using WicPixelFormat = Vortice.WIC.PixelFormat;

namespace Pentra;

// A decoded wallpaper. Lives on the render thread.
abstract class WallpaperSource : IDisposable
{
    // The current frame, or null until the first one is decoded.
    public abstract ID2D1Bitmap1? Frame { get; }
    // True while the frame can change without a command (playing video, running GIF).
    public virtual bool IsAnimating => false;
    // Returns true when Frame changed since the last call.
    public virtual bool Update(double now) => false;
    public virtual void Apply(Settings settings) { }
    public abstract void Dispose();

    public static WallpaperSource Open(string path, ID3D11Device device, ID2D1DeviceContext context,
        IWICImagingFactory wic, IMFDXGIDeviceManager dxgiManager, (int Width, int Height) screen, Action<string> onError)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".gif") return new GifSource(path, context, wic);
        if (Settings.IsVideo(path)) return new VideoSource(path, device, context, dxgiManager, onError);
        return new ImageSource(path, context, wic, screen);
    }

    protected static ID2D1Bitmap1 ToBitmap(ID2D1DeviceContext context, IWICImagingFactory wic, IWICBitmapSource source)
    {
        using var converter = wic.CreateFormatConverter();
        converter.Initialize(source, WicPixelFormat.Format32bppPBGRA).CheckError();
        return context.CreateBitmapFromWicBitmap(converter, null);
    }
}

// Decoded by Media Foundation on the GPU, straight into a Direct3D texture that Direct2D draws.
sealed class VideoSource : WallpaperSource
{
    readonly IMFMediaEngine engine;
    readonly ID3D11Device device;
    readonly ID2D1DeviceContext context;
    // Kept in a field: Media Foundation calls it after this constructor returns.
    readonly MediaEngineNotifyDelegate events;
    ID3D11Texture2D? texture;
    ID2D1Bitmap1? bitmap;
    bool paused;
    bool hasFrame;
    int maxHeight;

    public VideoSource(string path, ID3D11Device device, ID2D1DeviceContext context,
        IMFDXGIDeviceManager dxgiManager, Action<string> onError)
    {
        (this.device, this.context) = (device, context);
        events = (mediaEvent, _, error) =>
        {
            if (mediaEvent == MediaEngineEvent.Error)
                onError(Marshal.GetExceptionForHR(error)?.Message ?? $"Media Foundation error 0x{error:X8}");
        };
        using var attributes = MediaFactory.MFCreateAttributes(2);
        attributes.DxgiManager = dxgiManager;
        attributes.VideoOutputFormat = Format.B8G8R8A8_UNorm;
        using var factory = new IMFMediaEngineClassFactory();
        engine = factory.CreateInstance(MediaEngineCreateFlags.None, attributes, events);
        engine.Loop = true;
        engine.SetSource(new Uri(path).AbsoluteUri).CheckError();
    }

    public override ID2D1Bitmap1? Frame => bitmap;
    // A paused video still needs polling until its first frame arrives.
    public override bool IsAnimating => !paused || !hasFrame;

    public override void Apply(Settings settings)
    {
        paused = settings.IsPaused;
        maxHeight = settings.MaxVideoHeight;
        engine.Muted = settings.IsMuted;
        engine.Volume = settings.Volume;
        engine.DefaultPlaybackRate = settings.Speed;
        engine.PlaybackRate = settings.Speed;
        if (paused) engine.Pause();
        else engine.Play();
    }

    public override bool Update(double now)
    {
        // Media Foundation fails GetNativeVideoSize until the file's metadata has loaded.
        if (engine.ReadyState == MediaEngineReady.HaveNothing || !engine.HasVideo()) return false;
        var native = engine.NativeVideoSize;
        if (native.Width <= 0 || native.Height <= 0) return false;
        // Smart Power Saving: Media Foundation scales each frame into a smaller texture, like macOS's
        // preferredMaximumResolution (a 16:9 box of maxHeight lines).
        var scale = maxHeight <= 0 ? 1 : Math.Min(1, Math.Min(maxHeight * 16 / 9.0 / native.Width, (double)maxHeight / native.Height));
        var size = new SizeI(Math.Max(1, (int)Math.Round(native.Width * scale)), Math.Max(1, (int)Math.Round(native.Height * scale)));
        var retarget = texture == null || texture.Description.Width != size.Width || texture.Description.Height != size.Height;
        if (retarget) CreateTarget(size);
        // A new texture starts blank: fill it from the current frame even when paused.
        if (!engine.OnVideoStreamTick(out _) && !(retarget && hasFrame)) return false;
        var rect = new RectI(0, 0, size.Width, size.Height);
        engine.TransferVideoFrame(texture!, in rect);
        hasFrame = true;
        return true;
    }

    void CreateTarget(SizeI size)
    {
        bitmap?.Dispose();
        texture?.Dispose();
        texture = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)size.Width,
            (uint)size.Height, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceUsage.Default,
            CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));
        using var surface = texture.QueryInterface<IDXGISurface>();
        bitmap = context.CreateBitmapFromDxgiSurface(surface,
            new BitmapProperties1(new D2DPixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied)));
    }

    public override void Dispose()
    {
        engine.Shutdown();
        engine.Dispose();
        bitmap?.Dispose();
        texture?.Dispose();
    }
}

// Decoded once, at no more than the size needed to cover the largest monitor.
sealed class ImageSource : WallpaperSource
{
    readonly ID2D1Bitmap1 bitmap;

    public ImageSource(string path, ID2D1DeviceContext context, IWICImagingFactory wic, (int Width, int Height) screen)
    {
        using var decoder = wic.CreateDecoderFromFileName(path);
        using var frame = decoder.GetFrame(0);
        using var rotator = wic.CreateBitmapFlipRotator();
        // Phone photos store their rotation in EXIF instead of in the pixels.
        rotator.Initialize(frame, ExifTransform(frame));

        var size = rotator.Size;
        var scale = Math.Min(1, Math.Max((double)screen.Width / size.Width, (double)screen.Height / size.Height));
        using var scaler = wic.CreateBitmapScaler();
        scaler.Initialize(rotator, (uint)Math.Max(1, Math.Round(size.Width * scale)),
            (uint)Math.Max(1, Math.Round(size.Height * scale)), Vortice.WIC.BitmapInterpolationMode.Fant);
        bitmap = ToBitmap(context, wic, scaler);
    }

    public override ID2D1Bitmap1? Frame => bitmap;
    public override void Dispose() => bitmap.Dispose();

    static BitmapTransformOptions ExifTransform(IWICBitmapFrameDecode frame)
    {
        var orientation = 1;
        try
        {
            using var metadata = frame.MetadataQueryReader;
            orientation = Convert.ToInt32(metadata.GetMetadataByName("/app1/ifd/{ushort=274}").Value);
        }
        catch (Exception) // no EXIF block, or not a JPEG: keep the pixels as stored
        {
        }
        return orientation switch
        {
            2 => BitmapTransformOptions.FlipHorizontal,
            3 => BitmapTransformOptions.Rotate180,
            4 => BitmapTransformOptions.FlipVertical,
            5 => BitmapTransformOptions.Rotate90 | BitmapTransformOptions.FlipHorizontal,
            6 => BitmapTransformOptions.Rotate90,
            7 => BitmapTransformOptions.Rotate270 | BitmapTransformOptions.FlipHorizontal,
            8 => BitmapTransformOptions.Rotate270,
            _ => BitmapTransformOptions.Rotate0,
        };
    }
}

// Animated GIF: composes each frame onto a canvas, following the GIF frame offsets, delays and disposal.
sealed class GifSource : WallpaperSource
{
    readonly IWICBitmapDecoder decoder;
    readonly ID2D1DeviceContext context;
    readonly IWICImagingFactory wic;
    readonly ID2D1Bitmap1 canvas;
    readonly uint frameCount;
    uint index;
    double nextFrameAt;
    bool paused;
    bool clearPrevious;
    Rect previousRect;

    public GifSource(string path, ID2D1DeviceContext context, IWICImagingFactory wic)
    {
        (this.context, this.wic) = (context, wic);
        decoder = wic.CreateDecoderFromFileName(path);
        frameCount = decoder.FrameCount;
        using var first = decoder.GetFrame(0);
        int width, height;
        using (var metadata = decoder.MetadataQueryReader)
        {
            width = Read(metadata, "/logscrdesc/Width", first.Size.Width);
            height = Read(metadata, "/logscrdesc/Height", first.Size.Height);
        }
        canvas = context.CreateBitmap(new SizeI(width, height), IntPtr.Zero, 0, new BitmapProperties1(
            new D2DPixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target));
        DrawNextFrame(0);
    }

    public override ID2D1Bitmap1? Frame => canvas;
    public override bool IsAnimating => frameCount > 1 && !paused;
    public override void Apply(Settings settings) => paused = settings.IsPaused;

    public override bool Update(double now)
    {
        if (!IsAnimating || now < nextFrameAt) return false;
        DrawNextFrame(now);
        return true;
    }

    void DrawNextFrame(double now)
    {
        using var frame = decoder.GetFrame(index);
        int left, top, delay, disposal;
        using (var metadata = frame.MetadataQueryReader)
        {
            left = Read(metadata, "/imgdesc/Left", 0);
            top = Read(metadata, "/imgdesc/Top", 0);
            delay = Read(metadata, "/grctlext/Delay", 10);
            disposal = Read(metadata, "/grctlext/Disposal", 0);
        }
        using var bitmap = ToBitmap(context, wic, frame);
        var size = frame.Size;
        var rect = new Rect(left, top, size.Width, size.Height);

        var previousTarget = context.Target;
        context.Target = canvas;
        context.BeginDraw();
        if (index == 0) context.Clear(new Color4(0, 0, 0, 0));
        else if (clearPrevious)
        {
            context.PushAxisAlignedClip(previousRect, AntialiasMode.Aliased);
            context.Clear(new Color4(0, 0, 0, 0));
            context.PopAxisAlignedClip();
        }
        context.DrawBitmap(bitmap, rect, 1, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, null);
        context.EndDraw().CheckError();
        context.Target = previousTarget;
        previousTarget?.Dispose();

        // Disposal 2 restores the background. shortcut: disposal 3 (restore previous frame) is treated as 1
        // (keep); handle it if a GIF shows trails.
        clearPrevious = disposal == 2;
        previousRect = rect;
        // Browsers treat delays under 20 ms as 100 ms; GIF delays are in hundredths of a second.
        nextFrameAt = now + (delay < 2 ? 0.1 : delay / 100.0);
        index = (index + 1) % frameCount;
    }

    static int Read(IWICMetadataQueryReader metadata, string name, int fallback)
    {
        try
        {
            return Convert.ToInt32(metadata.GetMetadataByName(name).Value);
        }
        catch (Exception) // the property is optional in GIF files
        {
            return fallback;
        }
    }

    public override void Dispose()
    {
        canvas.Dispose();
        decoder.Dispose();
    }
}
