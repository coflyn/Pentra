using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Pentra;

public partial class SettingsWindow : Window
{
    readonly App app;
    string? previewPath;
    // True until the first Refresh: sliders fire ValueChanged while InitializeComponent builds them.
    bool refreshing = true;

    public SettingsWindow(App app)
    {
        InitializeComponent();
        this.app = app;
        app.Changed += Refresh;
        Closed += (_, _) => app.Changed -= Refresh;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Refresh();
    }

    void Refresh()
    {
        refreshing = true;
        var settings = app.CurrentSettings;
        var path = settings.WallpaperPath;
        if (path != previewPath)
        {
            previewPath = path;
            Preview.Source = path != null && File.Exists(path) ? Thumbnail(path) : null;
        }
        EmptyText.Visibility = path == null ? Visibility.Visible : Visibility.Collapsed;
        FileName.Text = path == null ? "" : Path.GetFileName(path);

        PauseButton.Content = settings.IsPaused ? "_Resume Playback" : "_Pause Playback";
        MuteButton.Content = settings.IsMuted ? "_Unmute Audio" : "_Mute Audio";
        PauseButton.IsEnabled = MuteButton.IsEnabled = app.HasVideo;
        VolumeSlider.Value = settings.Volume;
        VolumeSlider.IsEnabled = app.HasVideo && !settings.IsMuted;
        StartupCheck.IsChecked = app.StartsWithWindows;
        BrightnessSlider.Value = settings.Brightness;
        BlurSlider.Value = settings.Blur;
        ScaleBox.SelectedIndex = settings.ScaleMode;
        SpeedBox.SelectedIndex = Array.IndexOf(Speeds, settings.Speed) is var i and >= 0 ? i : 1;

        ErrorText.Text = app.LastError;
        ErrorText.Visibility = app.LastError == null ? Visibility.Collapsed : Visibility.Visible;
        refreshing = false;
    }

    void Choose_Click(object sender, RoutedEventArgs e) => app.ChooseWallpaper();
    void Pause_Click(object sender, RoutedEventArgs e) => app.TogglePause();
    void Mute_Click(object sender, RoutedEventArgs e) => app.ToggleMute();
    void Startup_Click(object sender, RoutedEventArgs e) => app.SetStartsWithWindows(StartupCheck.IsChecked == true);

    void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!refreshing) app.SetVolume(e.NewValue);
    }

    static readonly double[] Speeds = [0.5, 1, 1.5, 2];

    void Brightness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!refreshing) app.SetBrightness(e.NewValue);
    }

    void Blur_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!refreshing) app.SetBlur(e.NewValue);
    }

    void Scale_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!refreshing && ScaleBox.SelectedIndex >= 0) app.SetScaleMode(ScaleBox.SelectedIndex);
    }

    void Speed_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!refreshing && SpeedBox.SelectedIndex >= 0) app.SetSpeed(Speeds[SpeedBox.SelectedIndex]);
    }

    // Explorer's own thumbnail, so videos get a preview frame without decoding them here.
    // Returns null when Windows has no thumbnail for the file.
    static BitmapSource? Thumbnail(string path)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        try
        {
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            if (factory.GetImage(new Size2 { Width = 840, Height = 470 }, SIIGBF_BIGGERSIZEOK, out var bitmap) != 0)
                return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DeleteObject(bitmap);
            }
        }
        catch (Exception) // HRESULTs arrive as several exception types; a missing preview is not an error
        {
            return null;
        }
    }

    const int SIIGBF_BIGGERSIZEOK = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct Size2 { public int Width, Height; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(Size2 size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr handle);
}
