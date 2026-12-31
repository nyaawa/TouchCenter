using System;
using System.Windows.Threading;
using TouchCenter.Interop;

namespace TouchCenter.Services;

/// <summary>
/// Polls the foreground window (twice a second) and reports when a real fullscreen application
/// (game, video player, presentation) takes over the screen. Only used when the user enabled
/// "全屏时隐藏控制中心"; exclusive fullscreen modes may still cover the bar because Windows gives
/// such windows the topmost display surface.
/// </summary>
internal sealed class FullscreenWatcher : IDisposable
{
    private readonly DispatcherTimer _timer;
    private bool _fullscreen;
    private bool _disposed;

    /// <summary>Raised on the UI thread with the new state.</summary>
    public event Action<bool>? Changed;

    public bool IsFullscreen => _fullscreen;

    public FullscreenWatcher()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        _timer.Tick += (_, _) => Evaluate();
    }

    public void Start() => _timer.Start();

    public void Evaluate()
    {
        if (_disposed) return;
        bool fs = DetectFullscreen();
        if (fs == _fullscreen) return;
        _fullscreen = fs;
        AppLog.Info("Foreground fullscreen=" + fs);
        try { Changed?.Invoke(fs); } catch (Exception ex) { AppLog.Info("FullscreenWatcher.Changed failed: " + ex.Message); }
    }

    private static bool DetectFullscreen()
    {
        try
        {
            IntPtr hwnd = ScreenInterop.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            ScreenInterop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            if (!ScreenInterop.IsWindowVisible(hwnd) || ScreenInterop.IsIconic(hwnd)) return false;
            if (ScreenInterop.IsCloaked(hwnd)) return false;
            string cls = ScreenInterop.ClassNameOf(hwnd);
            if (ScreenInterop.IsShellOrDesktopClass(cls)) return false;
            if (!ScreenInterop.GetWindowRect(hwnd, out var r)) return false;
            if (r.Width <= 0 || r.Height <= 0) return false;
            return ScreenInterop.CoversMonitor(hwnd, r);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
    }
}
