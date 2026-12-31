using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TouchCenter.Interop;

/// <summary>Win32 helpers for fullscreen detection and region / window capture.</summary>
internal static class ScreenInterop
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const uint GA_ROOT = 2;
    public const uint GW_HWNDNEXT = 2;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const int DWMWA_CLOAKED = 14;

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    public static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
        }
        catch { }
        return false;
    }

    public static string ClassNameOf(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(256);
            int n = GetClassName(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, n) : "";
        }
        catch { return ""; }
    }

    /// <summary>Visible frame of a window without the invisible DWM resize borders (falls back to GetWindowRect).</summary>
    public static bool TryGetWindowFrame(IntPtr hwnd, out RECT rect)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0
                && rect.Width > 0 && rect.Height > 0)
            {
                return true;
            }
        }
        catch { }
        return GetWindowRect(hwnd, out rect);
    }

    public static bool IsShellOrDesktopClass(string cls)
    {
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Button"
            or "Windows.UI.Core.CoreWindow" or "ApplicationManager_DesktopShellWindow" or "MultitaskingViewFrame"
            or "ForegroundStaging" or "XamlExplorerHostIslandWindow" or "Shell_InputSwitchTopLevelWindow";
    }

    /// <summary>True when the rectangle covers the whole monitor the window is on.</summary>
    public static bool CoversMonitor(IntPtr hwnd, RECT r)
    {
        IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return false;
        RECT m = mi.rcMonitor;
        const int tolerance = 2;
        return r.Left <= m.Left + tolerance && r.Top <= m.Top + tolerance
            && r.Right >= m.Right - tolerance && r.Bottom >= m.Bottom - tolerance;
    }

    /// <summary>
    /// Top-level window under a physical screen point, ignoring our own process (overlay, panel, bar)
    /// and shell surfaces such as the taskbar and the desktop.
    /// </summary>
    public static IntPtr FindWindowAt(int screenX, int screenY, IntPtr ownHwnd)
    {
        uint ownPid = (uint)Environment.ProcessId;
        for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
        {
            if (h == ownHwnd) continue;
            if (!IsWindowVisible(h) || IsIconic(h)) continue;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == ownPid) continue;
            if (IsCloaked(h)) continue;
            if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TRANSPARENT) != 0) continue;
            if (IsShellOrDesktopClass(ClassNameOf(h))) continue;
            if (!GetWindowRect(h, out RECT r)) continue;
            if (r.Width < 16 || r.Height < 16) continue;
            if (screenX >= r.Left && screenX < r.Right && screenY >= r.Top && screenY < r.Bottom) return h;
        }
        return IntPtr.Zero;
    }
}
