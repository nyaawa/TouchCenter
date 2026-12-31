using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace TouchCenter.Services;

/// <summary>
/// Keeps the white touch / pen cursor (and the tap / press-and-hold feedback) out of TouchCenter.
/// The cursor Windows shows on a touchscreen is a regular cursor, so it can be hidden like one;
/// WPF's legacy input stack just keeps putting the element cursor back. Five cooperating layers
/// cover every path that can bring it back:
///
///  1. <see cref="Stylus.SetIsTouchFeedbackEnabled"/>, <see cref="Stylus.SetIsTapFeedbackEnabled"/>
///     and <see cref="Stylus.SetIsPressAndHoldEnabled"/> are false on every window, and every
///     HWND gets SetWindowFeedbackSetting(FALSE) for all 11 OS feedback kinds.
///  2. Touch and stylus events hide the cursor with <see cref="Mouse.OverrideCursor"/> =
///     <see cref="Cursors.None"/> and SetCursor(NULL).
///  3. Any mouse event that is not provably physical input is treated as touch. WPF marks
///     stylus-promoted mouse events with StylusDevice, the OS marks promoted mouse messages with
///     the 0xFF5157xx signature in GetMessageExtraInfo(), and WPF's own touch-promoted mouse
///     messages arrive late (hundreds of ms after the lift) with neither marker. Physical mice
///     and touchpads always produce a Raw Input mouse report immediately before their mouse
///     message, so only a mouse event backed by fresh raw mouse input clears the override again.
///  4. Every TouchCenter window is subclassed: after WPF / DefWindowProc handled a cursor or
///     mouse message, SetCursor(NULL) is re-asserted while the cursor is hidden, so neither the
///     element cursor (Hand on tiles) nor the window class cursor can flash back.
///  5. The raw HID touch sink reports every contact frame, so the cursor is hidden even for
///     touches that never reach a WPF element (layered edges, captured input, popups, ...).
/// </summary>
internal static class TouchFeedbackGuard
{
    private const int FeedbackFirst = 1;  // FEEDBACK_TOUCH_CONTACTVISUALIZATION
    private const int FeedbackLast = 11;  // FEEDBACK_GESTURE_PRESSANDHOLD
    private const long PromotedSignature = 0xFF515700L;
    private const long PromotedMask = 0xFFFFFF00L;
    // How long after a raw touch frame the promoted mouse messages are still expected. WPF often
    // delivers them 200-400 ms after the finger lifted; better to hide the cursor a little too
    // long than to let a late promoted move restore it.
    private const int RawTouchSettleMs = 900;
    private const int RawFrameFreshMs = 1200;
    // Raw mouse evidence for a physical mouse message. Verified on this machine: WM_INPUT arrives
    // 0-3 ms BEFORE the WM_MOUSEMOVE / button message of the same report, so a short window is
    // enough; WPF's promoted touch mouse messages come 250-450 ms after the finger lifted and
    // never have raw mouse input behind them.
    private const int RawMouseFreshMs = 220;

    private const uint WmNcDestroy = 0x0082;
    private const uint WmSetCursor = 0x0020;
    private const uint WmMouseMove = 0x0200;
    private const int GwlWndProc = -4;

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowFeedbackSetting(IntPtr hwnd, int feedback, uint flags, uint size, ref int configuration);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly SubclassProc SubclassDelegate = SubclassWndProc;
    private static readonly Dictionary<IntPtr, IntPtr> OldProcs = new();
    private static readonly Dictionary<string, int> TraceCounts = new();
    private static readonly Dictionary<string, long> TraceLastTick = new();

    private static bool _installed;
    private static bool _cursorHidden;
    private static long _lastRawActiveTick = long.MinValue / 2;
    private static long _lastRawFrameTick = long.MinValue / 2;
    private static long _lastRawMouseTick = long.MinValue / 2;
    private static bool _rawActive;
    private static long _lastWpfTouchTick = long.MinValue / 2;

    /// <summary>Registers app-wide touch / stylus / mouse class handlers. Call once on the UI thread before windows are created.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        int ok = 0;

