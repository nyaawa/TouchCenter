using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using TouchCenter.Interop;
using TouchCenter.Services;
using Windows.Devices.Radios;

namespace TouchCenter;

public partial class MainWindow : Window
{
    private const string GlyphPlay = "\uE768";
    private const string GlyphPause = "\uE769";
    private const string GlyphVolume = "\uE767";
    private const string GlyphMute = "\uE74F";
    private const string GlyphMic = "\uE720";
    private const string GlyphSpeakers = "\uE7F5";
    private const string GlyphMicMuted = "\uEC54"; // microphone with slash (mic row, muted state)
    private const string GlyphPinOn = "\uE841";    // filled pin: bar locked in place
    private const string GlyphPinOff = "\uE718";   // pin outline: tap to lock the bar

    // Backdrop look of the panel. false (default) = plain transparency: no DWM blur, no grain, no
    // colour wash, so the desktop behind the panel stays perfectly sharp; the fill is a little more
    // opaque to keep white text readable. true = the previous frosted glass (DWM blur + warm tints + grain).
    private static readonly bool UseFrostedGlassBackdrop = false;

    // Panel fill alpha for the base colour 0x14171F. The frosted look needs less because the blur
    // already hides the desktop; the plain backdrop needs more so text keeps contrast over a sharp one.
    private const byte FrostedBackdropAlpha = 0x80;
    private const byte ClearBackdropAlpha = 0xA6;

    // Real DWM acrylic tint for the non-layered glass window (AABBGGRR -> passed to AcrylicService).
    private const byte AcrylicTintAlpha = 0x80;
    private const byte AcrylicTintR = 0x13;
    private const byte AcrylicTintG = 0x12;
    private const byte AcrylicTintB = 0x1A;
    private const int AcrylicAccentState = AcrylicService.AccentBlurBehind;

    // Rounded corner radius in DIPs; must match RootCard.CornerRadius in MainWindow.xaml.
    private const int CornerRadiusDip = 20;

    // Square tile pitch in DIPs. The panel fits 6 tiles across: 6 x 49.143 = 294.86 (+ 18 DIP margin each side
    // => Window Width 330.86), so every switch / action tile stays a 45.14 DIP square like before.
    private const double TilePitch = 49.143;

    // The quick grid next to the media card is 3 x 3: up to nine tiles can be pinned there (any kind),
    // and it does not have to be full. Everything else lives in the 6-column action grid below.
    private const int MaxTopTiles = 9;
    // Scrolling is WPF's own touch panning (PanningMode=VerticalOnly in the XAML): 1:1 with the
    // finger plus release inertia. The value below only describes the extra "swipe up closes the
    // panel" gesture that starts at the very end of the content.
    private const double PanCollapseOvershootDip = 56;

    private static readonly string[] ToggleTileNames =
    {
        "WifiButton", "BluetoothButton", "HotspotButton", "AirplaneButton", "PowerSaveButton", "SingleClickButton",
        "NightLightButton", "FocusAssistButton"
    };

    private static readonly string[] ActionTileNames =
    {
        "RotationButton", "ScreenshotButton", "FullScreenShotButton", "QuickFullScreenButton", "QrScanButton", "CalcButton", "CameraButton",
        "PhotosButton", "MicMuteButton", "TaskViewButton", "KeyboardButton", "MagnifierButton",
        "ClipboardButton", "ProjectButton", "ConnectButton", "ThisPcButton", "RecycleButton",
        "SettingsButton", "ControlPanelButton",
        "TerminalButton", "TaskManagerButton", "WinXButton", "RunDialogButton", "NetworkSettingsButton",
        "VpnButton"
    };

    private static readonly string[] AllTileNames = ToggleTileNames.Concat(ActionTileNames).ToArray();
    private static readonly HashSet<string> AllTileNameSet = new(AllTileNames, StringComparer.Ordinal);

    // Fresh installs / "恢复默认布局": the six original switches start pinned in the top 3x3 grid (two rows of
    // three, third row left empty); rotation lock, the new switches and all actions start in the grid below.
    private static readonly string[] DefaultTopTileNames =
    {
        "WifiButton", "BluetoothButton", "HotspotButton", "AirplaneButton", "PowerSaveButton", "SingleClickButton"
    };

    // Canonical Chinese captions (looked up through Loc.T at runtime so a language switch updates the tiles).
    private static readonly Dictionary<string, string> TileLabels = new(StringComparer.Ordinal)
    {
        ["WifiButton"] = "Wi-Fi", ["BluetoothButton"] = "蓝牙", ["HotspotButton"] = "移动热点",
        ["AirplaneButton"] = "飞行模式", ["RotationButton"] = "旋转锁定", ["PowerSaveButton"] = "省电模式",
        ["SingleClickButton"] = "单击打开",
        ["NightLightButton"] = "夜间模式", ["FocusAssistButton"] = "勿扰",
        ["ScreenshotButton"] = "截图", ["FullScreenShotButton"] = "全屏截图", ["QuickFullScreenButton"] = "快捷全屏",
        ["QrScanButton"] = "扫码",
        ["CalcButton"] = "计算器", ["CameraButton"] = "相机",
        ["PhotosButton"] = "照片",
        ["MicMuteButton"] = "音频设备", ["TaskViewButton"] = "任务视图", ["KeyboardButton"] = "键盘",
        ["MagnifierButton"] = "放大镜", ["ClipboardButton"] = "剪贴板",
        ["ProjectButton"] = "投影", ["ConnectButton"] = "连接", ["ThisPcButton"] = "此电脑",
        ["RecycleButton"] = "回收站",
        ["SettingsButton"] = "设置", ["ControlPanelButton"] = "控制面板",
        ["TerminalButton"] = "终端",
        ["TaskManagerButton"] = "任务管理", ["WinXButton"] = "系统菜单", ["RunDialogButton"] = "运行",
        ["NetworkSettingsButton"] = "网络设置", ["VpnButton"] = "VPN"
    };

