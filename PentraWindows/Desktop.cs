using System.Runtime.InteropServices;

namespace Pentra;

// Places a window between the desktop background and the desktop icons.
static class Desktop
{
    // Places hwnd over one monitor (bounds in screen pixels). Returns null on success, or the step that failed.
    public static string? Attach(IntPtr hwnd, System.Drawing.Rectangle bounds)
    {
        var workerW = FindWorkerW(out var error);
        if (workerW == IntPtr.Zero) return error;

        SetParent(hwnd, workerW);
        // WorkerW starts at the top-left of the virtual screen, so positions inside it are offset by that corner.
        SetWindowPos(hwnd, IntPtr.Zero,
            bounds.X - GetSystemMetrics(SM_XVIRTUALSCREEN), bounds.Y - GetSystemMetrics(SM_YVIRTUALSCREEN),
            bounds.Width, bounds.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        return null;
    }

    // False right after login, while Explorer is still building the desktop.
    public static bool IsReady => FindWorkerW(out _) != IntPtr.Zero;

    // Finds the window behind the desktop icons, or returns IntPtr.Zero with the step that failed.
    static IntPtr FindWorkerW(out string? error)
    {
        error = null;
        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
        {
            error = "Progman window not found";
            return IntPtr.Zero;
        }

        // 0xD/0x1 are the values Lively Wallpaper sends.
        if (SendMessageTimeout(progman, 0x052C, 0xD, 0x1, SMTO_NORMAL, 1000, out _) == IntPtr.Zero)
        {
            error = "Explorer did not answer the WorkerW request";
            return IntPtr.Zero;
        }

        // Windows 10: the WorkerW right after the window that holds the icons (SHELLDLL_DefView)
        // is the one behind the icons.
        var workerW = IntPtr.Zero;
        var iconsHost = IntPtr.Zero;
        EnumWindows((top, _) =>
        {
            if (FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return true;
            iconsHost = top;
            workerW = FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
            return false;
        }, IntPtr.Zero);

        // shortcut: Windows 11 24H2 keeps the WorkerW inside Progman; this branch is untested, check it on a 24H2 machine.
        if (workerW == IntPtr.Zero) workerW = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        if (workerW == IntPtr.Zero)
            error = iconsHost == IntPtr.Zero
                ? "desktop icons window not found"
                : $"no WorkerW after the icons window ({(iconsHost == progman ? "Progman" : "WorkerW")}), Windows {Environment.OSVersion.Version}";
        return workerW;
    }

    // Re-applies the user's own wallpaper so the last video frame does not stay on the desktop after quitting.
    public static void Restore()
    {
        var path = new char[MAX_PATH];
        if (SystemParametersInfo(SPI_GETDESKWALLPAPER, MAX_PATH, path, 0))
            SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, new string(path).TrimEnd('\0'), 0);
    }

    const int SMTO_NORMAL = 0;
    const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77;
    const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;
    const uint SPI_GETDESKWALLPAPER = 0x0073, SPI_SETDESKWALLPAPER = 0x0014;
    const int MAX_PATH = 260;

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
        int flags, int timeoutMs, out IntPtr result);

    [DllImport("user32.dll")]
    static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SystemParametersInfo(uint action, uint param, char[] buffer, uint winIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SystemParametersInfo(uint action, uint param, string value, uint winIni);
}
