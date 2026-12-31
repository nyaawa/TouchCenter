using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using TouchCenter.Interop;
using TouchCenter.Services;

namespace TouchCenter;

/// <summary>
/// Pull zone for the control center: a thin translucent line lying on the very top edge of the work
/// area, as wide as the panel and centred over it. It is only shown while the panel is hidden
/// (there is nothing to "pull out" once the panel is open) and lives in a separate always-on-top
/// layered window (screenshot-visible, never capture-excluded).
/// Swipe down anywhere on the top-edge zone (touch or mouse) to show the panel; a tap also shows it;
/// press and hold the bar for a moment to take a full-screen screenshot.
/// Thickness, width, opacity and visibility of the line come from settings. (Global hotkeys live in
/// HotkeyService; they are user-configured and unbound by default.)
/// The bar can be locked at its saved position (fixed) or dragged to any monitor's top edge (movable);
/// in both modes the panel opens directly below the bar and follows it, never docked to a corner.
/// </summary>
public sealed class EdgeHotZoneWindow : Window
{
    private const double TriggerDistance = 14.0; // DIP, finger travel needed for "pull down"
    private const double TapSlop = 9.0;          // DIP, movement still treated as a tap
    private const int LongPressMs = 700;         // hold the bar this long to take a full-screen screenshot

    // Shared geometry (DIP) used by MainWindow.PlaceWindow.
    public const double PanelWidthDip = 330.86;
    public const double PanelTopDip = 10.0;                          // fixed mode: panel sits just below the hidden bar
    public const double HandleTopDip = 0.0;                          // flush with the top edge so edge swipes hit it
    public const double HandleWidthDip = PanelWidthDip;              // the whole top edge of the panel is swipeable
    public const double HandleHeightDip = 40.0;                      // generous finger target; the visible line is much thinner

    // Movable mode: the handle stays visible while the panel is open, and the panel starts just below
    // its invisible 20 DIP finger pad so the two never overlap.
    public const double PanelBelowHandleDip = 20.0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private IntPtr _hwnd;
    private bool _panelOpen;
    private bool _closing;
    private bool _closed;
    private bool _mouseTracking;
    private Point _mouseStart;
    private long _mouseDownTick;
    private bool _touchTracking;
    private Point _touchStart;
    private TouchDevice? _activeTouch;
    private long _touchDownTick;
    private long _lastTouchTick;
    private Border? _bar;
    private Border? _hitPad;
    private Border? _shotBadge;
    private ScaleTransform? _badgeScale;
    private TranslateTransform? _badgeSlide;
    private int _badgeAnimVersion;
    private bool _draggingBar;
    private double _dragGrabRatio;
    private int _dragLastLeft = int.MinValue;
    private int _dragLastTop = int.MinValue;
    private bool _hideBarForCapture;
    private bool _hiddenForFullscreen;
    private readonly DispatcherTimer _longPressTimer;
    private readonly DispatcherTimer _badgeTimer;
    private string? _longPressSource;
    private long _longPressStartTick;

    public event Action? SwipedDown;
    public event Action? HandleTapped;
    public event Action? HandleLongPressed;
    public event Action? HandleMoved;
    /// <summary>True while the bar is stepped aside for a foreground fullscreen window.</summary>
    public bool IsHiddenForFullscreen => _hiddenForFullscreen;
    /// <summary>True while a mouse button / finger is down on the bar (or the bar is being dragged).</summary>
    public event Action<bool>? PointerInteractionChanged;
    private bool _pointerInteracting;

    private void SetPointerInteracting(bool active)
    {
        if (_pointerInteracting == active) return;
        _pointerInteracting = active;
        try { PointerInteractionChanged?.Invoke(active); } catch { }
    }

