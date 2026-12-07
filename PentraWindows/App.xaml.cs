using System.IO;
using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Pentra;

public partial class App : Application
{
    Settings settings = Settings.Load();
    WallpaperForm? wallpaper;
    SettingsWindow? settingsWindow;
    Forms.NotifyIcon? tray;
    bool trayHintShown;
    // Kept in fields so they live as long as the app.
    Mutex? singleInstance;
    EventWaitHandle? showRequest;
    EventWaitHandle? quitRequest;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Raised after the settings, the wallpaper or the last error change.
    public event Action? Changed;
    public Settings CurrentSettings => settings;
    public bool HasVideo => wallpaper?.HasVideo == true;
    public string? LastError { get; private set; }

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

        var atLogin = e.Args.Contains("--background");
        if (settings.WallpaperPath is { } path)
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

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        if (wallpaper != null)
        {
            wallpaper.Dispose();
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
        menu.Items.Add("Open Pentra", null, (_, _) => ShowSettings());
        menu.Items.Add("Choose Wallpaper…", null, (_, _) => ChooseWallpaper());
        menu.Items.Add(new Forms.ToolStripMenuItem(settings.IsPaused ? "Resume Playback" : "Pause Playback", null,
            (_, _) => TogglePause()) { Enabled = HasVideo });
        menu.Items.Add(new Forms.ToolStripMenuItem(settings.IsMuted ? "Unmute Audio" : "Mute Audio", null,
            (_, _) => ToggleMute()) { Enabled = HasVideo });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Shutdown());
    }

    public void ChooseWallpaper()
    {
        var dialog = new OpenFileDialog { Title = "Choose Wallpaper", Filter = Settings.FileFilter };
        if (dialog.ShowDialog(settingsWindow) == true) ShowWallpaper(dialog.FileName);
    }

    public void TogglePause() => UpdatePlayback(settings with { IsPaused = !settings.IsPaused });
    public void ToggleMute() => UpdatePlayback(settings with { IsMuted = !settings.IsMuted });
    public void SetVolume(double volume) => UpdatePlayback(settings with { Volume = volume });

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

        // A fresh window per wallpaper: once a video has drawn into a window, Windows can keep showing
        // its last frame over anything painted there later. The old window closes only after the new one loads.
        var window = new WallpaperForm();
        window.PlaybackFailed += message =>
            Notify($"Could not play {Path.GetFileName(settings.WallpaperPath)}: {message}");
        // listen for the TaskbarCreated message to re-attach automatically.
        window.HandleDestroyed += (_, _) => { if (wallpaper == window) wallpaper = null; };
        window.Show(); // still off-screen: the file loads before the window moves onto the desktop
        try
        {
            window.Open(path);
        }
        catch (Exception e) // any decoder error from a user file is reported, not fatal
        {
            window.Dispose();
            Notify($"Could not open {Path.GetFileName(path)}: {e.Message}");
            return;
        }

        if (Desktop.Attach(window.Handle) is { } error)
        {
            window.Dispose();
            Notify($"Could not attach to the desktop: {error}.");
            return;
        }

        wallpaper?.Dispose();
        wallpaper = window;
        LastError = null;
        UpdatePlayback(settings with { WallpaperPath = path });
    }

    void UpdatePlayback(Settings updated)
    {
        settings = updated;
        wallpaper?.SetPlayback(settings.IsPaused, settings.IsMuted, settings.Volume);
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