    // Short English captions for the small tiles (the full names are used in tooltips and menus).
    private static readonly Dictionary<string, string> TileShortEnglish = new(StringComparer.Ordinal)
    {
        ["BluetoothButton"] = "Bluetooth", ["HotspotButton"] = "Hotspot", ["AirplaneButton"] = "Airplane",
        ["RotationButton"] = "Rotation", ["PowerSaveButton"] = "Battery", ["SingleClickButton"] = "1-Click",
        ["NightLightButton"] = "Night light", ["FocusAssistButton"] = "Focus assist",
        ["ScreenshotButton"] = "Screenshot", ["FullScreenShotButton"] = "Fullscreen", ["QuickFullScreenButton"] = "Quick shot",
        ["QrScanButton"] = "QR scan", ["CalcButton"] = "Calculator", ["MicMuteButton"] = "Audio",
        ["TaskViewButton"] = "Task view", ["RecycleButton"] = "Recycle bin", ["ControlPanelButton"] = "Control Panel",
        ["TaskManagerButton"] = "Task Manager", ["WinXButton"] = "Win+X", ["NetworkSettingsButton"] = "Network"
    };

    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _mediaTimer = new() { Interval = TimeSpan.FromMilliseconds(1600) };
    private const int HideDelayMs = 190;
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(HideDelayMs) };
    private readonly DispatcherTimer _brightnessDebounce = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer _volumeDebounce = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    // Quick-launch touch reorder: a 0.6 s hold arms the drag, so a plain swipe still scrolls the panel
    // and a plain tap still opens the app.
    private readonly DispatcherTimer _launcherHoldTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(2800) };

    private readonly AudioService _audio = new();
    private readonly MediaService _media = new();

    private IntPtr _hwnd;
    private bool _isShown;
    private bool _allowClose;
    private bool _disposed;
    private int _animVersion;

    // Auto-hide coordination
    private bool _menuOpen;
    private bool _menuKeepOpen;
    private ContextMenu? _activeMenu;
    private bool _suppressAutoHide;
    private bool _handleBusy;
    private DateTime _suppressAutoHideUntil = DateTime.MinValue;
    private bool _hideFromOutside; // pending auto-hide was armed by a raw touch / mouse down outside the panel
    private DateTime _suppressDeactivateUntilUtc = DateTime.MinValue; // settle window after a raw-swipe open
    private DateTime _lastOutsideHideUtc = DateTime.MinValue; // last collapse armed by a press outside the panel

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    // Volume
    private bool _audioAvailable;
    private bool _muted;
    private bool _volumeSyncing;
    private float _pendingVolume = -1f;
    private DateTime _volumeHoldUntil = DateTime.MinValue;

    // Microphone mute (round button at the right end of the volume row)
    private bool _micAvailable;
    private bool _micMuted;

    // Physical-pixel placement of the panel for the last PlaceWindow call (see ScreenLayout).
    private int _placeLeftPx;
    private int _placeTopPx;

    // Touch gesture observation on the outer ScrollViewer (native panning owns the scroll itself).
    private TouchDevice? _panTouch;
    private Point _panStart;
    private double _panStartOffset;
    private bool _panAtEnd;
    private int _panMoves;
    private long _panFirstTick;
    private bool _mainScrollPanPaused;

    // Brightness
    private bool _brightnessAvailable;
    private bool _brightnessSyncing;
    private bool _brightnessBusy;
    private int _pendingBrightness = -1;
    private DateTime _brightnessHoldUntil = DateTime.MinValue;

    // Media / refresh guards
    private bool _refreshBusy;
    private bool _mediaBusy;
    private string? _lastThumbSig;

    // Touch press-and-hold on launcher tiles
    private Button? _holdButton;
    private TouchDevice? _holdTouch;
    private Point _holdStart;
    private DateTime _suppressLauncherClickUntil = DateTime.MinValue;

    // QR scanner window (single instance)
    private QrScannerWindow? _scanner;
    private string _lastNetStateText = "";
    private readonly HashSet<string> _netBusy = new();
    private readonly HashSet<string> _quickBusy = new();
    private bool _powerSaveBusy; // battery saver toggle in flight: a background refresh must not overwrite the optimistic look
    private bool _hiddenForFullscreen;
    private bool _restorePanelAfterFullscreen;

    // Hideable tiles (switches + action tiles). Tiles tucked away by long-press / right-click or by dragging
    // them into the hidden zone in arrange mode are persisted in settings.json and restored from there.
    private readonly List<Button> _toggleTiles = new();
    private readonly List<Button> _actionTiles = new();
    private readonly Dictionary<Button, string> _tileGlyphs = new(); // original MDL2 glyph per tile, survives restyling
    private string? _pendingShotNotice;

    // Custom icon positions: the gear button opens the layout menu; arrange mode drags tiles between the
    // panel grids and the hidden zone. Long-press / right-click a tile to tuck it away.
    private Button? _tileDragButton;
    private TouchDevice? _tileDragTouch;
    private bool _tileDragMouse;
    private bool _tileDragActive;
    private Point _tileDragStart;   // pointer position in RootCard coordinates at press
    private Point _tileDragGrab;    // pointer offset inside the tile at press
    private Point _tileDragLast;    // last pointer position seen during the drag (RootCard coordinates)
    private bool _tileDragScrolling;
    private double _tileDragScrollOffset;
    private Border? _tileDragGhost;
    private DateTime _suppressTileClickUntil = DateTime.MinValue;

    // Quick-launch reorder: dragging an icon onto another slot, independent of the tile arrange mode
    // above. A ghost follows the pointer and the slot it would land in is outlined; the order is only
    // written when the mouse is released over a slot.
    private Button? _launcherDragButton;
    private LauncherVm? _launcherDragVm;
    private TouchDevice? _launcherDragTouch;
    private Point _launcherDragStart;   // pointer position inside the button at press
    private Point _launcherDragGrab;    // same point, used as the ghost offset
    private bool _launcherDragMouse;
    private bool _launcherDragActive;
    private bool _launcherDragArmed;
    private bool _launcherDragScrolling;
    private double _launcherDragScrollOffset;
    private Point _launcherDragLast;
    private int _launcherDragTarget = -1;
    private Border? _launcherGhost;
    private Border? _launcherSlot;

    // A single touch tap can raise a toggle tile's Click twice (the manual raise plus the promoted
    // mouse click WPF synthesises right after). Toggles must run once per tap, so each toggle tile
    // swallows a repeat click on the same tile within 350 ms.
    private Button? _lastToggleClick;
    private DateTime _lastToggleClickUtc = DateTime.MinValue;

    private bool ConsumeToggleClick(Button tile)
    {
        DateTime now = DateTime.UtcNow;
        if (ReferenceEquals(_lastToggleClick, tile) && now - _lastToggleClickUtc < TimeSpan.FromMilliseconds(350)) return false;
        _lastToggleClick = tile;
        _lastToggleClickUtc = now;
        return true;
    }

    // Explicit touch dragging for the brightness / volume sliders (parent panning paused while dragging).
    private Slider? _dragSlider;
    private TouchDevice? _dragTouch;
    // A finger that lands on a slider track is only a candidate until it clearly moves sideways; a
    // vertical move belongs to the panel (scroll, or the swipe up that closes it). See the slider
    // section below.
    private Slider? _sliderPending;
    private TouchDevice? _sliderPendingTouch;
    private Point _sliderPendingStart;
    private double _sliderPendingValue;
    private double _sliderDragX;
    private double _sliderDragValue;
    private bool _mixerScrollPanPaused;

    // In-panel Wi-Fi / Bluetooth / audio-device / volume-mixer chooser drawer (opened by a todo tile,
    // the audio-device tile or the volume-row chevron).
    private const string ChooserWifi = "wifi";
    private const string ChooserBluetooth = "bt";
    private const string ChooserAudio = "audio";
    private const string ChooserMixer = "mixer";
    private string? _chooserMode;
    private int _chooserVersion;
    private readonly List<WifiNetworkInfo> _wifiNetworks = new();
    private bool _wifiScanning;
    private bool _wifiOff;
    private string? _wifiConnectingSsid;
    private WifiNetworkInfo? _pendingWifi;
    private string? _wifiPasswordSsid;
    private readonly List<BluetoothDeviceInfo> _btDevices = new();
    private bool _btLoading;
    private bool _btOff;
    private ulong _btBusyAddress;
    private readonly List<AudioDeviceInfo> _audioDevices = new();
    private readonly List<AudioDeviceInfo> _inputDevices = new();
    private bool _audioInputMode; // true: the audio chooser shows recording (microphone) devices
    private bool _audioLoading;   // the currently shown audio tab is loading
    private bool _audioBusy;      // a default-device switch is in flight
    private bool _chooserBusy; // a radio switch inside the chooser drawer is in flight

    // Volume mixer (chooser mode "mixer"): master speaker row + one row per app audio session.
    private readonly List<AudioSessionInfo> _mixerSessions = new();
    private readonly List<MixerRowUi> _mixerRows = new();
    private readonly Dictionary<Slider, MixerRowUi> _mixerRowBySlider = new();
    private readonly HashSet<Slider> _mixerSliders = new();
    private Slider? _mixerMasterSlider;
    private TextBlock? _mixerMasterValue;
    private Button? _mixerMasterButton;
    private TextBlock? _mixerMasterGlyph;
    private string _mixerSignature = "";
    private string _mixerLoggedSig = "";
    private bool _mixerBuilt;
    private bool _mixerLoading;
    private bool _mixerRefreshing;
    private bool _mixerSyncing; // guard while the master slider mirrors the main volume slider
    private readonly Dictionary<string, bool> _mixerPreMute = new(StringComparer.OrdinalIgnoreCase);
    private bool _mixerMuteAllArmed;

    private sealed class MixerRowUi
    {
        public string Key = "";
        public Slider? Slider;
        public TextBlock? ValueText;
        public Button? IconButton;
        public Image? IconImage;
        public TextBlock? IconGlyph;
        public TextBlock? NameText;
        public TextBlock? MuteOverlay;
        public Border? IconBadge;
        public bool Syncing;
        public int PendingVolume = -1;
        public bool Pushing;
        public bool Muted;
        public int PendingMute = -1;
        public bool MutePushing;
        public DateTime HoldUntil = DateTime.MinValue;
    }

    /// <summary>Set by App: shows a tray balloon (used after a full-screen screenshot is saved).</summary>
    public Action<string, string>? TrayNotifier { get; set; }

    /// <summary>Raised when the panel becomes visible / fully hidden, so App can hide or show the pull hint.</summary>
    public event Action<bool>? PanelVisibilityChanged;

    /// <summary>Set by App: opens the TouchCenter settings window (gear tile).</summary>
    public Action? OpenSettingsRequested;

    /// <summary>Set by App: temporarily hides / restores the top bar visuals while the region capture overlay is up.</summary>
    public Action<bool>? SetBarHiddenForCapture { get; set; }

    /// <summary>
    /// Set by App: pops the screenshot icon at the top bar after a capture, reusing the long-press
    /// screenshot effect. The glyph is the icon of the action that ran (E8C6 region / E740 fullscreen).
    /// </summary>
    public Action<string>? ShowBarBadge { get; set; }

    /// <summary>Fullscreen hiding (设置 → 全屏时隐藏控制中心): step the panel aside and bring it back afterwards.</summary>
    public void SetFullscreenHidden(bool hide)
    {
        if (hide)
        {
            if (_hiddenForFullscreen) return;
            _hiddenForFullscreen = true;
            _restorePanelAfterFullscreen = _isShown || IsVisible;
            if (_isShown || IsVisible) HidePanelImmediate();
            return;
        }
        if (!_hiddenForFullscreen) return;
        _hiddenForFullscreen = false;
        if (_restorePanelAfterFullscreen)
        {
            _restorePanelAfterFullscreen = false;
            ShowPanel();
        }
    }

    /// <summary>Global hotkey: toggle the default speaker output mute and keep the panel icons in sync.</summary>
    public void ToggleSpeakersMuteFromHotkey()
    {
        if (!_audioAvailable) SyncAudioState();
        if (!_audioAvailable) return;
        ToggleMute();
    }

    /// <summary>Global hotkey: toggle the default microphone mute and keep the panel icons in sync.</summary>
    public void ToggleMicMuteFromHotkey()
    {
        if (!_micAvailable) SyncMicState();
        ToggleMicMute();
    }

    /// <summary>
    /// Set by App: raised when the quick-fix button on the panel toggles fixed / draggable mode, or
    /// when an imported / reset settings file changed it. App applies it to the pull bar.
    /// </summary>
    public Action? HandleSettingsChanged { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        TouchFeedbackGuard.Apply(this);
        ApplyBackdropLook();
        AttachSliderTouchDrag(BrightnessSlider);
        AttachSliderTouchDrag(VolumeSlider);

        _clockTimer.Tick += (_, _) => UpdateClock();
        _refreshTimer.Tick += async (_, _) => await RefreshSystemStateAsync();
        _mediaTimer.Tick += async (_, _) => await RefreshMediaAsync();
        _hideTimer.Tick += HideTimer_Tick;
        _holdTimer.Tick += HoldTimer_Tick;
        _launcherHoldTimer.Tick += LauncherHoldTimer_Tick;
        _frameWatchIdle.Tick += (_, _) =>
        {
            _frameWatchIdle.Stop();
            StopFrameWatch();
        };
        MainScrollViewer.ScrollChanged += MainScrollViewer_ScrollChanged;
        _toastTimer.Tick += (_, _) => HideToast();

        UpdateClock();
        ReloadLaunchers();
        RefreshToggleStates();
        InitializeTileManagement();
        UpdatePinButtonUi();

        // Anti-mistouch shield for the close button of maximized windows (persisted switch).
        if (SettingsStore.Current.CloseGuardEnabled) CloseTouchGuard.Enable();
    }

    // ------------------------------------------------------------------ lifecycle

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        WindowHelpers.MakeToolWindow(this);

        // Backdrop: the DWM glass frame stays either way (it is what makes the client area per-pixel
        // transparent). The frosted look additionally asks DWM for a blur behind; the plain look
        // removes that accent policy so the desktop behind the panel is reproduced 1:1, unblurred.
        if (UseFrostedGlassBackdrop)
        {
            bool acrylicOk = AcrylicService.Enable(_hwnd, AcrylicTintAlpha, AcrylicTintR, AcrylicTintG, AcrylicTintB, AcrylicAccentState);
            AppLog.Info($"Acrylic backdrop enabled={acrylicOk} state={AcrylicAccentState}");
        }
        else
        {
            AcrylicService.Disable(_hwnd);
            AppLog.Info("Backdrop: plain transparency (no DWM blur, no grain)");
        }

        // Keep the window region (rounded silhouette / click-through corners) in sync with size & DPI.
        SizeChanged += (_, _) => UpdateWindowRegion();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateWindowRegion), DispatcherPriority.Loaded);
        UpdateWindowRegion();
    }

    /// <summary>
    /// Clips the top-level (non-layered glass) window to the same rounded rectangle as RootCard.
    /// The window region clips the DWM acrylic blur as well as hit testing, so the real blur follows
    /// the rounded silhouette with no square corners leaking outside and no screen scraping needed.
    /// </summary>
    private void UpdateWindowRegion()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            double w = ActualWidth > 0 ? ActualWidth : Width;
            double h = ActualHeight > 0 ? ActualHeight : 0;
            if (double.IsNaN(w) || double.IsNaN(h) || w < 1 || h < 1) return;

            uint dpi = 96;
            try { uint d = NativeMethods.GetDpiForWindow(_hwnd); if (d > 0) dpi = d; } catch { }
            double scale = dpi / 96.0;
            int pw = (int)Math.Round(w * scale);
            int ph = (int)Math.Round(h * scale);
            if (pw <= 0 || ph <= 0) return;

            // CreateRoundRectRgn takes the ellipse width/height = 2 x corner radius.
            int diameter = (int)Math.Round(2 * CornerRadiusDip * scale);
            IntPtr rgn = NativeMethods.CreateRoundRectRgn(0, 0, pw + 1, ph + 1, diameter, diameter);
            if (rgn == IntPtr.Zero) return;
            if (NativeMethods.SetWindowRgn(_hwnd, rgn, true) == 0)
            {
                NativeMethods.DeleteObject(rgn);
                AppLog.Info("SetWindowRgn failed: " + Marshal.GetLastWin32Error());
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("UpdateWindowRegion failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Applies the selected backdrop look: panel fill alpha, decorative glass texture (tints / sheen /
    /// bottom dimming / grain) and the grain brush. The plain-transparent look drops all of it so the
    /// desktop behind the panel stays sharp and the only thing over it is the darkened fill.
    /// </summary>
    private void ApplyBackdropLook()
    {
        RootCard.Background = new SolidColorBrush(Color.FromArgb(
            UseFrostedGlassBackdrop ? FrostedBackdropAlpha : ClearBackdropAlpha, 0x14, 0x17, 0x1F));
        GlassTexture.Visibility = UseFrostedGlassBackdrop ? Visibility.Visible : Visibility.Collapsed;
        NoiseLayer.Fill = UseFrostedGlassBackdrop ? CreateNoiseBrush() : null;
    }

    private static ImageBrush CreateNoiseBrush()
    {
        // Subtle frosted-glass grain tiled over the acrylic so the surface feels like glass, not a flat wash.
        const int n = 128;
        var pixels = new byte[n * n * 4];
        var rng = new Random(20261226);
        for (int i = 0; i < n * n; i++)
        {
            byte v = (byte)rng.Next(256);
            pixels[i * 4] = v;
            pixels[i * 4 + 1] = v;
            pixels[i * 4 + 2] = v;
            pixels[i * 4 + 3] = 255;
        }
        var bmp = BitmapSource.Create(n, n, 96, 96, PixelFormats.Bgra32, null, pixels, n * 4);
        bmp.Freeze();
        var brush = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 128, 128)
        };
        brush.Freeze();
        return brush;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            HidePanelImmediate();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        DisposeResources();
        base.OnClosed(e);
    }

    public void CloseForExit()
    {
        _allowClose = true;
        DisposeResources();
        try { Close(); } catch { }
    }

    public void DisposeResources()
    {
        if (_disposed) return;
        _disposed = true;
        _hideTimer.Stop();
        _clockTimer.Stop();
        _refreshTimer.Stop();
        _mediaTimer.Stop();
        _brightnessDebounce.Stop();
        _volumeDebounce.Stop();
        _holdTimer.Stop();
        _toastTimer.Stop();
        CancelSliderDrag();
        CloseChooser();
        CloseMenus();
        try { _scanner?.Close(); } catch { }
        _scanner = null;
        try { BluetoothService.Shutdown(); } catch { }
        try { CloseTouchGuard.Shutdown(); } catch { }
        try { AcrylicService.Disable(_hwnd); } catch { }
        try { _audio.Dispose(); } catch { }
    }

    private void StartVisibilityTimers()
    {
        if (!_clockTimer.IsEnabled) _clockTimer.Start();
        if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
        if (!_mediaTimer.IsEnabled) _mediaTimer.Start();
    }

    private void StopVisibilityTimers()
    {
        _clockTimer.Stop();
        _refreshTimer.Stop();
        _mediaTimer.Stop();
    }

    // Temporary diagnostics: while the panel is scrolling, log render gaps so a "stutter" can be
    // traced to slow frames instead of guesswork. At most 40 lines per scroll burst. Turned on only
    // while something actually moves, so an idle panel does not keep rendering.
    private EventHandler? _frameWatchTick;
    private long _frameWatchLast;
    private double _frameWatchLastOffset;
    private int _frameWatchLogs;
    private readonly DispatcherTimer _frameWatchIdle = new() { Interval = TimeSpan.FromMilliseconds(800) };

    private void NoteScrollActivity()
    {
        StartFrameWatch();
        _frameWatchIdle.Stop();
        _frameWatchIdle.Start();
    }

    private void StartFrameWatch()
    {
        if (_frameWatchTick != null) return;
        _frameWatchLogs = 0;
        _frameWatchLast = Environment.TickCount64;
        _frameWatchLastOffset = MainScrollViewer.VerticalOffset;
        _frameWatchTick = (_, _) => OnFrameWatchFrame();
        CompositionTarget.Rendering += _frameWatchTick;
    }

    private void StopFrameWatch()
    {
        if (_frameWatchTick == null) return;
        CompositionTarget.Rendering -= _frameWatchTick;
        _frameWatchTick = null;
    }

    private void OnFrameWatchFrame()
    {
        long now = Environment.TickCount64;
        long gap = now - _frameWatchLast;
        _frameWatchLast = now;
        double offset = MainScrollViewer.VerticalOffset;
        double moved = offset - _frameWatchLastOffset;
        _frameWatchLastOffset = offset;
        if (gap < 34 || _frameWatchLogs >= 40) return;
        _frameWatchLogs++;
        AppLog.Info($"Frame gap {gap}ms (scroll {offset:0.#}, moved {moved:0.#})");
    }

    private void PlaceWindow()
    {
        // Always centre the panel under the pull bar on the bar's monitor (physical pixels), so it
        // works on every display and follows the bar in both fixed and draggable modes.
        //  - fixed mode: the bar is locked in place and hidden while the panel is open; panel at PanelTopDip.
        //  - movable mode: the bar stays visible above the open panel; panel just below its finger pad.
        var s = SettingsStore.Current;
        HandleBounds hb = ScreenLayout.GetHandleBounds(s);
        MonitorArea mon = hb.Monitor;
        double scale = mon.Scale;
        double panelWidth = EdgeHotZoneWindow.PanelWidthDip;
        int widthPx = (int)Math.Round(panelWidth * scale);
        double centerPx = hb.Left + hb.WidthPx / 2.0;
        int leftPx = ScreenLayout.ClampLeft((int)Math.Round(centerPx - widthPx / 2.0), widthPx, mon.Work);
        double topDip = s.HandleMovable ? EdgeHotZoneWindow.PanelBelowHandleDip : EdgeHotZoneWindow.PanelTopDip;
        int topPx = mon.Work.Top + (int)Math.Round(topDip * scale);
        _placeLeftPx = leftPx;
        _placeTopPx = topPx;

        MaxHeight = Math.Max(320, mon.Work.Height / scale - topDip - 10);
        if (_hwnd != IntPtr.Zero)
        {
            // Exact physical-pixel position: correct on every monitor / DPI scale.
            ScreenLayout.MoveWindow(_hwnd, _placeLeftPx, _placeTopPx);
        }
        else
        {
            // DIP fallback for the very first show (before the HWND exists).
            Left = leftPx / scale;
            Top = topPx / scale;
        }
    }

    /// <summary>
    /// The bar moved (drag or position slider) or the display layout changed: keep an open panel
    /// centred under the bar on the bar's monitor. When the panel is hidden the next ShowPanel
    /// already places it from the same bound.
    /// </summary>
    public void FollowHandle()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(FollowHandle));
            return;
        }
        if (_disposed) return;
        if (!_isShown || !IsVisible) return;
        PlaceWindow();
        UpdateLayout();
        UpdateWindowRegion();
    }

    /// <summary>Re-apply everything the settings window can change while the app is running.</summary>
    public void ApplySettingsFromStore()
    {
        if (SettingsStore.Current.CloseGuardEnabled) CloseTouchGuard.Enable();
        else CloseTouchGuard.Disable();
        bool changed = NormalizeTopTiles();
        changed |= NormalizeTileOrder();
        if (changed) SettingsStore.Save();
        ApplyCaptionVisibility();
        ApplyTileVisibility();
        UpdatePinButtonUi();
        if (_isShown && IsVisible)
        {
            PlaceWindow();
            UpdateWindowRegion();
        }
    }

    // ------------------------------------------------------------------ show / hide

    public void ShowPanel()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ShowPanel));
            return;
        }
        if (_disposed) return;

        _hideTimer.Stop();
        _hideFromOutside = false;
        // Pulled out fresh: the rows after the first one start tucked away again.
        if (!_isShown || !IsVisible)
        {
            if (_gridExpanded) AppLog.Info("Tile grid expanded=False (panel reopened)");
            _gridExpanded = false;
            ApplyGridExpansion();
        }
        if (_isShown && IsVisible)
        {
            Topmost = true;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            if (_hwnd != IntPtr.Zero && !WindowHelpers.ForceForeground(_hwnd))
                AppLog.Info("ShowPanel: foreground not acquired (already shown)");
            return;
        }

        // If a previous hide animation is still running, finish it before showing again.
        if (IsVisible) HidePanelImmediate();

        _isShown = true;
        HideToast();
        RefreshToggleStates();

        RootCard.BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);

        PlaceWindow();
        UpdateClock();

        RootCard.Opacity = 0;
        SlideTransform.Y = -10;
        Show();
        // Apply the exact physical-pixel position now that the HWND exists and the window is shown.
        if (_hwnd != IntPtr.Zero) ScreenLayout.MoveWindow(_hwnd, _placeLeftPx, _placeTopPx);
        Topmost = true;
        PanelVisibilityChanged?.Invoke(true);
        Activate();
        bool fg = _hwnd != IntPtr.Zero && WindowHelpers.ForceForeground(_hwnd);
        if (!fg) AppLog.Info("ShowPanel: foreground not acquired");
        AppLog.Info($"ShowPanel: shown active={IsActive} foreground={fg}");

        // Window is placed and sized: clip to the rounded silhouette before the fade-in.
        UpdateLayout();
        UpdateWindowRegion();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } });

        if (!string.IsNullOrEmpty(_pendingShotNotice))
        {
            string notice = _pendingShotNotice;
            _pendingShotNotice = null;
            ShowToast(notice);
        }

        StartVisibilityTimers();
        _ = RefreshSystemStateAsync();
        _ = RefreshMediaAsync();
    }

    /// <summary>
    /// Show triggered by the raw HID top-edge sink (global pull or a handle swipe the raw sink won).
    /// The finger has just lifted on the window underneath, and that window can claim activation
    /// back a fraction of a second later. Ignore Deactivated during that settle window and
    /// re-claim the foreground once the touch has fully drained, so the panel ends up genuinely
    /// active and the next tap beside it raises Deactivated. Dragging outside the panel is handled
    /// independently by the raw touch / mouse button downs.
    /// </summary>
    public void ShowPanelFromRawSwipe()
    {
        _suppressDeactivateUntilUtc = DateTime.UtcNow.AddMilliseconds(520);
        ShowPanel();
        if (!_isShown) return;
        _ = ReassertForegroundAfterRawSwipeAsync(380);
    }

    private async Task ReassertForegroundAfterRawSwipeAsync(int delayMs)
    {
        try { await Task.Delay(delayMs); } catch { }
        if (_disposed || !_isShown || !IsVisible) return;
        Activate();
        bool ok = _hwnd != IntPtr.Zero && WindowHelpers.ForceForeground(_hwnd);
        AppLog.Info($"Panel: raw-swipe settle foreground={ok} active={IsActive}");
    }

    public void ToggleFromExternal()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ToggleFromExternal));
            return;
        }
        if (_suppressAutoHide) return;
        if (_isShown) HidePanel();
        else ShowPanel();
    }

    /// <summary>
    /// Tray icon click. A touch on the tray icon produces its promoted mouse click a few hundred ms
    /// after the finger went down. If that press already collapsed the panel (outside-press path),
    /// the click that follows belongs to the same press and must not immediately reopen it.
    /// </summary>
    public void ToggleFromTray()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ToggleFromTray));
            return;
        }
        if (!_isShown && (DateTime.UtcNow - _lastOutsideHideUtc).TotalMilliseconds < 650)
        {
            AppLog.Info("Tray toggle ignored: panel just collapsed from an outside press");
            return;
        }
        ToggleFromExternal();
    }

    public void HidePanel() => HidePanel("requested");

    private void HidePanel(string reason)
    {
        if (!_isShown && !IsVisible) return;
        if (reason == "outside") _lastOutsideHideUtc = DateTime.UtcNow;
        AppLog.Info("Panel: hide (" + reason + ")");
        _isShown = false;
        _hideTimer.Stop();
        _hideFromOutside = false;
        _handleBusy = false;
        if (_arrangeMode) ExitArrangeMode();
        CancelTouchHold();
        CancelSliderDrag();
        ResetTileDrag();
        ResetLauncherDrag();
        ResetPanelTouch();
        CloseChooser();
        CloseMenus();
        HideToast();
        StopVisibilityTimers();

        int version = ++_animVersion;
        double fromOpacity = RootCard.Opacity;
        double fromY = SlideTransform.Y;

        RootCard.BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        // Mirror the opening animation so the close is clearly visible: fade out while the card
        // keeps sliding up (the same direction the swipe went), then hide for real.
        var fade = new DoubleAnimation(fromOpacity, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease };
        var slide = new DoubleAnimation(fromY, -28, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
        AppLog.Info($"Panel hide anim: opacity {fromOpacity:0.##}->0 in 150ms, y {fromY:0.#}->-28 in 200ms");
        fade.Completed += (_, _) =>
        {
            if (version != _animVersion || _isShown) return;
            RootCard.BeginAnimation(OpacityProperty, null);
            SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            RootCard.Opacity = 1;
            SlideTransform.Y = 0;
            Hide();
            PanelVisibilityChanged?.Invoke(false);
        };

        RootCard.BeginAnimation(OpacityProperty, fade);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void HidePanelImmediate()
    {
        _isShown = false;
        _animVersion++;
        _hideTimer.Stop();
        _hideFromOutside = false;
        _handleBusy = false;
        if (_arrangeMode) ExitArrangeMode();
        StopVisibilityTimers();
        CancelTouchHold();
        CancelSliderDrag();
        ResetTileDrag();
        ResetLauncherDrag();
        ResetPanelTouch();
        CloseChooser();
        CloseMenus();
        HideToast();
        RootCard.BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        RootCard.Opacity = 1;
        SlideTransform.Y = 0;
        if (IsVisible) Hide();
        PanelVisibilityChanged?.Invoke(false);
    }

    /// <summary>Hide the panel (with its short animation) and wait until it is really off screen.</summary>
    private async Task HideForActionAsync(int delayMs = 220)
    {
        if (_isShown || IsVisible) HidePanel();
        await Task.Delay(delayMs);
    }

    /// <summary>
    /// Long-press on the movable bar while the panel is open: close the panel first so it is not
    /// part of the screenshot. In fixed mode the bar is only visible while the panel is hidden, so
    /// there is nothing to do here.
    /// </summary>
    public async Task HideForHandleCaptureAsync()
    {
        if (_isShown || IsVisible) await HideForActionAsync(220);
    }

    private bool ChooserKeepsPanelOpen =>
        _chooserMode != null &&
        (_wifiPasswordSsid != null || _wifiScanning || _wifiConnectingSsid != null || _btLoading || _btBusyAddress != 0
         || _audioLoading || _audioBusy || _mixerLoading);

    private bool AutoHideSuppressed => _suppressAutoHide || _handleBusy || _arrangeMode || _panTouch != null || _launcherDragButton != null || DateTime.UtcNow < _suppressAutoHideUntil || ChooserKeepsPanelOpen;

    /// <summary>
    /// In movable mode the bar stays visible above the open panel. Pressing or dragging it activates
    /// the lightweight handle window (and the raw mouse sink sees a press outside the panel), so the
    /// panel must not auto-collapse while the bar is being held; once released it reclaims the foreground.
    /// </summary>
    public void SetHandleBusy(bool busy)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => SetHandleBusy(busy)));
            return;
        }
        if (busy)
        {
            if (!_isShown || !IsVisible || !SettingsStore.Current.HandleMovable) return;
            _handleBusy = true;
            _hideFromOutside = false;
            _hideTimer.Stop();
            return;
        }
        if (!_handleBusy) return;
        _handleBusy = false;
        if (_isShown && !IsActive)
        {
            _suppressAutoHideUntil = DateTime.UtcNow.AddMilliseconds(700);
            _ = ReassertForegroundAsync();
        }
    }

    private static bool IsScreenPointOnMovableHandle(int screenX, int screenY)
    {
        var s = SettingsStore.Current;
        if (!s.HandleMovable) return false;
        HandleBounds b = ScreenLayout.GetHandleBounds(s);
        int height = Math.Max(1, (int)Math.Round(EdgeHotZoneWindow.PanelBelowHandleDip * b.Monitor.Scale));
        return screenX >= b.Left && screenX < b.Left + b.WidthPx && screenY >= b.Top && screenY < b.Top + height;
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!_isShown) return;
        if (_handleBusy)
        {
            AppLog.Info("Panel: deactivated during handle interaction; ignored");
            return;
        }
        if (DateTime.UtcNow < _suppressDeactivateUntilUtc)
        {
            // Still the tail of the touch that opened the panel: the window underneath it took
            // activation back. The settle re-assert in ShowPanelFromRawSwipe will handle it.
            AppLog.Info("Panel: deactivated during raw-swipe settle; ignored");
            return;
        }
        if (_menuOpen || AutoHideSuppressed) return;
        AppLog.Info("Panel: deactivated; collapse scheduled");
        ScheduleAutoHide();
    }

    private void ScheduleAutoHide()
    {
        if (!_isShown) return;
        _hideFromOutside = false;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void HideTimer_Tick(object? sender, EventArgs e)
    {
        _hideTimer.Stop();
        bool outside = _hideFromOutside;
        _hideFromOutside = false;
        if (!_isShown || _menuOpen || AutoHideSuppressed) return;
        if (outside && IsLeftMouseButtonDown())
        {
            // The button is still held: this is probably a file being dragged from Explorer or
            // the desktop toward the panel. Keep the panel on screen while the drag is in flight;
            // check again shortly (the normal Deactivated hide does not wait for the button).
            _hideFromOutside = true;
            _hideTimer.Start();
            return;
        }
        if (!outside && IsActive) return;
        HidePanel(outside ? "outside" : "deactivated");
    }

    private static bool IsLeftMouseButtonDown()
        => (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;

    // ------------------------------------------------------------------ raw pointer downs outside the panel

    /// <summary>
    /// Called by the raw HID touch sink for every new finger contact (primary-screen physical
    /// pixels). Pull-gesture candidates (top band, or the handle zone in 白条下拉 mode) are ignored:
    /// a swipe that starts there is handled by the edge sink itself.
    /// </summary>
    public void NotifyRawTouchDown(int screenX, int screenY, bool mayPull)
    {
        if (mayPull) return;
        HandleRawPointerDown(screenX, screenY, "touch");
    }

    /// <summary>Called by the raw mouse sink for every physical mouse / touchpad button down.</summary>
    public void NotifyRawMouseDown(int screenX, int screenY) => HandleRawPointerDown(screenX, screenY, "mouse");

    /// <summary>A press landed on our own tray icon: that press is not a click beside the panel.</summary>
    public void CancelOutsideAutoHide()
    {
        if (!_hideFromOutside) return;
        _hideFromOutside = false;
        _hideTimer.Stop();
        AppLog.Info("Panel: outside collapse cancelled (tray press)");
    }

    /// <summary>
    /// Collapse the panel when a finger or mouse button goes down outside it. A panel opened by a
    /// raw top-edge swipe can end up topmost without holding activation (the window the touch
    /// started on keeps the input), and then it never receives Deactivated when the user taps
    /// beside it. The raw contact / raw mouse button is independent of focus, so it closes the
    /// panel whether or not the panel is active. Pull-gesture starts are filtered out earlier, and
    /// presses on our own tray icon cancel the pending collapse (see <see cref="CancelOutsideAutoHide"/>).
    /// The short delay matches the Deactivated auto-hide.
    /// </summary>
    private void HandleRawPointerDown(int screenX, int screenY, string source)
    {
        if (_disposed || !_isShown || !IsVisible) return;
        if (_menuOpen || AutoHideSuppressed) return;

        if (IsScreenPointOnPanel(screenX, screenY))
        {
            // Interaction moved back inside the panel: cancel a pending outside collapse.
            if (_hideFromOutside)
            {
                _hideFromOutside = false;
                _hideTimer.Stop();
            }
            return;
        }

        // Pressing the movable bar while the panel is open is how the panel is carried to another
        // monitor; it must never count as a click beside the panel.
        if (SettingsStore.Current.HandleMovable && IsScreenPointOnMovableHandle(screenX, screenY))
        {
            if (_hideFromOutside)
            {
                _hideFromOutside = false;
                _hideTimer.Stop();
            }
            return;
        }

        if (!_hideFromOutside || !_hideTimer.IsEnabled)
        {
            _hideFromOutside = true;
            AppLog.Info($"Panel: {source} down outside at ({screenX},{screenY}); collapse scheduled (active={IsActive})");
        }
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private bool IsScreenPointOnPanel(int screenX, int screenY)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out NativeRect r)) return false;
        return screenX >= r.Left && screenX < r.Right && screenY >= r.Top && screenY < r.Bottom;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_menuOpen)
        {
            HidePanel();
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------ toast

    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        if (ToastBorder != null) ToastBorder.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ hidden tiles

    /// <summary>Collect hideable tiles, apply the saved top-grid / hidden state, and hook gestures.</summary>
    private void InitializeTileManagement()
    {
        foreach (string n in ToggleTileNames)
            if (FindName(n) is Button b) { _toggleTiles.Add(b); CaptureTileGlyph(b); }
        foreach (string n in ActionTileNames)
            if (FindName(n) is Button b) { _actionTiles.Add(b); CaptureTileGlyph(b); }

        bool changed = NormalizeTopTiles();
        if (NormalizeTileOrder()) changed = true; // persist newly added tiles once so settings.json stays complete
        if (changed) SettingsStore.Save();
        HookTileGestures();
        RefreshTileVisuals();
        ApplyTileVisibility();
    }

    private void CaptureTileGlyph(Button b)
    {
        string glyph = "";
        if (b.Content is TextBlock direct) glyph = direct.Text;
        else if (b.Content is Panel panel)
            foreach (var child in panel.Children)
                if (child is TextBlock tb && tb.FontFamily.Source == "Segoe MDL2 Assets") { glyph = tb.Text; break; }
        if (string.IsNullOrEmpty(glyph)) glyph = FindGlyphText(b)?.Text ?? "";
        if (string.IsNullOrEmpty(glyph)) glyph = "\uE713";
        _tileGlyphs[b] = glyph;
    }

    /// <summary>Every tile button, whatever grid it currently lives in.</summary>
    private IEnumerable<Button> AllTileButtons() => _toggleTiles.Concat(_actionTiles);

    private Button? FindTile(string name)
    {
        foreach (var b in AllTileButtons())
            if (b.Name == name) return b;
        return null;
    }

    private static bool IsTopTile(string name)
    {
        var top = SettingsStore.Current.TopTiles;
        return top != null && top.Contains(name);
    }

    private static int TopOrderIndex(string name)
    {
        var top = SettingsStore.Current.TopTiles;
        int i = top?.IndexOf(name) ?? -1;
        return i < 0 ? int.MaxValue : i;
    }

    /// <summary>Give every tile the look of the grid it currently belongs to (top 3x3 vs action grid).</summary>
    private void RefreshTileVisuals()
    {
        foreach (var b in AllTileButtons()) ApplyTileVisual(b, IsTopTile(b.Name));
    }

    /// <summary>
    /// One tile, two looks: pinned in the top 3x3 grid it uses the tall switch style (icon + name inside
    /// the tile); in the action grid it uses the compact style with the optional caption underneath.
    /// The glyph is preserved so any tile can move between the two grids without losing its icon.
    /// </summary>
    private void ApplyTileVisual(Button b, bool top)
    {
        if (!_tileGlyphs.TryGetValue(b, out string? glyph)) glyph = "\uE713";
        // The audio-device tile shows "microphone / speaker" as its icon.
        bool combo = b.Name == "MicMuteButton";
        FrameworkElement glyphVisual;
        TextBlock? glyphText = null;
        if (combo)
        {
            var micTb = new TextBlock { Text = GlyphMic, FontFamily = new FontFamily("Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center };
            var slashTb = new TextBlock { Text = "/", FontFamily = new FontFamily("Segoe UI"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 1, 0) };
            var speakerTb = new TextBlock { Text = GlyphVolume, FontFamily = new FontFamily("Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center };
            var comboRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            comboRow.Children.Add(micTb);
            comboRow.Children.Add(slashTb);
            comboRow.Children.Add(speakerTb);
            _comboGlyphs[b] = (micTb, slashTb, speakerTb);
            glyphVisual = comboRow;
        }
        else
        {
            _comboGlyphs.Remove(b);
            glyphText = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            glyphVisual = glyphText;
        }
        var labelText = new TextBlock
        {
            Text = TileLabel(b.Name),
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(glyphVisual);
        stack.Children.Add(labelText);
        if (top)
        {
            b.Style = (Style)FindResource("ToggleTile");
            b.Height = double.NaN; // fill the 49.143 DIP grid row (minus the 2 DIP margin)
            if (glyphText != null) glyphText.FontSize = 18;
            SetComboGlyphSize(b, captions: true, top: true);
            labelText.FontSize = FitLabelFont(labelText.Text, 9.5);
            labelText.Margin = new Thickness(0, 3, 0, 0);
            _captions.Remove(b);
        }
        else
        {
            b.Style = (Style)FindResource("TileButton");
            b.Height = 45.14;
            bool captions = SettingsStore.Current.ShowTileCaptions;
            if (glyphText != null)
            {
                // A fixed-size, centred glyph box: some Segoe MDL2 glyphs are not centred in their own advance
                // width, which made those icons look off-centre inside the tile.
                glyphText.FontSize = captions ? 14 : 17;
                glyphText.Width = 28;
                glyphText.Height = 18;
                glyphText.TextAlignment = TextAlignment.Center;
            }
            SetComboGlyphSize(b, captions, top: false);
            labelText.FontSize = FitLabelFont(labelText.Text, 9);
            labelText.Margin = new Thickness(0);
            labelText.Visibility = captions ? Visibility.Visible : Visibility.Collapsed;
            _captions[b] = labelText;
            Grid.SetRow(b, 0);
            Grid.SetColumn(b, 0);
            Grid.SetColumnSpan(b, 1);
        }
        b.Margin = new Thickness(2);
        b.Content = stack;
    }

    /// <summary>English tile captions are longer than the Chinese ones; shrink slightly so they stay inside the square.</summary>
    private static double FitLabelFont(string? text, double baseSize)
    {
        if (!Loc.IsEnglish || string.IsNullOrEmpty(text) || text.Length <= 9) return baseSize;
        return Math.Max(7.2, baseSize * 9.0 / text.Length);
    }

    private readonly Dictionary<Button, (TextBlock Mic, TextBlock Slash, TextBlock Speaker)> _comboGlyphs = new();

    private void SetComboGlyphSize(Button b, bool captions, bool top)
    {
        if (!_comboGlyphs.TryGetValue(b, out var g)) return;
        double main = top ? 15 : (captions ? 12.5 : 15.5);
        g.Mic.FontSize = main;
        g.Speaker.FontSize = main;
        g.Slash.FontSize = main - 2.5;
    }

    private readonly Dictionary<Button, TextBlock> _captions = new();

    /// <summary>Show / hide the names under the icons (外观设置 → 显示图标名称). Tiles stay square.</summary>
    private void ApplyCaptionVisibility()
    {
        bool on = SettingsStore.Current.ShowTileCaptions;
        foreach (var (button, caption) in _captions)
        {
            caption.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (_comboGlyphs.ContainsKey(button)) SetComboGlyphSize(button, on, top: false);
            else if (FindGlyphText(button) is { } glyph) glyph.FontSize = on ? 14 : 17;
        }
    }

    /// <summary>
    /// Rows after the first one are tucked away until the user expands them (arrange mode shows all).
    /// The first row always holds the first six tiles that are not hidden, so hiding a first-row tile
    /// pulls the next one up instead of leaving a gap.
    /// </summary>
    private void ApplyGridExpansion()
    {
        var tiles = ActionGrid.Children.OfType<Button>().Where(b => b != ManageButton).ToList();
        var hidden = SettingsStore.Current.HiddenTiles;
        int visibleIndex = 0;
        foreach (var b in tiles)
        {
            if (hidden.Contains(b.Name)) continue; // visibility is decided by ApplyTileVisibility
            b.Visibility = (_gridExpanded || visibleIndex < FirstRowTiles) ? Visibility.Visible : Visibility.Collapsed;
            visibleIndex++;
        }
        MoreRow.Visibility = _arrangeMode ? Visibility.Collapsed : Visibility.Visible;
        MoreButton.Visibility = visibleIndex > FirstRowTiles ? Visibility.Visible : Visibility.Collapsed;
        if (MoreButton.Template?.FindName("MoreText", MoreButton) is TextBlock moreText) moreText.Text = _gridExpanded ? global::TouchCenter.Services.Loc.T("收起图标") : global::TouchCenter.Services.Loc.T("更多图标");
        if (MoreButton.Template?.FindName("MoreGlyph", MoreButton) is TextBlock moreGlyph) moreGlyph.Text = _gridExpanded ? "\uE70E" : "\uE70D";
    }

    private const int FirstRowTiles = 6;
    private bool _gridExpanded;

    private void More_Click(object sender, RoutedEventArgs e)
    {
        _gridExpanded = !_gridExpanded;
        AppLog.Info("Tile grid expanded=" + _gridExpanded);
        ApplyGridExpansion();
    }

    /// <summary>
    /// Quick-fix button on the bottom bar: lock the pull bar in place, or unlock it so it can be
    /// dragged along the top edge to adjust its position (the panel follows the bar). Saved at once;
    /// App reacts to <see cref="HandleSettingsChanged"/> and pushes the new mode to the pull bar.
    /// </summary>
    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        var s = SettingsStore.Current;
        s.HandleMovable = !s.HandleMovable;
        SettingsStore.Save();
        UpdatePinButtonUi();
        AppLog.Info("Quick fix toggled: handle movable=" + s.HandleMovable);
        try { HandleSettingsChanged?.Invoke(); }
        catch (Exception ex) { AppLog.Info("Quick fix apply failed: " + ex.Message); }
        ShowToast(s.HandleMovable
            ? global::TouchCenter.Services.Loc.T("已取消固定：拖动顶边横条调整位置，调好后再点蓝色图钉固定")
            : global::TouchCenter.Services.Loc.T("已固定横条位置"));
    }

    /// <summary>Bottom-bar round pin button mirrors HandleMovable (locked = blue filled pin, unlocked = dark outline pin).</summary>
    private void UpdatePinButtonUi()
    {
        if (PinButton == null) return;
        bool fixedInPlace = !SettingsStore.Current.HandleMovable;
        PinButton.Tag = fixedInPlace ? "on" : "off";
        if (PinGlyphText != null)
        {
            PinGlyphText.Text = fixedInPlace ? GlyphPinOn : GlyphPinOff;
            PinGlyphText.FontSize = fixedInPlace ? 14 : 15;
        }
        PinButton.ToolTip = fixedInPlace
            ? global::TouchCenter.Services.Loc.T("已固定（蓝色图钉）：横条已锁定在当前位置，面板跟着横条。点击取消固定后，可直接拖动顶边横条调整位置")
            : global::TouchCenter.Services.Loc.T("未固定（深色图钉）：横条已解锁，按住顶边横条拖动即可调整位置（面板跟随，可跨显示器）。调好后点这里固定");
    }

    /// <summary>Sanitize the pinned top-grid list (up to nine known tiles); null falls back to the six switches.</summary>
    /// <returns>True when the list changed and should be persisted.</returns>
    internal static bool NormalizeTopTiles()
    {
        var known = new HashSet<string>(AllTileNames, StringComparer.Ordinal);
        var top = SettingsStore.Current.TopTiles;
        bool changed = false;
        if (top == null)
        {
            top = DefaultTopTileNames.ToList();
            changed = true;
        }
        var cleaned = top.Where(known.Contains).Distinct(StringComparer.Ordinal).Take(MaxTopTiles).ToList();
        if (!changed && !cleaned.SequenceEqual(top)) changed = true;
        SettingsStore.Current.TopTiles = cleaned;
        // Drop names of tiles that no longer exist (e.g. the old MuteButton) from the hidden list.
        int removedHidden = SettingsStore.Current.HiddenTiles.RemoveAll(n => !known.Contains(n));
        if (removedHidden > 0) changed = true;
        return changed;
    }

    /// <summary>Keep the saved tile order limited to real tiles and complete (unknown / new tiles appended).</summary>
    /// <returns>True when the order changed and should be persisted.</returns>
    internal static bool NormalizeTileOrder()
    {
        var known = AllTileNameSet;
        var order = SettingsStore.Current.TileOrder;
        string before = string.Join(",", order);
        order.RemoveAll(n => !known.Contains(n));
        order = order.Distinct(StringComparer.Ordinal).ToList();
        // New tiles land next to a related tile so existing custom layouts keep their order and the new
        // tile is visible without hunting through the tucked-away rows. With no saved order (fresh
        // install / "恢复默认布局") the canonical order below already puts them in the right spot.
        if (order.Count > 0)
        {
            InsertNextTo(order, "RotationButton", "AirplaneButton");
            InsertNextTo(order, "KeyboardButton", "TaskViewButton");
            InsertNextTo(order, "QuickFullScreenButton", "FullScreenShotButton");
            InsertNextTo(order, "MicMuteButton", "PhotosButton");
            InsertNextTo(order, "NightLightButton", "PowerSaveButton");
            InsertNextTo(order, "FocusAssistButton", "NightLightButton");
        }
        foreach (string n in AllTileNames)
            if (!order.Contains(n)) order.Add(n);
        SettingsStore.Current.TileOrder = order;
        return before != string.Join(",", order);
    }

    private static void InsertNextTo(List<string> order, string name, string anchor)
    {
        if (order.Contains(name)) return;
        int i = order.IndexOf(anchor);
        if (i >= 0) order.Insert(i + 1, name);
        else order.Add(name);
    }

    private static string TileLabel(string name)
    {
        if (!TileLabels.TryGetValue(name, out string? l)) return name;
        if (Loc.IsEnglish && TileShortEnglish.TryGetValue(name, out string? en)) return en;
        return Loc.T(l);
    }

    private static string TileGlyph(Button button)
    {
        // The glyph is the first Segoe MDL2 TextBlock inside the tile's content.
        return FindGlyphText(button)?.Text ?? "";
    }

    private static TextBlock? FindGlyphText(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && tb.FontFamily.Source == "Segoe MDL2 Assets") return tb;
            var nested = FindGlyphText(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void HookTileGestures()
    {
        // The gear button is hooked like a tile so a touch on it raises Click without the touch-pointer dot.
        foreach (var b in _actionTiles.Append(ManageButton))
        {
            b.PreviewMouseLeftButtonDown += TileDrag_MouseDown;
            b.PreviewMouseMove += TileDrag_MouseMove;
            b.PreviewMouseLeftButtonUp += TileDrag_MouseUp;
            b.PreviewTouchDown += TileDrag_TouchDown;
            b.PreviewTouchMove += TileDrag_TouchMove;
            b.PreviewTouchUp += TileDrag_TouchUp;
            b.LostTouchCapture += TileDrag_LostTouchCapture;
            b.LostMouseCapture += TileDrag_LostMouseCapture;
            // RotationButton keeps its "open Display settings" right-click from XAML (Toggle_RightClick).
            if (b.Name != "RotationButton") b.PreviewMouseRightButtonUp += Tile_RightClick;
        }
        foreach (var b in _toggleTiles)
        {
            // Switches are only draggable in arrange mode; a long press (or right-click) tucks them away.
            // Touch is captured like the action tiles so the hold timer is reliable and scrolling is forwarded manually.
            b.PreviewMouseLeftButtonDown += TileDrag_MouseDown;
            b.PreviewMouseMove += TileDrag_MouseMove;
            b.PreviewMouseLeftButtonUp += TileDrag_MouseUp;
            b.LostMouseCapture += TileDrag_LostMouseCapture;
            b.PreviewTouchDown += TileDrag_TouchDown;
            b.PreviewTouchMove += TileDrag_TouchMove;
            b.PreviewTouchUp += TileDrag_TouchUp;
            b.LostTouchCapture += TileDrag_LostTouchCapture;
        }
    }

    private static bool IsActionTile(Button b) => b.Name != "ManageButton" && ActionTileNames.Contains(b.Name);

    /// <summary>Arrange mode moves every tile: the top 3x3 quick grid and the action grid below share one pool.</summary>
    private bool IsDraggableTile(Button b) => AllTileNameSet.Contains(b.Name);

    private static string? TileAppOverride(string tileName)
    {
        var map = SettingsStore.Current.TileApps;
        return map != null && map.TryGetValue(tileName, out string? app) && !string.IsNullOrWhiteSpace(app) ? app.Trim() : null;
    }

    private static void DetachFromParent(Button b)
    {
        if (b.Parent is Panel p) p.Children.Remove(b);
        else if (b.Parent is Decorator d) d.Child = null;
        else if (b.Parent is ContentControl c) c.Content = null;
    }

    /// <summary>
    /// Places every tile in its grid: the top 3x3 quick grid follows TopTiles (up to nine tiles of any
    /// kind, empty slots allowed), everything else follows TileOrder in the 6-column action grid.
    /// </summary>
    private void ApplyTileOrder()
    {
        if (_arrangeMode)
        {
            RebuildArrangeGrids();
            return;
        }
        var top = SettingsStore.Current.TopTiles ?? new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Action grid: every tile that is not pinned to the top, in TileOrder order.
        var actionOrder = new List<Button>();
        foreach (string n in SettingsStore.Current.TileOrder)
        {
            if (top.Contains(n) || !seen.Add(n)) continue;
            if (FindTile(n) is { } b) actionOrder.Add(b);
        }
        foreach (var b in AllTileButtons())
            if (!top.Contains(b.Name) && seen.Add(b.Name)) actionOrder.Add(b);
        foreach (var b in actionOrder)
        {
            DetachFromParent(b);
            ActionGrid.Children.Add(b);
        }

        // Top 3x3 grid: the pinned tiles, in TopTiles order.
        var topSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string n in top)
        {
            if (!topSeen.Add(n) || FindTile(n) is not { } b) continue;
            DetachFromParent(b);
            ToggleGrid.Children.Add(b);
        }

        ApplyGridExpansion();
        LayoutToggleTiles();
    }

    /// <summary>
    /// Arrange mode layout: shown tiles stay in their grids (pinned tiles in the top 3x3 grid, the rest
    /// in the 6-column grid), every hidden tile is parked in the zone below, so dragging between
    /// "shown" and "hidden" is one gesture.
    /// </summary>
    private void RebuildArrangeGrids()
    {
        var hidden = SettingsStore.Current.HiddenTiles;
        var top = SettingsStore.Current.TopTiles ?? new List<string>();
        RefreshTileVisuals();
        ActionGrid.Children.Clear();
        HiddenGrid.Children.Clear();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var actionOrder = new List<Button>();
        foreach (string n in SettingsStore.Current.TileOrder)
        {
            if (top.Contains(n) || !seen.Add(n)) continue;
            if (FindTile(n) is { } b) actionOrder.Add(b);
        }
        foreach (var b in AllTileButtons())
            if (!top.Contains(b.Name) && seen.Add(b.Name)) actionOrder.Add(b);
        foreach (var b in actionOrder)
        {
            DetachFromParent(b);
            (hidden.Contains(b.Name) ? HiddenGrid : ActionGrid).Children.Add(b);
            b.Visibility = Visibility.Visible; // hidden tiles are shown (in the zone below) while arranging
        }

        foreach (string n in top)
        {
            if (FindTile(n) is not { } b) continue;
            DetachFromParent(b);
            Panel target = hidden.Contains(n) ? HiddenGrid : ToggleGrid;
            target.Children.Add(b);
            b.Visibility = Visibility.Visible;
        }

        LayoutToggleTiles();
        HiddenZone.Visibility = Visibility.Visible;
        MoreRow.Visibility = Visibility.Collapsed; // every row is on show while arranging
    }

    /// <summary>Normal mode: hidden tiles are collapsed, so the grids compact around them.</summary>
    private void ApplyTileVisibility()
    {
        var hidden = SettingsStore.Current.HiddenTiles;
        foreach (var b in AllTileButtons())
        {
            b.Opacity = 1.0;
            b.Visibility = hidden.Contains(b.Name) ? Visibility.Collapsed : Visibility.Visible;
        }
        // The 🎤/🔊 audio-device tile stays usable even without a microphone (it still lists outputs).
        if (FindName("MicMuteButton") is Button audioTile) audioTile.IsEnabled = true;

        RefreshTileVisuals();
        ApplyTileOrder();
    }

    /// <summary>
    /// Places the visible top tiles on the 6-column micro grid (each tile spans 2 columns): up to 3
    /// tiles per row, each row centred, up to 3 rows. Fewer than 9 tiles simply leave the rest of the
    /// 3x3 area empty; 0 tiles collapse the grid.
    /// </summary>
    private void LayoutToggleTiles()
    {
        var tiles = ToggleGrid.Children.OfType<Button>()
            .Where(b => IsTopTile(b.Name) && b.Visibility == Visibility.Visible)
            .OrderBy(b => TopOrderIndex(b.Name)).ToList();
        int count = tiles.Count;
        int rows = count == 0 ? 0 : (count + 2) / 3;
        int idx = 0;
        int remaining = count;
        for (int r = 0; r < rows; r++)
        {
            int inRow = Math.Min(3, remaining);
            int startCol = 3 - inRow;
            for (int i = 0; i < inRow; i++)
            {
                var b = tiles[idx++];
                Grid.SetRow(b, r);
                Grid.SetColumn(b, startCol + i * 2);
                Grid.SetColumnSpan(b, 2);
            }
            remaining -= inRow;
        }
        ToggleGrid.Height = rows * TilePitch;
        ToggleGrid.Visibility = rows == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ tile add / remove / drag order

    /// <summary>
    /// Gear menu: enter arrange mode (drag between the shown grids and the hidden zone below), open the
    /// TouchCenter settings, or reset the layout. Hidden tiles are put back by dragging, not from here.
    /// </summary>
    private void ShowTileAddMenu()
    {
        var menu = CreateDarkMenu();
        var arrangeItem = new MenuItem { Header = global::TouchCenter.Services.Loc.T("调整图标顺序…") };
        arrangeItem.Click += (_, _) =>
        {
            CloseMenus();
            EnterArrangeMode();
        };
        menu.Items.Add(arrangeItem);
        var settingsItem = new MenuItem { Header = global::TouchCenter.Services.Loc.T("触控中心设置…") };
        settingsItem.Click += (_, _) =>
        {
            CloseMenus();
            OpenSettingsRequested?.Invoke();
        };
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Separator());
        var resetItem = new MenuItem { Header = global::TouchCenter.Services.Loc.T("恢复默认布局") };
        resetItem.Click += (_, _) =>
        {
            CloseMenus();
            SettingsStore.Current.HiddenTiles.Clear();
            SettingsStore.Current.TileOrder.Clear();
            SettingsStore.Current.TopTiles = DefaultTopTileNames.ToList();
            NormalizeTopTiles();
            NormalizeTileOrder();
            SettingsStore.Save();
            ApplyTileVisibility();
            AppLog.Info("Tile layout reset from the gear menu");
            ShowToast(global::TouchCenter.Services.Loc.T("已恢复默认布局"));
        };
        menu.Items.Add(resetItem);
        ShowMenu(menu, ManageButton, PlacementMode.Top);
    }

    /// <summary>Long-press / right-click menu of a tile: tuck it away (toggles also keep their Settings shortcut; the mic tile can pick its input device).</summary>
    private void ShowTileRemoveMenu(Button button)
    {
        string name = button.Name;
        string label = TileLabel(name);
        var menu = CreateDarkMenu();

        if (name == "MicMuteButton")
        {
            var pickInput = new MenuItem { Header = global::TouchCenter.Services.Loc.T("选择音频输出 / 输入设备…") };
            pickInput.Click += (_, _) =>
            {
                CloseMenus();
                OpenChooser(ChooserAudio, audioInput: false);
            };
            menu.Items.Add(pickInput);
        }

        var remove = new MenuItem { Header = global::TouchCenter.Services.Loc.F("收起「{0}」",label) };
        remove.Click += (_, _) =>
        {
            CloseMenus();
            if (SettingsStore.Current.HiddenTiles.Contains(name)) return;
            SettingsStore.Current.HiddenTiles.Add(name);
            SettingsStore.Save();
            ApplyTileVisibility();
            AppLog.Info("Tile removed: " + name);
            ShowToast(global::TouchCenter.Services.Loc.F("已收起「{0}」，点齿轮 → 调整图标顺序可拖回",label));
        };
        menu.Items.Add(remove);

        if ((_toggleTiles.Contains(button) || name == "RotationButton") && name != "SingleClickButton")
        {
            var settings = new MenuItem { Header = global::TouchCenter.Services.Loc.T("打开设置") };
            settings.Click += (_, _) =>
            {
                CloseMenus();
                OpenToggleSettings(button);
            };
            menu.Items.Add(settings);
        }
        ShowMenu(menu, button, PlacementMode.Top);
    }

    private void Tile_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button b) return;
        if (_arrangeMode || b == ManageButton) return; // while arranging, tiles are moved by dragging only
        e.Handled = true;
        ShowTileRemoveMenu(b);
    }

    // ---- arrange mode: explicit drag-to-reorder for action tiles (mouse and touch) ----
    //
    // Normal mode never drags tiles, so a tap or a scroll can never turn into an accidental move.
    // Arrange mode captures the input on the tile itself and keeps ButtonBase out of the gesture.
    // (Free mouse-dragging used to reorder the grid inside the button's own mouse-up, which left the
    // mouse capture stuck on that one button, so afterwards only that icon could be dragged.)

    private bool _arrangeMode;

    public void EnterArrangeMode()
    {
        if (_arrangeMode) return;
        CloseChooser();
        CloseMenus();
        _arrangeMode = true;
        ArrangeBanner.Visibility = Visibility.Visible;
        _hideTimer.Stop();
        ApplyTileVisibility(); // fills the action grid and the hidden zone below it
        MainScrollViewer.ScrollToTop();
        ShowToast(global::TouchCenter.Services.Loc.T("上面是在面板上的，下面是收起的，拖动即可调整"));
        AppLog.Info("Arrange mode on");
    }

    public void ExitArrangeMode()
    {
        if (!_arrangeMode) return;
        _arrangeMode = false;
        ResetTileDrag();
        ArrangeBanner.Visibility = Visibility.Collapsed;
        HiddenZone.Visibility = Visibility.Collapsed;
        ApplyTileVisibility(); // puts every tile back to its normal grid / visibility
        AppLog.Info("Arrange mode off");
        MaybeScheduleAutoHide();
    }

    private void ArrangeDone_Click(object sender, RoutedEventArgs e) => ExitArrangeMode();

    // ---- mouse (arrange mode only) ----

    private void TileDrag_MouseDown(object? sender, MouseButtonEventArgs e)
    {
        // A touch drag is tracked through the touch events below. WPF also promotes the same finger to
        // mouse events (PreviewMouseLeftButtonDown with a StylusDevice); treating those as a mouse drag
        // used to overwrite the touch state, and then the finger lift's LostTouchCapture cancelled the
        // drop before any mouse-up could finish it, so touch drags never moved anything.
        if (_tileDragTouch != null || e.StylusDevice != null)
        {
            e.Handled = true;
            return;
        }
        if (!_arrangeMode || sender is not Button b || !IsDraggableTile(b)) return;
        CancelTouchHold();
        _tileDragButton = b;
        _tileDragTouch = null;
        _tileDragMouse = true;
        _tileDragActive = false;
        _tileDragScrolling = false;
        _tileDragStart = e.GetPosition(RootCard);
        _tileDragGrab = e.GetPosition(b);
        try { b.CaptureMouse(); } catch { }
        e.Handled = true; // the tile owns the whole gesture; ButtonBase never sees the press
    }

    private void TileDrag_MouseMove(object? sender, MouseEventArgs e)
    {
        if (!_arrangeMode || !_tileDragMouse || _tileDragButton == null || !ReferenceEquals(sender, _tileDragButton)) return;
        var p = e.GetPosition(RootCard);
        if (!_tileDragActive)
        {
            if ((p - _tileDragStart).Length < 8) return;
            BeginTileDrag(p);
        }
        MoveTileGhost(p);
        e.Handled = true;
    }

    private void TileDrag_MouseUp(object? sender, MouseButtonEventArgs e)
    {
        if (!_tileDragMouse || !ReferenceEquals(sender, _tileDragButton)) return;
        var p = e.GetPosition(RootCard);
        if (_tileDragActive) EndTileDrag(p);
        else ResetTileDrag();
        e.Handled = true;
    }

    private void TileDrag_LostMouseCapture(object? sender, MouseEventArgs e)
    {
        if (_tileDragMouse && _tileDragActive && ReferenceEquals(sender, _tileDragButton)) ResetTileDrag();
    }

    // ---- touch drag (reorder action tiles; vertical movement scrolls the panel) ----

    private void TileDrag_TouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not Button b) return;
        CancelTouchHold();
        // Capture at once so the tile keeps receiving the moves; vertical gestures are forwarded to the
        // panel scroll below, so starting a scroll on a tile still works.
        bool capOk = false;
        try { capOk = b.CaptureTouch(e.TouchDevice); } catch { }
        PausePanningForSlider();
        if (!_arrangeMode)
        {
            _holdButton = b;
            _holdTouch = e.TouchDevice;
            _holdStart = e.GetTouchPoint(b).Position;
            _holdTimer.Stop();
            _holdTimer.Start();
        }

        _tileDragButton = b;
        _tileDragTouch = e.TouchDevice;
        _tileDragMouse = false;
        _tileDragActive = false;
        _tileDragScrolling = false;
        _tileDragStart = e.GetTouchPoint(RootCard).Position;
        _tileDragGrab = e.GetTouchPoint(b).Position;
        // Never promote tile touches to mouse: promoted touch makes Windows show the touch-pointer dot while
        // sliding. Taps are raised as Click in TileDrag_TouchUp instead.
        e.Handled = true;
    }

    private void TileDrag_TouchMove(object? sender, TouchEventArgs e)
    {
        if (_tileDragMouse || _tileDragButton == null || !ReferenceEquals(sender, _tileDragButton)) return;
        if (!ReferenceEquals(e.TouchDevice, _tileDragTouch)) return;
        var p = e.GetTouchPoint(RootCard).Position;
        if (!_tileDragActive && !_tileDragScrolling)
        {
            var d = p - _tileDragStart;
            if (d.Length < (_arrangeMode ? 8 : 12)) return;
            CancelTouchHold();
            if (_arrangeMode)
            {
                if (!IsDraggableTile(_tileDragButton)) return; // only real tiles move
                BeginTileDrag(p);
            }
            else
            {
                // Normal mode never moves a tile: any drag on a tile only scrolls the panel.
                _tileDragScrolling = true;
                _tileDragScrollOffset = MainScrollViewer.VerticalOffset;
            }
        }
        e.Handled = true;
        if (_tileDragScrolling)
        {
            MainScrollViewer.ScrollToVerticalOffset(_tileDragScrollOffset + (_tileDragStart.Y - p.Y));
            return;
        }
        if (_tileDragActive) MoveTileGhost(p);
    }

    private void TileDrag_TouchUp(object? sender, TouchEventArgs e)
    {
        if (_tileDragMouse || !ReferenceEquals(sender, _tileDragButton)) return;
        CancelTouchHold();
        var p = e.GetTouchPoint(RootCard).Position;
        if (_tileDragActive)
        {
            EndTileDrag(p);
            e.Handled = true;
            return;
        }
        bool scrolled = _tileDragScrolling;
        var button = _tileDragButton;
        var start = _tileDragStart;
        ResetTileDrag();
        e.Handled = true;
        if (_arrangeMode || scrolled || button == null || (p - start).Length > 12) return; // no click in arrange mode
        if (DateTime.UtcNow < _suppressTileClickUntil)
        {
            _suppressTileClickUntil = DateTime.MinValue;
            return; // the gesture was consumed by a long-press menu
        }
        AppLog.Info("Tile tap by touch: " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private void TileDrag_LostTouchCapture(object? sender, TouchEventArgs e)
    {
        // Losing the touch capture in the middle of an arrange drag (the finger lifted without a
        // TouchUp reaching the tile, or another element stole the capture) still completes the drop
        // where the finger was last seen instead of silently cancelling the move.
        if (!_tileDragActive || !ReferenceEquals(sender, _tileDragButton)) return;
        if (_arrangeMode) EndTileDrag(_tileDragLast);
        else ResetTileDrag();
    }

    private void BeginTileDrag(Point pointer)
    {
        if (_tileDragButton == null) return;
        _tileDragActive = true;
        _tileDragButton.Opacity = 0.35;
        _tileDragGhost = new Border
        {
            Width = _tileDragButton.ActualWidth,
            Height = _tileDragButton.ActualHeight,
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1A, 0x1A, 0x1A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Opacity = 0.92,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = TileGlyph(_tileDragButton),
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 17,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Panel.SetZIndex(_tileDragGhost, 30);
        (RootCard.Child as Grid)?.Children.Add(_tileDragGhost);
        MoveTileGhost(pointer);
    }

    private void MoveTileGhost(Point pointer)
    {
        _tileDragLast = pointer;
        if (_tileDragGhost == null) return;
        _tileDragGhost.RenderTransform = new TranslateTransform(pointer.X - _tileDragGrab.X, pointer.Y - _tileDragGrab.Y);
        // Keep the panel scrolling while a drag nears its top / bottom edge, so a long grid can be reached.
        if (MainScrollViewer.ScrollableHeight > 1)
        {
            double top = MainScrollViewer.TranslatePoint(new Point(0, 0), RootCard).Y;
            double bottom = top + MainScrollViewer.ActualHeight;
            if (pointer.Y > bottom - 44) MainScrollViewer.ScrollToVerticalOffset(MainScrollViewer.VerticalOffset + 10);
            else if (pointer.Y < top + 44) MainScrollViewer.ScrollToVerticalOffset(MainScrollViewer.VerticalOffset - 10);
        }
    }

    private bool IsOver(FrameworkElement element, Point pointer)
    {
        var origin = element.TranslatePoint(new Point(0, 0), RootCard);
        return pointer.X >= origin.X && pointer.X <= origin.X + element.ActualWidth
            && pointer.Y >= origin.Y && pointer.Y <= origin.Y + element.ActualHeight;
    }

    /// <summary>Topmost (actually the only) tile button of the given grid under the pointer, ignoring one being dragged.</summary>
    private Button? TileUnder(Panel container, Point pointer, Button? exclude)
    {
        foreach (var b in container.Children.OfType<Button>())
        {
            if (ReferenceEquals(b, exclude) || b.Visibility != Visibility.Visible) continue;
            if (IsOver(b, pointer)) return b;
        }
        return null;
    }

    /// <summary>
    /// Drop in arrange mode, exchange style: dropping a tile on another tile swaps the two, so no
    /// other tile gets pushed to the next row. Works across the top 3x3 quick grid, the action grid
    /// and the hidden zone below:
    ///   - top &lt;-&gt; top: swap inside TopTiles;
    ///   - action &lt;-&gt; action: swap inside the visible action order;
    ///   - top &lt;-&gt; action: the target takes the dragged tile's old slot;
    ///   - hidden &lt;-&gt; top / action: the dragged tile comes back and the target takes its hidden place;
    ///   - dropped on the hidden zone: tuck the dragged tile away;
    ///   - dropped on an empty top slot: pin it there (when fewer than nine are pinned);
    ///   - dropped on an empty action area: move it to the end of the action order.
    /// </summary>
    private void EndTileDrag(Point pointer)
    {
        var dragged = _tileDragButton;
        ResetTileDrag();
        _suppressTileClickUntil = DateTime.UtcNow.AddMilliseconds(700);
        if (!_arrangeMode || dragged == null || !IsDraggableTile(dragged)) return; // a swipe in normal mode never moves a tile

        string name = dragged.Name;
        var hidden = SettingsStore.Current.HiddenTiles;
        var top = SettingsStore.Current.TopTiles ??= new List<string>();
        var actions = VisibleActionNamesInOrder(); // visible action tiles, in order (excludes top / hidden / dragged when not an action tile)
        bool wasHidden = hidden.Contains(name);
        bool wasTop = top.Contains(name);
        int topIdx = top.IndexOf(name);
        int actionIdx = actions.IndexOf(name);

        bool overHidden = IsOver(HiddenZone, pointer);
        bool overTop = !overHidden && IsOverTopDropArea(pointer);
        bool overAction = !overHidden && !overTop && IsOver(ActionGrid, pointer);
        if (!overHidden && !overTop && !overAction) return; // dropped outside: no change

        Button? target = overHidden ? null : TileUnder(overTop ? ToggleGrid : ActionGrid, pointer, dragged);
        if (target != null && target.Name == name) return;

        if (overHidden)
        {
            if (wasHidden) return;
            if (wasTop) top.RemoveAt(topIdx);
            else if (actionIdx >= 0) actions.RemoveAt(actionIdx);
            hidden.Add(name);
        }
        else if (overTop)
        {
            if (target != null)
            {
                string targetName = target.Name;
                int tj = top.IndexOf(targetName);
                if (tj < 0) return;
                if (wasHidden)
                {
                    hidden.Remove(name);
                    hidden.Add(targetName);
                    top[tj] = name;
                }
                else if (wasTop)
                {
                    (top[topIdx], top[tj]) = (top[tj], top[topIdx]);
                }
                else
                {
                    if (actionIdx < 0) return;
                    top[tj] = name;
                    actions[actionIdx] = targetName;
                }
            }
            else
            {
                // Empty part of the top area: pin / move to the end of the top grid if there is room.
                if (wasTop || top.Count >= MaxTopTiles) return;
                if (wasHidden) hidden.Remove(name);
                else if (actionIdx >= 0) actions.RemoveAt(actionIdx);
                else return;
                top.Add(name);
            }
        }
        else // overAction
        {
            if (target != null)
            {
                string targetName = target.Name;
                int ti = actions.IndexOf(targetName);
                if (ti < 0) return;
                if (wasHidden)
                {
                    hidden.Remove(name);
                    hidden.Add(targetName);
                    actions[ti] = name;
                }
                else if (wasTop)
                {
                    actions[ti] = name;
                    top[topIdx] = targetName;
                }
                else
                {
                    if (actionIdx < 0) return;
                    (actions[actionIdx], actions[ti]) = (actions[ti], actions[actionIdx]);
                }
            }
            else
            {
                // Empty part of the action grid: move to the last slot (no other tile changes column).
                if (wasHidden)
                {
                    hidden.Remove(name);
                    actions.Add(name);
                }
                else if (wasTop)
                {
                    top.RemoveAt(topIdx);
                    actions.Add(name);
                }
                else
                {
                    if (actionIdx < 0 || actionIdx == actions.Count - 1) return;
                    actions.RemoveAt(actionIdx);
                    actions.Add(name);
                }
            }
        }

        SettingsStore.Current.TileOrder = BuildTileOrder(actions, top, hidden);
        SettingsStore.Save();
        // Re-order the grids after the current input event has finished, never inside it.
        Dispatcher.BeginInvoke(new Action(ApplyTileOrder), DispatcherPriority.Background);
        AppLog.Info($"Tile swapped: {name} hidden={hidden.Contains(name)} top={top.Contains(name)} target={target?.Name ?? "-"}");
    }

    /// <summary>Full TileOrder that reproduces the given action row order, hidden set and top grid order.</summary>
    private static List<string> BuildTileOrder(List<string> actions, List<string> top, List<string> hidden)
    {
        var order = new List<string>();
        order.AddRange(actions);
        var current = SettingsStore.Current.TileOrder ?? new List<string>();
        foreach (string n in current)
            if (hidden.Contains(n) && !order.Contains(n)) order.Add(n);
        foreach (string n in hidden)
            if (!order.Contains(n)) order.Add(n);
        foreach (string n in top)
            if (!order.Contains(n)) order.Add(n);
        foreach (string n in AllTileNames)
            if (!order.Contains(n)) order.Add(n);
        return order;
    }

    /// <summary>Names of the tiles shown in the action grid (not pinned to the top, not hidden), in order.</summary>
    private static List<string> VisibleActionNamesInOrder()
    {
        var top = SettingsStore.Current.TopTiles ?? new List<string>();
        var hidden = SettingsStore.Current.HiddenTiles;
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string n in SettingsStore.Current.TileOrder)
        {
            if (top.Contains(n) || hidden.Contains(n) || !AllTileNameSet.Contains(n)) continue;
            if (seen.Add(n)) result.Add(n);
        }
        foreach (string n in AllTileNames)
            if (!top.Contains(n) && !hidden.Contains(n) && seen.Add(n)) result.Add(n);
        return result;
    }

    /// <summary>The top drop area is the right half of the top block (the 3x3 quick grid, even when partly empty).</summary>
    private bool IsOverTopDropArea(Point pointer)
    {
        double half = TopBlock.ActualWidth / 2;
        var origin = TopBlock.TranslatePoint(new Point(half, 0), RootCard);
        return pointer.X >= origin.X && pointer.X <= origin.X + half
            && pointer.Y >= origin.Y && pointer.Y <= origin.Y + TopBlock.ActualHeight;
    }

    private void ResetTileDrag()
    {
        var b = _tileDragButton;
        var touch = _tileDragTouch;
        bool mouse = _tileDragMouse;
        _tileDragButton = null;
        _tileDragTouch = null;
        _tileDragActive = false;
        _tileDragScrolling = false;
        _tileDragMouse = false;
        if (b != null)
        {
            b.Opacity = 1.0;
            if (touch != null)
            {
                try { b.ReleaseTouchCapture(touch); } catch { }
            }
            if (mouse)
            {
                try { if (b.IsMouseCaptured) b.ReleaseMouseCapture(); } catch { }
            }
        }
        if (_tileDragGhost != null)
        {
            (RootCard.Child as Grid)?.Children.Remove(_tileDragGhost);
            _tileDragGhost = null;
        }
        RestorePanningAfterSlider();
    }

    // ------------------------------------------------------------------ menus

    private ContextMenu CreateDarkMenu()
    {
        var menu = new ContextMenu();
        menu.Closed += (_, _) => OnMenuClosed(menu);
        return menu;
    }

    private void ShowMenu(ContextMenu menu, FrameworkElement target, PlacementMode placement, double horizontalOffset = 0)
    {
        if (_activeMenu != null) _activeMenu.IsOpen = false;
        _menuOpen = true;
        _menuKeepOpen = false;
        _hideTimer.Stop();
        menu.PlacementTarget = target;
        menu.Placement = placement;
        menu.HorizontalOffset = horizontalOffset;
        menu.VerticalOffset = placement == PlacementMode.Bottom ? 4 : -4;
        _activeMenu = menu;
        menu.IsOpen = true;
    }

    private void OnMenuClosed(ContextMenu menu)
    {
        if (!ReferenceEquals(_activeMenu, menu)) return;
        _activeMenu = null;
        _menuOpen = false;

        if (_menuKeepOpen)
        {
            _menuKeepOpen = false;
            _hideTimer.Stop();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isShown) return;
                Activate();
                if (_hwnd != IntPtr.Zero) NativeMethods.SetForegroundWindow(_hwnd);
            }));
            return;
        }

        if (_isShown && !_suppressAutoHide && !IsActive) ScheduleAutoHide();
    }

    private void CloseMenus()
    {
        var menu = _activeMenu;
        _activeMenu = null;
        _menuOpen = false;
        _menuKeepOpen = false;
        if (menu != null)
        {
            try { menu.IsOpen = false; } catch { }
        }
    }

    private void ShowPowerMenu(FrameworkElement target, PlacementMode placement)
    {
        var menu = CreateDarkMenu();

        AddPowerItem(menu, global::TouchCenter.Services.Loc.T("锁定"), async () =>
        {
            await HideForActionAsync(170);
            SystemActions.Lock();
        });
        AddPowerItem(menu, global::TouchCenter.Services.Loc.T("睡眠"), async () =>
        {
            await HideForActionAsync(170);
            await Task.Run(() => SystemActions.Sleep());
        });
        AddPowerItem(menu, global::TouchCenter.Services.Loc.T("休眠"), async () =>
        {
            await HideForActionAsync(170);
            SystemActions.Hibernate();
        });
        AddPowerItem(menu, global::TouchCenter.Services.Loc.T("注销"), async () =>
        {
            await HideForActionAsync(170);
            SystemActions.SignOut();
        });
        menu.Items.Add(new Separator());
        AddPowerItem(menu, global::TouchCenter.Services.Loc.T("重启"), async () =>
        {
            await HideForActionAsync(170);
            SystemActions.Restart();
        }, danger: true);
        AddPowerItem(menu, global::TouchCenter.Services.Loc.T("关机"), async () =>
        {
            await HideForActionAsync(170);
            SystemActions.Shutdown();
        }, danger: true);

        // PlacementMode.Bottom centres the menu on the chip; shift it so its left edge lines up with
        // the power chip and the menu stays inside the panel instead of hanging off the left edge.
        // PlacementMode.Bottom aligns the menu's right edge with the chip's right edge, which
        // pushes this 156 DIP menu off the panel's left edge. Shift it right so the menu's left
        // edge lines up with the power chip and the whole menu stays inside the panel.
        double menuWidth = menu.MinWidth > 0 ? menu.MinWidth : 156; // ContextMenu MinWidth in App.xaml
        double offsetX = placement == PlacementMode.Bottom
            ? Math.Max(0, menuWidth - target.ActualWidth)
            : 0;
        ShowMenu(menu, target, placement, offsetX);
    }

    private void PowerButton_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Power button clicked");
        ShowPowerMenu(PowerButton, PlacementMode.Bottom);
    }

    private void AddPowerItem(ContextMenu menu, string header, Func<Task> action, bool danger = false)
    {
        var item = new MenuItem { Header = header };
        if (danger) item.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x7B, 0x7B));
        item.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex) { AppLog.Info($"Power action '{header}' failed: {ex.Message}"); }
        };
        menu.Items.Add(item);
    }

    private void ShowLauncherMenu(LauncherVm vm, FrameworkElement target)
    {
        var menu = CreateDarkMenu();

        var open = new MenuItem { Header = global::TouchCenter.Services.Loc.T("打开") };
        open.Click += async (_, _) =>
        {
            CloseMenus();
            await HideForActionAsync(130);
            SystemActions.LaunchLauncher(vm.Model);
        };

        var remove = new MenuItem { Header = global::TouchCenter.Services.Loc.T("从快捷启动移除") };
        remove.Click += (_, _) =>
        {
            // Keep the panel open after removing an item from the quick-launch list.
            _menuKeepOpen = true;
            RemoveLauncher(vm);
        };

        menu.Items.Add(open);
        menu.Items.Add(remove);
        ShowMenu(menu, target, PlacementMode.Top);
    }

    private void ShowLauncherMenuFromButton(Button button)
    {
        if (button.DataContext is LauncherVm vm) ShowLauncherMenu(vm, button);
    }

    private void Launcher_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button b)
        {
            e.Handled = true;
            ShowLauncherMenuFromButton(b);
        }
    }

    private void LauncherButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        if (b.Tag as string == "touch-hooked") return;
        b.Tag = "touch-hooked";
        b.PreviewTouchDown += LauncherButton_PreviewTouchDown;
        b.PreviewTouchMove += LauncherButton_PreviewTouchMove;
        b.PreviewTouchUp += LauncherButton_PreviewTouchUp;
        b.LostTouchCapture += LauncherButton_LostTouchCapture;
        b.PreviewMouseLeftButtonDown += LauncherDrag_MouseDown;
        b.PreviewMouseMove += LauncherDrag_MouseMove;
        b.PreviewMouseLeftButtonUp += LauncherDrag_MouseUp;
        b.LostMouseCapture += LauncherDrag_LostMouseCapture;
    }

    // ---- quick-launch reorder: drag an icon onto another slot and the list is reordered ----

    private void LauncherDrag_MouseDown(object? sender, MouseButtonEventArgs e)
    {
        // A finger is tracked through the touch handlers below; the mouse events WPF promotes from it
        // must not overwrite the touch drag state.
        if (_launcherDragTouch != null || e.StylusDevice != null)
        {
            e.Handled = true;
            return;
        }
        if (sender is not Button { DataContext: LauncherVm vm } b) return;
        CancelTouchHold();
        BeginLauncherPress(b, vm, null, true, e.GetPosition(RootCard), e.GetPosition(b));
        // Not handled: ButtonBase still sees the press, so a short click keeps working.
    }

    private void BeginLauncherPress(Button b, LauncherVm vm, TouchDevice? touch, bool mouse, Point start, Point grab)
    {
        _launcherHoldTimer.Stop();
        _launcherDragButton = b;
        _launcherDragVm = vm;
        _launcherDragTouch = touch;
        _launcherDragMouse = mouse;
        _launcherDragActive = false;
        _launcherDragArmed = false;
        _launcherDragScrolling = false;
        _launcherDragScrollOffset = 0;
        _launcherDragTarget = -1;
        _launcherDragStart = start;
        _launcherDragGrab = grab;
        _launcherDragLast = start;
        _launcherHoldTimer.Start();
        AppLog.Info($"Launcher press: {(mouse ? "mouse" : "touch")}");
    }

    private void LauncherDrag_MouseMove(object? sender, MouseEventArgs e)
    {
        if (!_launcherDragMouse || _launcherDragButton == null || !ReferenceEquals(sender, _launcherDragButton)) return;
        var p = e.GetPosition(RootCard);
        _launcherDragLast = p;
        if (_launcherDragArmed)
        {
            if (!_launcherDragActive)
            {
                if ((p - _launcherDragStart).Length < 4) { e.Handled = true; return; }
                BeginLauncherDrag(p);
            }
            MoveLauncherGhost(p);
            e.Handled = true;
            return;
        }
        if ((p - _launcherDragStart).Length > 14)
        {
            // Moved before the hold completed: not a reorder, and not a click either.
            ResetLauncherDrag(false);
            _suppressLauncherClickUntil = DateTime.UtcNow.AddMilliseconds(900);
        }
    }

    private void LauncherDrag_MouseUp(object? sender, MouseButtonEventArgs e)
    {
        if (!_launcherDragMouse || !ReferenceEquals(sender, _launcherDragButton)) return;
        _launcherHoldTimer.Stop();
        if (_launcherDragActive)
        {
            EndLauncherDrag(e.GetPosition(RootCard));
            e.Handled = true; // the button must not also fire Click on the drop
            return;
        }
        if (_launcherDragArmed)
        {
            ShowLauncherMenuAfterLongPress();
            e.Handled = true;
            return;
        }
        // A plain click: drop the candidate state without touching the button's mouse capture, or
        // ButtonBase would cancel its press and never raise Click.
        ResetLauncherDrag(false);
    }

    private void LauncherDrag_LostMouseCapture(object? sender, MouseEventArgs e)
    {
        if (_launcherDragMouse) ResetLauncherDrag();
    }

    private void BeginLauncherDrag(Point pointer)
    {
        if (_launcherDragButton == null || _launcherDragVm == null) return;
        if (_launcherDragActive) return;
        _launcherDragActive = true;
        if (_launcherDragMouse) { try { _launcherDragButton.CaptureMouse(); } catch { } }
        _launcherDragButton.Opacity = 0.35;
        _launcherGhost = BuildLauncherGhost(_launcherDragVm, _launcherDragButton.ActualWidth, _launcherDragButton.ActualHeight);
        Panel.SetZIndex(_launcherGhost, 41);
        (RootCard.Child as Grid)?.Children.Add(_launcherGhost);
        MoveLauncherGhost(pointer);
    }

    private static Border BuildLauncherGhost(LauncherVm vm, double width, double height)
    {
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var iconRow = new Grid { Width = 34, Height = 27, HorizontalAlignment = HorizontalAlignment.Center };
        if (vm.Icon != null)
        {
            iconRow.Children.Add(new Image
            {
                Source = vm.Icon,
                Width = 27,
                Height = 27,
                Stretch = Stretch.Uniform
            });
        }
        else
        {
            iconRow.Children.Add(new TextBlock
            {
                Text = vm.Glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 20,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        content.Children.Add(iconRow);
        content.Children.Add(new TextBlock
        {
            Text = vm.Name,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 10.5,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 54,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0)
        });
        return new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x1A, 0x1A, 0x1A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Opacity = 0.94,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = content
        };
    }

    private void MoveLauncherGhost(Point pointer)
    {
        if (_launcherGhost != null)
            _launcherGhost.RenderTransform = new TranslateTransform(pointer.X - _launcherDragGrab.X, pointer.Y - _launcherDragGrab.Y);
        UpdateLauncherDropTarget(pointer);
    }

    private void UpdateLauncherDropTarget(Point pointer)
    {
        int target = -1;
        Button? hit = null;
        var buttons = LauncherButtonsInOrder();
        for (int i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            if (ReferenceEquals(b, _launcherDragButton) || b.Visibility != Visibility.Visible) continue;
            if (IsOver(b, pointer))
            {
                target = i;
                hit = b;
                break;
            }
        }
        if (target == _launcherDragTarget && (_launcherSlot != null || target < 0)) return;
        _launcherDragTarget = target;
        var grid = RootCard.Child as Grid;
        if (_launcherSlot != null)
        {
            grid?.Children.Remove(_launcherSlot);
            _launcherSlot = null;
        }
        if (hit == null || grid == null) return;
        var origin = hit.TranslatePoint(new Point(0, 0), RootCard);
        var baseOrigin = grid.TranslatePoint(new Point(0, 0), RootCard);
        _launcherSlot = new Border
        {
            Width = hit.ActualWidth,
            Height = hit.ActualHeight,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(origin.X - baseOrigin.X, origin.Y - baseOrigin.Y)
        };
        Panel.SetZIndex(_launcherSlot, 40);
        grid.Children.Add(_launcherSlot);
    }

    private List<Button> LauncherButtonsInOrder()
    {
        var list = new List<Button>();
        foreach (var item in LaunchersList.Items)
        {
            var container = LaunchersList.ItemContainerGenerator.ContainerFromItem(item) as DependencyObject;
            var button = container == null ? null : FindButton(container);
            if (button != null) list.Add(button);
        }
        return list;
    }

    private static Button? FindButton(DependencyObject root)
    {
        if (root is Button b) return b;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var nested = FindButton(VisualTreeHelper.GetChild(root, i));
            if (nested != null) return nested;
        }
        return null;
    }

    private void EndLauncherDrag(Point pointer)
    {
        var dragged = _launcherDragButton;
        var vm = _launcherDragVm;
        int target = _launcherDragTarget;
        ResetLauncherDrag();
        _suppressLauncherClickUntil = DateTime.UtcNow.AddMilliseconds(900);
        if (dragged == null || vm == null || target < 0) return;

        var list = SettingsStore.Current.Launchers;
        int from = list.IndexOf(vm.Model);
        if (from < 0 || target == from) return;
        if (target >= list.Count) target = list.Count - 1;
        list.RemoveAt(from);
        list.Insert(target, vm.Model);
        SettingsStore.Save();
        ReloadLaunchers();
        AppLog.Info($"Launcher reordered: {vm.Model.Target} {from} -> {target}");
    }

    private void ResetLauncherDrag(bool releaseCapture = true)
    {
        _launcherHoldTimer.Stop();
        if (!_launcherDragMouse && !ReferenceEquals(_launcherDragButton, null)) RestorePanningAfterSlider();
        var grid = RootCard.Child as Grid;
        if (_launcherGhost != null)
        {
            grid?.Children.Remove(_launcherGhost);
            _launcherGhost = null;
        }
        if (_launcherSlot != null)
        {
            grid?.Children.Remove(_launcherSlot);
            _launcherSlot = null;
        }
        var button = _launcherDragButton;
        var touch = _launcherDragTouch;
        _launcherDragButton = null;
        _launcherDragVm = null;
        _launcherDragTouch = null;
        _launcherDragMouse = false;
        _launcherDragActive = false;
        _launcherDragArmed = false;
        _launcherDragScrolling = false;
        _launcherDragTarget = -1;
        if (button != null)
        {
            button.Opacity = 1;
            if (releaseCapture)
            {
                try { button.ReleaseMouseCapture(); } catch { }
                if (touch != null) { try { button.ReleaseTouchCapture(touch); } catch { } }
            }
        }
    }

    private void LauncherButton_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not Button { DataContext: LauncherVm vm } b) return;
        // Same gesture as the mouse: hold still for 0.6 s to arm the reorder. Capturing the touch here
        // keeps move/up events coming even when the finger leaves the icon, so the hold is not lost.
        CancelTouchHold();
        BeginLauncherPress(b, vm, e.TouchDevice, false, e.GetTouchPoint(RootCard).Position, e.GetTouchPoint(b).Position);
        ResetPanelTouch(); // a panel scroll must not keep running under a launcher press
        try { b.CaptureTouch(e.TouchDevice); } catch { }
        e.Handled = true; // ButtonBase must not turn this into a tap; taps are raised in TouchUp
    }

    private void LauncherHoldTimer_Tick(object? sender, EventArgs e)
    {
        _launcherHoldTimer.Stop();
        var button = _launcherDragButton;
        if (button == null || !_isShown) return;
        if (button.DataContext is not LauncherVm) return;
        // Still pressed after 0.6 s: arm the drag. From here on every move moves the icon, not the panel.
        _launcherDragArmed = true;
        if (_launcherDragTouch != null)
        {
            PausePanningForSlider();
            try { button.CaptureTouch(_launcherDragTouch); } catch { }
        }
        else if (_launcherDragMouse)
        {
            try { button.CaptureMouse(); } catch { }
        }
        _suppressLauncherClickUntil = DateTime.UtcNow.AddMilliseconds(1500);
        button.Opacity = 0.6;
        AppLog.Info($"Launcher long-press: drag armed ({(_launcherDragMouse ? "mouse" : "touch")})");
    }

    private void LauncherButton_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (sender is not Button b) return;
        if (_launcherDragTouch == null || !ReferenceEquals(e.TouchDevice, _launcherDragTouch)) return;
        var p = e.GetTouchPoint(RootCard).Position;
        _launcherDragLast = p;

        if (!_launcherDragArmed)
        {
            // Before the hold completes, movement scrolls the panel. Once it clearly does, stop the
            // hold timer; a short tap still stays a tap.
            if (_launcherDragScrolling)
            {
                MainScrollViewer.ScrollToVerticalOffset(_launcherDragScrollOffset + (_launcherDragStart.Y - p.Y));
                e.Handled = true;
                return;
            }
            if ((p - _launcherDragStart).Length > 12)
            {
                _launcherHoldTimer.Stop();
                _launcherDragScrolling = true;
                _launcherDragScrollOffset = MainScrollViewer.VerticalOffset;
                AppLog.Info("Launcher press: scroll, not a reorder");
            }
            e.Handled = true;
            return;
        }

        if (!_launcherDragActive)
        {
            if ((p - _launcherDragStart).Length < 4) { e.Handled = true; return; }
            BeginLauncherDrag(p);
        }
        MoveLauncherGhost(p);
        e.Handled = true; // armed: keep the scroll viewer from stealing the gesture
    }

    private void LauncherButton_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (_launcherDragTouch == null || !ReferenceEquals(e.TouchDevice, _launcherDragTouch))
        {
            if (ReferenceEquals(sender, _holdButton)) CancelTouchHold();
            return;
        }
        _launcherHoldTimer.Stop();
        var p = e.GetTouchPoint(RootCard).Position;
        if (_launcherDragActive)
        {
            EndLauncherDrag(p);
            e.Handled = true;
            return;
        }
        if (_launcherDragArmed)
        {
            ShowLauncherMenuAfterLongPress();
            e.Handled = true;
            return;
        }
        bool scrolled = _launcherDragScrolling;
        var button = _launcherDragButton;
        var start = _launcherDragStart;
        ResetLauncherDrag();
        e.Handled = true;
        if (scrolled || button == null || (p - start).Length > 12) return;
        if (DateTime.UtcNow < _suppressLauncherClickUntil)
        {
            _suppressLauncherClickUntil = DateTime.MinValue;
            return;
        }
        AppLog.Info("Launcher tap by touch");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private void ShowLauncherMenuAfterLongPress()
    {
        // Long-pressed but never moved. Opening the menu after the release event avoids the same
        // finger release immediately closing it again.
        var button = _launcherDragButton;
        ResetLauncherDrag();
        _suppressLauncherClickUntil = DateTime.UtcNow.AddMilliseconds(1200);
        if (button == null) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isShown) return;
            AppLog.Info("Launcher long-press menu (no drag)");
            ShowLauncherMenuFromButton(button);
        }), DispatcherPriority.Background);
    }

    private void LauncherButton_LostTouchCapture(object? sender, TouchEventArgs e)
    {
        if (_launcherDragTouch == null || !ReferenceEquals(e.TouchDevice, _launcherDragTouch)) return;
        if (_launcherDragActive) EndLauncherDrag(_launcherDragLast);
        else ResetLauncherDrag();
    }

    private void HoldTimer_Tick(object? sender, EventArgs e)
    {
        _holdTimer.Stop();
        var button = _holdButton;
        var touch = _holdTouch;
        _holdButton = null;
        _holdTouch = null;
        if (button == null || !_isShown) return;

        // The finger is still down: the release will raise a normal Click, which must be ignored.
        _suppressLauncherClickUntil = DateTime.UtcNow.AddMilliseconds(900);
        _suppressTileClickUntil = DateTime.UtcNow.AddMilliseconds(900);
        try { if (touch != null) button.ReleaseTouchCapture(touch); } catch { }
        if (_actionTiles.Contains(button) || _toggleTiles.Contains(button))
        {
            AppLog.Info("Tile long-press menu: " + button.Name);
            ShowTileRemoveMenu(button);
            return;
        }
        AppLog.Info("Launcher long-press menu");
        ShowLauncherMenuFromButton(button);
    }

    private void CancelTouchHold()
    {
        _holdTimer.Stop();
        _holdButton = null;
        _holdTouch = null;
    }

    // ------------------------------------------------------------------ clock

    private void UpdateClock()
    {
        var now = DateTime.Now;
        TimeText.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        string weekday = now.DayOfWeek switch
        {
            DayOfWeek.Monday => global::TouchCenter.Services.Loc.T("星期一"),
            DayOfWeek.Tuesday => global::TouchCenter.Services.Loc.T("星期二"),
            DayOfWeek.Wednesday => global::TouchCenter.Services.Loc.T("星期三"),
            DayOfWeek.Thursday => global::TouchCenter.Services.Loc.T("星期四"),
            DayOfWeek.Friday => global::TouchCenter.Services.Loc.T("星期五"),
            DayOfWeek.Saturday => global::TouchCenter.Services.Loc.T("星期六"),
            _ => global::TouchCenter.Services.Loc.T("星期日")
        };
        DateText.Text = global::TouchCenter.Services.Loc.F("{0}年 {1}月 {2}日 {3}",now.Year,now.Month,now.Day,weekday);
        UpdateBattery();
    }

    // ------------------------------------------------------------------ battery

    private const double BatteryTrackWidth = 18.0; // matches BatteryTrack.Width in MainWindow.xaml
    private static readonly SolidColorBrush BatteryNormalBrush = FrozenBrush(0xF2, 0xF2, 0xF2);
    private static readonly SolidColorBrush BatteryChargingBrush = FrozenBrush(0x7B, 0xE3, 0x8B);
    private static readonly SolidColorBrush BatteryLowBrush = FrozenBrush(0xFF, 0x7A, 0x6B);

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Battery level under the clock: a small drawn battery plus the percentage, refreshed with the clock.
    /// Hidden on machines without a battery (desktop PCs). Charging is green and says so; 20% or less is red.
    /// </summary>
    private void UpdateBattery()
    {
        try
        {
            if (!NativeMethods.GetSystemPowerStatus(out var status))
            {
                BatteryRow.Visibility = Visibility.Collapsed;
                return;
            }
            bool noBattery = (status.BatteryFlag & 128) != 0; // BATTERY_FLAG_NO_BATTERY
            int percent = status.BatteryLifePercent;
            if (noBattery || percent > 100)
            {
                BatteryRow.Visibility = Visibility.Collapsed;
                return;
            }
            bool charging = (status.BatteryFlag & 8) != 0; // BATTERY_FLAG_CHARGING
            bool acOnline = status.ACLineStatus == 1;
            SolidColorBrush brush = charging ? BatteryChargingBrush : percent <= 20 ? BatteryLowBrush : BatteryNormalBrush;
            BatteryRow.Visibility = Visibility.Visible;
            BatteryFill.Width = Math.Max(1.0, BatteryTrackWidth * percent / 100.0);
            BatteryFill.Background = brush;
            BatteryText.Foreground = brush;
            BatteryText.Text = charging ? global::TouchCenter.Services.Loc.F("{0}% 充电中",percent) : acOnline && percent >= 100 ? global::TouchCenter.Services.Loc.F("{0}% 已充满",percent) : $"{percent}%";
        }
        catch
        {
            BatteryRow.Visibility = Visibility.Collapsed;
        }
    }

    // ------------------------------------------------------------------ volume / brightness / network

    private async Task RefreshSystemStateAsync()
    {
        if (_refreshBusy) return;
        _refreshBusy = true;
        try
        {
            SyncAudioState();
            var brightnessTask = RefreshBrightnessInternalAsync();
            var networkTask = RefreshNetworkAsync();
            await Task.WhenAll(brightnessTask, networkTask);
        }
        catch (Exception ex)
        {
            AppLog.Info("RefreshSystemState failed: " + ex.Message);
        }
        finally
        {
            _refreshBusy = false;
        }
    }

    private static readonly SolidColorBrush VolumeGlyphNormalBrush = FrozenBrush(0xF2, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush VolumeGlyphMutedBrush = FrozenBrush(0xFD, 0xFF, 0x8A, 0x5C);

    private void SyncAudioState()
    {
        try
        {
            if (_audio.TryGet(out float volume, out bool muted))
            {
                _audioAvailable = true;
                VolumeSlider.IsEnabled = true;
                VolumeGlyphButton.IsEnabled = true;
                _muted = muted;

                if (_pendingVolume < 0 && DateTime.UtcNow >= _volumeHoldUntil)
                {
                    int v = (int)Math.Round(Math.Clamp(volume, 0f, 1f) * 100f);
                    _volumeSyncing = true;
                    VolumeSlider.Value = v;
                    _volumeSyncing = false;
                }
                UpdateVolumeUi();
            }
            else
            {
                _audioAvailable = false;
                VolumeSlider.IsEnabled = false;
                VolumeGlyphButton.IsEnabled = false;
                VolumeValueText.Text = "--";
                VolumeGlyphText.Text = GlyphVolume;
                VolumeGlyphText.Foreground = VolumeGlyphNormalBrush;
                VolumeGlyphButton.Tag = "off";
                VolumeGlyphButton.ToolTip = global::TouchCenter.Services.Loc.T("没有可用的音频输出设备");
                UpdateMixerMasterRow();
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("SyncAudioState failed: " + ex.Message);
        }
        SyncMicState();
    }

    private void UpdateVolumeUi()
    {
        VolumeGlyphText.Text = _muted ? GlyphMute : GlyphVolume;
        VolumeGlyphText.Foreground = _muted ? VolumeGlyphMutedBrush : VolumeGlyphNormalBrush;
        VolumeGlyphButton.Tag = _muted ? "on" : "off";
        VolumeGlyphButton.ToolTip = _muted ? global::TouchCenter.Services.Loc.T("已静音，点击取消静音") : global::TouchCenter.Services.Loc.T("静音");
        VolumeValueText.Text = _muted
            ? global::TouchCenter.Services.Loc.T("静音")
            : ((int)Math.Round(VolumeSlider.Value)).ToString(CultureInfo.InvariantCulture);
        UpdateMixerMasterRow();
    }

    /// <summary>Speaker icon on the volume row: toggles mute / unmute.</summary>
    private void VolumeGlyph_Click(object sender, RoutedEventArgs e) => ToggleMute();

    /// <summary>Chevron on the volume row: opens / closes the volume mixer (master + per-app sliders).</summary>
    private void VolumeDevices_Click(object sender, RoutedEventArgs e)
    {
        if (_chooserMode == ChooserMixer && ChooserDrawer.Visibility == Visibility.Visible)
        {
            CloseChooser();
            MaybeScheduleAutoHide();
        }
        else
        {
            OpenChooser(ChooserMixer);
        }
    }

    /// <summary>Microphone icon at the right end of the volume row: toggles microphone mute.</summary>
    private void MicMuteRow_Click(object sender, RoutedEventArgs e) => ToggleMicMute();

    /// <summary>Reads the mute state of the default recording device; updates the mic button on the volume row.</summary>
    private void SyncMicState()
    {
        try
        {
            if (_audio.TryGetMicMuted(out bool micMuted))
            {
                _micAvailable = true;
                _micMuted = micMuted;
            }
            else
            {
                _micAvailable = false;
                _micMuted = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("SyncMicState failed: " + ex.Message);
            _micAvailable = false;
            _micMuted = false;
        }
        UpdateMicTileUi();
    }

    private void UpdateMicTileUi()
    {
        // The 🎤/🔊 tile is for device switching only, so the mic mute lives on the volume row.
        if (MicMuteRowButton == null) return;
        MicMuteRowButton.IsEnabled = _micAvailable;
        MicMuteRowGlyph.Text = _micMuted ? GlyphMicMuted : GlyphMic;
        MicMuteRowGlyph.Foreground = _micMuted ? VolumeGlyphMutedBrush : VolumeGlyphNormalBrush;
        MicMuteRowButton.ToolTip = !_micAvailable
            ? global::TouchCenter.Services.Loc.T("没有可用的麦克风输入设备")
            : (_micMuted ? global::TouchCenter.Services.Loc.T("麦克风已静音，点击取消静音") : global::TouchCenter.Services.Loc.T("点击静音麦克风"));
    }

    private void ToggleMicMute()
    {
        if (!_micAvailable)
        {
            SyncMicState();
            if (!_micAvailable)
            {
                ShowToast(global::TouchCenter.Services.Loc.T("没有可用的麦克风"));
                return;
            }
        }
        try
        {
            bool target = !_micMuted;
            if (_audio.TrySetMicMuted(target))
            {
                _micMuted = target;
                UpdateMicTileUi();
                AppLog.Info("Mic mute=" + target);
            }
            else
            {
                AppLog.Info("ToggleMicMute failed");
                SyncMicState();
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("ToggleMicMute failed: " + ex.Message);
            SyncMicState();
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_volumeSyncing || VolumeValueText == null) return;
        int val = (int)Math.Round(e.NewValue);
        VolumeValueText.Text = val.ToString(CultureInfo.InvariantCulture);
        if (!_audioAvailable) return;

        _pendingVolume = (float)(Math.Clamp(val, 0, 100) / 100.0);
        _volumeHoldUntil = DateTime.UtcNow.AddMilliseconds(1000);
        _volumeDebounce.Stop(); // no "apply after release": the volume follows the finger live
        PumpVolume();
    }

    private bool _volumePumping;

    /// <summary>
    /// Applies the newest pending volume right away (and again whenever a newer one arrives while a write is
    /// in flight), so dragging the slider changes the sound continuously instead of only on release.
    /// </summary>
    private async void PumpVolume()
    {
        if (_volumePumping) return;
        _volumePumping = true;
        try
        {
            while (_pendingVolume >= 0f && _audioAvailable)
            {
                float volume = _pendingVolume;
                _pendingVolume = -1f;
                bool ok = await Task.Run(() =>
                {
                    if (_muted) { _audio.TrySetMute(false); _muted = false; }
                    return _audio.TrySetVolume(volume);
                });
                if (!ok)
                {
                    AppLog.Info($"Volume write failed (requested {volume:0.00})");
                    break;
                }
                _volumeHoldUntil = DateTime.UtcNow.AddMilliseconds(800);
                await Dispatcher.InvokeAsync(() => UpdateVolumeUi(), DispatcherPriority.Background);
                await Task.Delay(25); // light throttle so the endpoint is not flooded while dragging
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Volume apply failed: " + ex.Message);
        }
        finally
        {
            _volumePumping = false;
        }
    }

    private void ToggleMute()
    {
        if (!_audioAvailable) return;
        try
        {
            bool target = !_muted;
            if (_audio.TrySetMute(target))
            {
                _muted = target;
                _volumeHoldUntil = DateTime.UtcNow.AddMilliseconds(900);
                UpdateVolumeUi();
            }
            else
            {
                AppLog.Info("ToggleMute failed");
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("ToggleMute failed: " + ex.Message);
        }
    }

    private async Task RefreshBrightnessInternalAsync()
    {
        if (_brightnessBusy || DateTime.UtcNow < _brightnessHoldUntil) return;
        _brightnessBusy = true;
        try
        {
            var (ok, value) = await Task.Run(() =>
            {
                bool success = BrightnessService.TryGet(out int v);
                return (success, v);
            });

            if (DateTime.UtcNow < _brightnessHoldUntil) return;

            if (ok)
            {
                _brightnessAvailable = true;
                BrightnessSlider.IsEnabled = true;
                int b = Math.Clamp(value, 0, 100);
                _brightnessSyncing = true;
                BrightnessSlider.Value = b;
                _brightnessSyncing = false;
                BrightnessValueText.Text = b.ToString(CultureInfo.InvariantCulture);
            }
            else if (!_brightnessAvailable)
            {
                BrightnessSlider.IsEnabled = false;
                BrightnessValueText.Text = "--";
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("RefreshBrightness failed: " + ex.Message);
        }
        finally
        {
            _brightnessBusy = false;
        }
    }

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_brightnessSyncing || BrightnessValueText == null) return;
        int val = (int)Math.Round(e.NewValue);
        BrightnessValueText.Text = val.ToString(CultureInfo.InvariantCulture);
        if (!_brightnessAvailable) return;

        _pendingBrightness = Math.Clamp(val, 0, 100);
        _brightnessHoldUntil = DateTime.UtcNow.AddMilliseconds(1300);
        _brightnessDebounce.Stop(); // no "apply after release": the brightness follows the finger live
        PumpBrightness();
    }

    private bool _brightnessPumping;

    /// <summary>Applies the newest pending brightness right away (WMI), repeating while newer values arrive.</summary>
    private async void PumpBrightness()
    {
        if (_brightnessPumping) return;
        _brightnessPumping = true;
        try
        {
            while (_pendingBrightness >= 0 && _brightnessAvailable)
            {
                int value = _pendingBrightness;
                _pendingBrightness = -1;
                bool ok = await Task.Run(() => BrightnessService.TrySet(value));
                if (!ok)
                {
                    AppLog.Info($"Brightness write failed (requested {value})");
                    await Dispatcher.InvokeAsync(() =>
                    {
                        BrightnessValueText.Text = "--";
                        BrightnessSlider.ToolTip = global::TouchCenter.Services.Loc.T("此设备不允许通过 WMI 调节亮度（可在 Windows 设置或显示器按键中调节）");
                    });
                    break;
                }
                _brightnessHoldUntil = DateTime.UtcNow.AddMilliseconds(800);
                await Task.Delay(25); // light throttle so WMI is not flooded while dragging
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Brightness apply failed: " + ex.Message);
        }
        finally
        {
            _brightnessPumping = false;
        }
    }
    // ------------------------------------------------------------------ panel touch gestures

    /// <summary>
    /// Touch observation on the outer ScrollViewer. The scrolling itself is WPF's own panning
    /// (PanningMode=VerticalOnly in the XAML), which follows the finger 1:1 and flings on release;
    /// these handlers only watch the gesture: a swipe up that starts at the very end of the content
    /// still closes the panel, and slow frames during the move land in the log. Nested lists, text
    /// inputs and quick-launch icons keep their own gestures and are skipped here; a slider that is
    /// being dragged leaves through its own handlers (see the slider section below).
    /// </summary>
    private void MainScrollViewer_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        // Self-heal: a slider drag pauses panning; a leftover pause must never leave the panel
        // without panning for the next gesture.
        if (MainScrollViewer.PanningMode != PanningMode.VerticalOnly)
        {
            _mainScrollPanPaused = false;
            MainScrollViewer.PanningMode = PanningMode.VerticalOnly;
        }
        DependencyObject? src = e.OriginalSource as DependencyObject;
        if (IsInsideNestedScrollOrInput(src) || IsInsideLauncher(src)) return;
        if (_panTouch != null) return;
        _panTouch = e.TouchDevice;
        _panStart = e.GetTouchPoint(MainScrollViewer).Position;
        _panStartOffset = MainScrollViewer.VerticalOffset;
        double max = Math.Max(0, MainScrollViewer.ScrollableHeight);
        _panAtEnd = max <= 1 || _panStartOffset >= max - 1;
        _panMoves = 0;
        _panFirstTick = Environment.TickCount64;
        NoteScrollActivity();
    }

    private void MainScrollViewer_PreviewTouchMove(object sender, TouchEventArgs e)
    {
        if (_panTouch == null || !ReferenceEquals(e.TouchDevice, _panTouch)) return;
        _panMoves++; // observation only: WPF panning owns the scroll, this handler never eats the event
        NoteScrollActivity();
    }

    private void MainScrollViewer_PreviewTouchUp(object sender, TouchEventArgs e)
    {
        if (_panTouch == null || !ReferenceEquals(e.TouchDevice, _panTouch)) return;
        _panTouch = null;
        long span = Environment.TickCount64 - _panFirstTick;
        double dy = e.GetTouchPoint(MainScrollViewer).Position.Y - _panStart.Y;
        string rate = span > 30 ? (_panMoves * 1000.0 / span).ToString("0") : "0";
        AppLog.Info($"Panel touch: dy={dy:0} moves={_panMoves}/{span}ms (~{rate}/s) " +
                    $"scroll {_panStartOffset:0}->{MainScrollViewer.VerticalOffset:0} " +
                    $"of {Math.Max(0, MainScrollViewer.ScrollableHeight):0} " +
                    $"(extent {MainScrollViewer.ExtentHeight:0} viewport {MainScrollViewer.ViewportHeight:0}) endAtDown={_panAtEnd}");
        // A slider candidate whose finger the pan took over must not stay stuck for the next gesture.
        if (_sliderPending != null)
            Dispatcher.BeginInvoke(new Action(ClearSliderPending), DispatcherPriority.Background);
        if (_panAtEnd && dy <= -PanCollapseOvershootDip)
        {
            // Nothing above left to show: the swipe becomes "close the panel".
            AppLog.Info("Panel: swipe up inside panel (content at end)");
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isShown) HidePanel("swipe up");
            }), DispatcherPriority.Normal);
        }
    }

    private void MainScrollViewer_LostTouchCapture(object sender, TouchEventArgs e)
    {
        if (_panTouch == null || !ReferenceEquals(e.TouchDevice, _panTouch)) return;
        _panTouch = null;
    }

    private void MainScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) < 0.1) return;
        if (_panTouch != null)
        {
            ClearSliderPending();                         // the panel owns this touch now, not a slider
            CancelTouchHold();                            // no tile long-press menu in the middle of a scroll
            if (_tileDragButton != null) ResetTileDrag(); // the tile press became this scroll, not a drag
        }
        NoteScrollActivity();
    }

    /// <summary>Forget the finger being tracked (panel hide, launcher press, ...).</summary>
    private void ResetPanelTouch()
    {
        _panTouch = null;
        ClearSliderPending();
        _frameWatchIdle.Stop();
        StopFrameWatch();
    }

    /// <summary>True when the touch started on a quick-launch icon (that icon has its own press gesture).</summary>
    private bool IsInsideLauncher(DependencyObject? source)
    {
        int guard = 0;
        while (source != null && guard++ < 96)
        {
            if (ReferenceEquals(source, MainScrollViewer)) return false;
            if (source is FrameworkElement fe && fe.DataContext is LauncherVm) return true;
            source = GetParentSafe(source);
        }
        return false;
    }

    /// <summary>True when the touch started inside a nested list or text input (those keep their own gestures).</summary>
    private bool IsInsideNestedScrollOrInput(DependencyObject? source)
    {
        int guard = 0;
        while (source != null && guard++ < 96)
        {
            if (ReferenceEquals(source, MainScrollViewer)) return false;
            if (source is ScrollViewer || source is TextBoxBase || source is PasswordBox) return true;
            source = GetParentSafe(source);
        }
        return false;
    }

    private static DependencyObject? GetParentSafe(DependencyObject? d)
    {
        if (d == null) return null;
        try
        {
            if (d is Visual || d is System.Windows.Media.Media3D.Visual3D) return VisualTreeHelper.GetParent(d);
            return LogicalTreeHelper.GetParent(d);
        }
        catch
        {
            return null;
        }
    }

    private void PausePanningForSlider()
    {
        // While a finger is on a slider that slider is the gesture: switch panning off on both
        // scroll viewers (they go back on when the finger lifts) so the panel does not scroll under
        // the slider thumb.
        if (MainScrollViewer != null && MainScrollViewer.PanningMode != PanningMode.None)
        {
            MainScrollViewer.PanningMode = PanningMode.None;
            _mainScrollPanPaused = true;
        }
        if (MixerListScroll != null && MixerListScroll.PanningMode != PanningMode.None)
        {
            MixerListScroll.PanningMode = PanningMode.None;
            _mixerScrollPanPaused = true;
        }
    }

    private void RestorePanningAfterSlider()
    {
        if (_mainScrollPanPaused)
        {
            if (MainScrollViewer != null) MainScrollViewer.PanningMode = PanningMode.VerticalOnly;
            _mainScrollPanPaused = false;
        }
        if (_mixerScrollPanPaused)
        {
            if (MixerListScroll != null) MixerListScroll.PanningMode = PanningMode.VerticalOnly;
            _mixerScrollPanPaused = false;
        }
    }


    // ------------------------------------------------------------------ touch dragging for sliders

    private const double SliderThumbGrabDip = 16; // touching this close to the thumb grabs it at once
    private const double SliderAimDip = 5;        // sideways travel that settles "this is a slider drag"

    private void AttachSliderTouchDrag(Slider slider)
    {
        slider.PreviewTouchDown += Slider_PreviewTouchDown;
        slider.PreviewTouchMove += Slider_PreviewTouchMove;
        slider.PreviewTouchUp += Slider_PreviewTouchUp;
        slider.LostTouchCapture += Slider_LostTouchCapture;
        slider.PreviewMouseLeftButtonDown += Slider_PreviewMouseLeftButtonDown;
    }

    /// <summary>
    /// WPF promotes a touch to a mouse press before the touch handlers run, and a Slider snaps its
    /// thumb to a mouse-down position. Swallow that promoted press so simply touching the volume /
    /// brightness row can never change the value; real mouse input is left alone.
    /// </summary>
    private void Slider_PreviewMouseLeftButtonDown(object? sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice == null) return;
        e.Handled = true;
    }

    /// <summary>
    /// A finger on a slider is only a candidate for the first few DIP. Grabbing the thumb (or moving
    /// clearly sideways) makes it a slider drag; a mostly vertical move belongs to the panel (scroll,
    /// or the swipe up that closes it). Nothing is captured and no value changes until the axis is
    /// settled, so a finger brushing the volume row changes nothing and pulling the panel up from
    /// there still works.
    /// </summary>
    private void Slider_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled) return;
        if (_dragSlider != null && !ReferenceEquals(_dragTouch, e.TouchDevice)) CancelSliderDrag(); // stale gesture
        if (_sliderPending != null && !ReferenceEquals(_sliderPendingTouch, e.TouchDevice)) ClearSliderPending();
        if (_dragSlider != null || _sliderPending != null) return; // one slider gesture at a time
        var p = e.GetTouchPoint(slider).Position;
        _sliderPending = slider;
        _sliderPendingTouch = e.TouchDevice;
        _sliderPendingStart = p;
        _sliderPendingValue = slider.Value;
        // A finger on the thumb grabbed it on purpose: follow it at once, so a one-step change
        // (barely 2-3 DIP of travel) is never swallowed by a start threshold.
        if (IsOnSliderThumb(slider, p.X)) BeginSliderDrag(slider, e.TouchDevice);
        // Deliberately not handled: a vertical move must still reach the panel.
    }

    private void Slider_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (sender is not Slider slider) return;
        if (ReferenceEquals(slider, _dragSlider))
        {
            if (!ReferenceEquals(e.TouchDevice, _dragTouch)) return;
            // Once this gesture is a slider drag it stays one until the finger lifts: only X travel
            // counts, so sliding sideways and then pulling the finger up keeps adjusting the value
            // instead of half-handing the gesture to the panel.
            ApplySliderDrag(slider, e.GetTouchPoint(slider).Position.X);
            e.Handled = true;
            return;
        }
        if (!ReferenceEquals(slider, _sliderPending) || !ReferenceEquals(e.TouchDevice, _sliderPendingTouch)) return;
        var p = e.GetTouchPoint(slider).Position;
        double dx = p.X - _sliderPendingStart.X;
        double dy = p.Y - _sliderPendingStart.Y;
        if (Math.Abs(dx) < SliderAimDip) return;       // undecided: keep hands off entirely
        if (Math.Abs(dx) <= Math.Abs(dy) * 1.3)        // mostly vertical: the panel owns this gesture now
        {
            ClearSliderPending();
            return;
        }
        // Clearly sideways: it is a slider drag after all, measured from where the finger landed so
        // the value never jumps.
        BeginSliderDrag(slider, e.TouchDevice);
        ApplySliderDrag(slider, p.X);
        e.Handled = true;
    }

    private void Slider_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (sender is not Slider slider) return;
        if (ReferenceEquals(slider, _dragSlider))
        {
            if (!ReferenceEquals(e.TouchDevice, _dragTouch)) return;
            ApplySliderDrag(slider, e.GetTouchPoint(slider).Position.X);
            EndSliderTouch(e.TouchDevice, releaseCapture: true);
            e.Handled = true;
            return;
        }
        if (!ReferenceEquals(slider, _sliderPending) || !ReferenceEquals(e.TouchDevice, _sliderPendingTouch)) return;
        var p = e.GetTouchPoint(slider).Position;
        bool tap = Math.Abs(p.X - _sliderPendingStart.X) < SliderAimDip
                && Math.Abs(p.Y - _sliderPendingStart.Y) < SliderAimDip;
        ClearSliderPending();
        if (!tap) return; // a short vertical nudge went to the panel; nothing to do here
        // A tap on the track still sets the value to where it landed, like a mouse click.
        UpdateSliderFromTouch(slider, p.X);
        e.Handled = true;
    }

    private void Slider_LostTouchCapture(object? sender, TouchEventArgs e)
    {
        if (ReferenceEquals(sender, _dragSlider) && ReferenceEquals(e.TouchDevice, _dragTouch))
            EndSliderTouch(e.TouchDevice, releaseCapture: false);
        else if (ReferenceEquals(sender, _sliderPending) && ReferenceEquals(e.TouchDevice, _sliderPendingTouch))
            ClearSliderPending();
    }

    /// <summary>Start following the finger: from now on only X travel moves the value.</summary>
    private void BeginSliderDrag(Slider slider, TouchDevice touch)
    {
        _dragSlider = slider;
        _dragTouch = touch;
        _sliderDragX = _sliderPendingStart.X;      // value changes from where the finger landed
        _sliderDragValue = _sliderPendingValue;
        PausePanningForSlider();
        try { slider.CaptureTouch(touch); } catch { }
        AppLog.Info($"Slider drag started ({SliderName(slider)})");
    }

    /// <summary>Map the finger's X offset from the press point to the slider value (relative, no jump).</summary>
    private void ApplySliderDrag(Slider slider, double x)
    {
        double usable = Math.Max(1.0, slider.ActualWidth - 14.0); // ModernSlider thumb is 14 DIP wide
        double range = slider.Maximum - slider.Minimum;
        if (usable <= 1 || range <= 0) return;
        double value = _sliderDragValue + (x - _sliderDragX) * range / usable;
        double snapped = Math.Round(Math.Clamp(value, slider.Minimum, slider.Maximum));
        if (Math.Abs(slider.Value - snapped) > 0.0001) slider.Value = snapped;
    }

    /// <summary>True when the finger is on (or right next to) the slider thumb.</summary>
    private static bool IsOnSliderThumb(Slider slider, double x)
    {
        double width = slider.ActualWidth;
        double range = slider.Maximum - slider.Minimum;
        if (width <= 1 || range <= 0) return false;
        double usable = Math.Max(1.0, width - 14.0);
        double rel = Math.Clamp((slider.Value - slider.Minimum) / range, 0.0, 1.0);
        double center = 7.0 + rel * usable;
        return Math.Abs(x - center) <= SliderThumbGrabDip;
    }

    private static string SliderName(Slider slider) => string.IsNullOrEmpty(slider.Name) ? "unnamed" : slider.Name;

    private void ClearSliderPending()
    {
        _sliderPending = null;
        _sliderPendingTouch = null;
    }

    /// <summary>Map the finger's X position on the slider track to its integer 0..100 value.</summary>
    private void UpdateSliderFromTouch(Slider slider, double x)
    {
        double width = slider.ActualWidth;
        if (width <= 1) return;
        const double thumbWidth = 14.0; // ModernSlider thumb in MainWindow.xaml
        double usable = Math.Max(1.0, width - thumbWidth);
        double rel = Math.Clamp((x - thumbWidth / 2.0) / usable, 0.0, 1.0);
        double snapped = Math.Round(slider.Minimum + (slider.Maximum - slider.Minimum) * rel);
        snapped = Math.Clamp(snapped, slider.Minimum, slider.Maximum);
        if (Math.Abs(slider.Value - snapped) > 0.0001)
        {
            slider.Value = snapped; // ValueChanged -> label + existing debounce / real hardware write
        }
        else
        {
            // Same integer value (e.g. a tap exactly on the current position): still start the debounce.
            if (ReferenceEquals(slider, VolumeSlider))
                VolumeSlider_ValueChanged(slider, new RoutedPropertyChangedEventArgs<double>(slider.Value, slider.Value));
            else if (ReferenceEquals(slider, BrightnessSlider))
                BrightnessSlider_ValueChanged(slider, new RoutedPropertyChangedEventArgs<double>(slider.Value, slider.Value));
        }
    }

    private void EndSliderTouch(TouchDevice? touch, bool releaseCapture)
    {
        Slider? slider = _dragSlider;
        TouchDevice? activeTouch = _dragTouch;
        _dragSlider = null;
        _dragTouch = null;
        if (releaseCapture && slider != null && activeTouch != null)
        {
            try { slider.ReleaseTouchCapture(activeTouch); } catch { }
        }
        ClearSliderPending();
        RestorePanningAfterSlider();
    }

    private void CancelSliderDrag()
    {
        Slider? slider = _dragSlider;
        TouchDevice? touch = _dragTouch;
        _dragSlider = null;
        _dragTouch = null;
        if (slider != null && touch != null)
        {
            try { slider.ReleaseTouchCapture(touch); } catch { }
        }
        ClearSliderPending();
        RestorePanningAfterSlider();
    }

    // ------------------------------------------------------------------ Wi-Fi / Bluetooth chooser drawer

    /// <summary>Radio switch in the chooser header: the only place that turns Wi-Fi / Bluetooth off.</summary>
    private async void ChooserPower_Click(object sender, RoutedEventArgs e)
    {
        if (_chooserMode == ChooserAudio || _chooserMode == ChooserMixer) return; // audio modes have no radio switch
        bool wifi = _chooserMode == ChooserWifi;
        var kind = wifi ? RadioKind.WiFi : RadioKind.Bluetooth;
        if (_chooserBusy) return; // one radio change at a time
        _chooserBusy = true;
        ChooserPowerToggle.IsEnabled = false;
        ChooserRefreshButton.IsEnabled = false;
        AppLog.Info($"Chooser power switched: {kind}");
        try
        {
            ToggleResult result = await NetworkStatusService.ToggleRadioAsync(kind);
            if (!result.Ok)
            {
                ShowChooserStatus(result.Message + global::TouchCenter.Services.Loc.T("，正在打开系统设置"), error: true);
                OpenChooserSettings(wifi ? "ms-settings:network-wifi" : "ms-settings:bluetooth", "ms-settings:network");
                return;
            }
            ShowChooserStatus(result.Message, error: false);
            _chooserVersion++; // list requests started before the radio change are stale
            if (wifi)
            {
                _wifiScanning = true;
                UpdateChooserChrome();
                await RefreshNetworkAsync();
                await LoadWifiNetworksAsync(scan: true, clearStatus: false);
            }
            else
            {
                _btLoading = true;
                UpdateChooserChrome();
                await RefreshNetworkAsync();
                await LoadBluetoothDevicesAsync();
            }
        }
        finally
        {
            _chooserBusy = false;
            if (ChooserPowerToggle != null) ChooserPowerToggle.IsEnabled = true;
            UpdateChooserChrome();
        }
    }

    private void OpenChooser(string mode, bool audioInput = false)
    {
        CloseMenus();
        _hideTimer.Stop(); // interacting with the drawer must never auto-hide mid-action
        // Collapse the extra tile rows so the drawer and the controls below it (volume row, quick
        // launch) stay on screen; the user can expand the grid again after closing the drawer.
        if (_gridExpanded)
        {
            _gridExpanded = false;
            AppLog.Info("Tile grid expanded=False (chooser opened)");
            ApplyGridExpansion();
        }
        // Leaving the mixer for another drawer: stop its poller and clear its rows / loading flags.
        if (_chooserMode == ChooserMixer && mode != ChooserMixer)
        {
            _mixerLoading = false;
            _mixerRefreshing = false;
            _mixerLoggedSig = "";
            _mixerSessions.Clear();
            ResetMixerMuteAll();
            ClearMixerRows();
        }
        _chooserVersion++;
        _chooserMode = mode;
        _audioInputMode = mode == ChooserAudio && audioInput;
        _pendingWifi = null;
        HideWifiPasswordUi(clearText: true);
        ClearChooserStatus();
        WifiPasswordPanel.Visibility = Visibility.Collapsed;
        ChooserDrawer.Visibility = Visibility.Visible;
        ChooserDrawer.BeginAnimation(OpacityProperty, null);
        ChooserDrawer.Opacity = 0;
        ChooserDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)));
        AppLog.Info("Chooser opened: " + mode);
        if (mode == ChooserWifi)
        {
            _wifiScanning = true;
            UpdateChooserChrome();
            RenderWifiList();
            _ = LoadWifiNetworksAsync(scan: true);
        }
        else if (mode == ChooserAudio)
        {
            _audioLoading = true;
            _audioBusy = false;
            UpdateChooserChrome();
            RenderAudioList();
            _ = LoadAudioDevicesAsync(_audioInputMode);
        }
        else if (mode == ChooserMixer)
        {
            _mixerLoading = true;
            _mixerRefreshing = false;
            _mixerSessions.Clear();
            ResetMixerMuteAll();
            UpdateMixerMuteAllButton();
            UpdateChooserChrome();
            RenderMixerList();
            // Loaded once when the mixer opens; further updates only on the manual 刷新 button.
            _ = LoadMixerSessionsAsync(showLoading: false);
        }
        else
        {
            _btLoading = true;
            UpdateChooserChrome();
            RenderBluetoothList();
            _ = LoadBluetoothDevicesAsync();
        }
    }

    private void CloseChooser()
    {
        bool wasOpen = _chooserMode != null || (ChooserDrawer != null && ChooserDrawer.Visibility == Visibility.Visible);
        _chooserMode = null;
        _audioInputMode = false;
        _chooserVersion++;
        _pendingWifi = null;
        _wifiScanning = false;
        _btLoading = false;
        _audioLoading = false;
        _audioBusy = false;
        _mixerLoading = false;
        _mixerRefreshing = false;
        _mixerLoggedSig = "";
        _mixerSessions.Clear();
        ResetMixerMuteAll();
        ClearMixerRows();
        HideWifiPasswordUi(clearText: true);
        ClearChooserStatus();
        if (ChooserDrawer != null) ChooserDrawer.Visibility = Visibility.Collapsed;
        if (ChooserBusyBar != null) ChooserBusyBar.Visibility = Visibility.Collapsed;
        if (wasOpen) AppLog.Info("Chooser closed");
    }

    private void HideWifiPasswordUi(bool clearText)
    {
        if (WifiPasswordPanel == null) return;
        WifiPasswordPanel.Visibility = Visibility.Collapsed;
        _wifiPasswordSsid = null;
        if (clearText) WifiPasswordBox.Password = string.Empty;
        WifiPasswordStatus.Visibility = Visibility.Collapsed;
        WifiPasswordStatus.Text = string.Empty;
        WifiPasswordConnectButton.IsEnabled = true;
        WifiPasswordConnectButton.Content = global::TouchCenter.Services.Loc.T("连接");
    }

    /// <summary>Header switch mirrors the real radio state while the chooser is open.</summary>
    private void UpdatePowerToggle()
    {
        if (ChooserPowerToggle == null) return;
        if (_chooserMode == ChooserAudio || _chooserMode == ChooserMixer || _chooserMode == null)
        {
            ChooserPowerToggle.Visibility = Visibility.Collapsed;
            return;
        }
        ChooserPowerToggle.Visibility = Visibility.Visible;
        bool? on = _chooserMode == ChooserBluetooth
            ? (!_btOff && (BluetoothButton.Tag as string) == "on")
            : (!_wifiOff && (WifiButton.Tag as string) == "on");
        ChooserPowerToggle.IsChecked = on == true;
        ChooserPowerToggle.ToolTip = on == true ? global::TouchCenter.Services.Loc.T("关闭此无线开关") : global::TouchCenter.Services.Loc.T("打开此无线开关");
    }

    private void UpdateChooserChrome()
    {
        UpdatePowerToggle();
        if (_chooserMode == null)
        {
            ChooserBusyBar.Visibility = Visibility.Collapsed;
            return;
        }
        bool wifi = _chooserMode == ChooserWifi;
        bool audio = _chooserMode == ChooserAudio;
        bool mixer = _chooserMode == ChooserMixer;
        bool audioInput = audio && _audioInputMode;
        WifiPanel.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
        BluetoothPanel.Visibility = (!wifi && !audio && !mixer) ? Visibility.Visible : Visibility.Collapsed;
        AudioPanel.Visibility = audio ? Visibility.Visible : Visibility.Collapsed;
        MixerPanel.Visibility = mixer ? Visibility.Visible : Visibility.Collapsed;
        ChooserHeaderGlyph.Text = mixer ? GlyphVolume : (audio ? (audioInput ? GlyphMic : GlyphSpeakers) : (wifi ? "\uE701" : "\uE702"));
        ChooserSettingsButton.ToolTip = mixer
            ? global::TouchCenter.Services.Loc.T("打开 Windows 应用音量设置")
            : (audio ? global::TouchCenter.Services.Loc.T("打开 Windows 声音设置") : global::TouchCenter.Services.Loc.T("打开 Windows 网络 / 蓝牙设置"));
        bool busy;
        if (mixer)
        {
            ChooserTitle.Text = global::TouchCenter.Services.Loc.T("音量合成器");
            int apps = _mixerSessions.Count;
            if (_mixerLoading && _mixerRows.Count == 0) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("正在读取应用音量…");
            else if (apps == 0) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("扬声器音量");
            else ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("扬声器 + {0} 个应用",apps);
            busy = _mixerLoading || _mixerRefreshing;
            ChooserRefreshButton.IsEnabled = !_mixerLoading && !_mixerRefreshing;
            if (MixerRefreshButton != null) MixerRefreshButton.IsEnabled = !_mixerLoading && !_mixerRefreshing;
            if (MixerMuteAllButton != null) MixerMuteAllButton.IsEnabled = _mixerSessions.Count > 0;
        }
        else if (audio)
        {
            List<AudioDeviceInfo> list = audioInput ? _inputDevices : _audioDevices;
            string kind = audioInput ? global::TouchCenter.Services.Loc.T("输入") : global::TouchCenter.Services.Loc.T("输出");
            ChooserTitle.Text = audioInput ? global::TouchCenter.Services.Loc.T("选择输入设备") : global::TouchCenter.Services.Loc.T("选择输出设备");
            AudioOutputTab.Tag = audioInput ? null : "accent";
            AudioInputTab.Tag = audioInput ? "accent" : null;
            AudioOutputTab.IsEnabled = !_audioBusy;
            AudioInputTab.IsEnabled = !_audioBusy;
            AudioDeviceInfo? current = list.FirstOrDefault(d => d.IsDefault);
            if (_audioLoading && list.Count == 0) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("正在读取{0}设备…",kind);
            else if (list.Count == 0) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("没有可用的{0}设备",kind);
            else if (current != null) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("当前：") + current.Name;
            else ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("找到 {0} 个{1}设备",list.Count,kind);
            busy = _audioLoading || _audioBusy;
            ChooserRefreshButton.IsEnabled = !busy;
        }
        else if (wifi)
        {
            ChooserTitle.Text = _wifiConnectingSsid != null ? global::TouchCenter.Services.Loc.T("正在连接 Wi-Fi") : global::TouchCenter.Services.Loc.T("选择 Wi-Fi");
            if (_wifiConnectingSsid != null) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("正在连接 {0}…",_wifiConnectingSsid);
            else if (_wifiScanning) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("正在扫描附近的网络…");
            else if (_wifiOff) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("Wi-Fi 已关闭");
            else if (_wifiNetworks.Count == 0) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("未发现可用网络");
            else ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("找到 {0} 个网络",_wifiNetworks.Count);
            busy = _wifiScanning || _wifiConnectingSsid != null;
            ChooserRefreshButton.IsEnabled = !busy;
        }
        else
        {
            ChooserTitle.Text = _btBusyAddress != 0 ? global::TouchCenter.Services.Loc.T("正在处理蓝牙设备") : global::TouchCenter.Services.Loc.T("选择蓝牙设备");
            if (_btBusyAddress != 0)
            {
                BluetoothDeviceInfo? d = _btDevices.FirstOrDefault(x => x.Address == _btBusyAddress);
                ChooserSubtitle.Text = d == null ? global::TouchCenter.Services.Loc.T("正在连接…") : (d.Connected ? global::TouchCenter.Services.Loc.F("正在断开 {0}…",d.Name) : global::TouchCenter.Services.Loc.F("正在连接 {0}…",d.Name));
            }
            else if (_btLoading) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("正在读取已配对设备…");
            else if (_btOff) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("蓝牙已关闭");
            else if (_btDevices.Count == 0) ChooserSubtitle.Text = global::TouchCenter.Services.Loc.T("没有已配对的设备");
            else ChooserSubtitle.Text = global::TouchCenter.Services.Loc.F("已配对 {0} 台设备",_btDevices.Count);
            busy = _btLoading || _btBusyAddress != 0;
            ChooserRefreshButton.IsEnabled = !busy;
        }
        ChooserBusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        MaybeScheduleAutoHide();
    }

    private void ShowChooserStatus(string text, bool error)
    {
        if (string.IsNullOrWhiteSpace(text)) { ClearChooserStatus(); return; }
        ChooserStatusText.Text = text;
        ChooserStatusText.Foreground = new SolidColorBrush(error ? Color.FromRgb(0xFF, 0xC2, 0x7A) : Color.FromRgb(0xC8, 0xF2, 0xDD));
        ChooserStatusBorder.Visibility = Visibility.Visible;
    }

    private void ClearChooserStatus()
    {
        if (ChooserStatusBorder == null) return;
        ChooserStatusBorder.Visibility = Visibility.Collapsed;
        ChooserStatusText.Text = string.Empty;
    }

    /// <summary>Called whenever work that kept the panel open finishes; hides it if it is no longer active.</summary>
    private void MaybeScheduleAutoHide()
    {
        if (!_isShown || IsActive || _menuOpen || AutoHideSuppressed) return;
        ScheduleAutoHide();
    }

    private async void ChooserRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_chooserMode == ChooserWifi)
        {
            if (_wifiConnectingSsid != null) return;
            await LoadWifiNetworksAsync(scan: true);
        }
        else if (_chooserMode == ChooserBluetooth)
        {
            if (_btBusyAddress != 0) return;
            await LoadBluetoothDevicesAsync();
        }
        else if (_chooserMode == ChooserAudio)
        {
            if (_audioBusy) return;
            await LoadAudioDevicesAsync(_audioInputMode);
        }
        else if (_chooserMode == ChooserMixer)
        {
            if (_mixerLoading || _mixerRefreshing) return;
            await LoadMixerSessionsAsync(showLoading: true);
        }
    }

    private async void MixerRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_chooserMode != ChooserMixer || _mixerLoading || _mixerRefreshing) return;
        ClearChooserStatus();
        await LoadMixerSessionsAsync(showLoading: true);
    }

    /// <summary>
    /// 全部静音: first tap mutes every app audio session (remembering each one's own mute state),
    /// second tap restores every remembered session to what it was before — apps that were already
    /// muted stay muted, apps that were unmuted become unmuted again.
    /// </summary>
    private void MixerMuteAll_Click(object sender, RoutedEventArgs e)
    {
        if (_chooserMode != ChooserMixer || _mixerSessions.Count == 0) return;
        if (!_mixerMuteAllArmed)
        {
            _mixerPreMute.Clear();
            foreach (MixerRowUi ui in _mixerRows)
            {
                AudioSessionInfo? s = _mixerSessions.FirstOrDefault(x => x.Key == ui.Key);
                if (s == null) continue;
                _mixerPreMute[ui.Key] = ui.Muted;
                SetMixerRowMuted(ui, true);
            }
            _mixerMuteAllArmed = _mixerPreMute.Count > 0;
            AppLog.Info("Mixer mute all: " + string.Join(", ", _mixerPreMute.Select(kv => $"{kv.Key} was {(kv.Value ? "muted" : "unmuted")}")));
        }
        else
        {
            foreach (MixerRowUi ui in _mixerRows)
            {
                if (!_mixerPreMute.TryGetValue(ui.Key, out bool wasMuted)) continue;
                SetMixerRowMuted(ui, wasMuted);
            }
            AppLog.Info("Mixer mute all restored: " + string.Join(", ", _mixerPreMute.Select(kv => $"{kv.Key} -> {(kv.Value ? "muted" : "unmuted")}")));
            ResetMixerMuteAll();
        }
        UpdateMixerMuteAllButton();
    }

    private void ResetMixerMuteAll()
    {
        _mixerMuteAllArmed = false;
        _mixerPreMute.Clear();
        UpdateMixerMuteAllButton();
    }

    private void UpdateMixerMuteAllButton()
    {
        if (MixerMuteAllButton != null)
        {
            MixerMuteAllButton.Content = _mixerMuteAllArmed
                ? global::TouchCenter.Services.Loc.T("恢复静音前状态")
                : global::TouchCenter.Services.Loc.T("全部静音");
        }
    }

    private void ChooserSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_chooserMode == ChooserMixer)
        {
            OpenChooserSettings("ms-settings:apps-volume", "ms-settings:sound");
            return;
        }
        if (_chooserMode == ChooserAudio)
        {
            OpenChooserSettings("ms-settings:sound", "ms-settings:");
            return;
        }
        OpenChooserSettings(_chooserMode == ChooserBluetooth ? "ms-settings:bluetooth" : "ms-settings:network-wifi", "ms-settings:network");
    }

    private void ChooserClose_Click(object sender, RoutedEventArgs e)
    {
        CloseChooser();
        MaybeScheduleAutoHide();
    }

    private void OpenChooserSettings(string uri, string fallback = "ms-settings:network")
    {
        CloseChooser();
        _ = HideAndRunAsync(() => SystemActions.OpenUriOr(uri, fallback));
    }

    // ---------------------------------------------------------------- Wi-Fi list

    private async Task LoadWifiNetworksAsync(bool scan, bool clearStatus = true)
    {
        if (_chooserMode != ChooserWifi) return;
        int version = ++_chooserVersion;
        if (clearStatus) ClearChooserStatus();
        _wifiScanning = true;
        UpdateChooserChrome();
        RenderWifiList();
        try
        {
            NetworkState state = await NetworkStatusService.GetStatesAsync();
            if (version != _chooserVersion || _chooserMode != ChooserWifi) return;
            if (state.WifiOn == false)
            {
                _wifiOff = true;
                _wifiNetworks.Clear();
                AppLog.Info("Wifi chooser: radio is off");
                return;
            }
            _wifiOff = false;
            List<WifiNetworkInfo> nets = await WifiService.GetNetworksAsync(scan, scan ? 3200 : 0);
            if (version != _chooserVersion || _chooserMode != ChooserWifi) return;
            _wifiNetworks.Clear();
            _wifiNetworks.AddRange(nets);
            AppLog.Info($"Wifi chooser: loaded {_wifiNetworks.Count} networks (scan={scan})");
        }
        catch (Exception ex)
        {
            AppLog.Info("Wifi chooser load failed: " + ex.Message);
            if (version == _chooserVersion && _chooserMode == ChooserWifi)
                ShowChooserStatus(global::TouchCenter.Services.Loc.T("读取 Wi-Fi 列表失败：") + ex.Message, error: true);
        }
        finally
        {
            if (version == _chooserVersion && _chooserMode == ChooserWifi)
            {
                _wifiScanning = false;
                UpdateChooserChrome();
                RenderWifiList();
                MaybeScheduleAutoHide();
            }
        }
    }

    private async Task EnableWifiFromChooserAsync()
    {
        if (_chooserMode != ChooserWifi || _wifiScanning || _wifiConnectingSsid != null) return;
        ClearChooserStatus();
        _wifiScanning = true;
        _wifiOff = false;
        UpdateChooserChrome();
        RenderWifiList();
        bool ok = true;
        try
        {
            NetworkState state = await NetworkStatusService.GetStatesAsync();
            if (state.WifiOn != true)
            {
                ToggleResult r = await NetworkStatusService.ToggleRadioAsync(RadioKind.WiFi);
                AppLog.Info($"Wifi chooser enable radio -> ok={r.Ok} msg='{r.Message}'");
                if (!r.Ok)
                {
                    ok = false;
                    _wifiOff = true;
                    if (_chooserMode == ChooserWifi)
                    {
                        ShowChooserStatus(r.Message, error: true);
                        UpdateChooserChrome();
                        RenderWifiList();
                    }
                }
                else
                {
                    await RefreshNetworkAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ok = false;
            AppLog.Info("Wifi chooser enable radio failed: " + ex.Message);
            if (_chooserMode == ChooserWifi) ShowChooserStatus(global::TouchCenter.Services.Loc.T("开启 Wi-Fi 失败：") + ex.Message, error: true);
        }
        finally
        {
            if (_chooserMode == ChooserWifi)
            {
                _wifiScanning = false;
                UpdateChooserChrome();
                RenderWifiList();
            }
        }
        if (ok && _chooserMode == ChooserWifi) await LoadWifiNetworksAsync(scan: true, clearStatus: false);
        else MaybeScheduleAutoHide();
    }

    private void RenderWifiList()
    {
        WifiListPanel.Children.Clear();
        if (_chooserMode != ChooserWifi) return;

        if (_wifiOff)
        {
            WifiListPanel.Children.Add(BuildChooserEmptyState("\uE701", global::TouchCenter.Services.Loc.T("Wi-Fi 已关闭"), global::TouchCenter.Services.Loc.T("开启无线网络后即可扫描并连接"),
                global::TouchCenter.Services.Loc.T("开启 Wi-Fi"), "accent", () => _ = EnableWifiFromChooserAsync()));
            return;
        }
        if (_wifiScanning && _wifiNetworks.Count == 0)
        {
            WifiListPanel.Children.Add(BuildChooserEmptyState("\uE72C", global::TouchCenter.Services.Loc.T("正在扫描附近的 Wi-Fi…"), global::TouchCenter.Services.Loc.T("通常需要几秒钟"), null, null, null));
            return;
        }
        if (_wifiNetworks.Count == 0)
        {
            WifiListPanel.Children.Add(BuildChooserEmptyState("\uE701", global::TouchCenter.Services.Loc.T("未发现可用网络"), global::TouchCenter.Services.Loc.T("请确认附近有 Wi-Fi 信号，然后点右上角刷新"),
                global::TouchCenter.Services.Loc.T("重新扫描"), null, () => _ = LoadWifiNetworksAsync(scan: true)));
            return;
        }
        foreach (WifiNetworkInfo n in _wifiNetworks) WifiListPanel.Children.Add(BuildWifiRow(n));
    }

    private Border BuildChooserEmptyState(string glyph, string title, string detail, string? buttonText, string? tag, Action? onClick)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(6, 12, 6, 14) };
        panel.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 24,
            Foreground = new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)), HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new TextBlock
        {
            Text = title, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12.5,
            FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = detail, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)), HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 230
        });
        if (buttonText != null && onClick != null)
        {
            var button = new Button
            {
                Content = buttonText, Style = (Style)FindResource("ChooserActionButton"), Tag = tag,
                Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 92
            };
            button.Click += (_, _) => onClick();
            panel.Children.Add(button);
        }
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 0, 8, 2), Child = panel
        };
    }

    private Border BuildWifiRow(WifiNetworkInfo n)
    {
        bool connected = n.Connected;
        bool busy = _wifiConnectingSsid == n.Ssid;
        bool anyBusy = _wifiConnectingSsid != null;
        bool needPassword = n.Secured && !n.HasProfile && n.CanConnectHere;
        bool needsSettings = !n.CanConnectHere;

        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(5, 4, 6, 4),
            Background = connected
                ? new SolidColorBrush(Color.FromArgb(0x55, 0x16, 0x8B, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
            BorderBrush = connected
                ? new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            MinHeight = 46
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Row-wide hit area (under the action pill).
        var hit = new Button
        {
            Style = (Style)FindResource("ChooserRowButton"),
            IsEnabled = !connected && !anyBusy,
            Tag = n
        };
        Grid.SetColumnSpan(hit, 3);
        AutomationProperties.SetAutomationId(hit, "WifiRow:" + n.Ssid);
        hit.Click += async (_, _) => await HandleWifiActionAsync(n);
        grid.Children.Add(hit);

        // Wi-Fi glyph + lock badge for secured networks.
        var iconHost = new Grid
        {
            Width = 26, Height = 26, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        iconHost.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(connected ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            Child = new TextBlock
            {
                Text = "\uE701", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        });
        if (n.Secured)
        {
            iconHost.Children.Add(new Border
            {
                Width = 13, Height = 13, CornerRadius = new CornerRadius(6.5),
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1B, 0x1D, 0x24)),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -2, -2),
                Child = new TextBlock
                {
                    Text = "\uE72E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 7.5,
                    Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        Grid.SetColumn(iconHost, 0);
        grid.Children.Add(iconHost);

        string status = connected ? global::TouchCenter.Services.Loc.T("已连接")
            : needsSettings ? (n.Enterprise ? global::TouchCenter.Services.Loc.T("需要登录认证") : global::TouchCenter.Services.Loc.T("需在系统设置中连接"))
            : n.HasProfile ? global::TouchCenter.Services.Loc.T("已保存")
            : needPassword ? global::TouchCenter.Services.Loc.T("需要密码") : global::TouchCenter.Services.Loc.T("开放网络");
        if (n.SignalQuality > 0) status += global::TouchCenter.Services.Loc.F(" · 信号 {0}%",n.SignalQuality);
        var info = new StackPanel
        {
            Margin = new Thickness(7, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        info.Children.Add(new TextBlock
        {
            Text = n.Ssid, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, ToolTip = n.Ssid
        });
        info.Children.Add(new TextBlock
        {
            Text = status, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10.5,
            Foreground = connected ? new SolidColorBrush(Color.FromRgb(0xA6, 0xDC, 0xFF)) : new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        string actionText = busy ? global::TouchCenter.Services.Loc.T("连接中…") : connected ? global::TouchCenter.Services.Loc.T("已连接") : needsSettings ? global::TouchCenter.Services.Loc.T("设置") : global::TouchCenter.Services.Loc.T("连接");
        var action = new Button
        {
            Content = actionText,
            Style = (Style)FindResource("ChooserActionButton"),
            Tag = (connected || busy || (!needsSettings && n.CanConnectHere)) ? "accent" : null,
            IsEnabled = !anyBusy && !connected,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = busy ? 66 : connected ? 58 : needsSettings ? 46 : 52,
            Height = 28
        };
        AutomationProperties.SetAutomationId(action, "WifiAction:" + n.Ssid);
        action.Click += async (_, _) => await HandleWifiActionAsync(n);
        Grid.SetColumn(action, 2);
        Panel.SetZIndex(action, 2);
        grid.Children.Add(action);

        row.Child = grid;
        return row;
    }

    private async Task HandleWifiActionAsync(WifiNetworkInfo n)
    {
        if (_chooserMode != ChooserWifi || _wifiConnectingSsid != null) return;
        if (n.Connected)
        {
            ShowToast(global::TouchCenter.Services.Loc.F("已连接到 {0}",n.Ssid));
            return;
        }
        if (!n.CanConnectHere)
        {
            OpenChooserSettings("ms-settings:network-wifi");
            return;
        }
        if (n.Secured && !n.HasProfile)
        {
            ShowWifiPasswordUi(n);
            return;
        }
        await ConnectWifiAsync(n, null);
    }

    private void ShowWifiPasswordUi(WifiNetworkInfo n)
    {
        _pendingWifi = n;
        _wifiPasswordSsid = n.Ssid;
        WifiPasswordPanel.Visibility = Visibility.Visible;
        WifiPasswordTitle.Text = global::TouchCenter.Services.Loc.T("连接到 ") + n.Ssid;
        string security = n.AuthAlgorithm switch
        {
            7 => global::TouchCenter.Services.Loc.T("WPA2 个人网络"),
            4 => global::TouchCenter.Services.Loc.T("WPA 个人网络"),
            9 => global::TouchCenter.Services.Loc.T("WPA3 个人网络"),
            _ => global::TouchCenter.Services.Loc.T("加密网络")
        };
        WifiPasswordHint.Text = global::TouchCenter.Services.Loc.F("{0} · 密码 8–63 位字母、数字或符号",security);
        WifiPasswordBox.Password = string.Empty;
        WifiPasswordStatus.Visibility = Visibility.Collapsed;
        WifiPasswordStatus.Text = string.Empty;
        WifiPasswordConnectButton.IsEnabled = true;
        WifiPasswordConnectButton.Content = global::TouchCenter.Services.Loc.T("连接");
        ClearChooserStatus();
        try { WifiPasswordPanel.BringIntoView(); } catch { }
        try { WifiPasswordBox.Focus(); } catch { }
        UpdateChooserChrome();
    }

    private void WifiPasswordCancel_Click(object sender, RoutedEventArgs e)
    {
        _pendingWifi = null;
        HideWifiPasswordUi(clearText: true);
        UpdateChooserChrome();
        MaybeScheduleAutoHide();
    }

    private void WifiPasswordBox_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        // Touch input: pop the OS touch keyboard while keeping focus on the password box.
        SystemActions.ShowTouchKeyboard();
    }

    private void WifiKeyboard_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Wifi chooser touch keyboard toggled");
        SystemActions.ToggleTouchKeyboard();
    }

    private void WifiPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SubmitWifiPasswordAsync();
        }
    }

    private void WifiPasswordConnect_Click(object sender, RoutedEventArgs e)
    {
        _ = SubmitWifiPasswordAsync();
    }

    private async Task SubmitWifiPasswordAsync()
    {
        WifiNetworkInfo? n = _pendingWifi;
        if (n == null || _wifiConnectingSsid != null) return;
        string password = WifiPasswordBox.Password;
        if (!WifiService.IsValidPassphrase(password))
        {
            WifiPasswordStatus.Text = global::TouchCenter.Services.Loc.T("密码需为 8–63 位字母、数字或符号");
            WifiPasswordStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xC2, 0x7A));
            WifiPasswordStatus.Visibility = Visibility.Visible;
            try { WifiPasswordBox.Focus(); } catch { }
            return;
        }
        await ConnectWifiAsync(n, password);
    }

    private async Task ConnectWifiAsync(WifiNetworkInfo n, string? password)
    {
        if (_wifiConnectingSsid != null) return;
        _wifiConnectingSsid = n.Ssid;
        ClearChooserStatus();
        bool usingPassword = _wifiPasswordSsid == n.Ssid && WifiPasswordPanel.Visibility == Visibility.Visible;
        if (usingPassword)
        {
            WifiPasswordConnectButton.IsEnabled = false;
            WifiPasswordConnectButton.Content = global::TouchCenter.Services.Loc.T("连接中…");
            WifiPasswordStatus.Visibility = Visibility.Collapsed;
        }
        AppLog.Info($"Wifi chooser connect '{n.Ssid}' (profile={n.HasProfile}, secured={n.Secured}, auth={n.AuthAlgorithm}, withPassword={password != null})");
        UpdateChooserChrome();
        RenderWifiList();
        try
        {
            WifiConnectResult result = await WifiService.ConnectAsync(n, password);
            AppLog.Info($"Wifi chooser connect '{n.Ssid}' -> ok={result.Ok} msg='{result.Message}'");
            if (result.Ok)
            {
                if (_wifiPasswordSsid == n.Ssid) HideWifiPasswordUi(clearText: true);
                _pendingWifi = null;
                ShowChooserStatus(result.Message, error: false);
                ShowToast(result.Message);
                await RefreshNetworkAsync();
                if (_chooserMode == ChooserWifi) await LoadWifiNetworksAsync(scan: false, clearStatus: false);
            }
            else
            {
                if (usingPassword && _wifiPasswordSsid == n.Ssid)
                {
                    WifiPasswordConnectButton.IsEnabled = true;
                    WifiPasswordConnectButton.Content = global::TouchCenter.Services.Loc.T("连接");
                    WifiPasswordStatus.Text = result.Message;
                    WifiPasswordStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xC2, 0x7A));
                    WifiPasswordStatus.Visibility = Visibility.Visible;
                }
                else
                {
                    ShowChooserStatus(result.Message, error: true);
                    ShowToast(result.Message);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Wifi chooser connect failed: " + ex.Message);
            if (usingPassword && _wifiPasswordSsid == n.Ssid)
            {
                WifiPasswordConnectButton.IsEnabled = true;
                WifiPasswordConnectButton.Content = global::TouchCenter.Services.Loc.T("连接");
                WifiPasswordStatus.Text = global::TouchCenter.Services.Loc.T("连接失败：") + ex.Message;
                WifiPasswordStatus.Visibility = Visibility.Visible;
            }
            else
            {
                ShowChooserStatus(global::TouchCenter.Services.Loc.T("连接失败：") + ex.Message, error: true);
            }
        }
        finally
        {
            _wifiConnectingSsid = null;
            if (_chooserMode == ChooserWifi)
            {
                UpdateChooserChrome();
                RenderWifiList();
            }
            MaybeScheduleAutoHide();
        }
    }

    // ---------------------------------------------------------------- Audio devices (output + input chooser)

    /// <summary>Switch the drawer between output-device and input-device (microphone) lists.</summary>
    private void AudioTab_Click(object sender, RoutedEventArgs e)
    {
        bool input = ReferenceEquals(sender, AudioInputTab);
        if (_chooserMode != ChooserAudio || _audioBusy || _audioInputMode == input) return;
        _audioInputMode = input;
        _audioLoading = true;
        _chooserVersion++; // an in-flight load for the other tab must not touch the new list
        ClearChooserStatus();
        AppLog.Info("Audio chooser tab: " + (input ? "input" : "output"));
        UpdateChooserChrome();
        RenderAudioList();
        _ = LoadAudioDevicesAsync(input);
    }

    private async Task LoadAudioDevicesAsync(bool input)
    {
        if (_chooserMode != ChooserAudio || _audioInputMode != input) return;
        int version = ++_chooserVersion;
        ClearChooserStatus();
        _audioLoading = true;
        UpdateChooserChrome();
        RenderAudioList();
        string kind = input ? global::TouchCenter.Services.Loc.T("输入") : global::TouchCenter.Services.Loc.T("输出");
        try
        {
            List<AudioDeviceInfo> devices = await Task.Run(() => input ? _audio.GetCaptureDevices() : _audio.GetRenderDevices());
            if (version != _chooserVersion || _chooserMode != ChooserAudio || _audioInputMode != input) return;
            List<AudioDeviceInfo> target = input ? _inputDevices : _audioDevices;
            target.Clear();
            target.AddRange(devices);
            AppLog.Info($"Audio chooser: loaded {target.Count} {(input ? "input" : "output")} devices");
        }
        catch (Exception ex)
        {
            AppLog.Info("Audio chooser load failed: " + ex.Message);
            if (version == _chooserVersion && _chooserMode == ChooserAudio && _audioInputMode == input)
                ShowChooserStatus(global::TouchCenter.Services.Loc.F("读取{0}设备失败：",kind) + ex.Message, error: true);
        }
        finally
        {
            if (version == _chooserVersion && _chooserMode == ChooserAudio && _audioInputMode == input)
            {
                _audioLoading = false;
                UpdateChooserChrome();
                RenderAudioList();
                MaybeScheduleAutoHide();
            }
        }
    }

    private void RenderAudioList()
    {
        AudioListPanel.Children.Clear();
        if (_chooserMode != ChooserAudio) return;

        bool input = _audioInputMode;
        List<AudioDeviceInfo> list = input ? _inputDevices : _audioDevices;
        string kind = input ? global::TouchCenter.Services.Loc.T("输入") : global::TouchCenter.Services.Loc.T("输出");
        string glyph = input ? GlyphMic : GlyphSpeakers;

        if (_audioLoading && list.Count == 0)
        {
            AudioListPanel.Children.Add(BuildChooserEmptyState("\uE72C", global::TouchCenter.Services.Loc.F("正在读取{0}设备…",kind), global::TouchCenter.Services.Loc.T("请稍候"), null, null, null));
            return;
        }
        if (list.Count == 0)
        {
            AudioListPanel.Children.Add(input
                ? BuildChooserEmptyState(GlyphMic, global::TouchCenter.Services.Loc.T("未找到输入设备"),
                    global::TouchCenter.Services.Loc.T("请确认麦克风已连接，并在 Windows 隐私设置中允许应用访问麦克风，然后点右上角刷新"),
                    global::TouchCenter.Services.Loc.T("声音设置"), null, () => OpenChooserSettings("ms-settings:sound", "ms-settings:"))
                : BuildChooserEmptyState(GlyphSpeakers, global::TouchCenter.Services.Loc.T("未找到输出设备"),
                    global::TouchCenter.Services.Loc.T("请确认扬声器、耳机或蓝牙音频已连接，然后点右上角刷新"),
                    global::TouchCenter.Services.Loc.T("声音设置"), null, () => OpenChooserSettings("ms-settings:sound", "ms-settings:")));
            return;
        }
        foreach (AudioDeviceInfo d in list) AudioListPanel.Children.Add(BuildAudioRow(d, input, glyph));
    }

    private Border BuildAudioRow(AudioDeviceInfo d, bool input, string glyph)
    {
        bool active = d.IsDefault;
        bool busy = _audioBusy;

        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(5, 4, 6, 4),
            Background = active
                ? new SolidColorBrush(Color.FromArgb(0x55, 0x16, 0x8B, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
            BorderBrush = active
                ? new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            MinHeight = 46
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Row-wide hit area (under the action pill).
        string idPrefix = input ? "AudioInput" : "Audio";
        string kind = input ? global::TouchCenter.Services.Loc.T("输入") : global::TouchCenter.Services.Loc.T("输出");
        var hit = new Button
        {
            Style = (Style)FindResource("ChooserRowButton"),
            IsEnabled = !active && !busy,
            Tag = d
        };
        Grid.SetColumnSpan(hit, 3);
        AutomationProperties.SetAutomationId(hit, idPrefix + "Row:" + d.Name);
        hit.Click += async (_, _) => await HandleAudioDeviceAsync(d);
        grid.Children.Add(hit);

        var iconHost = new Grid
        {
            Width = 26, Height = 26, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        iconHost.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(active ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            Child = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        });
        Grid.SetColumn(iconHost, 0);
        grid.Children.Add(iconHost);

        var info = new StackPanel
        {
            Margin = new Thickness(7, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        info.Children.Add(new TextBlock
        {
            Text = d.Name, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, ToolTip = d.Name
        });
        info.Children.Add(new TextBlock
        {
            Text = active ? global::TouchCenter.Services.Loc.F("当前{0}设备",kind) : (busy ? global::TouchCenter.Services.Loc.T("正在切换…") : global::TouchCenter.Services.Loc.F("点按切换为默认{0}",kind)),
            FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10.5,
            Foreground = active ? new SolidColorBrush(Color.FromRgb(0xA6, 0xDC, 0xFF)) : new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        string actionText = active ? global::TouchCenter.Services.Loc.T("当前") : (busy ? global::TouchCenter.Services.Loc.T("切换中…") : global::TouchCenter.Services.Loc.T("切换"));
        var action = new Button
        {
            Content = actionText,
            Style = (Style)FindResource("ChooserActionButton"),
            Tag = active ? "accent" : null,
            IsEnabled = !active && !busy,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = busy ? 66 : active ? 54 : 52,
            Height = 28
        };
        AutomationProperties.SetAutomationId(action, idPrefix + "Action:" + d.Name);
        action.Click += async (_, _) => await HandleAudioDeviceAsync(d);
        Grid.SetColumn(action, 2);
        Panel.SetZIndex(action, 2);
        grid.Children.Add(action);

        row.Child = grid;
        return row;
    }

    private async Task HandleAudioDeviceAsync(AudioDeviceInfo d)
    {
        if (_chooserMode != ChooserAudio || _audioBusy) return;
        bool input = _audioInputMode;
        string kind = input ? global::TouchCenter.Services.Loc.T("输入") : global::TouchCenter.Services.Loc.T("输出");
        if (d.IsDefault)
        {
            ShowToast(global::TouchCenter.Services.Loc.F("已在用此{0}设备",kind));
            return;
        }
        int session = _chooserVersion;
        _audioBusy = true;
        ClearChooserStatus();
        AppLog.Info($"Audio chooser switch to {(input ? "input" : "output")} '{d.Name}'");
        UpdateChooserChrome();
        RenderAudioList();
        bool switched = false;
        try
        {
            switched = await Task.Run(() => input ? _audio.TrySetDefaultCaptureDevice(d.Id) : _audio.TrySetDefaultRenderDevice(d.Id));
            if (switched)
            {
                AppLog.Info($"Audio chooser switched {(input ? "input" : "output")} -> '{d.Name}'");
                if (input) SyncMicState(); // the mic tile now reflects the new default microphone
                else SyncAudioState();
                ShowToast(global::TouchCenter.Services.Loc.T("已切换到 ") + d.Name);
            }
            else if (_chooserMode == ChooserAudio && _chooserVersion == session && _audioInputMode == input)
            {
                ShowChooserStatus(global::TouchCenter.Services.Loc.F("切换{0}设备失败，可点右上角打开系统声音设置",kind), error: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Audio chooser switch failed: " + ex.Message);
            if (_chooserMode == ChooserAudio && _chooserVersion == session && _audioInputMode == input)
                ShowChooserStatus(global::TouchCenter.Services.Loc.T("切换失败：") + ex.Message, error: true);
        }
        finally
        {
            if (_chooserMode == ChooserAudio && _chooserVersion == session && _audioInputMode == input)
            {
                _audioBusy = false;
                UpdateChooserChrome();
                RenderAudioList();
                MaybeScheduleAutoHide();
                // Re-read the endpoint list so the default flag moves to the new device.
                if (switched) await LoadAudioDevicesAsync(input);
            }
        }
    }

    // ---------------------------------------------------------------- Volume mixer (master + per-app sliders)

    private static readonly SolidColorBrush MixerValueBrush = FrozenBrush(0xE6, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush MixerRowBackground = FrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush MixerRowBorder = FrozenBrush(0x1F, 0xFF, 0xFF, 0xFF);

    private async Task LoadMixerSessionsAsync(bool showLoading)
    {
        if (_chooserMode != ChooserMixer) return;
        if (_mixerRefreshing) return;
        _mixerRefreshing = true;
        if (showLoading)
        {
            _mixerLoading = true;
            _chooserVersion++;
            // A manual refresh can add / remove sessions, so any pending "restore pre-mute state" no longer applies.
            ResetMixerMuteAll();
            ClearChooserStatus();
            UpdateChooserChrome();
            RenderMixerList();
        }
        int version = _chooserVersion;
        try
        {
            List<AudioSessionInfo> sessions = await Task.Run(() => _audio.GetRenderSessions());
            if (version != _chooserVersion || _chooserMode != ChooserMixer) return;
            _mixerSessions.Clear();
            _mixerSessions.AddRange(sessions);
            _mixerLoading = false;
            _mixerRefreshing = false;
            string sig = string.Join(",", sessions.Select(x => x.Key));
            if (sig != _mixerLoggedSig)
            {
                _mixerLoggedSig = sig;
                AppLog.Info("Mixer sessions: " + string.Join(", ", sessions.Select(x => $"{x.Name} {Math.Round(x.Volume * 100)}{(x.Muted ? "%(mute)" : "%")}")));
            }
            UpdateChooserChrome();
            RenderMixerList();
        }
        catch (Exception ex)
        {
            AppLog.Info("Mixer load failed: " + ex.Message);
            if (version == _chooserVersion && _chooserMode == ChooserMixer)
            {
                _mixerLoading = false;
                _mixerRefreshing = false;
                ShowChooserStatus(global::TouchCenter.Services.Loc.T("读取应用音量失败：") + ex.Message, error: true);
                UpdateChooserChrome();
                RenderMixerList();
            }
        }
        finally
        {
            _mixerRefreshing = false;
            if (_chooserMode == ChooserMixer)
            {
                UpdateChooserChrome();
                MaybeScheduleAutoHide();
            }
        }
    }

    private void ClearMixerRows()
    {
        if (_dragSlider != null && _mixerSliders.Contains(_dragSlider)) CancelSliderDrag();
        _mixerRows.Clear();
        _mixerRowBySlider.Clear();
        _mixerSliders.Clear();
        _mixerMasterSlider = null;
        _mixerMasterValue = null;
        _mixerMasterButton = null;
        _mixerMasterGlyph = null;
        _mixerSignature = "";
        _mixerBuilt = false;
        if (MixerListPanel != null) MixerListPanel.Children.Clear();
    }

    private void RenderMixerList()
    {
        if (MixerListPanel == null || _chooserMode != ChooserMixer) return;
        string sig = (_mixerLoading ? "L" : "R") + (_audioAvailable ? "A" : "-") + "|" + string.Join("|", _mixerSessions.Select(s => s.Key));
        bool draggingMixer = _dragSlider != null && _mixerSliders.Contains(_dragSlider);
        if (!_mixerBuilt || (sig != _mixerSignature && !draggingMixer))
            BuildMixerRows();
        UpdateMixerRowValues();
        UpdateMixerMasterRow();
    }

    private void BuildMixerRows()
    {
        ClearMixerRows();
        _mixerSignature = (_mixerLoading ? "L" : "R") + (_audioAvailable ? "A" : "-") + "|" + string.Join("|", _mixerSessions.Select(s => s.Key));
        _mixerBuilt = true;
        MixerListPanel.Children.Add(BuildMixerMasterRow());
        if (_mixerSessions.Count == 0)
        {
            string hint = _audioAvailable
                ? (_mixerLoading ? global::TouchCenter.Services.Loc.T("正在读取正在播放声音的应用…") : global::TouchCenter.Services.Loc.T("暂无正在播放声音的应用\n打开音乐、视频或浏览器后会自动出现在这里"))
                : global::TouchCenter.Services.Loc.T("没有可用的音频输出设备");
            var hintText = new TextBlock
            {
                Text = hint,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 10.5,
                Foreground = FrozenBrush(0xB8, 0xFF, 0xFF, 0xFF),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            MixerListPanel.Children.Add(new Border
            {
                Margin = new Thickness(0, 4, 0, 0),
                Padding = new Thickness(10, 12, 10, 12),
                CornerRadius = new CornerRadius(10),
                Background = MixerRowBackground,
                Child = hintText
            });
            return;
        }
        foreach (AudioSessionInfo s in _mixerSessions) MixerListPanel.Children.Add(BuildMixerAppRow(s));
    }

    private Border BuildMixerMasterRow()
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 5),
            Padding = new Thickness(6, 5, 8, 5),
            Background = FrozenBrush(0x33, 0xFF, 0xFF, 0xFF),
            BorderBrush = FrozenBrush(0x26, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        var muteButton = new Button
        {
            Style = (Style)FindResource("ChooserIconButton"),
            Width = 28, Height = 28,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = _audioAvailable
        };
        AutomationProperties.SetAutomationId(muteButton, "MixerMasterMute");
        var glyph = new TextBlock
        {
            Text = _muted ? GlyphMute : GlyphVolume,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = _muted ? VolumeGlyphMutedBrush : VolumeGlyphNormalBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        muteButton.Content = glyph;
        muteButton.Click += (_, _) =>
        {
            ToggleMute();
            UpdateMixerMasterRow();
        };
        Grid.SetColumn(muteButton, 0);
        grid.Children.Add(muteButton);

        var info = new StackPanel { Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = global::TouchCenter.Services.Loc.T("扬声器"),
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        });
        var slider = new Slider
        {
            Style = (Style)FindResource("ModernSlider"),
            Height = 22,
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            LargeChange = 10,
            IsEnabled = _audioAvailable,
            Margin = new Thickness(4, 1, 4, 0),
            Value = Math.Round(VolumeSlider.Value),
            IsMoveToPointEnabled = true
        };
        AutomationProperties.SetAutomationId(slider, "MixerMasterSlider");
        slider.ValueChanged += MixerMasterSlider_ValueChanged;
        AttachSliderTouchDrag(slider);
        _mixerSliders.Add(slider);
        info.Children.Add(slider);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var value = new TextBlock
        {
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = MixerValueBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right
        };
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);

        row.Child = grid;
        _mixerMasterSlider = slider;
        _mixerMasterValue = value;
        _mixerMasterButton = muteButton;
        _mixerMasterGlyph = glyph;
        UpdateMixerMasterRow();
        return row;
    }

    private void MixerMasterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_mixerMasterSlider == null || !ReferenceEquals(sender, _mixerMasterSlider)) return;
        int v = (int)Math.Round(e.NewValue);
        if (_mixerMasterValue != null && !_muted)
        {
            _mixerMasterValue.Text = v.ToString(CultureInfo.InvariantCulture);
            _mixerMasterValue.Foreground = MixerValueBrush;
        }
        if (_mixerSyncing || !_audioAvailable) return;
        // Drive the main volume slider so the existing live-apply pump and labels stay in charge.
        if ((int)Math.Round(VolumeSlider.Value) != v)
            VolumeSlider.Value = v;
        else
            VolumeSlider_ValueChanged(VolumeSlider, new RoutedPropertyChangedEventArgs<double>(v, v));
    }

    private void UpdateMixerMasterRow()
    {
        if (_mixerMasterSlider == null) return;
        _mixerMasterSlider.IsEnabled = _audioAvailable;
        if (_mixerMasterButton != null) _mixerMasterButton.IsEnabled = _audioAvailable;
        bool dragging = ReferenceEquals(_dragSlider, _mixerMasterSlider) || _mixerMasterSlider.IsMouseCaptureWithin;
        if (!dragging)
        {
            _mixerSyncing = true;
            double target = Math.Round(VolumeSlider.Value);
            if (Math.Abs(_mixerMasterSlider.Value - target) > 0.01) _mixerMasterSlider.Value = target;
            _mixerSyncing = false;
        }
        int v = (int)Math.Round(_mixerMasterSlider.Value);
        if (_mixerMasterValue != null)
        {
            _mixerMasterValue.Text = !_audioAvailable ? "--" : (_muted ? global::TouchCenter.Services.Loc.T("静音") : v.ToString(CultureInfo.InvariantCulture));
            _mixerMasterValue.Foreground = _muted ? VolumeGlyphMutedBrush : MixerValueBrush;
        }
        if (_mixerMasterGlyph != null)
        {
            _mixerMasterGlyph.Text = _muted ? GlyphMute : GlyphVolume;
            _mixerMasterGlyph.Foreground = _muted ? VolumeGlyphMutedBrush : VolumeGlyphNormalBrush;
        }
        if (_mixerMasterButton != null)
            _mixerMasterButton.ToolTip = !_audioAvailable ? global::TouchCenter.Services.Loc.T("没有可用的音频输出设备") : (_muted ? global::TouchCenter.Services.Loc.T("已静音，点击取消静音") : global::TouchCenter.Services.Loc.T("静音"));
    }

    private Border BuildMixerAppRow(AudioSessionInfo s)
    {
        var ui = new MixerRowUi { Key = s.Key, Muted = s.Muted };
        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(6, 4, 8, 5),
            Background = MixerRowBackground,
            BorderBrush = MixerRowBorder,
            BorderThickness = new Thickness(1)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        // App icon doubles as the per-app mute toggle.
        var iconButton = new Button
        {
            Style = (Style)FindResource("ChooserIconButton"),
            Width = 28, Height = 28,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(iconButton, "MixerMute:" + s.Key);
        iconButton.Click += (_, _) => ToggleMixerMute(ui);
        var iconHost = new Grid { Width = 24, Height = 24 };
        Image? image = null;
        ImageSource? iconSrc = TryLoadFileIcon(s.Path);
        if (iconSrc != null)
        {
            image = new Image
            {
                Source = iconSrc, Width = 22, Height = 22, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            iconHost.Children.Add(image);
        }
        else
        {
            var badge = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Background = MixerBadgeBrush(s.Key + s.Name),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = MixerInitial(s),
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            iconHost.Children.Add(badge);
            ui.IconBadge = badge;
            ui.IconGlyph = (TextBlock)badge.Child;
        }
        var overlay = new TextBlock
        {
            Text = GlyphMute, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11,
            Foreground = VolumeGlyphMutedBrush, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -3, -3),
            Visibility = Visibility.Collapsed, IsHitTestVisible = false
        };
        iconHost.Children.Add(overlay);
        iconButton.Content = iconHost;
        Grid.SetColumn(iconButton, 0);
        grid.Children.Add(iconButton);

        var info = new StackPanel { Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var nameText = new TextBlock
        {
            Text = s.Name, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 11.5,
            FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, ToolTip = s.Name
        };
        info.Children.Add(nameText);
        int initial = (int)Math.Round(Math.Clamp(s.Volume, 0f, 1f) * 100f);
        ui.Syncing = true;
        var slider = new Slider
        {
            Style = (Style)FindResource("ModernSlider"),
            Height = 22,
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            LargeChange = 10,
            Margin = new Thickness(4, 1, 4, 0),
            Value = initial,
            IsMoveToPointEnabled = true
        };
        ui.Syncing = false;
        AutomationProperties.SetAutomationId(slider, "MixerSlider:" + s.Key);
        slider.ValueChanged += MixerSlider_ValueChanged;
        AttachSliderTouchDrag(slider);
        info.Children.Add(slider);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var value = new TextBlock
        {
            FontFamily = new FontFamily("Segoe UI"), FontSize = 11.5, FontWeight = FontWeights.SemiBold,
            Foreground = MixerValueBrush, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right
        };
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);

        row.Child = grid;
        ui.Slider = slider;
        ui.ValueText = value;
        ui.IconButton = iconButton;
        ui.IconImage = image;
        ui.NameText = nameText;
        ui.MuteOverlay = overlay;
        _mixerRows.Add(ui);
        _mixerRowBySlider[slider] = ui;
        _mixerSliders.Add(slider);
        ApplyMixerRowVisual(ui, s);
        return row;
    }

    private void UpdateMixerRowValues()
    {
        foreach (MixerRowUi ui in _mixerRows)
        {
            AudioSessionInfo? s = _mixerSessions.FirstOrDefault(x => x.Key == ui.Key);
            if (s == null) continue;
            if (ui.NameText != null)
            {
                ui.NameText.Text = s.Name;
                ui.NameText.ToolTip = s.Name;
            }
            bool dragging = ui.Slider != null && (ReferenceEquals(_dragSlider, ui.Slider) || ui.Slider.IsMouseCaptureWithin);
            if (dragging || ui.Pushing || ui.MutePushing || DateTime.UtcNow < ui.HoldUntil) continue;
            ApplyMixerRowVisual(ui, s);
        }
    }

    private void ApplyMixerRowVisual(MixerRowUi ui, AudioSessionInfo s)
    {
        ui.Muted = s.Muted;
        float vol = Math.Clamp(s.Volume, 0f, 1f);
        if (ui.Slider != null)
        {
            bool dragging = ReferenceEquals(_dragSlider, ui.Slider) || ui.Slider.IsMouseCaptureWithin;
            if (!dragging)
            {
                ui.Syncing = true;
                double target = Math.Round(vol * 100.0);
                if (Math.Abs(ui.Slider.Value - target) > 0.01) ui.Slider.Value = target;
                ui.Syncing = false;
            }
        }
        ApplyMixerMuteVisual(ui, s.Muted);
        if (ui.ValueText != null)
        {
            int shown = ui.Slider != null ? (int)Math.Round(ui.Slider.Value) : (int)Math.Round(vol * 100.0);
            ui.ValueText.Text = s.Muted ? global::TouchCenter.Services.Loc.T("静音") : shown + "%";
            ui.ValueText.Foreground = s.Muted ? VolumeGlyphMutedBrush : MixerValueBrush;
        }
    }

    private void ApplyMixerMuteVisual(MixerRowUi ui, bool muted)
    {
        if (ui.IconImage != null) ui.IconImage.Opacity = muted ? 0.35 : 1.0;
        if (ui.IconBadge != null) ui.IconBadge.Opacity = muted ? 0.35 : 1.0;
        if (ui.MuteOverlay != null) ui.MuteOverlay.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        if (ui.IconButton != null)
        {
            string name = ui.NameText?.Text ?? global::TouchCenter.Services.Loc.T("应用");
            ui.IconButton.ToolTip = muted ? global::TouchCenter.Services.Loc.F("已静音：{0}（点击取消静音）",name) : global::TouchCenter.Services.Loc.F("点击静音：{0}",name);
        }
    }

    private void MixerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider slider || !_mixerRowBySlider.TryGetValue(slider, out MixerRowUi? ui)) return;
        int v = (int)Math.Round(e.NewValue);
        if (ui.ValueText != null)
        {
            ui.ValueText.Text = ui.Muted ? global::TouchCenter.Services.Loc.T("静音") : v + "%";
            ui.ValueText.Foreground = ui.Muted ? VolumeGlyphMutedBrush : MixerValueBrush;
        }
        if (ui.Syncing) return;
        ui.PendingVolume = v;
        ui.HoldUntil = DateTime.UtcNow.AddMilliseconds(650);
        _ = PushMixerVolumeAsync(ui);
    }

    private async Task PushMixerVolumeAsync(MixerRowUi ui)
    {
        if (ui.Pushing) return;
        ui.Pushing = true;
        try
        {
            while (ui.PendingVolume >= 0)
            {
                int v = ui.PendingVolume;
                ui.PendingVolume = -1;
                bool ok = await Task.Run(() => _audio.SetRenderSessionVolume(ui.Key, v / 100f));
                if (!ok)
                {
                    AppLog.Info($"Mixer volume write failed: {ui.Key} -> {v}");
                    break;
                }
                ui.HoldUntil = DateTime.UtcNow.AddMilliseconds(650);
                await Task.Delay(25); // light throttle while dragging
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Mixer volume apply failed: " + ex.Message);
        }
        finally
        {
            ui.Pushing = false;
        }
    }

    private void ToggleMixerMute(MixerRowUi ui)
    {
        bool target = !ui.Muted;
        SetMixerRowMuted(ui, target);
        // A manual choice on one app takes it out of the pending "restore pre-mute state" set.
        if (_mixerMuteAllArmed && _mixerPreMute.Remove(ui.Key) && _mixerPreMute.Count == 0)
        {
            _mixerMuteAllArmed = false;
            UpdateMixerMuteAllButton();
        }
    }

    private void SetMixerRowMuted(MixerRowUi ui, bool target)
    {
        ui.Muted = target;
        ui.HoldUntil = DateTime.UtcNow.AddMilliseconds(900);
        ApplyMixerMuteVisual(ui, target);
        if (ui.ValueText != null)
        {
            int v = ui.Slider != null ? (int)Math.Round(ui.Slider.Value) : 0;
            ui.ValueText.Text = target ? global::TouchCenter.Services.Loc.T("静音") : v + "%";
            ui.ValueText.Foreground = target ? VolumeGlyphMutedBrush : MixerValueBrush;
        }
        ui.PendingMute = target ? 1 : 0;
        AppLog.Info($"Mixer mute: {ui.Key} muted={target}");
        _ = PushMixerMuteAsync(ui);
    }

    private async Task PushMixerMuteAsync(MixerRowUi ui)
    {
        if (ui.MutePushing) return;
        ui.MutePushing = true;
        try
        {
            while (ui.PendingMute >= 0)
            {
                bool target = ui.PendingMute == 1;
                ui.PendingMute = -1;
                bool ok = await Task.Run(() => _audio.SetRenderSessionMute(ui.Key, target));
                if (!ok)
                {
                    AppLog.Info($"Mixer mute write failed: {ui.Key} -> {target}");
                    break;
                }
                ui.HoldUntil = DateTime.UtcNow.AddMilliseconds(900);
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Mixer mute apply failed: " + ex.Message);
        }
        finally
        {
            ui.MutePushing = false;
        }
    }

    private static ImageSource? TryLoadFileIcon(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            ImageSource src = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(24, 24));
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
    }

    private static Brush MixerBadgeBrush(string seed)
    {
        Color[] palette =
        {
            Color.FromRgb(0x2E, 0x9B, 0xFF), Color.FromRgb(0x7B, 0x61, 0xFF), Color.FromRgb(0x2E, 0xC4, 0xA8),
            Color.FromRgb(0xE8, 0x7A, 0x4F), Color.FromRgb(0xD8, 0x5B, 0x9A)
        };
        int h = 17;
        unchecked
        {
            foreach (char c in seed) h = h * 31 + c;
        }
        var brush = new SolidColorBrush(palette[(h & 0x7fffffff) % palette.Length]);
        brush.Freeze();
        return brush;
    }

    private static string MixerInitial(AudioSessionInfo s)
    {
        string n = string.IsNullOrWhiteSpace(s.Name) ? "?" : s.Name.Trim();
        return char.ToUpperInvariant(n[0]).ToString();
    }

    // ---------------------------------------------------------------- Bluetooth list

    private async Task LoadBluetoothDevicesAsync(bool clearStatus = true)
    {
        if (_chooserMode != ChooserBluetooth) return;
        int version = ++_chooserVersion;
        if (clearStatus) ClearChooserStatus();
        _btLoading = true;
        UpdateChooserChrome();
        RenderBluetoothList();
        try
        {
            NetworkState state = await NetworkStatusService.GetStatesAsync();
            if (version != _chooserVersion || _chooserMode != ChooserBluetooth) return;
            if (state.BluetoothOn == false)
            {
                _btOff = true;
                _btDevices.Clear();
                AppLog.Info("BT chooser: radio is off");
                return;
            }
            _btOff = false;
            List<BluetoothDeviceInfo> devs = await BluetoothService.GetPairedDevicesAsync();
            if (version != _chooserVersion || _chooserMode != ChooserBluetooth) return;
            _btDevices.Clear();
            _btDevices.AddRange(devs);
            AppLog.Info($"BT chooser: loaded {_btDevices.Count} paired devices");
        }
        catch (Exception ex)
        {
            AppLog.Info("BT chooser load failed: " + ex.Message);
            if (version == _chooserVersion && _chooserMode == ChooserBluetooth)
                ShowChooserStatus(global::TouchCenter.Services.Loc.T("读取蓝牙设备失败：") + ex.Message, error: true);
        }
        finally
        {
            if (version == _chooserVersion && _chooserMode == ChooserBluetooth)
            {
                _btLoading = false;
                UpdateChooserChrome();
                RenderBluetoothList();
                MaybeScheduleAutoHide();
            }
        }
    }

    private async Task EnableBluetoothFromChooserAsync()
    {
        if (_chooserMode != ChooserBluetooth || _btLoading || _btBusyAddress != 0) return;
        ClearChooserStatus();
        _btLoading = true;
        _btOff = false;
        UpdateChooserChrome();
        RenderBluetoothList();
        bool ok = true;
        try
        {
            NetworkState state = await NetworkStatusService.GetStatesAsync();
            if (state.BluetoothOn != true)
            {
                ToggleResult r = await NetworkStatusService.ToggleRadioAsync(RadioKind.Bluetooth);
                AppLog.Info($"BT chooser enable radio -> ok={r.Ok} msg='{r.Message}'");
                if (!r.Ok)
                {
                    ok = false;
                    _btOff = true;
                    if (_chooserMode == ChooserBluetooth) ShowChooserStatus(r.Message, error: true);
                }
                else
                {
                    await RefreshNetworkAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ok = false;
            AppLog.Info("BT chooser enable radio failed: " + ex.Message);
            if (_chooserMode == ChooserBluetooth) ShowChooserStatus(global::TouchCenter.Services.Loc.T("开启蓝牙失败：") + ex.Message, error: true);
        }
        finally
        {
            if (_chooserMode == ChooserBluetooth)
            {
                _btLoading = false;
                UpdateChooserChrome();
                RenderBluetoothList();
            }
        }
        if (ok && _chooserMode == ChooserBluetooth) await LoadBluetoothDevicesAsync(clearStatus: false);
        else MaybeScheduleAutoHide();
    }

    private void RenderBluetoothList()
    {
        BtListPanel.Children.Clear();
        if (_chooserMode != ChooserBluetooth) return;

        if (_btOff)
        {
            BtListPanel.Children.Add(BuildChooserEmptyState("\uE702", global::TouchCenter.Services.Loc.T("蓝牙已关闭"), global::TouchCenter.Services.Loc.T("开启蓝牙后即可查看并连接已配对设备"),
                global::TouchCenter.Services.Loc.T("开启蓝牙"), "accent", () => _ = EnableBluetoothFromChooserAsync()));
            return;
        }
        if (_btLoading && _btDevices.Count == 0)
        {
            BtListPanel.Children.Add(BuildChooserEmptyState("\uE72C", global::TouchCenter.Services.Loc.T("正在读取已配对设备…"), global::TouchCenter.Services.Loc.T("请稍候"), null, null, null));
            return;
        }
        if (_btDevices.Count == 0)
        {
            BtListPanel.Children.Add(BuildChooserEmptyState("\uE702", global::TouchCenter.Services.Loc.T("未找到已配对的蓝牙设备"), global::TouchCenter.Services.Loc.T("请先在 Windows 蓝牙设置中配对设备，再回来刷新"),
                global::TouchCenter.Services.Loc.T("打开蓝牙设置"), null, () => OpenChooserSettings("ms-settings:bluetooth")));
            return;
        }
        foreach (BluetoothDeviceInfo d in _btDevices) BtListPanel.Children.Add(BuildBluetoothRow(d));
    }

    private Border BuildBluetoothRow(BluetoothDeviceInfo d)
    {
        bool connected = d.Connected;
        bool busy = _btBusyAddress == d.Address;
        bool anyBusy = _btBusyAddress != 0;
        bool can = d.CanConnectHere;

        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(5, 4, 6, 4),
            Background = connected
                ? new SolidColorBrush(Color.FromArgb(0x55, 0x16, 0x8B, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
            BorderBrush = connected
                ? new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            MinHeight = 46
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hit = new Button
        {
            Style = (Style)FindResource("ChooserRowButton"),
            IsEnabled = !anyBusy,
            Tag = d
        };
        Grid.SetColumnSpan(hit, 3);
        AutomationProperties.SetAutomationId(hit, "BtRow:" + d.Address.ToString("X12"));
        hit.Click += async (_, _) => await HandleBluetoothActionAsync(d);
        grid.Children.Add(hit);

        var iconHost = new Grid
        {
            Width = 26, Height = 26, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        iconHost.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(connected ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            Child = new TextBlock
            {
                Text = d.IsAudio ? "\uE7F6" : "\uE702", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        });
        Grid.SetColumn(iconHost, 0);
        grid.Children.Add(iconHost);

        string stateText = busy ? (connected ? global::TouchCenter.Services.Loc.T("正在断开…") : global::TouchCenter.Services.Loc.T("连接中…")) : connected ? global::TouchCenter.Services.Loc.T("已连接") : can ? global::TouchCenter.Services.Loc.T("未连接") : global::TouchCenter.Services.Loc.T("需在系统设置中连接");
        string status = d.KindText + " · " + stateText;
        var info = new StackPanel
        {
            Margin = new Thickness(7, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, ToolTip = d.AddressText
        };
        info.Children.Add(new TextBlock
        {
            Text = d.Name, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, ToolTip = d.Name
        });
        info.Children.Add(new TextBlock
        {
            Text = status, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10.5,
            Foreground = connected ? new SolidColorBrush(Color.FromRgb(0xA6, 0xDC, 0xFF)) : new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        string actionText = busy ? (connected ? global::TouchCenter.Services.Loc.T("断开中…") : global::TouchCenter.Services.Loc.T("连接中…")) : connected ? global::TouchCenter.Services.Loc.T("断开") : can ? global::TouchCenter.Services.Loc.T("连接") : global::TouchCenter.Services.Loc.T("设置");
        var action = new Button
        {
            Content = actionText,
            Style = (Style)FindResource("ChooserActionButton"),
            Tag = connected ? "danger" : (can ? "accent" : null),
            IsEnabled = !anyBusy,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = busy ? 66 : 52,
            Height = 28
        };
        AutomationProperties.SetAutomationId(action, "BtAction:" + d.Address.ToString("X12"));
        action.Click += async (_, _) => await HandleBluetoothActionAsync(d);
        Grid.SetColumn(action, 2);
        Panel.SetZIndex(action, 2);
        grid.Children.Add(action);

        row.Child = grid;
        return row;
    }

    private async Task HandleBluetoothActionAsync(BluetoothDeviceInfo d)
    {
        if (_chooserMode != ChooserBluetooth || _btBusyAddress != 0) return;
        if (!d.CanConnectHere)
        {
            OpenChooserSettings("ms-settings:bluetooth");
            return;
        }
        _btBusyAddress = d.Address;
        ClearChooserStatus();
        string verb = d.Connected ? "disconnect" : "connect";
        AppLog.Info($"BT chooser {verb} '{d.Name}' ({d.AddressText}, transport={d.Transport})");
        UpdateChooserChrome();
        RenderBluetoothList();
        BluetoothActionResult result;
        try
        {
            result = d.Connected
                ? await BluetoothService.DisconnectAsync(d)
                : await BluetoothService.ConnectAsync(d);
        }
        catch (Exception ex)
        {
            AppLog.Info("BT chooser action failed: " + ex.Message);
            result = new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("蓝牙操作失败：") + ex.Message);
        }
        AppLog.Info($"BT chooser {verb} '{d.Name}' -> ok={result.Ok} msg='{result.Message}'");
        _btBusyAddress = 0;
        ShowChooserStatus(result.Message, error: !result.Ok);
        ShowToast(result.Message);
        if (_chooserMode == ChooserBluetooth)
        {
            await RefreshNetworkAsync();
            await LoadBluetoothDevicesAsync(clearStatus: false);
        }
        MaybeScheduleAutoHide();
    }

    // ------------------------------------------------------------------ network / system toggles (direct)

    /// <summary>Refresh the on/off look of the non-network switches from their real system state.</summary>
    private void RefreshToggleStates()
    {
        try
        {
            SingleClickButton.Tag = ShellPreferences.SingleClick ? "on" : "off";
        }
        catch (Exception ex)
        {
            AppLog.Info("Refresh single-click state failed: " + ex.Message);
        }

        _ = RefreshQuickToggleStatesAsync();

        // Synchronous so the tile never shows a stale state on the first frames after the panel opens
        // (the async network refresh below can take a while; the handler reads the real state, so a
        // stale tile would make the first tap go the opposite way of what the user sees).
        try
        {
            if (!_powerSaveBusy) PowerSaveButton.Tag = PowerSaverService.IsOn() == true ? "on" : "off";
        }
        catch { }

        try
        {
            GuardButton.Tag = SettingsStore.Current.CloseGuardEnabled ? "on" : "off";
        }
        catch { }

        try
        {
            var rotation = RotationLockService.GetState();
            RotationButton.Tag = rotation.Locked ? "on" : "off";
            RotationButton.ToolTip = !rotation.Supported
                ? global::TouchCenter.Services.Loc.T("旋转锁定：此设备不支持自动旋转\n点击打开显示设置")
                : rotation.Locked
                    ? global::TouchCenter.Services.Loc.T("旋转锁定：已锁定（屏幕方向已固定）\n点击关闭，右键打开显示设置")
                    : global::TouchCenter.Services.Loc.T("旋转锁定：未锁定（屏幕可随设备旋转）\n点击开启，右键打开显示设置");
        }
        catch (Exception ex)
        {
            AppLog.Info("Refresh rotation-lock state failed: " + ex.Message);
        }
    }

    private async Task RefreshQuickToggleStatesAsync()
    {
        try
        {
            QuickToggleResult nl = await Task.Run(QuickToggleService.GetNightLight);
            // A click toggle in flight owns the tile's state; don't let an older read overwrite it.
            if (!_quickBusy.Contains(NightLightButton.Name)) ApplyQuickToggleTile(NightLightButton, nl, "夜间模式");
            QuickToggleResult fa = await Task.Run(QuickToggleService.GetFocusAssist);
            if (!_quickBusy.Contains(FocusAssistButton.Name)) ApplyQuickToggleTile(FocusAssistButton, fa, "勿扰");
        }
        catch (Exception ex)
        {
            AppLog.Info("Refresh quick toggles failed: " + ex.Message);
        }
    }

    private static void ApplyQuickToggleTile(Button btn, QuickToggleResult state, string labelZh)
    {
        if (btn == null) return;
        string label = Loc.T(labelZh);
        btn.Tag = state.Status == QuickToggleStatus.Ok && state.IsOn ? "on" : "off";
        if (state.Status == QuickToggleStatus.Unsupported)
        {
            btn.ToolTip = Loc.F("{0}：此设备不支持", label);
            return;
        }
        if (state.Status != QuickToggleStatus.Ok)
        {
            btn.ToolTip = Loc.F("{0}：无法读取当前状态\n右键打开 Windows 设置", label);
            return;
        }
        string st = state.IsOn ? Loc.T("已开启") : Loc.T("已关闭");
        string act = state.IsOn ? Loc.T("点击关闭") : Loc.T("点击开启");
        btn.ToolTip = Loc.F("{0}：{1}\n{2}（直接生效），右键打开设置", label, st, act);
    }

    /// <summary>夜间模式 / 勿扰 switches: toggle the real Windows state, light the tile and keep its tooltip in sync.</summary>
    private async void QuickToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (!ConsumeToggleClick(btn)) return;
        if (_arrangeMode) return;
        string name = btn.Name;
        bool isNight = name == "NightLightButton";
        string labelZh = isNight ? "夜间模式" : "勿扰";
        string label = Loc.T(labelZh);
        if (!_quickBusy.Add(name)) return;
        try
        {
            QuickToggleResult res = await Task.Run(() => isNight ? QuickToggleService.ToggleNightLight() : QuickToggleService.ToggleFocusAssist());
            AppLog.Info($"Quick toggle {name}: status={res.Status} on={res.IsOn} detail={res.Detail}");
            if (res.Status == QuickToggleStatus.Ok)
            {
                btn.Tag = res.IsOn ? "on" : "off";
                ShowToast(res.IsOn ? Loc.F("{0}已开启", label) : Loc.F("{0}已关闭", label));
                ApplyQuickToggleTile(btn, res, labelZh);
                return;
            }
            if (res.Status == QuickToggleStatus.Unsupported)
            {
                btn.Tag = "off";
                ShowToast(Loc.F("{0}：此设备不支持", label));
                ApplyQuickToggleTile(btn, res, labelZh);
                return;
            }
            // Failure: never fake the state; roll back and offer the matching Windows settings page.
            ShowToast(Loc.F("无法切换{0}，正在打开 Windows 设置", label));
            QuickToggleResult after = await Task.Run(() => isNight ? QuickToggleService.GetNightLight() : QuickToggleService.GetFocusAssist());
            ApplyQuickToggleTile(btn, after, labelZh);
            await Task.Delay(650);
            if (_isShown && IsVisible) await HideForActionAsync(150);
            SystemActions.OpenUri(isNight ? QuickToggleService.NightLightSettingsUri : QuickToggleService.FocusAssistSettingsUri);
        }
        catch (Exception ex)
        {
            AppLog.Info($"Quick toggle {name} failed: {ex.Message}");
            ShowToast(Loc.F("无法切换{0}，正在打开 Windows 设置", label));
        }
        finally
        {
            _quickBusy.Remove(name);
        }
    }

    private async Task RefreshNetworkAsync()
    {
        try
        {
            NetworkState s = await NetworkStatusService.GetStatesAsync();
            string sig = $"wifi={s.WifiOn} bt={s.BluetoothOn} hotspot={s.HotspotOn} airplane={s.AirplaneOn}";
            if (sig != _lastNetStateText) { _lastNetStateText = sig; AppLog.Info("Network states: " + sig); }
            ApplyNetworkTile(WifiButton, s.WifiOn, "Wi-Fi", s.WifiName);
            ApplyNetworkTile(BluetoothButton, s.BluetoothOn, global::TouchCenter.Services.Loc.T("蓝牙"), "");
            ApplyNetworkTile(HotspotButton, s.HotspotOn, global::TouchCenter.Services.Loc.T("移动热点"), "");
            ApplyNetworkTile(AirplaneButton, s.AirplaneOn, global::TouchCenter.Services.Loc.T("飞行模式"), "");
            if (!_powerSaveBusy) PowerSaveButton.Tag = PowerSaverService.IsOn() == true ? "on" : "off";
        }
        catch (Exception ex)
        {
            AppLog.Info("RefreshNetwork failed: " + ex.Message);
        }
    }

    private void ApplyNetworkTile(Button button, bool? on, string label, string detail)
    {
        // A toggle is in flight for this tile: keep the optimistic (already switched) look
        // until the real switch finishes, so the icon never flickers back while waiting.
        if (_netBusy.Contains(button.Name)) return;
        button.Tag = on == true ? "on" : "off";
        // Wi-Fi / 蓝牙 tiles open their chooser; keep the hint written in XAML instead of "点击关闭".
        if (button == WifiButton || button == BluetoothButton) return;
        string state = on == true
            ? (string.IsNullOrWhiteSpace(detail) ? global::TouchCenter.Services.Loc.T("已开启") : global::TouchCenter.Services.Loc.T("已开启 · ") + detail)
            : on == false ? global::TouchCenter.Services.Loc.T("已关闭") : global::TouchCenter.Services.Loc.T("状态未知");
        string action = on == true ? global::TouchCenter.Services.Loc.T("点击关闭") : global::TouchCenter.Services.Loc.T("点击开启");
        button.ToolTip = global::TouchCenter.Services.Loc.F("{0}：{1}\n{2}（直接生效），右键打开设置",label,state,action);
    }

    /// <summary>
    /// 省电 tile. Windows 11: energy saver on / off. Windows 10: only 节电模式 (battery saver, the leaf) and
    /// 更好的性能 — lit only while really in 节电模式, other gears picked elsewhere leave it unlit and untouched.
    /// Decides from the real state, shows the result at once and rolls back on refusal.
    /// </summary>
    private async void PowerSave_Click(object sender, RoutedEventArgs e)
    {
        if (!ConsumeToggleClick(PowerSaveButton)) return; // one toggle per tap: swallow the promoted duplicate click
        if (_arrangeMode || _powerSaveBusy) return;
        _powerSaveBusy = true;
        try
        {
            bool? current = await Task.Run(PowerSaverService.IsOn);
            bool targetOn = current != true;
            PowerSaveButton.Tag = targetOn ? "on" : "off"; // optimistic: light the tile up right now
            string mode = PowerSaverService.IsWindows11 ? "energy saver" : "battery saver";
            AppLog.Info($"Toggle clicked: PowerSaveButton (was {current?.ToString() ?? "unknown"} -> {(targetOn ? "on" : "off")}, {mode})");
            if (PowerSaverService.BlockedByAcPower(targetOn))
            {
                // Windows 10 keeps battery saver off while charging: say so instead of opening Settings.
                PowerSaveButton.Tag = "off";
                AppLog.Info("PowerSaveButton: battery saver cannot be turned on while on AC power");
                ShowToast(global::TouchCenter.Services.Loc.T("接通电源时无法开启节电模式"));
                return;
            }
            bool ok = await Task.Run(() => PowerSaverService.Set(targetOn));
            bool? after = ok ? await Task.Run(PowerSaverService.IsOn) : null;
            PowerSaveButton.Tag = after == true ? "on" : "off"; // trust the real state, not the request
            AppLog.Info($"PowerSaveButton: set {targetOn} -> ok={ok} after={after?.ToString() ?? "unknown"}");
            if (!ok || after != targetOn)
            {
                ShowToast(global::TouchCenter.Services.Loc.T("无法切换省电模式，正在打开电源设置"));
                await Task.Delay(650);
                if (_isShown && IsVisible)
                {
                    await HideForActionAsync(150);
                    SystemActions.OpenUri("ms-settings:powersleep");
                }
                return;
            }
            ShowToast(after == true ? global::TouchCenter.Services.Loc.T("省电模式已开启") : global::TouchCenter.Services.Loc.T("省电模式已关闭"));
        }
        finally
        {
            _powerSaveBusy = false;
        }
    }

    /// <summary>
    /// Top switches. Wi-Fi / Bluetooth tiles open their chooser (the radio switch lives inside the
    /// drawer header), so one tile has exactly one action and a touch can't toggle a radio by accident.
    /// The other switches toggle the real system state immediately: the tile lights up / dims at once
    /// (optimistic UI); if the real toggle is refused the tile is rolled back and only then does the
    /// matching Settings page open as a fallback.
    /// </summary>
    private async void NetworkToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (!ConsumeToggleClick(btn)) return; // one action per tap: swallow the promoted duplicate click
        if (_arrangeMode) return;
        string name = btn.Name;
        if (name == "WifiButton" || name == "BluetoothButton")
        {
            string mode = name == "BluetoothButton" ? ChooserBluetooth : ChooserWifi;
            if (_chooserMode == mode && ChooserDrawer.Visibility == Visibility.Visible)
            {
                CloseChooser();
                MaybeScheduleAutoHide();
            }
            else OpenChooser(mode);
            return;
        }
        if (!_netBusy.Add(name)) return; // ignore extra taps while this switch is in flight

        bool prevOn = (btn.Tag as string) == "on";
        bool targetOn = !prevOn;
        btn.Tag = targetOn ? "on" : "off"; // optimistic: light the icon up right now
        AppLog.Info($"Toggle clicked: {name} (optimistic {(targetOn ? "on" : "off")})");
        try
        {
            ToggleResult result;
            string fallbackUri;
            switch (name)
            {
                case "HotspotButton":
                    result = await NetworkStatusService.ToggleHotspotAsync();
                    fallbackUri = "ms-settings:network-mobilehotspot";
                    break;
                case "AirplaneButton":
                    result = await NetworkStatusService.ToggleAirplaneAsync();
                    fallbackUri = "ms-settings:network-airplanemode";
                    break;
                default:
                    return;
            }

            AppLog.Info($"Toggle {name}: ok={result.Ok} msg='{result.Message}'");
            ShowToast(result.Message);

            if (!result.Ok)
            {
                // Roll the optimistic look back, then (fallback only) open the matching Settings page.
                btn.Tag = prevOn ? "on" : "off";
                await Task.Delay(650);
                if (_isShown && IsVisible)
                {
                    await HideForActionAsync(150);
                    SystemActions.OpenUriOr(fallbackUri, "ms-settings:network");
                }
                return;
            }

            // Success: the tile already shows the new state; sync with the real system state shortly after.
            await Task.Delay(260);
            _netBusy.Remove(name);
            await RefreshNetworkAsync();
        }
        catch (Exception ex)
        {
            AppLog.Info($"Toggle {name} failed: {ex.Message}");
            btn.Tag = prevOn ? "on" : "off";
            ShowToast(global::TouchCenter.Services.Loc.T("切换失败"));
        }
        finally
        {
            _netBusy.Remove(name);
        }
    }

    /// <summary>Right-click on a top switch: open the detailed Settings page for that switch.</summary>
    private void Toggle_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button btn) return;
        e.Handled = true;
        OpenToggleSettings(btn);
    }

    private void OpenToggleSettings(Button btn)
    {
        string name = btn.Name;
        if (name == "GuardButton")
        {
            ShowToast(global::TouchCenter.Services.Loc.T("防误触只屏蔽最大化窗口右上角关闭按钮的触摸操作，鼠标点击仍可正常关闭。"));
            return;
        }
        if (name == "SingleClickButton")
        {
            _ = HideAndRunAsync(() => SystemActions.Run("control.exe", "folders"));
            return;
        }
        string uri = name switch
        {
            "WifiButton" => "ms-settings:network-wifi",
            "BluetoothButton" => "ms-settings:bluetooth",
            "HotspotButton" => "ms-settings:network-mobilehotspot",
            "AirplaneButton" => "ms-settings:network-airplanemode",
            "RotationButton" => "ms-settings:display",
            "PowerSaveButton" => "ms-settings:powersleep",
            "NightLightButton" => QuickToggleService.NightLightSettingsUri,
            "FocusAssistButton" => QuickToggleService.FocusAssistSettingsUri,
            _ => "ms-settings:network"
        };
        string fallback = name switch
        {
            "PowerSaveButton" => "ms-settings:powersleep",
            "RotationButton" => "ms-settings:display",
            "NightLightButton" => QuickToggleService.NightLightSettingsUri,
            "FocusAssistButton" => QuickToggleService.FocusAssistSettingsUri,
            _ => "ms-settings:network"
        };
        _ = HideAndRunAsync(() => SystemActions.OpenUriOr(uri, fallback));
    }

    private async Task HideAndRunAsync(Action action)
    {
        await HideForActionAsync(150);
        try { action(); } catch (Exception ex) { AppLog.Info("HideAndRun failed: " + ex.Message); }
    }

    /// <summary>
    /// 旋转锁定 tile: lock / unlock screen rotation via the shell's auto-rotation setter. The tile lights
    /// up while locked, and the real system state is read back afterwards; if Windows does not expose the
    /// setter or refuses the change, the Display settings page opens instead of showing a fake state.
    /// </summary>
    private async void Rotation_Click(object sender, RoutedEventArgs e)
    {
        if (!ConsumeToggleClick(RotationButton)) return; // one toggle per tap: swallow the promoted duplicate click
        if (_arrangeMode) return;
        var before = RotationLockService.GetState();
        if (!before.Supported)
        {
            ShowToast(global::TouchCenter.Services.Loc.T("此设备不支持自动旋转，正在打开显示设置"));
            await Task.Delay(650);
            if (_isShown && IsVisible)
            {
                await HideForActionAsync(150);
                SystemActions.OpenUri("ms-settings:display");
            }
            return;
        }
        bool targetLocked = !before.Locked;
        RotationButton.Tag = targetLocked ? "on" : "off"; // optimistic: light the tile up right now
        AppLog.Info($"Toggle clicked: RotationButton (was locked={before.Locked} -> {targetLocked})");
        bool ok = await Task.Run(() => RotationLockService.SetLocked(targetLocked));
        await Task.Delay(180); // let the shell apply the change before reading it back
        var after = await Task.Run(() => RotationLockService.GetState());
        RotationButton.Tag = after.Locked ? "on" : "off"; // trust the real state, not the request
        AppLog.Info($"Toggle RotationButton: ok={ok} locked={after.Locked} supported={after.Supported}");
        if (!ok || after.Locked != targetLocked)
        {
            ShowToast(global::TouchCenter.Services.Loc.T("无法切换旋转锁定，正在打开显示设置"));
            await Task.Delay(650);
            if (_isShown && IsVisible)
            {
                await HideForActionAsync(150);
                SystemActions.OpenUri("ms-settings:display");
            }
            return;
        }
        ShowToast(targetLocked ? global::TouchCenter.Services.Loc.T("旋转锁定已开启：屏幕方向已固定") : global::TouchCenter.Services.Loc.T("旋转锁定已关闭：屏幕可随设备旋转"));
    }

    /// <summary>File Explorer "single-click to open an item" (Folder Options switch), toggled directly.</summary>
    private void SingleClick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button managed) return;
        if (!ConsumeToggleClick(managed)) return; // one toggle per tap: swallow the promoted duplicate click
        try
        {
            bool target = !ShellPreferences.SingleClick;
            ShellPreferences.SingleClick = target;
            bool now = ShellPreferences.SingleClick;
            SingleClickButton.Tag = now ? "on" : "off";
            AppLog.Info($"SingleClick set {target} -> readback {now}");
            if (now != target)
                ShowToast(global::TouchCenter.Services.Loc.T("切换失败：系统未接受该设置"));
            else
                ShowToast(now
                    ? global::TouchCenter.Services.Loc.T("已开启「单击打开项目」：文件夹里点一下图标即可打开")
                    : global::TouchCenter.Services.Loc.T("已关闭「单击打开项目」：恢复双击打开"));
        }
        catch (Exception ex)
        {
            AppLog.Info("SingleClick toggle failed: " + ex.Message);
            ShowToast(global::TouchCenter.Services.Loc.T("切换失败"));
        }
    }

    /// <summary>Anti-mistouch switch: shield only the close button of maximized windows against touch.</summary>
    private void Guard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button) return;
        if (!ConsumeToggleClick(GuardButton)) return; // one toggle per tap: swallow the promoted duplicate click
        try
        {
            bool target = !SettingsStore.Current.CloseGuardEnabled;
            SettingsStore.Current.CloseGuardEnabled = target;
            SettingsStore.Save();
            if (target) CloseTouchGuard.Enable(); else CloseTouchGuard.Disable();
            GuardButton.Tag = target ? "on" : "off";
            AppLog.Info("Close guard -> " + target);
            ShowToast(target
                ? global::TouchCenter.Services.Loc.T("防误触已开启：最大化窗口的关闭按钮不响应触摸，鼠标仍可关闭")
                : global::TouchCenter.Services.Loc.T("防误触已关闭"));
        }
        catch (Exception ex)
        {
            AppLog.Info("Guard toggle failed: " + ex.Message);
            ShowToast(global::TouchCenter.Services.Loc.T("切换失败"));
        }
    }

    // ------------------------------------------------------------------ media

    private async Task RefreshMediaAsync()
    {
        if (_mediaBusy) return;
        _mediaBusy = true;
        try
        {
            var snap = await _media.RefreshAsync();
            if (!_isShown) return;
            ApplyMedia(snap);
        }
        catch (Exception ex)
        {
            AppLog.Info("RefreshMedia failed: " + ex.Message);
        }
        finally
        {
            _mediaBusy = false;
        }
    }

    private void ApplyMedia(MediaSnapshot snap)
    {
        bool has = snap.HasSession;
        if (!has)
        {
            MediaArtBackdrop.Visibility = Visibility.Collapsed;
            MediaEmptyPanel.Visibility = Visibility.Visible;
            MediaEmptyText.Text = global::TouchCenter.Services.Loc.T("暂无媒体");
            if (MediaCoverBackdrop.Source != null) MediaCoverBackdrop.Source = null;
            _lastThumbSig = null;
            MediaTitle.Text = "";
            MediaArtist.Text = "";
            PlayPauseGlyph.Text = GlyphPlay;
            PrevButton.IsEnabled = false;
            PlayPauseButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            return;
        }

        MediaEmptyPanel.Visibility = Visibility.Collapsed;
        MediaArtBackdrop.Visibility = Visibility.Visible;

        string title = (snap.Title ?? "").Trim();
        string artist = !string.IsNullOrWhiteSpace(snap.Artist) ? snap.Artist.Trim() : (snap.AlbumArtist ?? "").Trim();
        string app = FriendlyAppName(snap.SourceApp);

        if (string.IsNullOrEmpty(title))
            title = string.IsNullOrEmpty(app) ? global::TouchCenter.Services.Loc.T("正在播放") : app;
        if (string.IsNullOrEmpty(artist))
            artist = string.IsNullOrEmpty(app) || string.Equals(app, title, StringComparison.OrdinalIgnoreCase) ? global::TouchCenter.Services.Loc.T("系统媒体") : app;
        else if (!string.IsNullOrEmpty(app) && !string.Equals(app, artist, StringComparison.OrdinalIgnoreCase))
            artist = artist + " · " + app;

        MediaTitle.Text = title;
        MediaArtist.Text = artist;
        PlayPauseGlyph.Text = snap.IsPlaying ? GlyphPause : GlyphPlay;
        PrevButton.IsEnabled = snap.CanPrevious;
        PlayPauseButton.IsEnabled = snap.CanPlayPause;
        NextButton.IsEnabled = snap.CanNext;

        // Thumbnail: only decode when the bytes actually changed.
        if (snap.Thumbnail is { Length: > 0 } bytes)
        {
            string signature = bytes.Length + ":" + Convert.ToHexString(SHA1.HashData(bytes));
            if (!string.Equals(signature, _lastThumbSig, StringComparison.Ordinal))
            {
                _lastThumbSig = signature;
                try
                {
                    using var ms = new MemoryStream(bytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bmp.DecodePixelWidth = 256;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    MediaCoverBackdrop.Source = bmp;
                }
                catch (Exception ex)
                {
                    AppLog.Info("Media thumbnail decode failed: " + ex.Message);
                    MediaCoverBackdrop.Source = null;
                }
            }
        }
        else if (_lastThumbSig != null || MediaCoverBackdrop.Source != null)
        {
            _lastThumbSig = null;
            MediaCoverBackdrop.Source = null;
        }
    }

    private static string FriendlyAppName(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "";
        string s = aumid.Trim();
        if (s.Contains("ZuneMusic", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("MediaPlayer", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Groove", StringComparison.OrdinalIgnoreCase))
            return global::TouchCenter.Services.Loc.T("媒体播放器");
        if (s.StartsWith("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (s.Contains("chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (s.Contains("msedge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (s.Contains("firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (s.Contains("QQMusic", StringComparison.OrdinalIgnoreCase)) return global::TouchCenter.Services.Loc.T("QQ 音乐");
        if (s.Contains("CloudMusic", StringComparison.OrdinalIgnoreCase)) return global::TouchCenter.Services.Loc.T("网易云音乐");
        if (s.Contains("foobar", StringComparison.OrdinalIgnoreCase)) return "foobar2000";
        if (s.Contains("Kugou", StringComparison.OrdinalIgnoreCase)) return global::TouchCenter.Services.Loc.T("酷狗音乐");
        if (s.Contains("Kuwo", StringComparison.OrdinalIgnoreCase)) return global::TouchCenter.Services.Loc.T("酷我音乐");
        try { return Path.GetFileNameWithoutExtension(s); }
        catch { return s; }
    }

    private async void Prev_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _media.PreviousAsync();
            await Task.Delay(160);
        }
        catch (Exception ex) { AppLog.Info("Previous failed: " + ex.Message); }
        await RefreshMediaAsync();
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _media.TogglePlayPauseAsync();
            await Task.Delay(160);
        }
        catch (Exception ex) { AppLog.Info("PlayPause failed: " + ex.Message); }
        await RefreshMediaAsync();
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _media.NextAsync();
            await Task.Delay(160);
        }
        catch (Exception ex) { AppLog.Info("Next failed: " + ex.Message); }
        await RefreshMediaAsync();
    }

    // ------------------------------------------------------------------ quick launch

    private void ReloadLaunchers()
    {
        ResetLauncherDrag();
        var list = SettingsStore.Current.Launchers;
        var vms = list.Select(l => new LauncherVm(l)).ToList();
        LaunchersList.ItemsSource = null;
        LaunchersList.ItemsSource = vms;
        EmptyLauncherHint.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Launcher_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LauncherVm vm }) return;
        if (DateTime.UtcNow < _suppressLauncherClickUntil)
        {
            _suppressLauncherClickUntil = DateTime.MinValue;
            return;
        }
        AppLog.Info("Launcher clicked: " + vm.Model.Target);
        await HideForActionAsync(150);
        SystemActions.LaunchLauncher(vm.Model);
    }

    private void RemoveLauncher(LauncherVm vm)
    {
        var list = SettingsStore.Current.Launchers;
        if (list.Remove(vm.Model))
        {
            SettingsStore.Save();
            ReloadLaunchers();
            AppLog.Info("Launcher removed: " + vm.Model.Target);
        }
    }

    // Start Menu "Programs" folders: the current user's and the all-users one. No machine-specific path
    // is hardcoded; a missing folder is simply skipped.
    private static IEnumerable<string> StartMenuProgramFolders()
    {
        string? common = null, user = null;
        try { common = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms); } catch { }
        try { user = Environment.GetFolderPath(Environment.SpecialFolder.Programs); } catch { }
        if (!string.IsNullOrWhiteSpace(common) && Directory.Exists(common)) yield return common;
        if (!string.IsNullOrWhiteSpace(user) && Directory.Exists(user)
            && !string.Equals(user, common, StringComparison.OrdinalIgnoreCase)) yield return user;
    }

    /// <summary>Right-click on "+": open the Start Menu Programs folders in Explorer (all users + current user).</summary>
    private async void AddLauncher_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var folders = StartMenuProgramFolders().ToList();
        AppLog.Info("Start Menu programs folders opened: " + string.Join("; ", folders));
        if (folders.Count == 0)
        {
            MessageBox.Show(this, Loc.T("找不到开始菜单的「程序」文件夹。"), Loc.T("快捷启动"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await HideForActionAsync(120);
        foreach (string folder in folders) SystemActions.Run("explorer.exe", "\"" + folder + "\"");
    }

    private void AddLauncher_Click(object sender, RoutedEventArgs e)
    {
        _suppressAutoHide = true;
        _hideTimer.Stop();
        try
        {
            string? startDir = StartMenuProgramFolders().FirstOrDefault();
            var dialog = new OpenFileDialog
            {
                Title = global::TouchCenter.Services.Loc.T("添加到快捷启动（可多选）"),
                Filter = global::TouchCenter.Services.Loc.T("程序和快捷方式|*.exe;*.lnk;*.bat;*.cmd;*.com;*.msc;*.url|所有文件|*.*"),
                CheckFileExists = true,
                Multiselect = true,
                RestoreDirectory = true
            };
            if (startDir != null) dialog.InitialDirectory = startDir;
            bool? result = dialog.ShowDialog(this);
            if (result == true)
            {
                AddLaunchers(dialog.FileNames);
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("AddLauncher dialog failed: " + ex.Message);
        }
        finally
        {
            // Closing the file dialog can bounce activation back to whatever was in front before.
            // Ignore that bounce briefly and pull the panel back to the foreground.
            _suppressAutoHideUntil = DateTime.UtcNow.AddMilliseconds(900);
            _suppressAutoHide = false;
            if (_isShown) _ = ReassertForegroundAsync();
        }
    }

    private async Task ReassertForegroundAsync()
    {
        await Task.Delay(140);
        if (!_isShown || _menuOpen) return;
        Activate();
        if (_hwnd != IntPtr.Zero) WindowHelpers.ForceForeground(_hwnd);
    }

    // ---------------------------------------------------------------- drag & drop into quick launch

    private bool _quickLaunchDragActive;
    private bool _quickLaunchDragSuppressedAutoHide;

    private static bool HasFileDrop(DragEventArgs e)
    {
        try { return e.Data.GetDataPresent(DataFormats.FileDrop); }
        catch { return false; }
    }

    private static string[]? FileDropPaths(DragEventArgs e)
    {
        try { return e.Data.GetData(DataFormats.FileDrop) as string[]; }
        catch { return null; }
    }

    /// <summary>
    /// Keep the panel visible for the whole drag, even though the drag source (Explorer / the
    /// desktop) owns the activation. Without this a slow multi-file drag could lose the panel
    /// during the 190 ms deactivation collapse and the drop would land on the desktop instead.
    /// </summary>
    private void BeginQuickLaunchDragGuard()
    {
        if (_quickLaunchDragActive) return;
        _quickLaunchDragActive = true;
        _hideTimer.Stop();
        _quickLaunchDragSuppressedAutoHide = _suppressAutoHide;
        _suppressAutoHide = true;
    }

    /// <summary>End the drag guard; optionally arm the normal collapse when the panel lost focus.</summary>
    private void EndQuickLaunchDragGuard(bool scheduleWhenInactive)
    {
        if (!_quickLaunchDragActive) return;
        _quickLaunchDragActive = false;
        if (QuickLaunchArea != null) QuickLaunchArea.Opacity = 1.0;
        _suppressAutoHide = _quickLaunchDragSuppressedAutoHide;
        if (scheduleWhenInactive && _isShown && !IsActive && !_menuOpen && !_suppressAutoHide)
            ScheduleAutoHide();
    }

    private void QuickLaunch_DragEnter(object sender, DragEventArgs e)
    {
        if (!HasFileDrop(e)) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        BeginQuickLaunchDragGuard();
        if (QuickLaunchArea != null) QuickLaunchArea.Opacity = 0.78;
    }

    private void QuickLaunch_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasFileDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        BeginQuickLaunchDragGuard();
    }

    private void QuickLaunch_DragLeave(object sender, DragEventArgs e)
    {
        // Leaving only the quick-launch row is not the end of the drag: the window-level DragLeave
        // decides whether the pointer really left the panel (or the drag was cancelled).
        if (QuickLaunchArea != null) QuickLaunchArea.Opacity = 1.0;
    }

    private void QuickLaunch_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        EndQuickLaunchDragGuard(scheduleWhenInactive: false);
        if (!HasFileDrop(e)) return;
        if (FileDropPaths(e) is not { Length: > 0 } files) return;
        e.Effects = DragDropEffects.Copy;
        AppLog.Info($"Quick launch drop: {files.Length} item(s)");
        AddLaunchers(files);
        _suppressAutoHideUntil = DateTime.UtcNow.AddMilliseconds(1200);
        if (_isShown) _ = ReassertForegroundAsync();
    }

    // The whole panel is a drop target, not only the small quick-launch row. This also catches the
    // slightly-off drops that previously fell outside the row and did nothing.
    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        if (!HasFileDrop(e)) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        BeginQuickLaunchDragGuard();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasFileDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        BeginQuickLaunchDragGuard();
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        // DragLeave bubbles up even when only a child (the quick-launch row) is left. Keep the
        // guard while the pointer is still inside the panel and the button is still held.
        Point p = e.GetPosition(this);
        bool inside = p.X >= 0 && p.Y >= 0 && p.X < ActualWidth && p.Y < ActualHeight;
        if (inside && IsLeftMouseButtonDown()) return;
        EndQuickLaunchDragGuard(scheduleWhenInactive: true);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        EndQuickLaunchDragGuard(scheduleWhenInactive: false);
        if (!HasFileDrop(e)) return;
        if (FileDropPaths(e) is not { Length: > 0 } files) return;
        e.Effects = DragDropEffects.Copy;
        AppLog.Info($"Quick launch drop on panel: {files.Length} item(s)");
        AddLaunchers(files);
        _suppressAutoHideUntil = DateTime.UtcNow.AddMilliseconds(1200);
        if (_isShown) _ = ReassertForegroundAsync();
    }

    /// <summary>
    /// Add one or more files, shortcuts or folders to quick launch, keeping the given order and
    /// skipping any path that is already there (or repeated inside the same batch).
    /// </summary>
    private void AddLaunchers(IEnumerable<string> files)
    {
        try
        {
            var list = SettingsStore.Current.Launchers;
            var known = new HashSet<string>(
                list.Select(l => SafeFullPath(l.Target)).Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            int added = 0;
            foreach (string raw in files)
            {
                string full = SafeFullPath(raw);
                if (full.Length == 0) continue;
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    AppLog.Info("Launcher skipped (not found): " + raw);
                    continue;
                }
                if (!known.Add(full)) continue;

                bool isDir = Directory.Exists(full);
                string name = isDir
                    ? new DirectoryInfo(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name
                    : Path.GetFileNameWithoutExtension(full);
                if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(name)) name = full;

                list.Add(new LauncherItem
                {
                    Name = name,
                    Target = full,
                    Glyph = "\uE7F4"
                });
                added++;
                AppLog.Info("Launcher added: " + full);
            }
            if (added == 0) return;
            SettingsStore.Save();
            ReloadLaunchers();
        }
        catch (Exception ex)
        {
            AppLog.Info("AddLaunchers failed: " + ex.Message);
        }
    }

    private static string SafeFullPath(string? path)
    {
        try
        {
            string p = (path ?? "").Trim().Trim('"');
            return p.Length == 0 ? "" : Path.GetFullPath(p);
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ action tiles

    private void OpenQrScanner()
    {
        try
        {
            if (_scanner != null)
            {
                _scanner.Activate();
                return;
            }
            var scanner = new QrScannerWindow();
            scanner.Closed += (_, _) =>
            {
                if (ReferenceEquals(_scanner, scanner)) _scanner = null;
            };
            _scanner = scanner;
            scanner.Show();
            scanner.Activate();
            AppLog.Info("QR scanner opened");
        }
        catch (Exception ex)
        {
            AppLog.Info("OpenQrScanner failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Full-screen screenshot: close the control center first, let it disappear, capture the whole
    /// screen (all monitors) to Pictures\Screenshots, copy it to the clipboard and notify via tray balloon.
    /// The panel stays hidden; the next time it opens a short toast confirms where the file went.
    /// </summary>
    private async Task CaptureFullScreenAsync()
    {
        AppLog.Info("FullScreenShot requested");
        await HideForActionAsync(320);
        try
        {
            string path = ScreenshotService.SaveFullScreen(out int w, out int h);
            AppLog.Info($"FullScreenShot saved: {path} ({w}x{h})");
            ShowBarBadge?.Invoke("\uE740"); // same icon as the FullScreenShot tile
            if (SettingsStore.Current.ScreenshotTrayNotificationEnabled)
                TrayNotifier?.Invoke(global::TouchCenter.Services.Loc.T("触控中心 · 全屏截图已保存"), path);
            else
                AppLog.Info("FullScreenShot tray notification disabled");
        }
        catch (Exception ex)
        {
            AppLog.Info("FullScreenShot failed: " + ex.Message);
            _pendingShotNotice = null;
            ShowPanel();
            ShowToast(global::TouchCenter.Services.Loc.T("全屏截图失败：") + ex.Message);
        }
    }

    /// <summary>
    /// 截图 tile: close the panel and hide the bar line, then let the user pick a window / the desktop
    /// with a click or drag a freeform region on the overlay, adjust it, and confirm with ✔ (✖ / Esc /
    /// right-click cancels). The chosen physical-pixel rectangle is captured to Pictures\Screenshots,
    /// copied to the clipboard and reported like the full-screen shot.
    /// </summary>
    private async Task CaptureRegionAsync()
    {
        AppLog.Info("RegionCapture requested");
        HidePanelImmediate();
        SetBarHiddenForCapture?.Invoke(true);
        bool captured = false;
        try
        {
            await Task.Delay(140); // let the panel and the bar line disappear from the screen

            var overlay = new RegionCaptureWindow();
            overlay.ShowDialog();
            System.Drawing.Rectangle? picked = overlay.SelectedRectPx;
            if (picked is not { Width: >= 1, Height: >= 1 } area)
            {
                AppLog.Info("RegionCapture cancelled");
                return;
            }

            await Task.Delay(150); // let the overlay close before grabbing the pixels underneath
            string prefix = Loc.T("截图");
            var saved = await Task.Run(() =>
            {
                string p = ScreenshotService.SaveRegion(area, prefix, out int ww, out int hh);
                return (path: p, width: ww, height: hh);
            });
            AppLog.Info($"RegionCapture saved: {saved.path} ({saved.width}x{saved.height}) from {area.X},{area.Y} {area.Width}x{area.Height}");
            captured = true;
            if (SettingsStore.Current.ScreenshotTrayNotificationEnabled)
                TrayNotifier?.Invoke(Loc.T("触控中心 · 截图已保存"), saved.path);
            else
                AppLog.Info("RegionCapture tray notification disabled");
        }
        catch (Exception ex)
        {
            AppLog.Info("RegionCapture failed: " + ex.Message);
            _pendingShotNotice = null;
            ShowPanel();
            ShowToast(Loc.T("截图失败：") + ex.Message);
        }
        finally
        {
            SetBarHiddenForCapture?.Invoke(false);
            // The panel is already gone; pop the region-capture icon at the bar for a second.
            if (captured) ShowBarBadge?.Invoke("\uE8C6");
        }
    }

    /// <summary>
    /// Full-screen screenshot triggered by a long press on the top-edge pull bar. The panel is
    /// already hidden; the bar's visible line was hidden by the caller and is restored afterwards.
    /// Returns true when the screenshot was saved.
    /// </summary>
    public async Task<bool> CaptureFullScreenFromHandleAsync()
    {
        AppLog.Info("FullScreenShot requested (handle long-press)");
        await Task.Delay(180); // let the hidden bar vanish from the screen before capturing
        try
        {
            string path = ScreenshotService.SaveFullScreen(out int w, out int h);
            AppLog.Info($"FullScreenShot saved: {path} ({w}x{h})");
            _pendingShotNotice = global::TouchCenter.Services.Loc.T("全屏截图已保存：") + Path.GetFileName(path);
            if (SettingsStore.Current.ScreenshotTrayNotificationEnabled)
                TrayNotifier?.Invoke(global::TouchCenter.Services.Loc.T("触控中心 · 全屏截图已保存"), path);
            else
                AppLog.Info("FullScreenShot tray notification disabled");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("FullScreenShot failed: " + ex.Message);
            _pendingShotNotice = null;
            if (SettingsStore.Current.ScreenshotTrayNotificationEnabled)
                TrayNotifier?.Invoke(global::TouchCenter.Services.Loc.T("触控中心 · 全屏截图失败"), ex.Message);
            else
                AppLog.Info("FullScreenShot failure tray notification disabled");
            return false;
        }
    }

    private async void ActionTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (_arrangeMode) return; // in arrange mode tiles only drag, never act
        if (!ConsumeToggleClick(button)) return; // one action per tap: swallow the promoted duplicate click
        if (DateTime.UtcNow < _suppressTileClickUntil)
        {
            _suppressTileClickUntil = DateTime.MinValue;
            return; // the tap was consumed by a drag or a long-press menu
        }
        string name = button.Name;
        AppLog.Info("Tile clicked: " + name);

        try
        {
            // 基础设置 → 指定应用: a custom program / shortcut / protocol replaces the built-in action.
            if (TileAppOverride(name) is { } customApp)
            {
                await HideForActionAsync(150);
                AppLog.Info($"Tile {name}: launching custom app {customApp}");
                SystemActions.Run(customApp);
                return;
            }

            switch (name)
            {
                // Top media card
                // (PrevButton / PlayPauseButton / NextButton have their own handlers)

                // 6-column grid: capture / scan / tools
                case "ScreenshotButton":
                    await CaptureRegionAsync();
                    break;
                case "FullScreenShotButton":
                    await CaptureFullScreenAsync();
                    break;
                case "QuickFullScreenButton":
                    await HideForActionAsync(220); // let the previous foreground window take focus back first
                    if (!NativeMethods.SendShortcut(NativeMethods.VK_LMENU, NativeMethods.VK_RETURN)) // Alt+Enter
                        AppLog.Info("Quick full screen (Alt+Enter) failed");
                    break;
                case "ManageButton":
                    ShowTileAddMenu();
                    break;
                case "QrScanButton":
                    await HideForActionAsync(120);
                    OpenQrScanner();
                    break;
                case "CalcButton":
                    await HideForActionAsync(140);
                    SystemActions.Run("calc.exe");
                    break;
                case "CameraButton":
                    await HideForActionAsync(150);
                    if (!SystemActions.OpenUri("microsoft.windows.camera:"))
                        SystemActions.OpenUri("ms-settings:privacy-webcam");
                    break;
                case "PhotosButton":
                    await HideForActionAsync(140);
                    if (!SystemActions.OpenUri("ms-photos:"))
                        SystemActions.Run("explorer.exe", "\"" + Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) + "\"");
                    break;
                case "MicMuteButton":
                    OpenChooser(ChooserAudio, audioInput: false);
                    break;

                case "TaskViewButton":
                    await HideForActionAsync(190);
                    SystemActions.TaskView();
                    break;
                case "KeyboardButton":
                    await HideForActionAsync(180); // get the panel out of the way first
                    SystemActions.ToggleTouchKeyboard();
                    break;
                case "MagnifierButton":
                    await HideForActionAsync(140);
                    SystemActions.Run("magnify.exe");
                    break;
                case "ClipboardButton":
                    await HideForActionAsync(200);
                    if (!NativeMethods.SendShortcut(0x5B, 0x56)) // Win+V: clipboard history
                        SystemActions.OpenUri("ms-settings:clipboard");
                    break;
                case "ProjectButton":
                    await HideForActionAsync(200);
                    SystemActions.Project();
                    break;
                case "ConnectButton":
                    await HideForActionAsync(200);
                    SystemActions.ConnectFlyout();
                    break;

                case "ThisPcButton":
                    await HideForActionAsync(140);
                    SystemActions.Run("explorer.exe", "shell:MyComputerFolder");
                    break;
                case "RecycleButton":
                    await HideForActionAsync(140);
                    SystemActions.Run("explorer.exe", "shell:RecycleBinFolder");
                    break;
                case "SettingsButton":
                    await HideForActionAsync(150);
                    SystemActions.OpenUri("ms-settings:");
                    break;
                case "ControlPanelButton":
                    await HideForActionAsync(140);
                    SystemActions.Run("control.exe");
                    break;
                case "TerminalButton":
                    await HideForActionAsync(140);
                    SystemActions.OpenTerminal();
                    break;
                case "TaskManagerButton":
                    await HideForActionAsync(140);
                    SystemActions.Run("taskmgr.exe");
                    break;
                case "WinXButton":
                    await HideForActionAsync(200);
                    if (!NativeMethods.SendShortcut(0x5B, 0x58)) // Win+X: system quick link menu
                        SystemActions.OpenUri("ms-settings:");
                    break;
                case "RunDialogButton":
                    await HideForActionAsync(200);
                    if (!NativeMethods.SendShortcut(0x5B, 0x52)) // Win+R: Run dialog
                        SystemActions.Run("explorer.exe", "shell:AppsFolder");
                    break;
                case "NetworkSettingsButton":
                    await HideForActionAsync(150);
                    SystemActions.OpenUri("ms-settings:network");
                    break;
                case "VpnButton":
                    await HideForActionAsync(150);
                    SystemActions.OpenUriOr("ms-settings:network-vpn", "ms-settings:network");
                    break;
                default:
                    AppLog.Info("Unhandled tile: " + name);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"Tile {name} failed: {ex.Message}");
        }
    }
}
