using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Pentra;

public partial class App : Application
{
    Settings settings = Settings.Load();
    Renderer? renderer;
    readonly List<WallpaperForm> monitors = [];
    readonly DispatcherTimer displayChange = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly DispatcherTimer playlistTimer = new();
    // Checks the battery and whether windows cover the desktop.
    readonly DispatcherTimer playbackCheck = new() { Interval = TimeSpan.FromMilliseconds(500) };
    SessionWatcher? session;
    DateTime? coveredSince;
    Settings? applied;
    bool keepingAwake;
    bool exiting;
    SettingsWindow? settingsWindow;
    Forms.NotifyIcon? tray;
    bool trayHintShown;
    // Kept in fields so they live as long as the app.
    Mutex? singleInstance;
    EventWaitHandle? showRequest;
    EventWaitHandle? quitRequest;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static readonly string ErrorLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pentra", "error.log");

    public static void LogError(Exception? error)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);
            File.AppendAllText(ErrorLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {error}\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Logging must never be the thing that crashes the app.
        }
    }

    // Raised after the settings, the wallpaper or the last error change.
    public event Action? Changed;
    public Settings CurrentSettings => settings;
    public bool HasVideo => settings.WallpaperPath is { } path && Settings.IsVideo(path);
    public IReadOnlyList<string> Playlist => settings.Playlist ?? [];
    // Like macOS: Next and the timer skip playlist files that were moved or deleted.
    List<string> Playable() => Playlist.Where(File.Exists).ToList();
    public bool CanAdvance => Playable().Count > 1;
    public string? LastError { get; private set; }
    // Why playback is paused without the user asking, or null.
    public string? AutoPauseReason { get; private set; }
    // The Smart Power Saving limit in effect, or 0.
    public int VideoHeightLimit { get; private set; }

    public bool StartsWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Pentra") != null;
        }
    }

    // --background: started at login, so no window. --quit: used by the uninstaller to close a running copy.
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Report unexpected errors instead of closing; the log keeps the details for a bug report.
        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);
            Notify($"Unexpected error: {args.Exception.Message}. Details are in {ErrorLogPath}.");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogError(args.ExceptionObject as Exception);
        var quit = e.Args.Contains("--quit");

        // Two running copies would stack two wallpapers. A second launch asks the first copy to show its window.
        singleInstance = new Mutex(true, @"Local\Pentra", out var isFirstInstance);
        showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Pentra.Show");
        quitRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Pentra.Quit");
        if (!isFirstInstance)
        {
            if (quit)
            {
                quitRequest.Set();
                // Wait until the running copy has exited, so the uninstaller can delete its files.
                try { singleInstance.WaitOne(5000); } catch (AbandonedMutexException) { }
            }
            else showRequest.Set();
            Shutdown();
            return;
        }
        if (quit)
        {
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(showRequest,
            (_, _) => Dispatcher.InvokeAsync(ShowSettings), null, Timeout.Infinite, false);
        ThreadPool.RegisterWaitForSingleObject(quitRequest,
            (_, _) => Dispatcher.InvokeAsync(() => Shutdown()), null, Timeout.Infinite, true);

        var iconStream = GetResourceStream(new Uri("pack://application:,,,/pentra.ico")).Stream;
        tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize),
            Text = "Pentra",
            ContextMenuStrip = new Forms.ContextMenuStrip(),
            Visible = true,
        };
        tray.ContextMenuStrip.Opening += (_, args) =>
        {
            BuildMenu(tray.ContextMenuStrip);
            args.Cancel = false; // an empty strip starts out cancelled
        };
        tray.MouseClick += (_, args) => { if (args.Button == Forms.MouseButtons.Left) ShowSettings(); };

        // Monitors added, removed or resized: rebuild the wallpaper windows once the changes settle.
        displayChange.Tick += (_, _) =>
        {
            displayChange.Stop();
            if (monitors.Count == 0) return;
            CloseMonitors();
            OpenMonitors();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        playlistTimer.Tick += (_, _) => NextWallpaper();
        RestartPlaylistTimer();
        session = new SessionWatcher(EvaluatePlayback);
        playbackCheck.Tick += (_, _) => EvaluatePlayback();
        playbackCheck.Start();

        var atLogin = e.Args.Contains("--background");
        var playable = Playable();
        var start = playable.Contains(settings.WallpaperPath ?? "") ? settings.WallpaperPath : playable.FirstOrDefault();
        if (start is { } path)
        {
            if (atLogin) ShowWallpaperWhenDesktopReady(path);
            else ShowWallpaper(path);
        }
        if (!atLogin) ShowSettings();
    }

    // Startup apps run while Explorer is still building the desktop, so wait up to a minute for it.
    async void ShowWallpaperWhenDesktopReady(string path)
    {
        for (var attempt = 0; attempt < 30 && !Desktop.IsReady; attempt++)
            await Task.Delay(2000);
        ShowWallpaper(path);
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        displayChange.Stop();
        displayChange.Start();
    });

    protected override void OnExit(ExitEventArgs e)
    {
        exiting = true;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        playbackCheck.Stop();
        session?.Dispose();
        tray?.Dispose();
        renderer?.Dispose();
        if (monitors.Count > 0)
        {
            foreach (var window in monitors) window.Dispose();
            Desktop.Restore();
        }
        base.OnExit(e);
    }

    void ShowSettings()
    {
        if (settingsWindow == null)
        {
            settingsWindow = new SettingsWindow(this);
            settingsWindow.Closed += (_, _) =>
            {
                settingsWindow = null;
                if (trayHintShown) return;
                trayHintShown = true;
                Notify("Pentra is still running. Click its tray icon to open it again.", inWindow: false);
            };
        }
        settingsWindow.Show();
        if (settingsWindow.WindowState == WindowState.Minimized) settingsWindow.WindowState = WindowState.Normal;
        settingsWindow.Activate();
    }

    void BuildMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        var name = settings.WallpaperPath is { } path ? Path.GetFileNameWithoutExtension(path) : "No Wallpaper";
        menu.Items.Add(new Forms.ToolStripMenuItem($"Now Playing: {name}") { Enabled = false });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem(settings.IsPaused ? "Resume Playback" : "Pause Playback", null,
            (_, _) => TogglePause()) { Enabled = HasVideo });
        menu.Items.Add(new Forms.ToolStripMenuItem("Next Wallpaper", null, (_, _) => NextWallpaper())
            { Enabled = CanAdvance });
        menu.Items.Add(new Forms.ToolStripMenuItem(settings.IsMuted ? "Unmute Audio" : "Mute Audio", null,
            (_, _) => ToggleMute()) { Enabled = HasVideo });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Open Pentra", null, (_, _) => ShowSettings());
        menu.Items.Add("Add Wallpapers…", null, (_, _) => ChooseWallpapers());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Shutdown());
    }

    public void ChooseWallpapers()
    {
        var dialog = new OpenFileDialog { Title = "Add Wallpapers", Filter = Settings.FileFilter, Multiselect = true };
        if (dialog.ShowDialog(settingsWindow) == true) AddWallpapers(dialog.FileNames);
    }

    // Adds files to the end of the playlist. Like macOS, the wallpaper only changes if none is showing.
    public void AddWallpapers(IEnumerable<string> paths)
    {
        var candidates = paths.ToList();
        var added = candidates.Where(Settings.IsSupported).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => !Playlist.Contains(path, StringComparer.OrdinalIgnoreCase)).ToList();
        if (added.Count == 0)
        {
            if (!candidates.Any(Settings.IsSupported)) Notify("Pentra plays videos, GIFs and images only.");
            return;
        }
        Update(settings with { Playlist = [.. Playlist, .. added] });
        if (!Playable().Contains(settings.WallpaperPath ?? "")) ShowWallpaper(added[0]);
    }

    public void SelectWallpaper(string path)
    {
        if (path != settings.WallpaperPath) ShowWallpaper(path);
    }

    // Removing the wallpaper on screen shows the item that takes its place, or the user's own wallpaper
    // when the playlist is empty.
    public void RemoveWallpaper(string path)
    {
        var index = Playable().IndexOf(path);
        Update(settings with { Playlist = Playlist.Where(p => p != path).ToArray() });
        if (path != settings.WallpaperPath) return;
        var rest = Playable();
        if (rest.Count > 0)
        {
            ShowWallpaper(rest[Math.Clamp(index, 0, rest.Count - 1)]);
            return;
        }
        renderer?.Clear();
        if (monitors.Count > 0)
        {
            CloseMonitors();
            Desktop.Restore();
        }
        Update(settings with { WallpaperPath = null });
    }

    public void NextWallpaper()
    {
        var paths = Playable();
        if (paths.Count < 2) return;
        ShowWallpaper(paths[NextIndex(paths.IndexOf(settings.WallpaperPath ?? ""), paths.Count, settings.IsShuffle)]);
    }

    // Shuffle never repeats the current wallpaper, like macOS. current is -1 when nothing in the list is showing.
    internal static int NextIndex(int current, int count, bool shuffle)
    {
        if (!shuffle) return (current + 1) % count;
        var next = Random.Shared.Next(count);
        return next == current ? (current + 1) % count : next;
    }

    void RestartPlaylistTimer()
    {
        playlistTimer.Stop();
        if (settings.PlaylistInterval <= 0 || !CanAdvance) return;
        playlistTimer.Interval = TimeSpan.FromMinutes(settings.PlaylistInterval);
        playlistTimer.Start();
    }

    // One week at most: DispatcherTimer rejects intervals over about 24 days.
    public void SetPlaylistInterval(int minutes) =>
        Update(settings with { PlaylistInterval = Math.Clamp(minutes, 0, 7 * 24 * 60) });

    public void SetShuffle(bool shuffle) => Update(settings with { IsShuffle = shuffle });

    public void DismissError()
    {
        LastError = null;
        Changed?.Invoke();
    }

    public void TogglePause() => Update(settings with { IsPaused = !settings.IsPaused });
    public void ToggleMute() => Update(settings with { IsMuted = !settings.IsMuted });
    public void SetVolume(double volume) => Update(settings with { Volume = volume });
    public void SetScaleMode(int mode) => Update(settings with { ScaleMode = mode });
    public void SetBlur(double blur) => Update(settings with { Blur = blur });
    public void SetBrightness(double brightness) => Update(settings with { Brightness = brightness });
    public void SetSpeed(double speed) => Update(settings with { Speed = speed });
    public void SetPauseBatteryThreshold(int percent) =>
        Update(settings with { PauseBatteryThreshold = Math.Clamp(percent, 0, 100) });
    public void SetSmartPowerSaving(bool enabled) => Update(settings with { SmartPowerSaving = enabled });
    public void SetKeepAwake(bool enabled) => Update(settings with { KeepAwake = enabled });

    public void SetStartsWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue("Pentra", $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue("Pentra", throwOnMissingValue: false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Notify($"Could not change the startup setting: {e.Message}");
            return;
        }
        Changed?.Invoke();
    }

    void ShowWallpaper(string path)
    {
        if (!File.Exists(path))
        {
            Notify($"Wallpaper file not found: {path}. Choose another one.");
            return;
        }
        if (!OpenMonitors()) return;
        LastError = null;
        renderer!.Show(path);
        Update(settings with { WallpaperPath = path });
    }

    // One wallpaper window per monitor, all drawn by one renderer. Returns false if the desktop is unavailable.
    bool OpenMonitors()
    {
        if (monitors.Count > 0) return true;
        if (renderer == null)
        {
            renderer = new Renderer();
            renderer.Failed += message => Dispatcher.InvokeAsync(() => Notify(message));
            renderer.DeviceLost += () => Dispatcher.InvokeAsync(RestartRenderer);
            applied = null; // a new renderer has no settings yet
            EvaluatePlayback();
        }
        foreach (var screen in Forms.Screen.AllScreens)
        {
            var window = new WallpaperForm(screen.Bounds.Size);
            window.Painted += () => renderer?.Invalidate();
            window.HandleDestroyed += (_, _) => OnMonitorWindowLost(window);
            window.Show();
            if (Desktop.Attach(window.Handle, screen.Bounds) is { } error)
            {
                window.Dispose();
                CloseMonitors();
                Notify($"Could not attach to the desktop: {error}.");
                return false;
            }
            monitors.Add(window);
        }
        renderer.SetSurfaces(monitors.Select(w => (w.Handle, w.ClientSize.Width, w.ClientSize.Height)).ToList());
        return true;
    }

    void CloseMonitors()
    {
        var windows = monitors.ToList();
        monitors.Clear(); // first, so the HandleDestroyed handlers below ignore these windows
        renderer?.SetSurfaces([]);
        foreach (var window in windows) window.Dispose();
    }

    // Explorer restarted and destroyed the windows with its WorkerW: attach new ones once the desktop is back.
    async void OnMonitorWindowLost(WallpaperForm window)
    {
        if (exiting || !monitors.Contains(window)) return;
        CloseMonitors();
        for (var attempt = 0; attempt < 30 && !Desktop.IsReady; attempt++)
            await Task.Delay(2000);
        if (!exiting && settings.WallpaperPath != null) OpenMonitors();
    }

    // The GPU was reset, for example by a driver update: start again with a new Direct3D device.
    void RestartRenderer()
    {
        var old = renderer;
        renderer = null;
        old?.Dispose();
        CloseMonitors();
        if (settings.WallpaperPath is { } path) ShowWallpaper(path);
    }

    void Update(Settings updated)
    {
        var playlistChanged = updated.Playlist != settings.Playlist || updated.PlaylistInterval != settings.PlaylistInterval;
        settings = updated;
        if (playlistChanged) RestartPlaylistTimer();
        EvaluatePlayback();
        try
        {
            settings.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Notify($"Could not save settings: {e.Message}");
        }
        Changed?.Invoke();
    }

    // The macOS rules: pause while nobody can see the wallpaper or the battery is below the threshold,
    // and keep the display awake only while a video actually plays.
    void EvaluatePlayback()
    {
        var power = PowerStatus.Read();
        var coveredNow = monitors.Count > 0 &&
            Desktop.IsCovered(Forms.Screen.AllScreens.Select(screen => screen.WorkingArea).ToList());
        coveredSince = coveredNow ? coveredSince ?? DateTime.UtcNow : null;
        // Like macOS, wait 1.5 seconds before pausing, so dragging windows around does not stutter playback.
        var covered = coveredSince is { } since && DateTime.UtcNow - since >= TimeSpan.FromSeconds(1.5);
        var reason =
            session is { Asleep: true } ? "the PC is asleep" :
            session is { Locked: true } ? "the screen is locked" :
            session is { DisplayOff: true } ? "the display is off" :
            power.Pauses(settings) ? "on battery" :
            covered ? "windows cover the desktop" : null;

        var effective = settings with
        {
            IsPaused = settings.IsPaused || reason != null,
            MaxVideoHeight = power.MaxVideoHeight(settings),
        };
        var stateChanged = reason != AutoPauseReason || effective.MaxVideoHeight != VideoHeightLimit;
        AutoPauseReason = reason;
        VideoHeightLimit = effective.MaxVideoHeight;
        if (effective != applied && renderer != null)
        {
            applied = effective;
            renderer.Apply(effective);
        }
        var awake = settings.KeepAwake && HasVideo && monitors.Count > 0 && !effective.IsPaused;
        if (awake != keepingAwake)
        {
            keepingAwake = awake;
            PowerStatus.KeepDisplayAwake(awake);
        }
        if (stateChanged) Changed?.Invoke();
    }

    // Errors show in the window when it is open, otherwise as a tray notification.
    void Notify(string message, bool inWindow = true)
    {
        if (inWindow)
        {
            LastError = message;
            Changed?.Invoke();
        }
        if (!inWindow || settingsWindow == null)
            tray?.ShowBalloonTip(5000, "Pentra", message, Forms.ToolTipIcon.Info);
    }
}
