using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TouchCenter.Interop;
using TouchCenter.Services;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Rectangle = System.Drawing.Rectangle;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;

namespace TouchCenter;

/// <summary>
/// Full-screen overlay for the 截图 tile. Everything here works in physical screen pixels and covers
/// the whole virtual screen (all monitors), so a 150% DPI display is no longer clipped to two thirds.
/// Click a window or the desktop to frame it, drag outside the frame to pick a freeform region,
/// resize the frame from its edges and drag inside it to move it. ✔ saves, ✖ / Esc / right-click cancels.
/// No annotation or editing tools: this is a plain screenshot picker.
/// </summary>
public sealed class RegionCaptureWindow : Window
{
    private enum DragMode { None, Create, Move, Resize }

    private enum Handle { None, Left, Top, Right, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

    private const int MinSizePx = 8;
    private const double DragThresholdDip = 3.0;

    private readonly Rectangle _virtualPx;
    private readonly RegionOverlayVisual _visual;
    private readonly string _hintIdle;
    private readonly string _hintSelected;
    private IntPtr _hwnd;
    private double _scale = 1.0;
    private bool _applyingBounds;
    private ScreenInterop.POINT _cursor;
    private Rectangle? _selectionPx;
    private Rectangle? _hoverPx;
    private DragMode _mode;
    private Handle _handle;
    private ScreenInterop.POINT _pressPx;
    private Rectangle _basePx;
    private bool _dragged;

    public Rectangle? SelectedRectPx { get; private set; }

    public RegionCaptureWindow()
    {
        _virtualPx = System.Windows.Forms.SystemInformation.VirtualScreen;
        if (_virtualPx.Width <= 0 || _virtualPx.Height <= 0)
            _virtualPx = new Rectangle(0, 0, 1024, 768);

        double systemScale = NativeMethods.GetDpiForSystem() / 96.0;
        if (systemScale < 0.5 || systemScale > 4.0) systemScale = 1.0;

        Title = "TouchCenterRegionCapture";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        Focusable = true;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // Initial WPF placement (DIPs). The real bounds are set in physical pixels once the handle exists.
        Left = Math.Floor(_virtualPx.X / systemScale);
        Top = Math.Floor(_virtualPx.Y / systemScale);
        Width = Math.Ceiling(_virtualPx.Width / systemScale);
        Height = Math.Ceiling(_virtualPx.Height / systemScale);

        _hintIdle = Loc.T("单击窗口或桌面选中 · 拖动框选区域 · Esc 或右键取消");
        _hintSelected = Loc.T("拖动边缘调整大小，拖动内部移动 · Esc 或右键取消");

        _visual = new RegionOverlayVisual
        {
            OriginPx = new System.Drawing.Point(_virtualPx.X, _virtualPx.Y),
            Focusable = true
        };
        Content = _visual;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyPhysicalBounds();
        };
        DpiChanged += (_, _) => ApplyPhysicalBounds();
        Loaded += (_, _) =>
        {
            ApplyPhysicalBounds();
            UpdateLayout();
            UpdateCursorPoint();
            UpdateHover();
            UpdateVisual();
            UpdateCursorAppearance();
            Activate();
            Keyboard.Focus(_visual);
            Focus();
        };
        Closed += (_, _) =>
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
        };

