using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace Pentra;

public partial class SettingsWindow : Window
{
    readonly App app;
    IReadOnlyList<string>? shownPlaylist;
    List<PlaylistEntry> entries = [];
    // Lives as long as the window, so closing it frees the images.
    readonly Dictionary<string, BitmapSource?> thumbnails = new(StringComparer.OrdinalIgnoreCase);
    // True until the first Refresh: sliders fire ValueChanged while InitializeComponent builds them.
    bool refreshing = true;

    // Values for the segment, combo box and preset lists, in the order the window shows them (as on macOS).
    static readonly double[] Speeds = [0.5, 1, 1.5, 2];
    static readonly int[] Intervals = [0, 1, 5, 10, 15, 30, 60]; // minutes; the last combo box item is Custom
    static readonly int[] BatteryThresholds = [0, 20, 50]; // percent; the last combo box item is Custom

    public SettingsWindow(App app)
    {
        InitializeComponent();
        this.app = app;
        var version = typeof(App).Assembly.GetName().Version!;
        VersionText.Text = $"Version {version.Major}.{version.Minor}.{version.Build} • © 2026 Coflyn";
        app.Changed += Refresh;
        Closed += (_, _) => app.Changed -= Refresh;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Refresh();
    }

    RadioButton[] ScaleButtons => ScaleGroup.Children.OfType<RadioButton>().ToArray();
    RadioButton[] SpeedButtons => SpeedGroup.Children.OfType<RadioButton>().ToArray();

