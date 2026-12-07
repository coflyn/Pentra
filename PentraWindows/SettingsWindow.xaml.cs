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
    IReadOnlyList<string>? shownPlaylist;
    List<PlaylistEntry> entries = [];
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
        var playlist = app.Playlist;
        if (!ReferenceEquals(playlist, shownPlaylist))
        {
            shownPlaylist = playlist;
            entries = playlist.Select(file => new PlaylistEntry(file)).ToList();
            PlaylistBox.ItemsSource = entries;
        }
        PlaylistBox.SelectedIndex = entries.FindIndex(entry => entry.File == path);
        NextButton.IsEnabled = app.CanAdvance;
        IntervalRow.Visibility = ShuffleCheck.Visibility = playlist.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var interval = settings.PlaylistInterval;
        var isCustom = Array.IndexOf(Intervals, interval) < 0;
        IntervalBox.SelectedIndex = isCustom ? Intervals.Length : Array.IndexOf(Intervals, interval);
        CustomInterval.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        if (!CustomInterval.IsKeyboardFocused) CustomInterval.Text = interval.ToString();
        ShuffleCheck.IsChecked = settings.IsShuffle;

        var threshold = settings.PauseBatteryThreshold;
        var customBattery = Array.IndexOf(BatteryThresholds, threshold) < 0;
        BatteryBox.SelectedIndex = customBattery ? BatteryThresholds.Length : Array.IndexOf(BatteryThresholds, threshold);
        CustomBattery.Visibility = customBattery ? Visibility.Visible : Visibility.Collapsed;
        if (!CustomBattery.IsKeyboardFocused) CustomBattery.Text = threshold.ToString();
        PowerSavingCheck.IsChecked = settings.SmartPowerSaving;
        KeepAwakeCheck.IsChecked = settings.KeepAwake;
        var status = new List<string>();
        if (app.HasVideo && !settings.IsPaused && app.AutoPauseReason is { } reason)
            status.Add($"Paused automatically: {reason}.");
        if (app.HasVideo && app.VideoHeightLimit > 0) status.Add($"Smart Power Saving: video at {app.VideoHeightLimit}p.");
        StatusText.Text = string.Join(" ", status);
        StatusText.Visibility = status.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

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

    void Add_Click(object sender, RoutedEventArgs e) => app.ChooseWallpapers();
    void Next_Click(object sender, RoutedEventArgs e) => app.NextWallpaper();
    void Shuffle_Click(object sender, RoutedEventArgs e) => app.SetShuffle(ShuffleCheck.IsChecked == true);

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string file }) app.RemoveWallpaper(file);
    }

    void Playlist_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!refreshing && PlaylistBox.SelectedItem is PlaylistEntry entry) app.SelectWallpaper(entry.File);
    }

    // Minutes, as on macOS. The last item of IntervalBox is Custom.
    static readonly int[] Intervals = [0, 1, 5, 10, 15, 30, 60];

    void Interval_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (refreshing || IntervalBox.SelectedIndex < 0) return;
        if (IntervalBox.SelectedIndex < Intervals.Length) app.SetPlaylistInterval(Intervals[IntervalBox.SelectedIndex]);
        // Custom starts at 2 minutes, like macOS, so the field shows a value that is not in the list.
        else if (Array.IndexOf(Intervals, app.CurrentSettings.PlaylistInterval) >= 0) app.SetPlaylistInterval(2);
    }

    void CustomInterval_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CustomInterval_Commit(sender, e);
    }

    void CustomInterval_Commit(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(CustomInterval.Text, out var minutes) && minutes >= 1) app.SetPlaylistInterval(minutes);
        else CustomInterval.Text = app.CurrentSettings.PlaylistInterval.ToString();
    }

    // Percent, as on macOS. The last item of BatteryBox is Custom.
    static readonly int[] BatteryThresholds = [0, 20, 50];

    void Battery_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (refreshing || BatteryBox.SelectedIndex < 0) return;
        if (BatteryBox.SelectedIndex < BatteryThresholds.Length)
            app.SetPauseBatteryThreshold(BatteryThresholds[BatteryBox.SelectedIndex]);
        // Custom starts at 30%, like macOS.
        else if (Array.IndexOf(BatteryThresholds, app.CurrentSettings.PauseBatteryThreshold) >= 0)
            app.SetPauseBatteryThreshold(30);
    }

    void CustomBattery_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CustomBattery_Commit(sender, e);
    }

    void CustomBattery_Commit(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(CustomBattery.Text, out var percent) && percent is >= 1 and <= 100)
            app.SetPauseBatteryThreshold(percent);
        else CustomBattery.Text = app.CurrentSettings.PauseBatteryThreshold.ToString();
    }

    void PowerSaving_Click(object sender, RoutedEventArgs e) => app.SetSmartPowerSaving(PowerSavingCheck.IsChecked == true);
    void KeepAwake_Click(object sender, RoutedEventArgs e) => app.SetKeepAwake(KeepAwakeCheck.IsChecked == true);

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) app.AddWallpapers(files);
        e.Handled = true;
    }

    // One playlist row. Missing files stay in the list, like macOS, but Next skips them.
    internal sealed record PlaylistEntry(string File)
    {
        public string Name { get; } = Path.GetFileName(File) + (System.IO.File.Exists(File) ? "" : " (file not found)");
        public string RemoveLabel => $"Remove {Path.GetFileName(File)}";
    }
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