        PreviewMouseMove += OnMouseMove;
        PreviewMouseLeftButtonDown += OnMouseLeftDown;
        PreviewMouseLeftButtonUp += OnMouseLeftUp;
        PreviewMouseRightButtonDown += (_, e) => { e.Handled = true; Cancel(); };
        PreviewKeyDown += OnKeyDown;
        Deactivated += (_, _) =>
        {
            // A UAC prompt / Alt+Tab while selecting: keep the overlay above the desktop when we return.
            if (IsVisible) Topmost = true;
        };
    }

    private void ApplyPhysicalBounds()
    {
        if (_hwnd == IntPtr.Zero || _applyingBounds) return;
        _applyingBounds = true;
        try
        {
            uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
            double scale = dpi >= 48 ? dpi / 96.0 : 1.0;
            if (scale <= 0) scale = 1.0;
            _scale = scale;
            _visual.ScaleX = scale;
            _visual.ScaleY = scale;

            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST,
                _virtualPx.X, _virtualPx.Y, _virtualPx.Width, _virtualPx.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            _visual.InvalidateVisual();
        }
        finally
        {
            _applyingBounds = false;
        }
    }

    private Point CursorDip
    {
        get
        {
            double x = (_cursor.X - _virtualPx.X) / _scale;
            double y = (_cursor.Y - _virtualPx.Y) / _scale;
            return new Point(x, y);
        }
    }

    private void UpdateCursorPoint()
    {
        if (ScreenInterop.GetCursorPos(out ScreenInterop.POINT p))
        {
            _cursor = p;
        }
        else
        {
            Point dip = Mouse.GetPosition(this);
            _cursor = new ScreenInterop.POINT
            {
                X = (int)Math.Round(_virtualPx.X + dip.X * _scale),
                Y = (int)Math.Round(_virtualPx.Y + dip.Y * _scale)
            };
        }
    }

    /// <summary>Frames the window under the pointer, or the desktop (monitor work area) when there is none.</summary>
    private void UpdateHover()
    {
        if (_selectionPx != null)
        {
            if (_hoverPx != null) _hoverPx = null;
            return;
        }

        Rectangle? found = WindowRectAt(_cursor);
        if (found is null)
        {
            var mon = ScreenLayout.GetMonitor(_cursor.X, _cursor.Y);
            var work = Rectangle.FromLTRB(mon.Work.Left, mon.Work.Top, mon.Work.Right, mon.Work.Bottom);
            var clipped = Rectangle.Intersect(work, _virtualPx);
            if (clipped.Width >= 16 && clipped.Height >= 16) found = clipped;
        }

        if (found != _hoverPx)
        {
            _hoverPx = found;
        }
    }

    private Rectangle? WindowRectAt(ScreenInterop.POINT point)
    {
        IntPtr h = ScreenInterop.FindWindowAt(point.X, point.Y, _hwnd);
        if (h != IntPtr.Zero && ScreenInterop.TryGetWindowFrame(h, out ScreenInterop.RECT r))
        {
            var rect = Rectangle.Intersect(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), _virtualPx);
            if (rect.Width >= 16 && rect.Height >= 16) return rect;
        }
        return null;
    }

    /// <summary>Click: frame the window (or desktop) under the pointer; never capture immediately.</summary>
    private void SelectAtCursor()
    {
        Rectangle? rect = WindowRectAt(_cursor);
        if (rect is null)
        {
            var mon = ScreenLayout.GetMonitor(_cursor.X, _cursor.Y);
            var work = Rectangle.FromLTRB(mon.Work.Left, mon.Work.Top, mon.Work.Right, mon.Work.Bottom);
            var clipped = Rectangle.Intersect(work, _virtualPx);
            if (clipped.Width >= 16 && clipped.Height >= 16) rect = clipped;
        }

        if (rect is not { Width: >= 1, Height: >= 1 } area) return;
        _selectionPx = area;
        _hoverPx = null;
    }

    private void Confirm()
    {
        if (_selectionPx is not { Width: >= 2, Height: >= 2 } sel) return;
        Rectangle clamped = Rectangle.Intersect(sel, _virtualPx);
        if (clamped.Width < 2 || clamped.Height < 2) return;
        SelectedRectPx = clamped;
        try { Close(); } catch { }
    }

    private void Cancel()
    {
        SelectedRectPx = null;
        try { Close(); } catch { }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
        else if (e.Key == Key.Enter && _selectionPx != null)
        {
            e.Handled = true;
            Confirm();
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        UpdateCursorPoint();
        if (_mode != DragMode.None)
        {
            if (!_dragged)
            {
                double dx = (_cursor.X - _pressPx.X) / _scale;
                double dy = (_cursor.Y - _pressPx.Y) / _scale;
                if (Math.Abs(dx) >= DragThresholdDip || Math.Abs(dy) >= DragThresholdDip) _dragged = true;
            }
            if (_dragged) ApplyDrag();
            UpdateVisual();
            UpdateCursorAppearance();
            return;
        }

        UpdateHover();
        UpdateVisual();
        UpdateCursorAppearance();
        e.Handled = true;
    }

    private void OnMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        UpdateCursorPoint();
        Point dip = CursorDip;

        if (_selectionPx != null)
        {
            var toolbar = _visual.LayoutToolbar();
            if (toolbar.Pill.Width > 0)
            {
                if (toolbar.Check.Contains(dip)) { e.Handled = true; Confirm(); return; }
                if (toolbar.Cancel.Contains(dip)) { e.Handled = true; Cancel(); return; }
                if (toolbar.Pill.Contains(dip)) { e.Handled = true; return; }
            }

            _handle = HitHandleAt(_cursor);
            if (_handle != Handle.None)
            {
                _mode = DragMode.Resize;
                _basePx = _selectionPx.Value;
            }
            else if (_selectionPx.Value.Contains(_cursor.X, _cursor.Y))
            {
                _mode = DragMode.Move;
                _basePx = _selectionPx.Value;
            }
            else
            {
                _mode = DragMode.Create;
            }
        }
        else
        {
            _mode = DragMode.Create;
        }

        _pressPx = _cursor;
        _dragged = false;
        CaptureMouse();
        e.Handled = true;
        UpdateCursorAppearance();
    }

    private void OnMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode == DragMode.None) return;
        UpdateCursorPoint();
        e.Handled = true;

        DragMode mode = _mode;
        bool dragged = _dragged;
        _mode = DragMode.None;
        _handle = Handle.None;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (mode == DragMode.Create || mode == DragMode.Move)
        {
            // A plain click (or a one-pixel wobble) still means "frame the window / desktop under the pointer".
            if (!dragged || _selectionPx is not { Width: >= 4, Height: >= 4 })
                SelectAtCursor();
        }

        if (_selectionPx is { Width: < 1 } or { Height: < 1 }) _selectionPx = null;

        UpdateHover();
        UpdateVisual();
        UpdateCursorAppearance();
    }

    private void ApplyDrag()
    {
        switch (_mode)
        {
            case DragMode.Create:
            {
                var rect = Rectangle.FromLTRB(
                    Math.Min(_pressPx.X, _cursor.X), Math.Min(_pressPx.Y, _cursor.Y),
                    Math.Max(_pressPx.X, _cursor.X), Math.Max(_pressPx.Y, _cursor.Y));
                var clipped = Rectangle.Intersect(rect, _virtualPx);
                _selectionPx = clipped.Width > 0 && clipped.Height > 0 ? clipped : null;
                break;
            }
            case DragMode.Move:
            {
                int dx = _cursor.X - _pressPx.X;
                int dy = _cursor.Y - _pressPx.Y;
                int x = _basePx.X + dx;
                int y = _basePx.Y + dy;
                x = Clamp(x, _virtualPx.Left, _virtualPx.Right - _basePx.Width);
                y = Clamp(y, _virtualPx.Top, _virtualPx.Bottom - _basePx.Height);
                _selectionPx = new Rectangle(x, y, _basePx.Width, _basePx.Height);
                break;
            }
            case DragMode.Resize:
            {
                int l = _basePx.Left, t = _basePx.Top, r = _basePx.Right, b = _basePx.Bottom;
                int dx = _cursor.X - _pressPx.X;
                int dy = _cursor.Y - _pressPx.Y;
                if (_handle is Handle.Left or Handle.TopLeft or Handle.BottomLeft) l += dx;
                if (_handle is Handle.Right or Handle.TopRight or Handle.BottomRight) r += dx;
                if (_handle is Handle.Top or Handle.TopLeft or Handle.TopRight) t += dy;
                if (_handle is Handle.Bottom or Handle.BottomLeft or Handle.BottomRight) b += dy;

                l = Math.Max(_virtualPx.Left, Math.Min(l, r - MinSizePx));
                t = Math.Max(_virtualPx.Top, Math.Min(t, b - MinSizePx));
                r = Math.Min(_virtualPx.Right, Math.Max(r, l + MinSizePx));
                b = Math.Min(_virtualPx.Bottom, Math.Max(b, t + MinSizePx));
                _selectionPx = Rectangle.FromLTRB(l, t, r, b);
                break;
            }
        }
    }

    private static int Clamp(int value, int min, int max)
    {
        if (max < min) return min;
        return Math.Max(min, Math.Min(max, value));
    }

    private Handle HitHandleAt(ScreenInterop.POINT p)
    {
        if (_selectionPx is not { } s) return Handle.None;
        int tol = (int)Math.Round(9 * _scale);
        if (p.X < s.Left - tol || p.X > s.Right + tol) return Handle.None;
        if (p.Y < s.Top - tol || p.Y > s.Bottom + tol) return Handle.None;

        bool left = Math.Abs(p.X - s.Left) <= tol;
        bool right = Math.Abs(p.X - s.Right) <= tol;
        bool top = Math.Abs(p.Y - s.Top) <= tol;
        bool bottom = Math.Abs(p.Y - s.Bottom) <= tol;

        if (left && top) return Handle.TopLeft;
        if (right && top) return Handle.TopRight;
        if (left && bottom) return Handle.BottomLeft;
        if (right && bottom) return Handle.BottomRight;
        if (left) return Handle.Left;
        if (right) return Handle.Right;
        if (top) return Handle.Top;
        if (bottom) return Handle.Bottom;
        return Handle.None;
    }

    private void UpdateVisual()
    {
        Rectangle? selection = _selectionPx;
        Rectangle? highlight = selection is null ? _hoverPx : null;
        bool showToolbar = selection != null && _mode != DragMode.Create;
        string hint = selection is null || _mode == DragMode.Create ? _hintIdle : _hintSelected;

        bool changed = _visual.SelectionPx != selection
            || _visual.HighlightPx != highlight
            || _visual.ShowToolbar != showToolbar
            || !string.Equals(_visual.Hint, hint, StringComparison.Ordinal);

        _visual.SelectionPx = selection;
        _visual.HighlightPx = highlight;
        _visual.ShowToolbar = showToolbar;
        _visual.Hint = hint;

        var toolbar = _visual.LayoutToolbar();
        Point dip = CursorDip;
        bool checkHovered = toolbar.Pill.Width > 0 && toolbar.Check.Contains(dip);
        bool cancelHovered = toolbar.Pill.Width > 0 && toolbar.Cancel.Contains(dip);

        if (_visual.CheckHovered != checkHovered || _visual.CancelHovered != cancelHovered) changed = true;
        _visual.CheckHovered = checkHovered;
        _visual.CancelHovered = cancelHovered;

        if (changed) _visual.InvalidateVisual();
    }

    private void UpdateCursorAppearance()
    {
        if (_mode == DragMode.Create) { Cursor = Cursors.Cross; return; }
        if (_mode == DragMode.Move) { Cursor = Cursors.SizeAll; return; }
        if (_mode == DragMode.Resize) { Cursor = CursorForHandle(_handle); return; }

        if (_selectionPx != null)
        {
            var toolbar = _visual.LayoutToolbar();
            Point dip = CursorDip;
            if (toolbar.Pill.Width > 0 && (toolbar.Check.Contains(dip) || toolbar.Cancel.Contains(dip)))
            {
                Cursor = Cursors.Hand;
                return;
            }

            Handle h = HitHandleAt(_cursor);
            if (h != Handle.None) { Cursor = CursorForHandle(h); return; }
            if (_selectionPx.Value.Contains(_cursor.X, _cursor.Y)) { Cursor = Cursors.SizeAll; return; }
        }
        Cursor = Cursors.Cross;
    }

    private static Cursor CursorForHandle(Handle h) => h switch
    {
        Handle.Left or Handle.Right => Cursors.SizeWE,
        Handle.Top or Handle.Bottom => Cursors.SizeNS,
        Handle.TopLeft or Handle.BottomRight => Cursors.SizeNWSE,
        Handle.TopRight or Handle.BottomLeft => Cursors.SizeNESW,
        _ => Cursors.Cross
    };
}

