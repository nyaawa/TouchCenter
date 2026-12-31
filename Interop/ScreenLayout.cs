using System;
using System.Runtime.InteropServices;
using TouchCenter.Services;

namespace TouchCenter.Interop;

internal readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

internal readonly record struct MonitorArea(ScreenRect Work, uint Dpi)
{
    public double Scale => Dpi >= 48 ? Dpi / 96.0 : 1.0;
}

internal readonly record struct HandleBounds(int Left, int Top, int WidthPx, int HeightPx, MonitorArea Monitor);

/// <summary>
/// Physical-pixel screen geometry shared by the top-edge pull bar and the panel, so both stay on the
/// same monitor and follow the bar even when monitor layouts / DPI scales differ.
/// </summary>
internal static class ScreenLayout
{
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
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

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    private static MonitorArea FromHandle(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                uint dpi = 96;
                try
                {
                    if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dx, out _) != 0 || dx == 0) dpi = 96;
                    else dpi = dx;
                }
                catch
                {
                    dpi = 96;
                }
                var work = new ScreenRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
                return new MonitorArea(work, dpi);
            }
        }
        return new MonitorArea(new ScreenRect(0, 0, 1024, 768), 96);
    }

    /// <summary>Monitor whose work area contains (or is nearest to) the given physical screen point.</summary>
    public static MonitorArea GetMonitor(int screenX, int screenY)
        => FromHandle(MonitorFromPoint(new POINT { X = screenX, Y = screenY }, MONITOR_DEFAULTTONEAREST));

    public static MonitorArea GetPrimaryMonitor()
        => FromHandle(MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY));

    /// <summary>
    /// Where the top-edge bar lives, in physical screen pixels: the saved position clamped into the
    /// nearest monitor's work area, with its top edge pinned to that monitor's top. A bar that has
    /// never been positioned starts top-centre on the primary monitor. The panel is always centred
    /// under this bar (both fixed and draggable modes), so no corner docking is involved.
    /// </summary>
    public static HandleBounds GetHandleBounds(AppSettings s)
    {
        if (s.HandleX != int.MinValue && s.HandleY != int.MinValue)
        {
            MonitorArea mon = GetMonitor(s.HandleX + 24, s.HandleY + 4);
            int width = (int)Math.Round(EdgeHotZoneWindow.HandleWidthDip * mon.Scale);
            int height = (int)Math.Round(EdgeHotZoneWindow.HandleHeightDip * mon.Scale);
            int left = ClampLeft(s.HandleX, width, mon.Work);
            // The saved left edge may hug the seam between two monitors: follow where the bar's centre is.
            MonitorArea center = GetMonitor(left + width / 2, mon.Work.Top + 2);
            if (center.Work != mon.Work)
            {
                mon = center;
                width = (int)Math.Round(EdgeHotZoneWindow.HandleWidthDip * mon.Scale);
                height = (int)Math.Round(EdgeHotZoneWindow.HandleHeightDip * mon.Scale);
                left = ClampLeft(s.HandleX, width, mon.Work);
            }
            return new HandleBounds(left, mon.Work.Top, width, height, mon);
        }

        MonitorArea primary = GetPrimaryMonitor();
        int fixedWidth = (int)Math.Round(EdgeHotZoneWindow.HandleWidthDip * primary.Scale);
        int fixedHeight = (int)Math.Round(EdgeHotZoneWindow.HandleHeightDip * primary.Scale);
        int centeredLeft = primary.Work.Left + Math.Max(0, (primary.Work.Width - fixedWidth) / 2);
        return new HandleBounds(centeredLeft, primary.Work.Top, fixedWidth, fixedHeight, primary);
    }

    /// <summary>Horizontal position of the bar on its current monitor: 0 = left edge, 100 = right edge.</summary>
    public static double GetHandlePercent(AppSettings s)
    {
        HandleBounds b = GetHandleBounds(s);
        int travel = b.Monitor.Work.Width - b.WidthPx;
        if (travel <= 0) return 50.0;
        double pct = (b.Left - b.Monitor.Work.Left) * 100.0 / travel;
        return Math.Clamp(pct, 0.0, 100.0);
    }

    /// <summary>Move the bar (and therefore the panel) horizontally on its current monitor; 0..100 spans the full work width.</summary>
    public static void SetHandlePercent(AppSettings s, double percent)
    {
        HandleBounds b = GetHandleBounds(s);
        int travel = Math.Max(0, b.Monitor.Work.Width - b.WidthPx);
        double pct = Math.Clamp(percent, 0.0, 100.0);
        int left = b.Monitor.Work.Left + (int)Math.Round(travel * pct / 100.0);
        s.HandleX = ClampLeft(left, b.WidthPx, b.Monitor.Work);
        s.HandleY = b.Top;
    }

    public static int ClampLeft(int left, int width, ScreenRect work)
    {
        int max = Math.Max(work.Left, work.Right - width);
        return Math.Clamp(left, work.Left, max);
    }

    /// <summary>Move a window to a physical-pixel position (optionally resizing); keeps z-order and activation.</summary>
    public static bool MoveWindow(IntPtr hwnd, int left, int top, bool resize = false, int widthPx = 0, int heightPx = 0)
    {
        if (hwnd == IntPtr.Zero) return false;
        uint flags = SWP_NOZORDER | SWP_NOACTIVATE;
        if (!resize) flags |= SWP_NOSIZE;
        return SetWindowPos(hwnd, IntPtr.Zero, left, top, widthPx, heightPx, flags);
    }

    /// <summary>Raise a topmost window above other topmost windows without activating it.</summary>
    public static void BringToTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public static bool TryGetWindowRect(IntPtr hwnd, out ScreenRect rect)
    {
        rect = default;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT r)) return false;
        rect = new ScreenRect(r.Left, r.Top, r.Right, r.Bottom);
        return true;
    }
}
