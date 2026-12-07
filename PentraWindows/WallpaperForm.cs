using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Pentra;

sealed class WallpaperForm : Forms.Form
{
    IMFPMediaPlayer? player;
    PlayerEvents? events;
    bool paused, muted;
    float volume = 0.5f;

    public event Action<string>? PlaybackFailed;

    public bool HasVideo => player != null;

    static bool mediaFoundationStarted;

    public WallpaperForm()
    {
        FormBorderStyle = Forms.FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = Forms.FormStartPosition.Manual;
        Location = new Drawing.Point(-32000, -32000);
        // Full size while still off-screen, so the content is ready before Desktop.Attach shows the window.
        Size = Forms.Screen.PrimaryScreen!.Bounds.Size;
        BackColor = Drawing.Color.Black;
    }

    protected override bool ShowWithoutActivation => true;

    // Draws the screen-sized image in one unscaled copy, with no black fill first.
    protected override void OnPaintBackground(Forms.PaintEventArgs e)
    {
        if (BackgroundImage is { } image) e.Graphics.DrawImageUnscaled(image, 0, 0);
        else base.OnPaintBackground(e);
    }

    // Call once, after the window has its final size. Throws if the file cannot be opened; later video
    // errors arrive through PlaybackFailed.
    public void Open(string path)
    {
        if (!Settings.IsVideo(path))
        {
            BackgroundImage = DecodeCover(path, ClientSize.Width, ClientSize.Height);
            return;
        }

        // Started here, inside the caller's error handling: Windows N editions lack Media Foundation.
        if (!mediaFoundationStarted)
        {
            Marshal.ThrowExceptionForHR(MFStartup(0x00020070 /* MF_VERSION */, 0));
            mediaFoundationStarted = true;
        }
        events = new PlayerEvents { Owner = this };
        Marshal.ThrowExceptionForHR(MFPCreateMediaPlayer(path, true, 0, events, Handle, out var created));
        player = created;
    }

    public void SetPlayback(bool paused, bool muted, double volume)
    {
        (this.paused, this.muted, this.volume) = (paused, muted, (float)volume);
        if (player == null) return;
        player.SetMute(muted ? 1 : 0);
        player.SetVolume(this.volume);
        if (paused) player.Pause();
        else player.Play();
    }

    void OnPlayerEvent(EventHeader e)
    {
        if (player == null) return;
        if (e.Result < 0)
        {
            PlaybackFailed?.Invoke(Marshal.GetExceptionForHR(e.Result)?.Message ?? $"error 0x{e.Result:X8}");
            return;
        }
        switch (e.Type)
        {
            case MFP_EVENT_TYPE_MEDIAITEM_SET:
                // Crop the video to fill the screen, like the image path does.
                if (player.GetNativeVideoSize(out var video, out _) >= 0 && video.Width > 0 && video.Height > 0)
                {
                    var (x, y, w, h) = CoverCrop(video.Width, video.Height, ClientSize.Width, ClientSize.Height);
                    var rect = new NormalizedRect { Left = (float)x, Top = (float)y, Right = (float)(x + w), Bottom = (float)(y + h) };
                    player.SetAspectRatioMode(0 /* MFVideoARMode_None */);
                    player.SetVideoSourceRect(ref rect);
                }
                SetPlayback(paused, muted, volume);
                break;
            case MFP_EVENT_TYPE_PLAYBACK_ENDED:
                var start = Guid.Empty; // MFP_POSITIONTYPE_100NS
                var zero = new PropVariant { Type = 20 /* VT_I8 */ };
                player.SetPosition(ref start, ref zero);
                if (!paused) player.Play();
                break;
        }
    }

    // Normalized part of a source image that fills the target without distortion (centered crop).
    public static (double X, double Y, double W, double H) CoverCrop(double srcW, double srcH, double dstW, double dstH)
    {
        var scale = Math.Max(dstW / srcW, dstH / srcH);
        var w = dstW / scale / srcW;
        var h = dstH / scale / srcH;
        return ((1 - w) / 2, (1 - h) / 2, w, h);
    }