    public EdgeHotZoneWindow()
    {
        Title = "TouchCenterHandle";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        Cursor = Cursors.Hand;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;

        Content = BuildHandleVisual();
        TouchFeedbackGuard.Apply(this);

        PreviewMouseLeftButtonDown += OnMouseDown;
        PreviewMouseMove += OnMouseMove;
        PreviewMouseLeftButtonUp += OnMouseUp;
        LostMouseCapture += (_, _) =>
        {
            if (_draggingBar)
            {
                _mouseTracking = false;
                FinishBarDrag();
                SetPointerInteracting(false);
            }
            if (!_mouseTracking)
            {
                SetPointerInteracting(false);
                return;
            }
            _mouseTracking = false;
            CancelLongPress();
            SetPointerInteracting(false);
        };

        _longPressTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _longPressTimer.Tick += OnLongPressTick;

        _badgeTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _badgeTimer.Tick += (_, _) =>
        {
            _badgeTimer.Stop();
            HideShotBadgeAnimated();
        };

        PreviewTouchDown += OnTouchDown;
        PreviewTouchMove += OnTouchMove;
        PreviewTouchUp += OnTouchUp;
        LostTouchCapture += OnLostTouchCapture;

        SourceInitialized += OnSourceInitialized;
        DpiChanged += (_, _) => PlaceOnPrimaryTopLeft();
        // The pull bar is a background helper window: a stray close (WM_CLOSE, Alt+F4 on it, ...)
        // must only hide it, never destroy it while the app is running and leave Show() failing.
        Closing += OnWindowClosing;
        Closed += (_, _) => { _closed = true; _closing = true; };

        PlaceOnPrimaryTopLeft();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        try { Hide(); } catch { }
    }

    /// <summary>Show the bar window if it is still alive; never throw from a background visibility change.</summary>
    private void ShowBarWindow()
    {
        if (_closing || _closed) return;
        try
        {
            if (!IsVisible) Show();
            Topmost = true;
        }
        catch (InvalidOperationException ex)
        {
            AppLog.Info("Handle show skipped: " + ex.Message);
        }
    }

    /// <summary>The visible hint: one slim translucent line along the top edge (geometry / opacity from settings).</summary>
    private FrameworkElement BuildHandleVisual()
    {
        var root = new Grid { Background = Brushes.Transparent, ClipToBounds = false };

        // Nearly transparent (alpha 1/255) finger pad under the line: a layered WPF window only
        // receives the pointer where something with non-zero alpha is drawn, and the 3 DIP line
        // alone is too thin to reliably tap or long-press with a fingertip. It is invisible.
        _hitPad = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = true
        };
        root.Children.Add(_hitPad);

