using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using TouchCenter.Services;

namespace TouchCenter;

/// <summary>System tray icon + right-click menu. Lives for the whole process lifetime.</summary>
internal sealed class TrayHost : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Action _togglePanel;
    private readonly Action _showPanel;
    private readonly Action _openSettings;
    private readonly Action _exit;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private ContextMenuStrip _menu;
    private ToolStripMenuItem? _showItem;
    private ToolStripMenuItem? _settingsItem;
    private ToolStripMenuItem? _exitItem;
    private string? _showHotkey;
    private DateTime _lastClickUtc = DateTime.MinValue;
    private bool _disposed;

    public TrayHost(Action togglePanel, Action showPanel, Action openSettings, Action exit, Action? trayButtonDown = null)
    {
        _togglePanel = togglePanel;
        _showPanel = showPanel;
        _openSettings = openSettings;
        _exit = exit;
        _menu = BuildMenu();

        Icon? icon = LoadTrayIcon() ?? Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        icon ??= SystemIcons.Application;

        _icon = new NotifyIcon
        {
            Icon = icon,
            Text = TrayTooltip(),
            Visible = true,
            ContextMenuStrip = _menu
        };

        // A press on our own tray icon must not be mistaken for a click outside the panel.
        _icon.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) trayButtonDown?.Invoke();
        };

        _icon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var now = DateTime.UtcNow;
            if ((now - _lastClickUtc).TotalMilliseconds < 350) return;
            _lastClickUtc = now;
            _togglePanel();
        };
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();

        _showItem = new ToolStripMenuItem();
        _showItem.Click += (_, _) => _showPanel();

        _settingsItem = new ToolStripMenuItem();
        _settingsItem.Click += (_, _) => _openSettings();

        _exitItem = new ToolStripMenuItem();
        _exitItem.Click += (_, _) => _exit();

        // 开机自启 lives in Settings → 基础设置, the tray menu only keeps the panel / settings / exit actions.
        menu.Items.Add(_showItem);
        menu.Items.Add(_settingsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitItem);
        ApplyMenuTexts();
        return menu;
    }

    /// <summary>Update the existing tray menu items in place (no NotifyIcon / ContextMenuStrip churn on language switch).</summary>
    private void ApplyMenuTexts()
    {
        if (_showItem != null)
            _showItem.Text = _showHotkey != null ? Loc.F("显示控制中心  ({0})", _showHotkey) : Loc.T("显示控制中心");
        if (_settingsItem != null) _settingsItem.Text = Loc.T("设置…");
        if (_exitItem != null) _exitItem.Text = Loc.T("退出触控中心");
    }

    private string TrayTooltip()
    {
        string text = _showHotkey != null
            ? Loc.F("触控中心 — 点击图标、顶边下滑或按 {0}", _showHotkey)
            : Loc.T("触控中心 — 点击图标或从屏幕顶边向下滑");
        return text.Length <= 63 ? text : text.Substring(0, 63);
    }

    /// <summary>Show the user's "show panel" hotkey in the tray menu / tooltip; null hides it (no hardcoded keys).</summary>
    public void SetShowHotkey(string? hotkey)
    {
        if (_disposed) return;
        hotkey = string.IsNullOrWhiteSpace(hotkey) ? null : hotkey;
        if (string.Equals(_showHotkey, hotkey, StringComparison.Ordinal)) return;
        _showHotkey = hotkey;
        RefreshTexts();
    }

    private void RefreshTexts()
    {
        if (_disposed) return;
        try
        {
            // The hotkey change may come from another thread; marshal defensively.
            if (_uiContext != null && SynchronizationContext.Current != _uiContext)
            {
                _uiContext.Post(_ => RefreshTexts(), null);
                return;
            }
            ApplyMenuTexts();
            _icon.Text = TrayTooltip();
        }
        catch (Exception ex)
        {
            AppLog.Info("Tray text refresh failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Tray artwork (white line icon, distinct from the app icon). The multi-size file is an embedded
    /// resource; the small frame is picked on purpose so Windows does not shrink the 256 px one.
    /// </summary>
    private static Icon? LoadTrayIcon()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            using var rms = asm.GetManifestResourceStream(asm.GetName().Name + ".g.resources");
            if (rms == null) return null;
            using var reader = new System.Resources.ResourceReader(rms);
            System.IO.Stream? ico = null;
            foreach (System.Collections.DictionaryEntry entry in reader)
            {
                if (!string.Equals(entry.Key as string, "assets/tray.ico", StringComparison.OrdinalIgnoreCase)) continue;
                ico = entry.Value as System.IO.Stream;
                break;
            }
            if (ico == null) return null;
            // Ask for the tray's own size so the multi-size file hands out its small frame, not the 256 px one.
            return new Icon(ico, SystemInformation.SmallIconSize);
        }
        catch (Exception ex)
        {
            AppLog.Info("Tray icon load failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Show a tray balloon notification (used for "full-screen screenshot saved").</summary>
    public void ShowBalloon(string title, string text)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = ToolTipIcon.Info;
            _icon.ShowBalloonTip(4000);
        }
        catch (Exception ex)
        {
            AppLog.Info("ShowBalloon failed: " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _icon.Visible = false;
            _icon.Dispose();
        }
        catch { }
        try { _menu.Dispose(); } catch { }
    }
}
