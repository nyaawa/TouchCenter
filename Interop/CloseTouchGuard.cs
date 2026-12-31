using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using TouchCenter.Services;

namespace TouchCenter.Interop;

/// <summary>
/// Anti-mistouch shield for the close button of the foreground maximized / fullscreen / top-right
/// snapped window. A nearly invisible layered window (alpha = 1) sits over the real close corner:
///   - touch and pen input is swallowed, so the close button does not react to fingers;
///   - physical mouse input falls straight through (WM_NCHITTEST returns HTTRANSPARENT), so the
///     close button, title bar and content stay fully usable with a mouse;
///   - the covered rectangle is derived from the window's real DWM frame (not just the work area)
///     and refined by probing its WM_NCHITTEST HTCLOSE region, so taller title bars (Firefox,
///     custom-drawn apps, Electron) are covered as well. Base coverage is 46 x 50 DIP, expanded to
///     the probed close-button hit rectangle (bounded to 96 x 76 DIP from the top-right corner).
/// </summary>
internal static class CloseTouchGuard
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_TOUCH = 0x0240;
    private const uint WM_POINTERUPDATE = 0x0245;
    private const uint WM_POINTERDOWN = 0x0246;
    private const uint WM_POINTERUP = 0x0247;
    private const uint WM_POINTERENTER = 0x0249;
    private const uint WM_POINTERLEAVE = 0x024A;
    private const uint WM_POINTERCAPTURECHANGED = 0x024C;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_CLOSE = 0xF060;
    private const int SC_MOUSEMENU = 0xF090;
    private const int MA_NOACTIVATE = 3;
    private const int HTCLIENT = 1;
    private const int HTTRANSPARENT = -1;
    private const int HTCLOSE = 20;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const int IDC_ARROW = 32512;
    private const uint SMTO_BLOCK = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const double BaseWidthDip = 46.0;
    private const double BaseHeightDip = 50.0;
    private const double ProbeWidthDip = 96.0;
    private const double ProbeHeightDip = 72.0;
    private const double ProbeStepDip = 6.0;
    private const int ProbeIntervalMs = 1600;
    private const int PollIntervalMs = 100;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT_SOURCE { public int Device, Origin; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType, pointerId, frameId, pointerFlags;
        public IntPtr sourceDevice, hwndTarget;
        public POINT ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
        public uint dwTime, historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int i);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowFeedbackSetting(IntPtr hwnd, uint feedback, uint flags, uint size, ref int configuration);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetPropW(IntPtr hWnd, string lpString, IntPtr hData);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern bool GetCurrentInputMessageSource(out INPUT_SOURCE source);

    [DllImport("user32.dll")]
    private static extern bool GetPointerInfo(uint id, out POINTER_INFO info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    private const string ClassName = "TouchCenter.CloseButtonGuard";

    private static WndProcDelegate? _wndProc;
    private static DispatcherTimer? _poll;
    private static IntPtr _guardHwnd;
    private static IntPtr _target;
    private static IntPtr _pressedTarget;
    private static uint _pressedPid, _pressedThread;
    private static RECT _bounds, _frame, _monitor;
    private static RECT _probeRect;
    private static bool _hasProbe;
    private static double _scale = 1.0;
    private static long _lastProbeTick;
    private static bool _active;
    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    /// <summary>Start (or resume) guarding the maximized foreground window. Must be called on the UI thread.</summary>
    public static void Enable()
    {
        if (!EnsureCreated()) return;
        _active = true;
        _lastProbeTick = 0;
        if (_poll != null && !_poll.IsEnabled) _poll.Start();
        Update();
    }

    /// <summary>Stop guarding and hide the shield window.</summary>
    public static void Disable()
    {
        _active = false;
        _poll?.Stop();
        Hide();
    }

    /// <summary>Destroy the shield window (application exit).</summary>
    public static void Shutdown()
    {
        _active = false;
        _poll?.Stop();
        _poll = null;
        Hide();
        if (_guardHwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_guardHwnd); } catch { }
            _guardHwnd = IntPtr.Zero;
        }
    }

    private static bool EnsureCreated()
    {
        if (_guardHwnd != IntPtr.Zero) return true;
        try
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (hInstance == IntPtr.Zero) return false;
            _wndProc = WndProc;
            var wc = new WNDCLASSW
            {
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(IDC_ARROW)),
                hbrBackground = GetStockObject(0),
                lpszClassName = ClassName
            };
            ushort atom = RegisterClassW(ref wc);
            if (atom == 0 && Marshal.GetLastWin32Error() != 1410)
            {
                AppLog.Info("CloseTouchGuard RegisterClass failed: " + Marshal.GetLastWin32Error());
                return false;
            }

            uint exStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            _guardHwnd = CreateWindowExW(exStyle, ClassName, "TouchCenter Close Button Touch Guard", WS_POPUP,
                0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_guardHwnd == IntPtr.Zero)
            {
                AppLog.Info("CloseTouchGuard CreateWindowEx failed: " + Marshal.GetLastWin32Error());
                return false;
            }

            // Nearly invisible (alpha 1/255) but still hit-testable.
            SetLayeredWindowAttributes(_guardHwnd, 0, 1, 2);
            int disabled = 0;
            for (uint feature = 1; feature <= 11; feature++)
                SetWindowFeedbackSetting(_guardHwnd, feature, 0, 4, ref disabled);
            SetPropW(_guardHwnd, "MicrosoftTabletPenServiceProperty", new IntPtr(0x00110019));

            _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
            _poll.Tick += (_, _) => Update();
            AppLog.Info("CloseTouchGuard created");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("CloseTouchGuard init failed: " + ex.Message);
            return false;
        }
    }

    private static void Update()
    {
        if (!_active || _guardHwnd == IntPtr.Zero) return;
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _guardHwnd || !TryGuardFrame(fg, out RECT frame, out RECT monitor, out double scale))
        {
            Hide();
            return;
        }

        long now = Environment.TickCount64;
        bool changed = _target != fg || !SameRect(frame, _frame) || !SameRect(monitor, _monitor) || Math.Abs(scale - _scale) > 0.001;
        if (changed)
        {
            CancelMouse();
            _target = fg;
            _frame = frame;
            _monitor = monitor;
            _scale = scale;
            _hasProbe = false;
            _lastProbeTick = 0;
        }

        bool needProbe = _lastProbeTick == 0 || now - _lastProbeTick >= ProbeIntervalMs;
        if (needProbe)
        {
            _lastProbeTick = now;
            _hasProbe = ProbeCloseRegion(fg, frame, scale, out RECT probe);
            _probeRect = probe;
        }

        RECT rect = ComputeGuardRect(frame, monitor, scale, _hasProbe, _probeRect);
        bool moved = !SameRect(rect, _bounds) || !IsWindowVisible(_guardHwnd);
        if (!moved) return;
        _bounds = rect;
        SetWindowPos(_guardHwnd, HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height,
            SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
    }

    private static void Hide()
    {
        CancelMouse();
        _target = IntPtr.Zero;
        _hasProbe = false;
        _lastProbeTick = 0;
        if (_guardHwnd != IntPtr.Zero && IsWindowVisible(_guardHwnd)) ShowWindow(_guardHwnd, 0);
    }

    private static bool SameRect(RECT a, RECT b)
        => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private static bool IsShellClass(string cls)
    {
        switch (cls)
        {
            case "Progman":
            case "WorkerW":
            case "Shell_TrayWnd":
            case "Shell_SecondaryTrayWnd":
            case "Windows.UI.Core.CoreWindow":
            case "ApplicationManager_DesktopShellWindow":
            case "MultitaskingViewFrame":
            case "ForegroundStaging":
            case "XamlExplorerHostIslandWindow":
            case "SysShadow":
                return true;
            default:
                return cls.StartsWith("TouchCenter", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Decide whether the foreground window deserves a guard and return its visible DWM frame plus
    /// monitor bounds. Covers maximized windows, fullscreen borderless windows and windows snapped
    /// to the top-right corner of the work area; shell surfaces and our own process are ignored.
    /// </summary>
    private static bool TryGuardFrame(IntPtr window, out RECT frame, out RECT monitor, out double scale)
    {
        frame = default;
        monitor = default;
        scale = 1.0;
        try
        {
            if (window == IntPtr.Zero || !IsWindow(window) || !IsWindowVisible(window)) return false;
            uint pid = 0;
            GetWindowThreadProcessId(window, out pid);
            if (pid == 0 || pid == OwnPid) return false;

            var sb = new StringBuilder(256);
            GetClassNameW(window, sb, sb.Capacity);
            string cls = sb.ToString();
            if (IsShellClass(cls)) return false;

            IntPtr mon = MonitorFromWindow(window, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (mon == IntPtr.Zero) return false;
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(mon, ref info)) return false;

            uint dpi = 96;
            try
            {
                if (GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out uint dx, out _) == 0 && dx > 0) dpi = dx;
            }
            catch { }
            scale = dpi / 96.0;
            double sc = scale;

            RECT fr = default;
            bool frameOk = false;
            try
            {
                int hr = DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out fr, Marshal.SizeOf<RECT>());
                frameOk = hr == 0 && fr.Width > 0 && fr.Height > 0;
            }
            catch { }
            if (!frameOk && !GetWindowRect(window, out fr)) return false;
            if (fr.Width < (int)Math.Round(280 * sc) || fr.Height < (int)Math.Round(200 * sc)) return false;

            RECT monRect = info.rcMonitor, work = info.rcWork;
            bool zoomed = IsZoomed(window);
            bool fullscreen = fr.Width >= (int)Math.Round(monRect.Width * 0.94) && fr.Height >= (int)Math.Round(monRect.Height * 0.94);
            // Top-right snapped windows: flush with the work area's top and right, still a large window.
            // (A quarter snap is about half the work area's width and height, so don't require more than that.)
            // Use the window rect for the edge test: the DWM extended frame is inset by the invisible resize
            // border (~10px at 150%), which would make a flush-snapped window look 8-10px short of the edge.
            RECT wr = default;
            bool hasWindowRect = GetWindowRect(window, out wr);
            RECT edge = hasWindowRect ? wr : fr;
            bool snappedRight = edge.Top <= work.Top + (int)Math.Round(3 * sc)
                                && Math.Abs(edge.Right - work.Right) <= (int)Math.Round(4 * sc)
                                && fr.Width >= (int)Math.Round(monRect.Width * 0.42)
                                && fr.Height >= (int)Math.Round(work.Height * 0.40);
            if (!zoomed && !fullscreen && !snappedRight) return false;

            // The visible top-right corner must be on this monitor.
            if (fr.Right < monRect.Left + 200 * sc || fr.Right > monRect.Right + (int)Math.Round(4 * sc)) return false;
            if (fr.Top < monRect.Top - (int)Math.Round(4 * sc) || fr.Top > monRect.Top + (int)Math.Round(8 * sc)) return false;

            frame = fr;
            monitor = monRect;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Sample the target's WM_NCHITTEST grid near the top-right corner to find its real HTCLOSE area.</summary>
    private static bool ProbeCloseRegion(IntPtr target, RECT frame, double scale, out RECT closeRect)
    {
        closeRect = default;
        if (IsHungAppWindow(target)) return false;
        int step = Math.Max(3, (int)Math.Round(ProbeStepDip * scale));
        int searchW = (int)Math.Round(ProbeWidthDip * scale);
        int searchH = (int)Math.Round(ProbeHeightDip * scale);
        int left = frame.Right - searchW;
        int top = frame.Top;
        int right = frame.Right - 1;
        int bottom = frame.Top + searchH;

        int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
        int samples = 0;
        for (int y = top; y <= bottom; y += step)
        {
            for (int x = left; x <= right; x += step)
            {
                IntPtr lParam = new(((y & 0xFFFF) << 16) | (x & 0xFFFF));
                IntPtr r;
                IntPtr ok = SendMessageTimeoutW(target, WM_NCHITTEST, IntPtr.Zero, lParam,
                    SMTO_ABORTIFHUNG | SMTO_BLOCK, 12, out r);
                if (ok == IntPtr.Zero) return false; // hung / unresponsive: fall back to the base rectangle
                samples++;
                if (r.ToInt32() != HTCLOSE) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (maxX < 0 || samples == 0) return false;
        // The scan hits cell centres, so grow the found sample bounds by one step on every side.
        closeRect = new RECT
        {
            Left = Math.Max(frame.Right - searchW, minX - step),
            Top = Math.Max(frame.Top, minY - step),
            Right = Math.Min(frame.Right, maxX + step + 1),
            Bottom = Math.Min(frame.Top + searchH, maxY + step + 1)
        };
        return closeRect.Width > 0 && closeRect.Height > 0;
    }

    /// <summary>Base 46 x 50 DIP top-right corner, unioned with the probed close-button region.</summary>
    private static RECT ComputeGuardRect(RECT frame, RECT monitor, double scale, bool hasProbe, RECT probe)
    {
        int baseW = (int)Math.Round(BaseWidthDip * scale, MidpointRounding.AwayFromZero);
        int baseH = (int)Math.Round(BaseHeightDip * scale, MidpointRounding.AwayFromZero);
        int left = frame.Right - baseW;
        int top = frame.Top;
        int right = frame.Right;
        int bottom = frame.Top + baseH;
        if (hasProbe)
        {
            left = Math.Min(left, probe.Left);
            top = Math.Min(top, probe.Top);
            right = Math.Max(right, probe.Right);
            bottom = Math.Max(bottom, probe.Bottom);
            // Never grow beyond the probe search window.
            left = Math.Max(left, frame.Right - (int)Math.Round(ProbeWidthDip * scale));
            bottom = Math.Min(bottom, frame.Top + (int)Math.Round(ProbeHeightDip * scale));
        }
        left = Math.Max(monitor.Left, left);
        top = Math.Max(monitor.Top, top);
        right = Math.Min(monitor.Right, right);
        bottom = Math.Min(monitor.Bottom, bottom);
        if (right <= left || bottom <= top) return new RECT { Left = Math.Max(monitor.Left, monitor.Right - baseW), Top = monitor.Top, Right = monitor.Right, Bottom = Math.Min(monitor.Bottom, monitor.Top + baseH) };
        return new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
    }

    private static bool Contains(RECT r, POINT p) => p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;

    /// <summary>True for a physical mouse / touchpad message (not a promoted touch message).</summary>
    private static bool IsRealMouse()
    {
        try
        {
            if (((ulong)GetMessageExtraInfo().ToInt64() & 0xFFFFFF00UL) == 0xFF515700UL) return false;
            return !GetCurrentInputMessageSource(out INPUT_SOURCE source) || source.Device == 0 || source.Device == 2;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Strict variant used by WM_NCHITTEST: only an explicit mouse source is passed through.</summary>
    private static bool IsMouseHitTest()
    {
        try
        {
            if (((ulong)GetMessageExtraInfo().ToInt64() & 0xFFFFFF00UL) == 0xFF515700UL) return false;
            return GetCurrentInputMessageSource(out INPUT_SOURCE source) && source.Device == 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Fallback mouse-close detection when a mouse message still reaches the guard.</summary>
    private static bool IsClosePoint(POINT pt)
    {
        if (_hasProbe && Contains(_probeRect, pt)) return true;
        // Standard Windows caption button: right-most 46 x 32 DIP.
        int w = (int)Math.Round(BaseWidthDip * _scale, MidpointRounding.AwayFromZero);
        int h = (int)Math.Round(32.0 * _scale, MidpointRounding.AwayFromZero);
        return pt.X >= _frame.Right - w && pt.X < _frame.Right && pt.Y >= _frame.Top && pt.Y < _frame.Top + h;
    }

    private static void CancelMouse()
    {
        if (_pressedTarget != IntPtr.Zero && GetCapture() == _guardHwnd)
        {
            try { ReleaseCapture(); } catch { }
        }
        _pressedTarget = IntPtr.Zero;
        _pressedPid = 0;
        _pressedThread = 0;
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                // Physical mouse falls through to the app below (native close/title bar/content
                // behavior). Touch, pen and unknown sources are hit as the guard so they can be swallowed.
                return new IntPtr(IsMouseHitTest() ? HTTRANSPARENT : HTCLIENT);

            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);

            case WM_SETCURSOR:
                SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(IDC_ARROW)));
                return new IntPtr(1);

            case WM_TOUCH:
                // Touch contact on the shield: swallow it, nothing reaches the window below.
                return IntPtr.Zero;

            case WM_POINTERDOWN:
            case WM_POINTERUPDATE:
            case WM_POINTERUP:
            case WM_POINTERENTER:
            case WM_POINTERLEAVE:
            case WM_POINTERCAPTURECHANGED:
                {
                    uint pointerId = (uint)((long)wParam & 0xFFFF);
                    if (GetPointerInfo(pointerId, out POINTER_INFO info) && (info.pointerType == 2 || info.pointerType == 3))
                    {
                        // Touch (2) or pen (3): swallow so Windows does not promote it to a mouse click.
                        CancelMouse();
                        return IntPtr.Zero;
                    }
                    break;
                }

            case WM_LBUTTONDOWN:
            case WM_LBUTTONDBLCLK:
                if (IsRealMouse() && _target != IntPtr.Zero && GetForegroundWindow() == _target &&
                    GetCursorPos(out POINT downPt) && Contains(_bounds, downPt))
                {
                    SetCapture(hwnd);
                    if (GetCapture() == hwnd)
                    {
                        _pressedTarget = _target;
                        _pressedThread = GetWindowThreadProcessId(_target, out _pressedPid);
                    }
                }
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                {
                    IntPtr pressed = _pressedTarget;
                    bool close = GetCapture() == hwnd && IsRealMouse() && pressed != IntPtr.Zero && pressed == _target &&
                                 GetForegroundWindow() == pressed && GetCursorPos(out POINT upPt) && Contains(_bounds, upPt) &&
                                 IsClosePoint(upPt);
                    uint thread = 0;
                    uint pid = 0;
                    if (pressed != IntPtr.Zero) thread = GetWindowThreadProcessId(pressed, out pid);
                    close = close && thread != 0 && thread == _pressedThread && pid == _pressedPid;
                    CancelMouse();
                    if (close)
                    {
                        // Real mouse on the close button: let the target window handle its own close command.
                        PostMessageW(pressed, WM_SYSCOMMAND, new IntPtr(SC_CLOSE), IntPtr.Zero);
                    }
                    return IntPtr.Zero;
                }

            case WM_RBUTTONUP:
                if (IsRealMouse() && _target != IntPtr.Zero && GetForegroundWindow() == _target &&
                    GetCursorPos(out POINT menuPt) && Contains(_bounds, menuPt) && IsClosePoint(menuPt))
                {
                    IntPtr lp = new IntPtr(((menuPt.Y & 0xFFFF) << 16) | (menuPt.X & 0xFFFF));
                    PostMessageW(_target, WM_SYSCOMMAND, new IntPtr(SC_MOUSEMENU), lp);
                }
                return IntPtr.Zero;

            case WM_CAPTURECHANGED:
                _pressedTarget = IntPtr.Zero;
                _pressedPid = 0;
                _pressedThread = 0;
                break;

            case WM_DESTROY:
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}