    // Decodes through WIC (so WebP and HEIC work when their codecs are installed) at screen size only.
    static Drawing.Bitmap DecodeCover(string path, int width, int height)
    {
        var uri = new Uri(path);
        var header = BitmapDecoder.Create(uri, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        var scale = Math.Max((double)width / header.PixelWidth, (double)height / header.PixelHeight);

        var decoded = new BitmapImage();
        decoded.BeginInit();
        decoded.UriSource = uri;
        decoded.CacheOption = BitmapCacheOption.OnLoad; // decode now and release the file
        decoded.DecodePixelWidth = Math.Max(width, (int)Math.Round(header.PixelWidth * scale));
        decoded.EndInit();

        var cropW = Math.Min(width, decoded.PixelWidth);
        var cropH = Math.Min(height, decoded.PixelHeight);
        var crop = new Int32Rect((decoded.PixelWidth - cropW) / 2, (decoded.PixelHeight - cropH) / 2, cropW, cropH);
        var pixels = new FormatConvertedBitmap(new CroppedBitmap(decoded, crop), PixelFormats.Pbgra32, null, 0);

        var bitmap = new Drawing.Bitmap(cropW, cropH, Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new Drawing.Rectangle(0, 0, cropW, cropH),
            Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            pixels.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * cropH, data.Stride);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return bitmap;
    }

    void SetBackground(Drawing.Image? image)
    {
        var old = BackgroundImage;
        BackgroundImage = image;
        old?.Dispose();
    }

    void ReleaseVideo()
    {
        if (events != null) events.Owner = null; // ignore late events from the old player
        if (player != null)
        {
            player.Shutdown();
            Marshal.ReleaseComObject(player);
        }
        (player, events) = (null, null);
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseVideo();
        if (disposing) SetBackground(null);
        base.Dispose(disposing);
    }

    // MFPlay calls back on the thread that created the player, which is the UI thread here.
    sealed class PlayerEvents : IMFPMediaPlayerCallback
    {
        public WallpaperForm? Owner;
        public void OnMediaPlayerEvent(IntPtr header) => Owner?.OnPlayerEvent(Marshal.PtrToStructure<EventHeader>(header));
    }

    const int MFP_EVENT_TYPE_MEDIAITEM_SET = 6, MFP_EVENT_TYPE_PLAYBACK_ENDED = 11;

    [StructLayout(LayoutKind.Sequential)]
    struct EventHeader { public int Type; public int Result; public IntPtr Player; public int State; public IntPtr PropertyStore; }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeSize { public int Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    struct NormalizedRect { public float Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public long Value; }

    [ComImport, Guid("766C8FFB-5FDB-4fea-A28D-B912996F51BD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFPMediaPlayerCallback
    {
        [PreserveSig] void OnMediaPlayerEvent(IntPtr header);
    }

    // Methods must stay in mfplay.h vtable order; unused ones take raw pointers.
    [ComImport, Guid("A714590A-58AF-430a-85BF-44F5EC838D85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFPMediaPlayer
    {
        [PreserveSig] int Play();
        [PreserveSig] int Pause();
        [PreserveSig] int Stop();
        [PreserveSig] int FrameStep();
        [PreserveSig] int SetPosition(ref Guid positionType, ref PropVariant value);
        [PreserveSig] int GetPosition(ref Guid positionType, IntPtr value);
        [PreserveSig] int GetDuration(ref Guid positionType, IntPtr value);
        [PreserveSig] int SetRate(float rate);
        [PreserveSig] int GetRate(out float rate);
        [PreserveSig] int GetSupportedRates(int forward, out float slowest, out float fastest);
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int CreateMediaItemFromURL(IntPtr url, int sync, IntPtr userData, IntPtr item);
        [PreserveSig] int CreateMediaItemFromObject(IntPtr source, int sync, IntPtr userData, IntPtr item);
        [PreserveSig] int SetMediaItem(IntPtr item);
        [PreserveSig] int ClearMediaItem();
        [PreserveSig] int GetMediaItem(IntPtr item);
        [PreserveSig] int GetVolume(out float volume);
        [PreserveSig] int SetVolume(float volume);
        [PreserveSig] int GetBalance(out float balance);
        [PreserveSig] int SetBalance(float balance);
        [PreserveSig] int GetMute(out int mute);
        [PreserveSig] int SetMute(int mute);
        [PreserveSig] int GetNativeVideoSize(out NativeSize video, out NativeSize aspectRatio);
        [PreserveSig] int GetIdealVideoSize(IntPtr min, IntPtr max);
        [PreserveSig] int SetVideoSourceRect(ref NormalizedRect source);
        [PreserveSig] int GetVideoSourceRect(IntPtr source);
        [PreserveSig] int SetAspectRatioMode(int mode);
        [PreserveSig] int GetAspectRatioMode(out int mode);
        [PreserveSig] int GetVideoWindow(out IntPtr hwnd);
        [PreserveSig] int UpdateVideo();
        [PreserveSig] int SetBorderColor(int color);
        [PreserveSig] int GetBorderColor(out int color);
        [PreserveSig] int InsertEffect(IntPtr effect, int optional);
        [PreserveSig] int RemoveEffect(IntPtr effect);
        [PreserveSig] int RemoveAllEffects();
        [PreserveSig] int Shutdown();
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFStartup(int version, int flags);

    [DllImport("mfplay.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int MFPCreateMediaPlayer(string url, bool startPlayback, int options,
        IMFPMediaPlayerCallback callback, IntPtr hwnd, out IMFPMediaPlayer player);
}
