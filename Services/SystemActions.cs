using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TouchCenter.Interop;

namespace TouchCenter.Services;

internal static class SystemActions
{
    public const ushort VK_LWIN = 0x5B;

    /// <summary>Opens a protocol / file / folder through the shell. Returns false if Windows has no handler.</summary>
    public static bool OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info($"OpenUri({uri}) failed: {ex.Message}");
            return false;
        }
    }

    public static void OpenUriOr(string uri, string fallbackUri)
    {
        if (!OpenUri(uri)) OpenUri(fallbackUri);
    }

    public static void Run(string file, string args = "")
    {
        try
        {
            var psi = new ProcessStartInfo(file) { UseShellExecute = true };
            if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
            if (File.Exists(file))
            {
                var dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
            }
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            AppLog.Info($"Run({file}, {args}) failed: {ex.Message}");
        }
    }

    public static void LaunchLauncher(LauncherItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Arguments)) Run(item.Target, item.Arguments);
        else Run(item.Target);
    }

    public static void OpenNetworkFlyout()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "ms-availablenetworks:") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Info("Network flyout failed: " + ex.Message);
            OpenUri("ms-settings:network-wifi");
        }
    }

    public static void Snipping()
    {
        if (!OpenUri("ms-screenclip:"))
        {
            string exe = Path.Combine(Environment.SystemDirectory, "SnippingTool.exe");
            if (File.Exists(exe)) Run(exe);
        }
    }

    public static void TaskView() => NativeMethods.SendShortcut(VK_LWIN, 0x09);   // Win+Tab
    public static void Project() => NativeMethods.SendShortcut(VK_LWIN, 0x50);    // Win+P
    public static void ConnectFlyout() => NativeMethods.SendShortcut(VK_LWIN, 0x4B); // Win+K
    public static void Lock() => NativeMethods.LockWorkStation();

    public static bool Sleep()
    {
        try
        {
            bool priv = NativeMethods.SetPrivilege("SeShutdownPrivilege", true);
            bool ok = NativeMethods.SetSuspendState(false, false, false);
            if (priv) NativeMethods.SetPrivilege("SeShutdownPrivilege", false);
            AppLog.Info($"Sleep requested priv={priv} ok={ok}");
            return ok;
        }
        catch (Exception ex)
        {
            AppLog.Info("Sleep failed: " + ex.Message);
            return false;
        }
    }

    public static void Hibernate() => Run("shutdown.exe", "/h");
    public static void SignOut() => Run("shutdown.exe", "/l");
    public static void Shutdown() => Run("shutdown.exe", "/s /t 0");
    public static void Restart() => Run("shutdown.exe", "/r /t 0");

    public static void OpenTerminal()
    {
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true });
            return;
        }
        catch
        {
            // Windows Terminal is not installed on every Windows 10 machine.
        }
        Run("powershell.exe");
    }

    private const uint WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;
    private static readonly SemaphoreSlim KeyboardGate = new(1, 1);
    private static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>
    /// Show the touch keyboard without blocking the caller (UI thread). Windows 11 uses the shell
    /// "ms-inputapp:" protocol and the text input framework's invoke COM call (the keyboard is normally
    /// hosted by TextInputHost.exe); Windows 10 shows the classic TabTip keyboard (IPTip_Main_Window).
    /// TabTip.exe is the host on every build; osk.exe is never used (it would stack a second keyboard).
    /// </summary>
    public static void ShowTouchKeyboard() => QueueKeyboardWork(showOnly: true);

    /// <summary>Show the touch keyboard, or dismiss it first when it is already on screen.</summary>
    public static void ToggleTouchKeyboard() => QueueKeyboardWork(showOnly: false);

    private static void QueueKeyboardWork(bool showOnly)
    {
        // Both the window enumeration and the wait loop can take a couple of seconds, so never run them on
        // the UI thread. One request at a time keeps a quick double-tap from stacking waits or keyboards.
        _ = Task.Run(() =>
        {
            KeyboardGate.Wait();
            try
            {
                if (showOnly) ShowTouchKeyboardCore();
                else ToggleTouchKeyboardCore();
            }
            catch (Exception ex)
            {
                AppLog.Info("Touch keyboard failed: " + ex.Message);
            }
            finally
            {
                KeyboardGate.Release();
            }
        });
    }

    private static void ShowTouchKeyboardCore()
    {
        if (IsTouchKeyboardVisible()) return;

        if (IsWindows11)
        {
            // Shell protocol used by the taskbar's touch keyboard button; the host can take a moment to appear.
            try { Process.Start(new ProcessStartInfo("ms-inputapp:") { UseShellExecute = true }); }
            catch (Exception ex) { AppLog.Info("ms-inputapp failed: " + ex.Message); }
            if (WaitTouchKeyboard(2500)) { AppLog.Info("Touch keyboard shown (ms-inputapp)"); return; }
        }

        ShowTabTipTouchKeyboard();
    }

    /// <summary>
    /// What the taskbar keyboard button does: make sure TabTip.exe (the UIHostNoLaunch COM server) is
    /// running, then call ITipInvocation.Toggle(desktop window) on a fresh instance. A stale TabTip process
    /// can sit there with no keyboard, so a failed first try restarts it and toggles once more. On builds
    /// without the COM class, starting TabTip.exe itself may still bring the keyboard up.
    /// </summary>
    private static void ShowTabTipTouchKeyboard()
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) KillProcess("TabTip"); // stale host: restart it once
            bool running = IsProcessRunning("TabTip");
            if (!running)
            {
                if (!StartTabTip()) return;
                Thread.Sleep(300); // let the host start before toggling (the taskbar click comes a moment later)
            }
            if (ToggleTip() && WaitTouchKeyboard(running ? 1500 : 2500))
            {
                AppLog.Info("Touch keyboard shown (TipInvocation)");
                return;
            }
            if (!running && WaitTouchKeyboard(600))
            {
                AppLog.Info("Touch keyboard shown (TabTip)");
                return;
            }
        }
        AppLog.Info("Touch keyboard did not appear");
    }

    private static bool StartTabTip()
    {
        string tabtip = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            "microsoft shared", "ink", "TabTip.exe");
        if (!File.Exists(tabtip))
        {
            AppLog.Info("Touch keyboard unavailable: TabTip.exe not found");
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(tabtip) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("TabTip start failed: " + ex.Message);
            return false;
        }
    }

    private static bool IsProcessRunning(string name)
    {
        var list = Process.GetProcessesByName(name);
        bool any = list.Length > 0;
        foreach (var p in list) p.Dispose();
        return any;
    }

    private static void ToggleTouchKeyboardCore()
    {
        if (IsTouchKeyboardVisible())
        {
            HideTouchKeyboard();
            return;
        }
        ShowTouchKeyboardCore();
    }

    private static void HideTouchKeyboard()
    {
        // The input pane API is the reliable on-screen check on Windows 10 2004+ / Windows 11: the keyboard is
        // hosted by TextInputHost and no visible top-level keyboard window may exist. Toggling closes it.
        if (IsInputPaneOpen() && ToggleTip() && WaitTouchKeyboardHidden(1500))
        {
            AppLog.Info("Touch keyboard hidden");
            return;
        }

        // Older builds expose the keyboard as a top-level window: ask it to close, then end only the host
        // that owns it when it ignores SC_CLOSE (the Windows 11 TextInputHost CoreWindow does).
        IntPtr hwnd = FindTouchKeyboardWindow();
        if (hwnd == IntPtr.Zero)
        {
            AppLog.Info(IsTouchKeyboardVisible() ? "Touch keyboard still visible" : "Touch keyboard hidden");
            return;
        }
        PostMessage(hwnd, WmSysCommand, new IntPtr(ScClose), IntPtr.Zero);
        var until = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < until)
        {
            if (FindTouchKeyboardWindow() == IntPtr.Zero)
            {
                AppLog.Info("Touch keyboard hidden");
                return;
            }
            Thread.Sleep(60);
        }
        if (GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid != 0)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                if (p.ProcessName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)
                    || p.ProcessName.Equals("TabTip", StringComparison.OrdinalIgnoreCase))
                {
                    p.Kill();
                }
            }
            catch { }
        }
        AppLog.Info("Touch keyboard hidden");
    }

    private static void KillProcess(string name)
    {
        foreach (var p in Process.GetProcessesByName(name))
        {
            try { p.Kill(); } catch { }
            finally { p.Dispose(); }
        }
    }

    private static bool WaitTouchKeyboard(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            if (IsTouchKeyboardVisible()) return true;
            Thread.Sleep(80);
        }
        return IsTouchKeyboardVisible();
    }

    private static bool WaitTouchKeyboardHidden(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            if (!IsTouchKeyboardVisible()) return true;
            Thread.Sleep(80);
        }
        return !IsTouchKeyboardVisible();
    }

    /// <summary>True when the touch keyboard is on screen (input pane shown, or a visible legacy keyboard window).</summary>
    public static bool IsTouchKeyboardVisible() => IsInputPaneOpen() || FindTouchKeyboardWindow() != IntPtr.Zero;

    /// <summary>
    /// The supported way to ask whether the touch keyboard / handwriting pane is up: a non-empty screen
    /// location from IFrameworkInputPane. This is what actually tracks the Windows 10 2004+ keyboard,
    /// which TextInputHost draws without a visible top-level window.
    /// </summary>
    private static bool IsInputPaneOpen()
    {
        try
        {
            var pane = (IFrameworkInputPane)new FrameworkInputPane();
            try
            {
                if (pane.Location(out RECT rect) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top) return true;
            }
            finally
            {
                Marshal.ReleaseComObject(pane);
            }
        }
        catch { } // class not registered on very old builds
        return false;
    }

    /// <summary>Show / hide the touch keyboard the way the taskbar button does; every click uses a fresh COM instance.</summary>
    private static bool ToggleTip()
    {
        try
        {
            var host = new UIHostNoLaunch();
            try
            {
                ((ITipInvocation)host).Toggle(GetDesktopWindow());
            }
            finally
            {
                Marshal.ReleaseComObject(host);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("TipInvocation.Toggle failed: " + ex.Message);
            return false;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    /// <summary>
    /// A window can carry the "visible" style and still be kept off screen by the shell (DWM cloaked).
    /// The touch keyboard host works like that: its CoreWindow stays "visible" while the keyboard is
    /// tucked away, so the cloak flag is what really tells shown from hidden.
    /// </summary>
    private static bool IsReallyVisible(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd)) return false;
        int hr = DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int));
        return hr != 0 || cloaked == 0;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder buffer, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    /// <summary>
    /// The touch keyboard is a visible, non-cloaked top-level window: Windows 10 shows TabTip.exe's
    /// "IPTip_Main_Window"; Windows 11 uses a "Windows.UI.Core.CoreWindow" owned by TextInputHost.exe
    /// (or TabTip.exe). A running host process alone does not mean the keyboard is on screen.
    /// </summary>
    private static IntPtr FindTouchKeyboardWindow()
    {
        IntPtr result = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsReallyVisible(hwnd)) return true;
            if (!GetWindowRect(hwnd, out RECT rect)) return true;
            if (rect.Right - rect.Left < 100 || rect.Bottom - rect.Top < 80) return true; // cloaked/zero-size leftovers

            var sb = new StringBuilder(128);
            if (GetClassName(hwnd, sb, sb.Capacity) == 0) return true;
            string cls = sb.ToString();
            bool legacyClass = cls == "IPTip_Main_Window";
            bool coreClass = cls == "Windows.UI.Core.CoreWindow";
            if (!legacyClass && !coreClass) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            try
            {
                using var p = Process.GetProcessById((int)pid);
                string name = p.ProcessName;
                bool tabTip = name.Equals("TabTip", StringComparison.OrdinalIgnoreCase);
                bool textInput = name.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase);
                if ((legacyClass && tabTip) || (coreClass && (tabTip || textInput)))
                {
                    result = hwnd;
                    return false;
                }
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    // Undocumented shell COM pair: the taskbar touch-keyboard button creates UIHostNoLaunch and calls
    // ITipInvocation.Toggle(desktop hwnd). TabTip.exe is its local server, so it must be running first.
    [ComImport, Guid("4ce576fa-83dc-4f88-951c-9d0782b4e376")]
    private class UIHostNoLaunch
    {
    }

    [ComImport, Guid("37c994e7-432b-4834-a2f7-dce1f13b834b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITipInvocation
    {
        void Toggle(IntPtr hwnd);
    }

    // Supported input-pane API (shobjidl_core): Location() returns an empty rect when the keyboard is hidden.
    [ComImport, Guid("d5120aa3-46ba-44c5-822d-ca8092c1fc72")]
    private class FrameworkInputPane
    {
    }

    [ComImport, Guid("5752238b-24f0-495a-82f1-2fd593056796")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFrameworkInputPane
    {
        [PreserveSig]
        int Advise([MarshalAs(UnmanagedType.IUnknown)] object pWindow, [MarshalAs(UnmanagedType.IUnknown)] object pHandler, out int pdwCookie);

        [PreserveSig]
        int AdviseWithHWND(IntPtr hwnd, [MarshalAs(UnmanagedType.IUnknown)] object pHandler, out int pdwCookie);

        [PreserveSig]
        int Unadvise(int pdwCookie);

        [PreserveSig]
        int Location(out RECT prcInputPaneScreenLocation);
    }
}