    void Refresh()
    {
        refreshing = true;
        var settings = app.CurrentSettings;

        var playlist = app.Playlist;
        if (!ReferenceEquals(playlist, shownPlaylist))
        {
            shownPlaylist = playlist;
            entries = playlist.Select(file => new PlaylistEntry(file)).ToList();
            Thumbnails.ItemsSource = entries;
            LoadThumbnails();
        }
        foreach (var entry in entries) entry.IsActive = entry.File == settings.WallpaperPath;
        EmptyPlaylistText.Visibility = Show(playlist.Count == 0);
        IntervalSection.Visibility = Show(playlist.Count > 1);
        SelectPreset(IntervalBox, CustomInterval, CustomInterval, Intervals, settings.PlaylistInterval);

        BrightnessSlider.Value = settings.Brightness;
        BlurSlider.Value = settings.Blur;
        for (var i = 0; i < ScaleButtons.Length; i++) ScaleButtons[i].IsChecked = settings.ScaleMode == i;
        MuteSwitch.IsChecked = settings.IsMuted;
        VolumeRow.Visibility = Show(!settings.IsMuted);
        VolumeSlider.Value = settings.Volume;

        for (var i = 0; i < SpeedButtons.Length; i++) SpeedButtons[i].IsChecked = settings.Speed == Speeds[i];
        ShuffleSwitch.IsChecked = settings.IsShuffle;
        PauseSwitch.IsChecked = settings.IsPaused;
        SelectPreset(BatteryBox, CustomBatteryPanel, CustomBattery, BatteryThresholds, settings.PauseBatteryThreshold);
        PowerSavingSwitch.IsChecked = settings.SmartPowerSaving;
        KeepAwakeSwitch.IsChecked = settings.KeepAwake;
        StartupSwitch.IsChecked = app.StartsWithWindows;

        // macOS shows only the user's pause; Windows also says when it paused by itself, and why.
        var autoReason = app.HasVideo && !settings.IsPaused ? app.AutoPauseReason : null;
        var paused = settings.IsPaused || autoReason != null;
        EngineDot.SetResourceReference(Shape.FillProperty, paused ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");
        EngineText.Text = paused ? "Engine Paused" : "Engine Running";
        EngineReason.Text = autoReason == null ? "" : $"Automatically: {autoReason}";
        EngineReason.Visibility = Show(autoReason != null);

        ErrorText.Text = app.LastError;
        ErrorBanner.Visibility = Show(app.LastError != null);
        refreshing = false;
    }

    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    // A combo box of presets whose last item is Custom, with a text field shown for custom values.
    static void SelectPreset(ComboBox box, UIElement customPanel, TextBox customField, int[] presets, int value)
    {
        var index = Array.IndexOf(presets, value);
        box.SelectedIndex = index < 0 ? presets.Length : index;
        customPanel.Visibility = Show(index < 0);
        if (!customField.IsKeyboardFocused) customField.Text = value.ToString();
    }

    // Explorer makes the thumbnails on one background thread, in playlist order.
    void LoadThumbnails()
    {
        var pending = new List<PlaylistEntry>();
        foreach (var entry in entries)
        {
            if (thumbnails.TryGetValue(entry.File, out var cached)) entry.SetThumbnail(cached);
            else pending.Add(entry);
        }
        if (pending.Count == 0) return;
        var thread = new Thread(() =>
        {
            foreach (var entry in pending)
            {
                var image = File.Exists(entry.File) ? Thumbnail(entry.File) : null;
                Dispatcher.InvokeAsync(() =>
                {
                    thumbnails[entry.File] = image;
                    entry.SetThumbnail(image);
                });
            }
        }) { IsBackground = true, Name = "Pentra thumbnails" };
        thread.SetApartmentState(ApartmentState.STA); // the shell's thumbnail objects expect a COM STA thread
        thread.Start();
    }

    void Thumbnails_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The row has no scrollbar, like macOS: the wheel scrolls it sideways, and once it reaches an end
        // the wheel scrolls the page instead.
        var row = ThumbnailScroller;
        var atEnd = e.Delta < 0 ? row.HorizontalOffset >= row.ScrollableWidth : row.HorizontalOffset <= 0;
        if (atEnd) MainScroller.ScrollToVerticalOffset(MainScroller.VerticalOffset - e.Delta);
        else row.ScrollToHorizontalOffset(row.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    void Add_Click(object sender, RoutedEventArgs e) => app.ChooseWallpapers();
    void Select_Click(object sender, RoutedEventArgs e) => app.SelectWallpaper((string)((FrameworkElement)sender).Tag);
    void Remove_Click(object sender, RoutedEventArgs e) => app.RemoveWallpaper((string)((FrameworkElement)sender).Tag);
    void DismissError_Click(object sender, RoutedEventArgs e) => app.DismissError();

    void Link_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo((string)((FrameworkElement)sender).Tag) { UseShellExecute = true });

    void Interval_Changed(object sender, SelectionChangedEventArgs e)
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

    void Brightness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!refreshing) app.SetBrightness(e.NewValue);
    }

    void Blur_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!refreshing) app.SetBlur(e.NewValue);
    }

    void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!refreshing) app.SetVolume(e.NewValue);
    }

    void Scale_Click(object sender, RoutedEventArgs e) => app.SetScaleMode(Array.IndexOf(ScaleButtons, sender));
    void Speed_Click(object sender, RoutedEventArgs e) => app.SetSpeed(Speeds[Array.IndexOf(SpeedButtons, sender)]);
    void Mute_Click(object sender, RoutedEventArgs e) => app.ToggleMute();
    void Shuffle_Click(object sender, RoutedEventArgs e) => app.SetShuffle(ShuffleSwitch.IsChecked == true);
    void Pause_Click(object sender, RoutedEventArgs e) => app.TogglePause();
    void PowerSaving_Click(object sender, RoutedEventArgs e) => app.SetSmartPowerSaving(PowerSavingSwitch.IsChecked == true);
    void KeepAwake_Click(object sender, RoutedEventArgs e) => app.SetKeepAwake(KeepAwakeSwitch.IsChecked == true);
    void Startup_Click(object sender, RoutedEventArgs e) => app.SetStartsWithWindows(StartupSwitch.IsChecked == true);

    void Battery_Changed(object sender, SelectionChangedEventArgs e)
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

    // One thumbnail in the Wallpaper Source row. Missing files stay in the list, like macOS, but Next skips them.
    internal sealed class PlaylistEntry(string file) : INotifyPropertyChanged
    {
        bool isActive;

        public event PropertyChangedEventHandler? PropertyChanged;
        public string File => file;
        public string Name { get; } = Path.GetFileName(file);
        public bool Missing { get; } = !System.IO.File.Exists(file);
        public string Label => Missing ? $"{Name} (file not found)" : Name;
        public string RemoveLabel => $"Remove {Name}";
        public BitmapSource? Thumbnail { get; private set; }
        public bool IsLoading { get; private set; } = true;
        public bool ShowPlaceholder => !IsLoading && Thumbnail == null;
        // Error, video or picture glyph from Segoe MDL2 Assets.
        public string PlaceholderGlyph => Missing ? "" : Settings.IsVideo(file) ? "" : "";

        public bool IsActive
        {
            get => isActive;
            set
            {
                if (isActive == value) return;
                isActive = value;
                PropertyChanged?.Invoke(this, new(nameof(IsActive)));
            }
        }

        public void SetThumbnail(BitmapSource? image)
        {
            (Thumbnail, IsLoading) = (image, false);
            foreach (var name in new[] { nameof(Thumbnail), nameof(IsLoading), nameof(ShowPlaceholder) })
                PropertyChanged?.Invoke(this, new(name));
        }
    }

    // Explorer's own thumbnail, so videos get a preview frame without decoding them here.
    // Returns null when Windows has no thumbnail for the file.
    static BitmapSource? Thumbnail(string path)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        try
        {
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            if (factory.GetImage(new Size2 { Width = 256, Height = 170 }, SIIGBF_BIGGERSIZEOK, out var bitmap) != 0)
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
