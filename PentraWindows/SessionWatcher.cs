using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Pentra;

// Tracks the states in which nobody can see the wallpaper: displays off, system asleep, screen locked.
// A hidden window receives the notifications on the UI thread.
sealed class SessionWatcher : Forms.NativeWindow, IDisposable
{
    readonly Action changed;
    readonly IntPtr displayNotification;

    public bool DisplayOff { get; private set; }
    public bool Asleep { get; private set; }
    public bool Locked { get; private set; }

    public SessionWatcher(Action changed)
    {
        this.changed = changed;
        CreateHandle(new Forms.CreateParams());
        var displayState = ConsoleDisplayState;
        // Windows also sends the current display state right after this call.
        displayNotification = RegisterPowerSettingNotification(Handle, ref displayState, DEVICE_NOTIFY_WINDOW_HANDLE);
        WTSRegisterSessionNotification(Handle, NOTIFY_FOR_THIS_SESSION);
    }

    protected override void WndProc(ref Forms.Message m)
    {
        var before = (DisplayOff, Asleep, Locked);
        if (m.Msg == WM_POWERBROADCAST)
        {
            switch ((int)m.WParam)
            {
                case PBT_APMSUSPEND: Asleep = true; break;
                case PBT_APMRESUMEAUTOMATIC: Asleep = false; break;
                // POWERBROADCAST_SETTING: a GUID, the data length, then the state (0 off, 1 on, 2 dimmed).
                case PBT_POWERSETTINGCHANGE: DisplayOff = Marshal.ReadInt32(m.LParam, 20) == 0; break;
            }
        }
        else if (m.Msg == WM_WTSSESSION_CHANGE)
        {
            if ((int)m.WParam == WTS_SESSION_LOCK) Locked = true;
            else if ((int)m.WParam == WTS_SESSION_UNLOCK) Locked = false;
        }
        base.WndProc(ref m);
        if ((DisplayOff, Asleep, Locked) != before) changed();
    }

    public void Dispose()
    {
        WTSUnRegisterSessionNotification(Handle);
        UnregisterPowerSettingNotification(displayNotification);
        DestroyHandle();
    }

    static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    const int WM_POWERBROADCAST = 0x0218, WM_WTSSESSION_CHANGE = 0x02B1;
    const int PBT_APMSUSPEND = 0x4, PBT_APMRESUMEAUTOMATIC = 0x12, PBT_POWERSETTINGCHANGE = 0x8013;
    const int WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;
    const int DEVICE_NOTIFY_WINDOW_HANDLE = 0, NOTIFY_FOR_THIS_SESSION = 0;

    [DllImport("user32.dll")]
    static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, int flags);

    [DllImport("user32.dll")]
    static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    [DllImport("wtsapi32.dll")]
    static extern bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);

    [DllImport("wtsapi32.dll")]
    static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
}
