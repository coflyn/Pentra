using System.Runtime.InteropServices;

namespace Pentra;

// The power state that decides Pause on Battery and Smart Power Saving, with the macOS rules.
readonly record struct PowerStatus(bool OnBattery, int Percent, bool BatterySaver)
{
    public static PowerStatus Read()
    {
        if (!GetSystemPowerStatus(out var status)) return new(false, 100, false);
        // Desktops without a battery report 255 (unknown): treat them as full, like macOS.
        return new(status.ACLineStatus == 0, status.BatteryLifePercent > 100 ? 100 : status.BatteryLifePercent,
            status.SystemStatusFlag == 1);
    }

    // Threshold 0 never pauses; 100 pauses at any battery level.
    public bool Pauses(Settings settings) =>
        OnBattery && settings.PauseBatteryThreshold > 0 && Percent <= settings.PauseBatteryThreshold;

    // Smart Power Saving: 480p in Battery Saver or at 20% or less, 720p on battery, otherwise 0 (full size).
    public int MaxVideoHeight(Settings settings) =>
        !settings.SmartPowerSaving ? 0 : BatterySaver || Percent <= 20 ? 480 : OnBattery ? 720 : 0;

    // Stops the display from turning off while a video plays. The flag lasts until the next call from this thread.
    public static void KeepDisplayAwake(bool awake) =>
        SetThreadExecutionState(ES_CONTINUOUS | (awake ? ES_DISPLAY_REQUIRED : 0));

    const uint ES_CONTINUOUS = 0x80000000, ES_DISPLAY_REQUIRED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    struct SystemPowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}
