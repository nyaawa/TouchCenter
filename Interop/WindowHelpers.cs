using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using TouchCenter.Interop;
using TouchCenter.Services;

namespace TouchCenter.Interop;

internal static class WindowHelpers
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    /// <summary>
    /// Pull one of our windows to the foreground even when another process owns the foreground.
    /// A swipe observed through Raw Input arrives while the app underneath still owns the foreground,
    /// so a plain SetForegroundWindow is denied by the foreground lock; the panel would show topmost
    /// but inactive and would never receive Deactivated when the user taps somewhere else. Attaching
    /// to the foreground thread's input queue lifts that restriction for the call.
    /// </summary>
    public static bool ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        IntPtr fg = GetForegroundWindow();
        if (fg == hwnd) return true;

        uint curThread = GetCurrentThreadId();
        uint fgThread = 0;
        bool attached = false;
        try
        {
            if (fg != IntPtr.Zero)
            {
                fgThread = GetWindowThreadProcessId(fg, out _);
                if (fgThread != 0 && fgThread != curThread)
                    attached = AttachThreadInput(curThread, fgThread, true);
            }
            BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd) return true;
        }
        catch
        {
            // Fall through to the switch-based fallback.
        }
        finally
        {
            if (attached) AttachThreadInput(curThread, fgThread, false);
        }

        if (GetForegroundWindow() != hwnd)
        {
            try
            {
                SwitchToThisWindow(hwnd, true);
                NativeMethods.SetForegroundWindow(hwnd);
            }
            catch { }
        }
        return GetForegroundWindow() == hwnd;
    }

    /// <summary>Hide the window from Alt+Tab and (optionally) stop it from taking focus.</summary>
    public static void MakeToolWindow(Window window, bool noActivate = false)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex = (ex | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
            if (noActivate) ex |= NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
        }
        catch (Exception ex)
        {
            AppLog.Info("MakeToolWindow failed: " + ex.Message);
        }
    }
}