internal readonly record struct ToolbarLayout(Rect Pill, Rect Check, Rect Cancel);

/// <summary>
/// Draws the dim layer, the frame hole (hovered window / desktop or the picked region), the hint pill,
/// the size badge and the ✔ / ✖ buttons. Button geometry is also exposed for hit testing.
/// </summary>
internal sealed class RegionOverlayVisual : FrameworkElement
{
    public double ScaleX { get; set; } = 1.0;
    public double ScaleY { get; set; } = 1.0;
    public System.Drawing.Point OriginPx { get; set; }
    public string Hint { get; set; } = "";
    public Rectangle? HighlightPx { get; set; }
    public Rectangle? SelectionPx { get; set; }
    public bool ShowToolbar { get; set; }
    public bool CheckHovered { get; set; }
    public bool CancelHovered { get; set; }

    private static readonly Brush DimBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0x00, 0x00, 0x00)));
    // Almost transparent, but non-zero alpha so the layered window still receives clicks inside the hole.
    private static readonly Brush HitBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00)));
    private static readonly Brush PillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE6, 0x14, 0x18, 0x20)));
    private static readonly Brush PillBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)));
    private static readonly Brush ButtonGlyphBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly Brush CheckBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0xF6)));
    private static readonly Brush CheckHoverBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0x93, 0xFF)));
    private static readonly Brush CancelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x42, 0x52)));
    private static readonly Brush CancelHoverBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4C, 0x55, 0x67)));
    private static readonly Pen BorderPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x4D, 0xA3, 0xFF))), 2.5));
    private static readonly Pen BorderOuterPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0x00, 0x00, 0x00))), 4.5));
    private static readonly DashStyle HoverDash = Freeze(new DashStyle(new double[] { 4, 3 }, 0));
    private static readonly Pen HoverPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xB0, 0x4D, 0xA3, 0xFF))), 1.6)
    {
        DashStyle = HoverDash
    });
    private static readonly Pen PillBorderPen = Freeze(new Pen(PillBorderBrush, 1));
    private static readonly Typeface TextFace = new("Microsoft YaHei UI");
    private static readonly Typeface GlyphFace = new("Segoe MDL2 Assets");

    private const double ButtonSize = 40;
    private const double ButtonGap = 10;
    private const double PillPad = 7;

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private Rect ToDip(Rectangle px)
    {
        double sx = ScaleX > 0 ? ScaleX : 1.0;
        double sy = ScaleY > 0 ? ScaleY : 1.0;
        return new Rect((px.X - OriginPx.X) / sx, (px.Y - OriginPx.Y) / sy, px.Width / sx, px.Height / sy);
    }

    /// <summary>Where the ✔ / ✖ pill goes for the current selection (DIPs relative to this element).</summary>
    public ToolbarLayout LayoutToolbar()
    {
        if (!ShowToolbar || SelectionPx is not { Width: > 0, Height: > 0 } sel) return default;
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return default;

        Rect selDip = ToDip(sel);
        double pillW = PillPad * 2 + ButtonSize * 2 + ButtonGap;
        double pillH = PillPad * 2 + ButtonSize;
        double x = selDip.Left + (selDip.Width - pillW) / 2;
        x = Math.Max(8, Math.Min(x, w - pillW - 8));
        double y = selDip.Bottom + 12;
        if (y + pillH > h - 8) y = selDip.Top - pillH - 12;
        if (y < 8) y = Math.Max(8, h - pillH - 8);

        var pill = new Rect(x, y, pillW, pillH);
        var check = new Rect(pill.Left + PillPad, pill.Top + PillPad, ButtonSize, ButtonSize);
        var cancel = new Rect(check.Right + ButtonGap, pill.Top + PillPad, ButtonSize, ButtonSize);
        return new ToolbarLayout(pill, check, cancel);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        Rect? hole = null;
        Rectangle? framePx = SelectionPx ?? HighlightPx;
        if (framePx is { Width: > 0, Height: > 0 } px)
        {
            Rect r = ToDip(px);
            r = Rect.Intersect(r, new Rect(0, 0, w, h));
            if (r.Width > 0 && r.Height > 0) hole = r;
        }

        // Dim everything outside the hole (EvenOdd) and keep the hole hit-testable.
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry(new Rect(0, 0, w, h)));
        if (hole is { Width: > 0, Height: > 0 } hr) group.Children.Add(new RectangleGeometry(hr));
        dc.DrawGeometry(DimBrush, null, group);

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (hole is { Width: > 0, Height: > 0 } hr2)
        {
            dc.DrawRectangle(HitBrush, null, hr2);
            dc.DrawRectangle(null, BorderOuterPen, hr2);
            dc.DrawRectangle(null, SelectionPx != null ? BorderPen : HoverPen, hr2);
        }

        if (!string.IsNullOrEmpty(Hint))
        {
            var text = new FormattedText(Hint, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                TextFace, 14, TextBrush, pixelsPerDip);
            double padX = 18, padY = 9;
            double boxW = Math.Min(text.Width + padX * 2, Math.Max(0, w - 16));
            double boxH = text.Height + padY * 2;
            double x = Math.Max(8, (w - boxW) / 2), y = 34;
            dc.DrawRoundedRectangle(PillBrush, PillBorderPen, new Rect(x, y, boxW, boxH), 12, 12);
            dc.DrawText(text, new Point(x + padX, y + padY));
        }

        if (SelectionPx is { Width: > 0, Height: > 0 } sel)
            DrawSelectionChrome(dc, sel, w, h, pixelsPerDip);

        if (ShowToolbar) DrawToolbar(dc, pixelsPerDip);
    }

    private void DrawSelectionChrome(DrawingContext dc, Rectangle px, double w, double h, double pixelsPerDip)
    {
        Rect dip = ToDip(px);

        // Size badge, top-left outside the frame when there is room, inside otherwise.
        string label = string.Format(CultureInfo.InvariantCulture, "{0} × {1}", px.Width, px.Height);
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            TextFace, 12.5, TextBrush, pixelsPerDip);
        double boxW = text.Width + 16, boxH = text.Height + 8;
        double bx = Math.Min(Math.Max(4, dip.Left), Math.Max(4, w - boxW - 4));
        double by = dip.Top - boxH - 6;
        if (by < 4) by = Math.Min(dip.Top + 4, h - boxH - 4);
        dc.DrawRoundedRectangle(PillBrush, PillBorderPen, new Rect(bx, by, boxW, boxH), 8, 8);
        dc.DrawText(text, new Point(bx + 8, by + 4));

        // Eight resize handles.
        const double half = 3.5;
        double cx0 = dip.Left, cx1 = dip.Left + dip.Width / 2, cx2 = dip.Right;
        double cy0 = dip.Top, cy1 = dip.Top + dip.Height / 2, cy2 = dip.Bottom;
        foreach (var (cx, cy) in new[]
        {
            (cx0, cy0), (cx1, cy0), (cx2, cy0),
            (cx0, cy1), (cx2, cy1),
            (cx0, cy2), (cx1, cy2), (cx2, cy2)
        })
        {
            Rect handle = new(cx - half, cy - half, half * 2, half * 2);
            handle.Intersect(new Rect(0, 0, w, h));
            if (handle.IsEmpty) continue;
            dc.DrawRectangle(TextBrush, null, handle);
            dc.DrawRectangle(null, BorderOuterPenThin, handle);
        }
    }

    private void DrawToolbar(DrawingContext dc, double pixelsPerDip)
    {
        var layout = LayoutToolbar();
        if (layout.Pill.Width <= 0) return;

        dc.DrawRoundedRectangle(PillBrush, PillBorderPen, layout.Pill, 26, 26);

        DrawButton(dc, layout.Check, CheckHovered, CheckBrush, CheckHoverBrush, "\uE73E", pixelsPerDip);
        DrawButton(dc, layout.Cancel, CancelHovered, CancelBrush, CancelHoverBrush, "\uE711", pixelsPerDip);
    }

    private static void DrawButton(DrawingContext dc, Rect r, bool hovered, Brush normal, Brush hover, string glyph, double pixelsPerDip)
    {
        dc.DrawEllipse(hovered ? hover : normal, null, new Point(r.Left + r.Width / 2, r.Top + r.Height / 2), r.Width / 2, r.Height / 2);
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            GlyphFace, 16, ButtonGlyphBrush, pixelsPerDip);
        dc.DrawText(text, new Point(
            r.Left + (r.Width - text.Width) / 2,
            r.Top + (r.Height - text.Height) / 2));
    }

    private static readonly Pen BorderOuterPenThin = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xAA, 0x00, 0x00, 0x00))), 1.2));
}