        try
        {
            // Register on the window instead of every UIElement. Touching the panel routes one event
            // through a deep visual tree; a UIElement class handler used to run for every element on
            // that route (plus stylus and promoted mouse events), which showed up as touch-only
            // stutter. Once per window is enough: these handlers only observe the source and keep the
            // cursor hidden, and the raw HID sink covers popups as well.
            var touchHandler = new EventHandler<TouchEventArgs>(OnPreviewTouch);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewTouchDownEvent, touchHandler, true);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewTouchMoveEvent, touchHandler, true);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewTouchUpEvent, touchHandler, true);
            ok |= 1;
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard touch handlers failed: " + ex.Message);
        }

        try
        {
            // StylusDown uses StylusDownEventHandler; Move / Up use StylusEventHandler.
            var stylusDownHandler = new StylusDownEventHandler(OnPreviewStylusDown);
            var stylusHandler = new StylusEventHandler(OnPreviewStylus);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewStylusDownEvent, stylusDownHandler, true);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewStylusMoveEvent, stylusHandler, true);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewStylusUpEvent, stylusHandler, true);
            ok |= 2;
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard stylus handlers failed: " + ex.Message);
        }

        try
        {
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseMoveEvent,
                new MouseEventHandler(OnPreviewMouseMove), true);
            EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseDownEvent,
                new MouseButtonEventHandler(OnPreviewMouseDown), true);
            ok |= 4;
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard mouse handlers failed: " + ex.Message);
        }

        AppLog.Info($"TouchFeedbackGuard installed (touch={(ok & 1) != 0}, stylus={(ok & 2) != 0}, mouse={(ok & 4) != 0})");
    }

    /// <summary>Turns off the built-in touch feedback and installs the cursor guards for a window.</summary>
    public static void Apply(Window window)
    {
        try
        {
            Stylus.SetIsTouchFeedbackEnabled(window, false);
            Stylus.SetIsTapFeedbackEnabled(window, false);
            Stylus.SetIsPressAndHoldEnabled(window, false);
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard apply failed: " + ex.Message);
        }
        try
        {
            window.SourceInitialized += (_, _) =>
            {
                DisableOsFeedback(window);
                SubclassWindow(window);
            };
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard hook failed: " + ex.Message);
        }
    }

    /// <summary>Called by the raw HID touch sink for every parsed report (true while any finger is on the glass).</summary>
    public static void NoteTouchContacts(bool active)
    {
        long now = Environment.TickCount64;
        _lastRawFrameTick = now;
        _rawActive = active;
        if (!active) return;
        _lastRawActiveTick = now;
        Trace("raw", 3, 1500, "TouchFeedbackGuard: raw touch frame active -> hide");
        HideCursor("raw-touch");
    }

    /// <summary>Called by the raw input mouse sink for every physical mouse / touchpad report.</summary>
    public static void NoteMouseInput()
    {
        _lastRawMouseTick = Environment.TickCount64;
    }

    // ------------------------------------------------------------------ WPF input events (all on the UI thread)

    private static bool IsTouchLikeMouse(MouseEventArgs e)
    {
        if (e.StylusDevice != null) return true;
        long extra = GetMessageExtraInfo().ToInt64();
        if ((extra & PromotedMask) == PromotedSignature) return true;
        long now = Environment.TickCount64;
        // A raw mouse report immediately before the mouse message proves physical mouse / touchpad
        // input, even if a finger touched the screen a moment ago (the mouse cursor must come back).
        if (now - _lastRawMouseTick <= RawMouseFreshMs) return false;
        if (_rawActive && now - _lastRawFrameTick < RawFrameFreshMs) return true;
        if (now - _lastRawActiveTick < RawTouchSettleMs) return true;
        if (now - _lastWpfTouchTick < RawTouchSettleMs) return true;
        // No raw mouse report accompanied this mouse message: it is a promoted touch / pen
        // mouse message (WPF delivers those late, after the finger lifted), not physical input.
        return true;
    }

    private static void OnPreviewTouch(object? sender, TouchEventArgs e)
    {
        _lastWpfTouchTick = Environment.TickCount64;
        string src = e.OriginalSource?.GetType().Name ?? "?";
        int id = e.TouchDevice?.Id ?? -1;
        Trace("touch", 6, 500, $"TouchFeedbackGuard: touch event src={src} dev={id}");
        HideCursor("touch");
    }

    private static void OnPreviewStylusDown(object sender, StylusDownEventArgs e)
    {
        _lastWpfTouchTick = Environment.TickCount64;
        string src = e.OriginalSource?.GetType().Name ?? "?";
        Trace("stylus", 6, 500, $"TouchFeedbackGuard: stylus down src={src}");
        HideCursor("stylus");
    }

    private static void OnPreviewStylus(object sender, StylusEventArgs e)
    {
        _lastWpfTouchTick = Environment.TickCount64;
        string src = e.OriginalSource?.GetType().Name ?? "?";
        Trace("stylus", 6, 500, $"TouchFeedbackGuard: stylus event src={src}");
        HideCursor("stylus");
    }

    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (IsTouchLikeMouse(e))
        {
            if (_cursorHidden)
            {
                long extra = GetMessageExtraInfo().ToInt64();
                Trace("touch-mouse", 8, 1000,
                    $"TouchFeedbackGuard: touch-like mouse move -> hide (stylus={e.StylusDevice != null} extra=0x{extra:X})");
            }
            HideCursor("touch-mouse");
            return;
        }
        if (_cursorHidden)
        {
            long extra = GetMessageExtraInfo().ToInt64();
            Trace("real-mouse", 8, 600, $"TouchFeedbackGuard: physical mouse move -> restore (extra=0x{extra:X})");
        }
        RestoreCursor("mouse-move");
    }

    private static void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsTouchLikeMouse(e))
        {
            if (_cursorHidden)
            {
                long extra = GetMessageExtraInfo().ToInt64();
                Trace("touch-mouse", 8, 1000,
                    $"TouchFeedbackGuard: touch-like mouse down -> hide (stylus={e.StylusDevice != null} extra=0x{extra:X})");
            }
            HideCursor("touch-mouse");
            return;
        }
        if (_cursorHidden)
        {
            long extra = GetMessageExtraInfo().ToInt64();
            Trace("real-mouse", 8, 600, $"TouchFeedbackGuard: physical mouse down -> restore (extra=0x{extra:X})");
        }
        RestoreCursor("mouse-down");
    }

    // ------------------------------------------------------------------ cursor state

    private static void HideCursor(string trigger)
    {
        // Already blank: skip user32 here. This runs on every routed touch event, and the window
        // subclass already re-asserts SetCursor(NULL) after any cursor message, so repeating the
        // call for every move only added touch input latency.
        if (_cursorHidden) return;
        _cursorHidden = true;
        try
        {
            if (!ReferenceEquals(Mouse.OverrideCursor, Cursors.None))
                Mouse.OverrideCursor = Cursors.None;
            SetCursor(IntPtr.Zero);
            Mouse.UpdateCursor();
            Trace("hide", 10, 500, "TouchFeedbackGuard: cursor hidden via " + trigger);
        }
        catch
        {
            // Never let cursor handling break touch input.
        }
    }

    private static void RestoreCursor(string trigger)
    {
        if (!_cursorHidden) return;
        _cursorHidden = false;
        try
        {
            Mouse.OverrideCursor = null;
            Mouse.UpdateCursor();
        }
        catch { }
        Trace("restore", 10, 500, "TouchFeedbackGuard: cursor restored via " + trigger);
    }

    /// <summary>
    /// After WPF / DefWindowProc handled a cursor or mouse message, put the blank cursor back while
    /// touch owns the pointer. The original window procedure always runs first.
    /// </summary>
    private static IntPtr SubclassWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!OldProcs.TryGetValue(hwnd, out IntPtr old)) return DefWindowProc(hwnd, msg, wParam, lParam);
        IntPtr result = CallWindowProc(old, hwnd, msg, wParam, lParam);
        if (msg == WmNcDestroy)
        {
            OldProcs.Remove(hwnd);
            SetWindowLongPtr(hwnd, GwlWndProc, old);
        }
        else if (_cursorHidden && IsCursorMessage(msg))
        {
            SetCursor(IntPtr.Zero);
        }
        return result;
    }

    private static bool IsCursorMessage(uint msg) =>
        msg == WmSetCursor || msg == WmMouseMove || msg == 0x00A0 /*WM_NCMOUSEMOVE*/ ||
        (msg >= 0x0201 && msg <= 0x020E) || (msg >= 0x00A1 && msg <= 0x00A6) ||
        msg == 0x0240 /*WM_TOUCH*/ || (msg >= 0x0245 && msg <= 0x024C) /*WM_POINTER...*/;

    private static void SubclassWindow(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || OldProcs.ContainsKey(hwnd)) return;
            IntPtr old = SetWindowLongPtr(hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(SubclassDelegate));
            if (old == IntPtr.Zero)
            {
                AppLog.Info($"TouchFeedbackGuard subclass failed for 0x{hwnd:X}: err={Marshal.GetLastWin32Error()}");
                return;
            }
            OldProcs[hwnd] = old;
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard subclass failed: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ rate-limited diagnostics

    private static void Trace(string key, int max, int minIntervalMs, string message)
    {
        int count = TraceCounts.TryGetValue(key, out int n) ? n : 0;
        if (count >= max) return;
        long now = Environment.TickCount64;
        if (TraceLastTick.TryGetValue(key, out long last) && now - last < minIntervalMs) return;
        TraceLastTick[key] = now;
        TraceCounts[key] = count + 1;
        AppLog.Info(message);
    }

    /// <summary>Disables every OS touch/pen feedback visual on the window's HWND.</summary>
    private static void DisableOsFeedback(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int applied = 0;
            int lastError = 0;
            for (int feedback = FeedbackFirst; feedback <= FeedbackLast; feedback++)
            {
                int off = 0;
                if (SetWindowFeedbackSetting(hwnd, feedback, 0, sizeof(int), ref off)) applied++;
                else lastError = Marshal.GetLastWin32Error();
            }
            AppLog.Info($"TouchFeedbackGuard OS feedback off for window 0x{hwnd:X}: {applied}/{FeedbackLast} (err={lastError})");
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchFeedbackGuard OS feedback failed: " + ex.Message);
        }
    }
}
