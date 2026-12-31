using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TouchCenter.Interop;
using TouchCenter.Services;

namespace TouchCenter;

public partial class App : Application
{
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private MainWindow? _main;
    private EdgeHotZoneWindow? _edge;
    private TouchEdgeSwipe? _touchEdge;
    private TrayHost? _tray;
    private FullscreenWatcher? _fullscreen;
    private HotkeyService? _hotkeys;
    private bool _fullscreenHidden;
    private bool _ownsMutex;
    private volatile bool _listening;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppLog.Info("App starting; args=" + string.Join(" ", e.Args));

        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Info("DispatcherUnhandledException: " + args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Info("UnhandledException: " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Info("UnobservedTaskException: " + args.Exception);
            args.SetObserved();
        };

        _mutex = new Mutex(initiallyOwned: true, @"Local\TouchCenter.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            try { EventWaitHandle.OpenExisting(@"Local\TouchCenter.ShowEvent").Set(); } catch { }
            AppLog.Info("Another instance is already running; asked it to show the panel.");
            Shutdown();
            return;
        }
        _ownsMutex = true;

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TouchCenter.ShowEvent");
        _listening = true;
        var listener = new Thread(ShowListenerLoop) { IsBackground = true, Name = "TouchCenter.ShowListener" };
        listener.Start();

        SettingsStore.Load();
        Loc.Initialize(SettingsStore.Current.Language);

        // Hide the white touch cursor / tap feedback app-wide (must be installed before any window exists).
        TouchFeedbackGuard.Install();

        _main = new MainWindow();

        _edge = new EdgeHotZoneWindow();
        _edge.SwipedDown += () => Dispatcher.InvokeAsync(() => _main?.ShowPanel());
        _edge.HandleTapped += () => Dispatcher.InvokeAsync(() => _main?.ToggleFromExternal());
        _edge.HandleLongPressed += () => Dispatcher.InvokeAsync(() => _ = OnHandleLongPressedAsync());
        _edge.HandleMoved += () =>
        {
            try { _main?.FollowHandle(); }
            catch (Exception ex) { AppLog.Info("FollowHandle failed: " + ex.Message); }
        };
        _edge.PointerInteractionChanged += active =>
        {
            try { _main?.SetHandleBusy(active); }
            catch (Exception ex) { AppLog.Info("SetHandleBusy failed: " + ex.Message); }
        };
        _main.OpenSettingsRequested = OpenSettings;
        _main.SetBarHiddenForCapture = hide =>
        {
            try
            {
                if (hide) _edge?.HideHandleVisualForCapture();
                else _edge?.RestoreHandleVisualAfterCapture(false);
            }
            catch (Exception ex) { AppLog.Info("Bar capture visibility failed: " + ex.Message); }
        };
        // A screenshot taken from the panel pops the same icon at the bar that the long-press capture
        // uses; the glyph tells which action finished (region capture vs fullscreen).
        _main.ShowBarBadge = glyph =>
        {
            try { _edge?.ShowCaptureBadge(glyph); }
            catch (Exception ex) { AppLog.Info("Bar capture badge failed: " + ex.Message); }
        };
        _main.HandleSettingsChanged = () =>
        {
            // Quick-fix button on the panel (or a settings import / reset) switched fixed / draggable:
            // move the open panel below the bar for the new mode first, then show / hide / resize the bar.
            try { _main?.FollowHandle(); } catch (Exception ex) { AppLog.Info("FollowHandle failed: " + ex.Message); }
            try { _edge?.ApplySettings(); } catch (Exception ex) { AppLog.Info("Handle apply failed: " + ex.Message); }
        };
        _main.PanelVisibilityChanged += open =>
        {
            if (Dispatcher.CheckAccess()) _edge?.SetPanelOpen(open);
            else Dispatcher.InvokeAsync(() => _edge?.SetPanelOpen(open));
        };
        _edge.ApplySettings(); // shows the pull zone only when it is enabled in settings

        // Observe raw HID touch reports so a fast top-edge swipe opens the panel:
        //   global mode -> anywhere along the top edge,
        //   handle mode -> only over the pull handle's top-edge zone (白条下拉).
        // Independent of the visible handle window and its hit-testing. Nothing is consumed.
        // Raw mouse buttons are observed on the same window for click-outside collapse and for
        // telling physical mouse input apart from touch-promoted mouse messages.
        _touchEdge = new TouchEdgeSwipe();
        _touchEdge.StartFilter = (x, y) =>
            !_fullscreenHidden &&
            (string.Equals(SettingsStore.Current.PullMode, "global", StringComparison.OrdinalIgnoreCase) ||
             (_edge?.ContainsScreenPoint(x, y) ?? false));
        _touchEdge.ContactDown += (x, y, mayPull) => Dispatcher.BeginInvoke(new Action(() => _main?.NotifyRawTouchDown(x, y, mayPull)));
        _touchEdge.MouseButtonDown += (x, y) => Dispatcher.BeginInvoke(new Action(() => _main?.NotifyRawMouseDown(x, y)));
        _touchEdge.SwipedDown += () => _ = ShowPanelAfterRawSwipeAsync();
        _touchEdge.Start();

        _tray = new TrayHost(
            togglePanel: () => _main?.ToggleFromTray(),
            showPanel: () => _main?.ShowPanel(),
            openSettings: OpenSettings,
            exit: ExitApplication,
            trayButtonDown: () => _main?.CancelOutsideAutoHide());
        _main.TrayNotifier = _tray.ShowBalloon;

        // User-recorded global hotkeys (all unbound by default; RegisterHotKey failures are reported in Settings).
        _hotkeys = new HotkeyService(
            showPanel: () => _main?.ShowPanel(),
            muteSpeakers: () => _main?.ToggleSpeakersMuteFromHotkey(),
            muteMic: () => _main?.ToggleMicMuteFromHotkey());
        _hotkeys.Changed += UpdateTrayHotkey;
        UpdateTrayHotkey();

        // Fullscreen hiding (opt-in in Settings → 基础设置).
        _fullscreen = new FullscreenWatcher();
        _fullscreen.Changed += OnForegroundFullscreenChanged;
        _fullscreen.Start();

        bool startHidden = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        if (!startHidden) _main.ShowPanel();
        if (e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase))) OpenSettings();

        try
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _displayEventsHooked = true;
        }
        catch (Exception ex)
        {
            AppLog.Info("Display events unavailable: " + ex.Message);
        }
    }

    private bool _displayEventsHooked;

    private void UpdateTrayHotkey()
    {
        try
        {
            string show = HotkeyService.GetSetting(HotkeyAction.ShowPanel);
            if (_hotkeys?.Failures.ContainsKey(HotkeyAction.ShowPanel) == true) show = "";
            _tray?.SetShowHotkey(string.IsNullOrWhiteSpace(show) ? null : show);
        }
        catch (Exception ex)
        {
            AppLog.Info("UpdateTrayHotkey failed: " + ex.Message);
        }
    }

    private void OnForegroundFullscreenChanged(bool fullscreen)
    {
        if (Dispatcher.CheckAccess()) ApplyFullscreenHide(fullscreen && SettingsStore.Current.HideInFullscreen);
        else Dispatcher.BeginInvoke(new Action(() => ApplyFullscreenHide(fullscreen && SettingsStore.Current.HideInFullscreen)));
    }

    /// <summary>Step the panel + top bar aside while a foreground fullscreen window is active (setting on).</summary>
    private void ApplyFullscreenHide(bool hide)
    {
        if (hide == _fullscreenHidden) return;
        _fullscreenHidden = hide;
        AppLog.Info("Fullscreen hide=" + hide);
        if (hide)
        {
            try { _main?.SetFullscreenHidden(true); } catch (Exception ex) { AppLog.Info("Fullscreen hide panel failed: " + ex.Message); }
            try { _edge?.SetHiddenForFullscreen(true); } catch (Exception ex) { AppLog.Info("Fullscreen hide bar failed: " + ex.Message); }
        }
        else
        {
            // Restore the panel first (its visibility drives whether the bar should show in fixed mode).
            try { _main?.SetFullscreenHidden(false); } catch (Exception ex) { AppLog.Info("Fullscreen restore panel failed: " + ex.Message); }
            try { _edge?.SetHiddenForFullscreen(false); } catch (Exception ex) { AppLog.Info("Fullscreen restore bar failed: " + ex.Message); }
        }
    }

    /// <summary>Monitors were added / removed / rearranged: keep the bar and the panel on a real monitor.</summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { _edge?.ApplySettings(); } catch { }
            try { _main?.FollowHandle(); } catch { }
        }));
    }

    /// <summary>Long-press on the top-edge bar: take a full-screen screenshot, then bring the bar back.</summary>
    private async Task OnHandleLongPressedAsync()
    {
        bool captured = false;
        try
        {
            if (_main != null)
            {
                // In movable mode the bar stays visible while the panel is open; close the panel first so
                // it is not part of the captured screen.
                await _main.HideForHandleCaptureAsync();
                captured = await _main.CaptureFullScreenFromHandleAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Handle long-press capture failed: " + ex.Message);
        }
        finally
        {
            // Restore the line first, then (when enabled) pop the full-screen screenshot icon for 1 second.
            try { _edge?.RestoreHandleVisualAfterCapture(captured); } catch { }
        }
    }

    /// <summary>
    /// Raw-swipe open: wait briefly so the closing tail of the opening touch (pointer-up and the
    /// promoted mouse messages) is handled by the window underneath before the panel shows; then
    /// the panel claims the foreground for real instead of being pulled back to that window.
    /// </summary>
    private async Task ShowPanelAfterRawSwipeAsync()
    {
        try { await Task.Delay(90); } catch { }
        if (_exiting) return;
        _main?.ShowPanelFromRawSwipe();
    }

    private void ShowListenerLoop()
    {
        while (_listening)
        {
            try
            {
                if (_showEvent?.WaitOne(400) == true)
                {
                    Dispatcher.InvokeAsync(() => _main?.ShowPanel());
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Info("Show listener: " + ex.Message);
                break;
            }
        }
    }

    private SettingsWindow? _settings;

    /// <summary>Open (or re-activate) the settings window; every change is applied live to the panel and the pull line.</summary>
    public void OpenSettings()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OpenSettings));
            return;
        }
        if (_settings != null)
        {
            try { _settings.Activate(); } catch { }
            return;
        }
        // First time Settings is opened after install/upgrade it lands on 欢迎; later it lands on 基础设置.
        bool firstSettingsOpen = !SettingsStore.Current.WelcomePageSeen;
        if (firstSettingsOpen)
        {
            SettingsStore.Current.WelcomePageSeen = true;
            SettingsStore.Save();
        }
        _settings = new SettingsWindow(
            () =>
            {
                try { _main?.ApplySettingsFromStore(); } catch (Exception ex) { AppLog.Info("Apply settings failed: " + ex.Message); }
                try { _edge?.ApplySettings(); } catch { }
                try { _fullscreen?.Evaluate(); } catch { }
                try { ApplyFullscreenHide((_fullscreen?.IsFullscreen ?? false) && SettingsStore.Current.HideInFullscreen); } catch (Exception ex) { AppLog.Info("Apply fullscreen hide failed: " + ex.Message); }
                try { _hotkeys?.ApplyFromSettings(); UpdateTrayHotkey(); } catch (Exception ex) { AppLog.Info("Apply hotkeys failed: " + ex.Message); }
            },
            firstSettingsOpen,
            _hotkeys);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        AppLog.Info("Settings: opened page=" + (firstSettingsOpen ? "welcome" : "basic"));
    }

    public void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        AppLog.Info("Exit requested.");
        _listening = false;
        if (_displayEventsHooked)
        {
            try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
            _displayEventsHooked = false;
        }

        try { _fullscreen?.Dispose(); } catch { }
        _fullscreen = null;
        try { _hotkeys?.Dispose(); } catch { }
        _hotkeys = null;
        try { _tray?.Dispose(); } catch { }
        _tray = null;
        try { _main?.CloseForExit(); } catch { }
        try { _edge?.CloseForExit(); } catch { }
        try { _touchEdge?.Dispose(); } catch { }
        _touchEdge = null;
        try { _showEvent?.Set(); } catch { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _listening = false;
        try { _touchEdge?.Dispose(); } catch { }
        _touchEdge = null;
        try { _showEvent?.Set(); _showEvent?.Dispose(); } catch { }
        _showEvent = null;
        try
        {
            if (_ownsMutex) _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { }
        _mutex = null;
        AppLog.Info("App exited.");
        base.OnExit(e);
    }
}
