using System.Runtime.InteropServices;

namespace WattScope.UI.Services;

public sealed class FullscreenGameDetector
{
    private const int QunsRunningD3dFullScreen = 3;
    private const uint MonitorDefaultToNearest = 2;

    public bool IsFullscreenAppActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0 && state == QunsRunningD3dFullScreen)
            {
                return true;
            }

            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || IsIconic(hwnd))
            {
                return false;
            }

            if (!GetWindowRect(hwnd, out var winRect))
            {
                return false;
            }

            IntPtr hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (hMonitor == IntPtr.Zero)
            {
                return false;
            }

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(hMonitor, ref mi))
            {
                return false;
            }

            // Exclude desktop shell windows (Explorer/Progman/WorkerW) and compare exact fullscreen coverage.
            bool coversMonitor = winRect.Left <= mi.rcMonitor.Left &&
                                 winRect.Top <= mi.rcMonitor.Top &&
                                 winRect.Right >= mi.rcMonitor.Right &&
                                 winRect.Bottom >= mi.rcMonitor.Bottom;

            if (!coversMonitor)
            {
                return false;
            }

            IntPtr shell = GetShellWindow();
            IntPtr desktop = GetDesktopWindow();
            return hwnd != shell && hwnd != desktop;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