        _bar = new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                BlurRadius = 4,
                ShadowDepth = 1,
                Direction = 270,
                Opacity = 0.22,
                Color = Colors.Black
            }
        };
        root.Children.Add(_bar);

        // Transient full-screen screenshot icon popped at the pull line for 1 s after a long-press capture.
        _badgeScale = new ScaleTransform(0.45, 0.45);
        _badgeSlide = new TranslateTransform(0, -8);
        var badgeTransform = new TransformGroup();
        badgeTransform.Children.Add(_badgeScale);
        badgeTransform.Children.Add(_badgeSlide);
        _shotBadge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x17, 0x17, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, 0x16, 0x8B, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 0, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = badgeTransform,
            Effect = new DropShadowEffect
            {
                BlurRadius = 8,
                ShadowDepth = 1,
                Direction = 270,
                Opacity = 0.35,
                Color = Colors.Black
            },
            Child = new TextBlock
            {
                Text = "\uE740",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        root.Children.Add(_shotBadge);
        return root;
    }

    private static double HandleOpacity
    {
        get
        {
            double v = SettingsStore.Current.HandleOpacity;
            return double.IsNaN(v) ? 0.35 : Math.Clamp(v, 0.10, 1.0);
        }
    }

    private static bool HandleEnabled => SettingsStore.Current.HandleEnabled;

    private void ApplyHandleVisual()
    {
        if (_bar == null) return;
        var s = SettingsStore.Current;
        double thickness = double.IsNaN(s.HandleThicknessDip) ? 3.0 : Math.Clamp(s.HandleThicknessDip, 2.0, 8.0);
        double pct = double.IsNaN(s.HandleWidthPercent) ? 50.0 : Math.Clamp(s.HandleWidthPercent, 20.0, 100.0);
        _bar.Height = thickness;
        _bar.Width = HandleWidthDip * pct / 100.0;
        _bar.CornerRadius = new CornerRadius(thickness / 2.0);
        _bar.Opacity = HandleOpacity;
        if (_hitPad != null)
        {
            _hitPad.Width = Math.Min(HandleWidthDip, _bar.Width + 24.0); // a little wider than the line
            _hitPad.Height = Math.Min(HandleHeightDip, 20.0);             // ~30 px finger target at 150 %
        }
        // The switch only controls the visible hint line. The invisible pull zone stays, because the
        // swipe-down gesture is the touch-first way to open the panel and must work with no line shown.
        // While a long-press screenshot is being taken the line is hidden temporarily so it is not captured.
        bool showHandle = s.HandleEnabled && !_hideBarForCapture;
        _bar.Visibility = showHandle ? Visibility.Visible : Visibility.Collapsed;
        if (_hitPad != null) _hitPad.Visibility = showHandle ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Hide the visible line (the window stays in place so the held touch keeps landing on it).</summary>
    public void HideHandleVisualForCapture()
    {
        _hideBarForCapture = true;
        if (_bar != null) _bar.Visibility = Visibility.Collapsed;
        if (_hitPad != null) _hitPad.Visibility = Visibility.Collapsed;
        HideShotBadge();
    }

    /// <summary>Show the visible line again once the screenshot has been taken; optionally pop the capture badge.</summary>
    public void RestoreHandleVisualAfterCapture(bool showBadge = false)
    {
        if (_hideBarForCapture)
        {
            _hideBarForCapture = false;
            ApplyHandleVisual();
        }
        if (showBadge) ShowFullScreenShotBadge();
    }

    private void ClearBadgeAnimations()
    {
        _shotBadge?.BeginAnimation(OpacityProperty, null);
        _badgeScale?.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _badgeScale?.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _badgeSlide?.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void HideShotBadge()
    {
        _badgeTimer.Stop();
        _badgeAnimVersion++;
        if (_shotBadge == null) return;
        ClearBadgeAnimations();
        _shotBadge.Opacity = 0;
        _shotBadge.Visibility = Visibility.Collapsed;
    }

    /// <summary>Short pop-in at the bar, then keep it visible for a second before the timer collapses it.</summary>
    public void ShowFullScreenShotBadge()
    {
        var s = SettingsStore.Current;
        if (!s.LongPressScreenshotEnabled || !s.LongPressScreenshotBadgeEnabled || _panelOpen)
        {
            HideShotBadge();
            return;
        }
        ShowShotBadgeCore("\uE740"); // fullscreen screenshot glyph
    }

    /// <summary>
    /// Pop the capture icon at the bar for a screenshot taken from the panel. The panel is already
    /// closed by then, so this reuses the long-press pop; the glyph matches the action that ran
    /// (region capture or fullscreen), so the user can tell which one finished.
    /// </summary>
    public void ShowCaptureBadge(string glyph)
    {
        if (_panelOpen) return;
        ShowShotBadgeCore(glyph);
    }

    private void ShowShotBadgeCore(string glyph)
    {
        if (_shotBadge == null || _badgeScale == null || _badgeSlide == null) return;
        if (_shotBadge.Child is TextBlock text && !string.IsNullOrEmpty(glyph)) text.Text = glyph;
        _badgeTimer.Stop();
        _badgeAnimVersion++;
        ClearBadgeAnimations();
        _shotBadge.Visibility = Visibility.Visible;
        _shotBadge.Opacity = 0;
        _badgeScale.ScaleX = 0.45;
        _badgeScale.ScaleY = 0.45;
        _badgeSlide.Y = -8;

        var popEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var popDur = TimeSpan.FromMilliseconds(280);
        _shotBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110)));
        _badgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.45, 1, popDur) { EasingFunction = popEase });
        _badgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.45, 1, popDur) { EasingFunction = popEase });
        _badgeSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, popDur) { EasingFunction = popEase });
        _badgeTimer.Start();
        AppLog.Info($"Screenshot badge shown (1000ms, glyph=U+{(string.IsNullOrEmpty(glyph) ? "?" : ((int)glyph[0]).ToString("X4"))})");
    }

    /// <summary>Shrink + fade the badge, then hide it once the animation has finished.</summary>
    private void HideShotBadgeAnimated()
    {
        if (_shotBadge == null || _shotBadge.Visibility != Visibility.Visible) return;
        int version = ++_badgeAnimVersion;
        double fromOpacity = _shotBadge.Opacity;
        double fromScale = _badgeScale?.ScaleX ?? 1;
        double fromSlide = _badgeSlide?.Y ?? 0;
        ClearBadgeAnimations();
        _shotBadge.Opacity = fromOpacity;
        if (_badgeScale != null)
        {
            _badgeScale.ScaleX = fromScale;
            _badgeScale.ScaleY = fromScale;
        }
        if (_badgeSlide != null) _badgeSlide.Y = fromSlide;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(fromOpacity, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (version != _badgeAnimVersion) return;
            if (_shotBadge != null) _shotBadge.Visibility = Visibility.Collapsed;
            AppLog.Info("FullScreenShot badge hidden");
        };
        _shotBadge.BeginAnimation(OpacityProperty, fade);
        if (_badgeScale != null)
        {
            var shrink = new DoubleAnimation(fromScale, 0.55, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease };
            _badgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            _badgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        }
        if (_badgeSlide != null)
            _badgeSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromSlide, -6, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
    }

    private void PlaceOnPrimaryTopLeft()
    {
        var s = SettingsStore.Current;
        HandleBounds b = ScreenLayout.GetHandleBounds(s);
        // While the panel is open in movable mode the bar stays on screen: shrink the window to the
        // finger pad (20 DIP) so it never overlaps or blocks the top of the panel just below it.
        double heightDip = s.HandleMovable && _panelOpen ? PanelBelowHandleDip : HandleHeightDip;
        int heightPx = (int)Math.Round(heightDip * b.Monitor.Scale);
        Width = HandleWidthDip;
        Height = heightDip;
        if (_hwnd != IntPtr.Zero)
        {
            // Position in physical pixels so the bar lands on the right monitor / DPI scale.
            ScreenLayout.MoveWindow(_hwnd, b.Left, b.Top, resize: true, widthPx: b.WidthPx, heightPx: heightPx);
        }
        else
        {
            double scale = b.Monitor.Scale;
            Left = b.Left / scale;
            Top = b.Top / scale;
        }
    }

    /// <summary>
    /// True when a primary-screen physical pixel lies over the pull handle's window (the whole
    /// top-edge strip of the panel, whether or not the visible line is turned on). The raw HID
    /// edge sink asks this in 白条下拉 mode so only swipes starting on the bar open the panel.
    /// </summary>
    public bool ContainsScreenPoint(int screenX, int screenY)
    {
        if (_hiddenForFullscreen) return false;
        IntPtr hwnd = _hwnd;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT r)) return false;
        return screenX >= r.Left && screenX < r.Right && screenY >= r.Top && screenY < r.Bottom;
    }

    /// <summary>Re-read the zone's geometry, the line's look and its on/off state from the settings.</summary>
    public void ApplySettings()
    {
        ApplyHandleVisual();
        PlaceOnPrimaryTopLeft();
        var s = SettingsStore.Current;
        if (!s.LongPressScreenshotEnabled) CancelLongPress();
        if (!s.LongPressScreenshotEnabled || !s.LongPressScreenshotBadgeEnabled) HideShotBadge();
        if (_hiddenForFullscreen)
        {
            if (IsVisible) Hide();
            return;
        }
        if (_panelOpen)
        {
            // Fixed mode hides the bar while the panel is open; movable mode keeps it so it can be dragged.
            if (!s.HandleMovable)
            {
                if (IsVisible) Hide();
            }
            else if (!_closing && !IsVisible)
            {
                ShowBarWindow();
            }
            return;
        }
        if (!_closing && !IsVisible)
        {
            ShowBarWindow();
        }
    }

    /// <summary>
    /// Show the pull zone only while the panel is hidden (the line itself may be turned off in settings).
    /// In movable mode the bar stays visible while the panel is open so it can be dragged and the panel follows.
    /// </summary>
    public void SetPanelOpen(bool open)
    {
        if (_panelOpen == open) return;
        _panelOpen = open;
        if (SettingsStore.Current.HandleMovable && IsVisible) PlaceOnPrimaryTopLeft(); // resize hit area for panel open / closed
        _mouseTracking = false;
        _touchTracking = false;
        _activeTouch = null;
        if (_draggingBar) FinishBarDrag();
        CancelLongPress();
        try { if (IsMouseCaptured) ReleaseMouseCapture(); } catch { }
        SetPointerInteracting(false);
        if (open)
        {
            HideShotBadge();
            if (!SettingsStore.Current.HandleMovable || _hiddenForFullscreen)
            {
                if (IsVisible) Hide();
                return;
            }
            ApplyHandleVisual();
            PlaceOnPrimaryTopLeft();
            ShowBarWindow();
            return;
        }
        if (_closing || _hiddenForFullscreen) return;
        ApplyHandleVisual();
        PlaceOnPrimaryTopLeft();
        ShowBarWindow();
    }

    /// <summary>
    /// Fullscreen hiding (settings → 全屏时隐藏控制中心): step the visible bar aside while a foreground
    /// window is fullscreen, and bring it back (unless the panel is open in fixed mode) afterwards.
    /// </summary>
    public void SetHiddenForFullscreen(bool hidden)
    {
        if (_hiddenForFullscreen == hidden) return;
        _hiddenForFullscreen = hidden;
        if (hidden)
        {
            _mouseTracking = false;
            _touchTracking = false;
            _activeTouch = null;
            if (_draggingBar) FinishBarDrag();
            CancelLongPress();
            SetPointerInteracting(false);
            try { if (IsMouseCaptured) ReleaseMouseCapture(); } catch { }
            try { if (IsVisible) Hide(); } catch { }
            return;
        }
        ApplyHandleVisual();
        PlaceOnPrimaryTopLeft();
        if (_panelOpen && !SettingsStore.Current.HandleMovable) return;
        if (!_closing && !_closed) ShowBarWindow();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        WindowHelpers.MakeToolWindow(this, noActivate: true);
        if (_hwnd == IntPtr.Zero) return;

        PlaceOnPrimaryTopLeft();
    }

    // ---------- gesture completion ----------

    private void TriggerSwipe(string source, double dy)
    {
        AppLog.Info($"Handle swipe triggered by {source} (dy={dy:0.0})");
        SwipedDown?.Invoke();
    }

    private void TriggerTap(string source)
    {
        AppLog.Info($"Handle tapped by {source}");
        HandleTapped?.Invoke();
    }

    private void BeginLongPress(string source)
    {
        if (!SettingsStore.Current.LongPressScreenshotEnabled) return;
        _longPressSource = source;
        _longPressStartTick = Environment.TickCount64;
        _longPressTimer.Stop();
        _longPressTimer.Start();
    }

    private void CancelLongPress()
    {
        _longPressTimer.Stop();
        _longPressSource = null;
    }

    private void OnLongPressTick(object? sender, EventArgs e)
    {
        if (_longPressSource == null)
        {
            _longPressTimer.Stop();
            return;
        }
        if (Environment.TickCount64 - _longPressStartTick < LongPressMs) return;
        TriggerLongPress(_longPressSource);
    }

    private void TriggerLongPress(string source)
    {
        CancelLongPress();
        if (!SettingsStore.Current.LongPressScreenshotEnabled)
        {
            AppLog.Info("Handle long-press ignored (long-press screenshot disabled)");
            return;
        }
        // Keep the capture (touch / mouse) alive until the finger or button lifts, so the release
        // stays with the handle instead of clicking whatever window sits underneath the top edge.
        if (source == "touch")
        {
            _touchTracking = false;
            _activeTouch = null;
            _lastTouchTick = Environment.TickCount64;
        }
        else
        {
            _mouseTracking = false;
        }
        AppLog.Info($"Handle long-pressed by {source}");
        HideHandleVisualForCapture();
        HandleLongPressed?.Invoke();
    }

    // ---------- movable bar drag ----------

    /// <summary>Start dragging the bar horizontally along the top edge of whichever monitor the pointer is on.</summary>
    private void BeginBarDrag(Point clientPos)
    {
        _draggingBar = true;
        _dragLastLeft = int.MinValue;
        _dragLastTop = int.MinValue;
        CancelLongPress();
        HideShotBadge();
        Point screen = PointToScreen(clientPos);
        double ratio = 0.5;
        if (ScreenLayout.TryGetWindowRect(_hwnd, out ScreenRect r) && r.Width > 0)
            ratio = Math.Clamp((screen.X - r.Left) / r.Width, 0.0, 1.0);
        _dragGrabRatio = ratio;
        AppLog.Info($"Handle drag started at x={screen.X:0} ratio={ratio:0.00}");
        UpdateBarDrag(screen);
    }

    private void UpdateBarDrag(Point screenPx)
    {
        int px = (int)Math.Round(screenPx.X);
        int py = (int)Math.Round(screenPx.Y);
        MonitorArea mon = ScreenLayout.GetMonitor(px, py);
        int width = (int)Math.Round(HandleWidthDip * mon.Scale);
        int candidateLeft = px - (int)Math.Round(width * _dragGrabRatio);
        int left = ScreenLayout.ClampLeft(candidateLeft, width, mon.Work);
        int top = mon.Work.Top;
        if (left == _dragLastLeft && top == _dragLastTop) return;
        _dragLastLeft = left;
        _dragLastTop = top;
        var s = SettingsStore.Current;
        s.HandleX = left;
        s.HandleY = top;
        PlaceOnPrimaryTopLeft();
        HandleMoved?.Invoke();
    }

    private void FinishBarDrag()
    {
        if (!_draggingBar) return;
        _draggingBar = false;
        var s = SettingsStore.Current;
        if (s.HandleX != int.MinValue && s.HandleY != int.MinValue)
        {
            SettingsStore.Save();
            AppLog.Info($"Handle moved: x={s.HandleX} y={s.HandleY}");
        }
    }

    // ---------- Mouse ----------

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_touchTracking || Environment.TickCount64 - _lastTouchTick < 450) return; // touch already handled
        _mouseTracking = true;
        _mouseStart = e.GetPosition(this);
        _mouseDownTick = Environment.TickCount64;
        try { CaptureMouse(); } catch { }
        SetPointerInteracting(true);
        BeginLongPress("mouse");
        e.Handled = true;
        AppLog.Info($"Handle mouse down at x={_mouseStart.X:0.0} y={_mouseStart.Y:0.0}");
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingBar)
        {
            if (_mouseTracking) UpdateBarDrag(PointToScreen(e.GetPosition(this)));
            e.Handled = true;
            return;
        }
        if (!_mouseTracking) return;
        var p = e.GetPosition(this);
        double dy = p.Y - _mouseStart.Y;
        double adx = Math.Abs(p.X - _mouseStart.X);
        bool movable = SettingsStore.Current.HandleMovable;
        bool dragIntent = movable && ((adx > TapSlop && adx > Math.Abs(dy))
                                      || (_panelOpen && (adx > TapSlop || Math.Abs(dy) > TapSlop)));
        if (dragIntent)
        {
            // In movable mode a horizontal drag moves the bar (and the panel follows); it never opens
            // the panel. While the panel is already open any drag moves the bar, so it can also be
            // pulled onto a monitor stacked above / below.
            BeginBarDrag(p);
            e.Handled = true;
            return;
        }
        if (Math.Abs(dy) > TapSlop || adx > TapSlop) CancelLongPress();
        if (dy >= TriggerDistance && (!movable || dy >= adx))
        {
            _mouseTracking = false;
            CancelLongPress();
            try { ReleaseMouseCapture(); } catch { }
            TriggerSwipe("mouse", dy);
        }
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingBar)
        {
            _mouseTracking = false;
            try { ReleaseMouseCapture(); } catch { }
            FinishBarDrag();
            SetPointerInteracting(false);
            e.Handled = true;
            return;
        }
        if (!_mouseTracking)
        {
            SetPointerInteracting(false);
            return;
        }
        _mouseTracking = false;
        CancelLongPress();
        try { ReleaseMouseCapture(); } catch { }
        e.Handled = true;

        var p = e.GetPosition(this);
        double dy = p.Y - _mouseStart.Y;
        double dx = Math.Abs(p.X - _mouseStart.X);
        long held = Environment.TickCount64 - _mouseDownTick;
        if (dy >= TriggerDistance || (dy > TapSlop && dy >= dx)) TriggerSwipe("mouse", dy);
        else if (dx <= TapSlop && Math.Abs(dy) <= TapSlop)
        {
            if (held >= LongPressMs) TriggerLongPress("mouse");
            else if (held <= 1100) TriggerTap("mouse");
        }
        SetPointerInteracting(false);
    }

    // ---------- Touch ----------

    private void OnTouchDown(object? sender, TouchEventArgs e)
    {
        if (_touchTracking) return;
        _touchTracking = true;
        _activeTouch = e.TouchDevice;
        _touchStart = e.GetTouchPoint(this).Position;
        _touchDownTick = Environment.TickCount64;
        try { CaptureTouch(e.TouchDevice); } catch { }
        SetPointerInteracting(true);
        BeginLongPress("touch");
        e.Handled = true;
        AppLog.Info($"Handle touch down at x={_touchStart.X:0.0} y={_touchStart.Y:0.0}");
    }

    private void OnTouchMove(object? sender, TouchEventArgs e)
    {
        if (_draggingBar)
        {
            if (_touchTracking && ReferenceEquals(e.TouchDevice, _activeTouch))
            {
                UpdateBarDrag(PointToScreen(e.GetTouchPoint(this).Position));
                e.Handled = true;
            }
            return;
        }
        if (!_touchTracking || !ReferenceEquals(e.TouchDevice, _activeTouch)) return;
        var p = e.GetTouchPoint(this).Position;
        double dy = p.Y - _touchStart.Y;
        double adx = Math.Abs(p.X - _touchStart.X);
        bool movable = SettingsStore.Current.HandleMovable;
        bool dragIntent = movable && ((adx > TapSlop && adx > Math.Abs(dy))
                                      || (_panelOpen && (adx > TapSlop || Math.Abs(dy) > TapSlop)));
        if (dragIntent)
        {
            BeginBarDrag(p);
            e.Handled = true;
            return;
        }
        if (Math.Abs(dy) > TapSlop || adx > TapSlop) CancelLongPress();
        if (dy >= TriggerDistance && (!movable || dy >= adx))
        {
            _touchTracking = false;
            _activeTouch = null;
            _lastTouchTick = Environment.TickCount64;
            CancelLongPress();
            try { ReleaseTouchCapture(e.TouchDevice); } catch { }
            e.Handled = true;
            TriggerSwipe("touch", dy);
            return;
        }
        e.Handled = true;
    }

    private void OnTouchUp(object? sender, TouchEventArgs e)
    {
        if (_draggingBar)
        {
            _touchTracking = false;
            _activeTouch = null;
            _lastTouchTick = Environment.TickCount64;
            try { ReleaseTouchCapture(e.TouchDevice); } catch { }
            FinishBarDrag();
            CancelLongPress();
            SetPointerInteracting(false);
            e.Handled = true;
            return;
        }
        if (!_touchTracking || !ReferenceEquals(e.TouchDevice, _activeTouch))
        {
            // Tail of a long press: the touch was already handled, keep the release from becoming a tap.
            _lastTouchTick = Environment.TickCount64;
            SetPointerInteracting(false);
            return;
        }
        _touchTracking = false;
        _activeTouch = null;
        _lastTouchTick = Environment.TickCount64;
        CancelLongPress();
        var p = e.GetTouchPoint(this).Position;
        try { ReleaseTouchCapture(e.TouchDevice); } catch { }
        e.Handled = true;

        double dy = p.Y - _touchStart.Y;
        double dx = Math.Abs(p.X - _touchStart.X);
        long held = Environment.TickCount64 - _touchDownTick;
        if (dy >= TriggerDistance || (dy > TapSlop && dy >= dx)) TriggerSwipe("touch", dy);
        else if (dx <= TapSlop && Math.Abs(dy) <= TapSlop)
        {
            if (held >= LongPressMs) TriggerLongPress("touch");
            else TriggerTap("touch");
        }
        SetPointerInteracting(false);
    }

    private void OnLostTouchCapture(object? sender, TouchEventArgs e)
    {
        SetPointerInteracting(false);
        if (_draggingBar)
        {
            _touchTracking = false;
            _activeTouch = null;
            _lastTouchTick = Environment.TickCount64;
            FinishBarDrag();
            CancelLongPress();
            return;
        }
        if (!_touchTracking || !ReferenceEquals(e.TouchDevice, _activeTouch))
        {
            _lastTouchTick = Environment.TickCount64;
            return;
        }
        _touchTracking = false;
        _activeTouch = null;
        _lastTouchTick = Environment.TickCount64;
        CancelLongPress();
        AppLog.Info("Handle touch capture lost");
    }

    public void CloseForExit()
    {
        _closing = true;
        if (_draggingBar) FinishBarDrag();
        SetPointerInteracting(false);
        try { _badgeTimer.Stop(); } catch { }
        try { Close(); } catch { }
    }
}
