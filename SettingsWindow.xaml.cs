using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using TouchCenter.Interop;
using TouchCenter.Services;

namespace TouchCenter;

/// <summary>
/// Settings window (left navigation + content pages, in the spirit of the TouchToys settings UI).
/// Every change is saved immediately and pushed to the live app through the <see cref="onChange"/> callback.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly Action _onChange;
    private readonly UpdateCheckPresenter _updates;
    private readonly HotkeyService? _hotkeys;
    private HotkeyAction? _recordingAction;
    private bool _loading;

    private static readonly HotkeyAction[] HotkeyActions =
    {
        HotkeyAction.ShowPanel, HotkeyAction.MuteSpeakers, HotkeyAction.MuteMic
    };

    internal SettingsWindow(Action onChange, bool startOnWelcome = false, HotkeyService? hotkeys = null)
    {
        InitializeComponent();
        TouchFeedbackGuard.Apply(this);
        // Touch scrolling for the page + direct finger dragging on the sliders (pausing the page pan
        // while a slider is held, otherwise the scroll viewer would steal a vertical slider drag).
        BodyScroll.PreviewTouchDown += BodyScroll_PreviewTouchDown;
        AttachSliderTouchDrag(OpacitySlider);
        AttachSliderTouchDrag(PositionSlider);
        AttachSliderTouchDrag(ThicknessSlider);
        AttachSliderTouchDrag(WidthSlider);
        _onChange = onChange;
        _hotkeys = hotkeys;
        RepoUrlText.Text = UpdateChecker.RepoUrl;
        // 检查更新 / repository live on the 关于 page only; the 欢迎 page is just the quick-start guide.
        _updates = new UpdateCheckPresenter(UpdateCheckButton, UpdateStatusText, OpenDownloadButton);
        PreviewKeyDown += Settings_PreviewKeyDown;
        Deactivated += (_, _) => CancelHotkeyRecording();
        Closed += (_, _) =>
        {
            PreviewKeyDown -= Settings_PreviewKeyDown;
        };
        LoadUi();
        UpdateCodeTexts();
        // First time Settings is opened after install/upgrade it lands on 欢迎 with the full guide unfolded;
        // every later time on 基础设置 (the guide stays folded when 欢迎 is opened from the left nav).
        SelectPage(startOnWelcome ? "welcome" : "basic");
        SetWelcomeGuideExpanded(startOnWelcome);
    }

    private static string VersionLabel()
    {
        return "v" + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.5.0");
    }

    /// <summary>Texts the window sets from code (XAML-bound texts refresh themselves on language change).</summary>
    private void UpdateCodeTexts()
    {
        string version = VersionLabel();
        VersionText.Text = version;
        AboutVersionText.Text = version + global::TouchCenter.Services.Loc.T(" · 触摸优先的 Windows 控制中心");
        SetWelcomeGuideExpanded(WelcomeGuidePanel.Visibility == Visibility.Visible);
        RefreshHotkeyUi();
    }

    private void LoadUi()
    {
        _loading = true;
        try
        {
            var s = SettingsStore.Current;
            StartupCheck.IsChecked = StartupManager.IsEnabled();
            bool globalPull = string.Equals(s.PullMode, "global", StringComparison.OrdinalIgnoreCase);
            PullGlobal.IsChecked = globalPull;
            PullHandle.IsChecked = !globalPull;
            double pct = Math.Clamp(Math.Round(s.HandleOpacity * 100), 10, 100);
            OpacitySlider.Value = pct;
            OpacityValue.Text = pct.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
            GuardCheck.IsChecked = s.CloseGuardEnabled;
            LongPressShotCheck.IsChecked = s.LongPressScreenshotEnabled;
            ShotBadgeCheck.IsChecked = s.LongPressScreenshotBadgeEnabled;
            ShotBadgeCheck.IsEnabled = s.LongPressScreenshotEnabled;
            ShotBadgeCheck.Opacity = s.LongPressScreenshotEnabled ? 1 : 0.4;
            ShotNotifyCheck.IsChecked = s.ScreenshotTrayNotificationEnabled;
            HandleEnabledCheck.IsChecked = s.HandleEnabled;
            double thick = double.IsNaN(s.HandleThicknessDip) ? 3.0 : Math.Clamp(s.HandleThicknessDip, 2.0, 8.0);
            ThicknessSlider.Value = Math.Round(thick);
            ThicknessValue.Text = ((int)Math.Round(thick)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            double wpct = double.IsNaN(s.HandleWidthPercent) ? 50.0 : Math.Clamp(Math.Round(s.HandleWidthPercent / 5) * 5, 20, 100);
            WidthSlider.Value = wpct;
            WidthValue.Text = ((int)wpct).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
            double pos = Math.Clamp(Math.Round(ScreenLayout.GetHandlePercent(s)), 0, 100);
            PositionSlider.Value = pos;
            PositionValue.Text = ((int)pos).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
            CaptionsCheck.IsChecked = s.ShowTileCaptions;
            string lang = Loc.NormalizeSetting(s.Language);
            LangSystem.IsChecked = lang == Loc.FollowSystem;
            LangZh.IsChecked = lang == Loc.SimplifiedChinese;
            LangEn.IsChecked = lang == Loc.English;
            HideFullscreenCheck.IsChecked = s.HideInFullscreen;
            foreach (var (name, box) in TileAppBoxes)
                box.Text = s.TileApps.TryGetValue(name, out string? app) ? app ?? "" : "";
            RefreshHotkeyUi();
        }
        finally
        {
            _loading = false;
        }
    }

    private Dictionary<string, TextBox>? _tileAppBoxes;
    private Dictionary<string, TextBox> TileAppBoxes => _tileAppBoxes ??= new()
    {
        ["ScreenshotButton"] = ScreenshotAppBox,
        ["CalcButton"] = CalcAppBox,
        ["CameraButton"] = CameraAppBox,
        ["PhotosButton"] = PhotosAppBox,
        ["MagnifierButton"] = MagnifierAppBox,
        ["ControlPanelButton"] = ControlPanelAppBox,
        ["TerminalButton"] = TerminalAppBox,
        ["TaskManagerButton"] = TaskManagerAppBox,
        ["SettingsButton"] = SettingsAppBox
    };

    private void Changed()
    {
        SettingsStore.Save();
        try { _onChange(); } catch (Exception ex) { AppLog.Info("Settings apply failed: " + ex.Message); }
    }

    // ---- window chrome ----

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyPage((sender as FrameworkElement)?.Tag as string ?? "basic");
    }

    /// <summary>Check a left-nav item and show its page (used for the initial page before Loaded).</summary>
    private void SelectPage(string tag)
    {
        RadioButton nav = tag switch
        {
            "welcome" => NavWelcome,
            "apps" => NavApps,
            "appearance" => NavAppearance,
            "about" => NavAbout,
            _ => NavBasic
        };
        nav.IsChecked = true;
        ApplyPage(nav.Tag as string ?? "basic");
    }

    private void ApplyPage(string tag)
    {
        PageWelcome.Visibility = tag == "welcome" ? Visibility.Visible : Visibility.Collapsed;
        PageBasic.Visibility = tag == "basic" ? Visibility.Visible : Visibility.Collapsed;
        PageApps.Visibility = tag == "apps" ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        try { BodyScroll.ScrollToTop(); } catch { }
    }

    // ---- welcome guide (collapsible) ----

    private void WelcomeGuideToggle_Click(object sender, RoutedEventArgs e)
    {
        SetWelcomeGuideExpanded(WelcomeGuidePanel.Visibility != Visibility.Visible);
    }

    /// <summary>Fold or unfold the full quick-start guide on the 欢迎 page.</summary>
    private void SetWelcomeGuideExpanded(bool expanded)
    {
        WelcomeGuidePanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        WelcomeGuideHint.Text = expanded ? global::TouchCenter.Services.Loc.T("收起") : global::TouchCenter.Services.Loc.T("展开");
        WelcomeGuideChevron.Text = expanded ? "\uE70E" : "\uE70D";
    }

    // ---- basic ----

    private void StartupCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = StartupCheck.IsChecked == true;
        try
        {
            StartupManager.SetEnabled(want);
            AppLog.Info("Settings: startup=" + want);
        }
        catch (Exception ex)
        {
            AppLog.Info("Settings: startup toggle failed: " + ex.Message);
            MessageBox.Show(global::TouchCenter.Services.Loc.T("无法修改开机自启：") + ex.Message, global::TouchCenter.Services.Loc.T("触控中心"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        StartupCheck.IsChecked = StartupManager.IsEnabled();
    }

    private void Pull_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        string mode = PullGlobal.IsChecked == true ? "global" : "handle";
        if (SettingsStore.Current.PullMode == mode) return;
        SettingsStore.Current.PullMode = mode;
        AppLog.Info("Settings: pull mode=" + mode);
        Changed();
    }

    // ---- language (saved immediately, applied after restart) ----

    private void ShowLanguageRestartHintIfNeeded(string setting)
    {
        string target = Loc.EffectiveFor(setting);
        if (string.Equals(target, Loc.EffectiveLanguage, StringComparison.OrdinalIgnoreCase)) return;
        AppLog.Info("Settings: language saved, restart required (current=" + Loc.EffectiveLanguage + ", next=" + target + ")");
        MessageBox.Show(this,
            global::TouchCenter.Services.Loc.T("语言设置已保存，请重启触控中心后生效。"),
            global::TouchCenter.Services.Loc.T("界面语言"),
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Language_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        string lang = LangEn.IsChecked == true ? Loc.English
            : (LangZh.IsChecked == true ? Loc.SimplifiedChinese : Loc.FollowSystem);
        if (string.Equals(Loc.NormalizeSetting(SettingsStore.Current.Language), lang, StringComparison.Ordinal)) return;
        SettingsStore.Current.Language = lang;
        AppLog.Info("Settings: language=" + lang);
        SettingsStore.Save();
        // Deliberately no live switch: applying a new language in-place rebuilds the whole UI
        // and can freeze WPF. Keep the current UI and apply the saved setting on next launch.
        ShowLanguageRestartHintIfNeeded(lang);
    }

    // ---- fullscreen hiding ----

    private void HideFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.HideInFullscreen = HideFullscreenCheck.IsChecked == true;
        AppLog.Info("Settings: hide in fullscreen=" + SettingsStore.Current.HideInFullscreen);
        Changed();
    }

    // ---- global hotkey recorder ----

    private static HotkeyAction? HotkeyActionFromTag(object? tag) => (tag as string) switch
    {
        "ShowPanel" => HotkeyAction.ShowPanel,
        "MuteSpeakers" => HotkeyAction.MuteSpeakers,
        "MuteMic" => HotkeyAction.MuteMic,
        _ => null
    };

    private Button? HotkeyButtonFor(HotkeyAction action) => action switch
    {
        HotkeyAction.ShowPanel => HotkeyShowButton,
        HotkeyAction.MuteSpeakers => HotkeySpeakersButton,
        _ => HotkeyMicButton
    };

    private TextBlock? HotkeyStatusFor(HotkeyAction action) => action switch
    {
        HotkeyAction.ShowPanel => HotkeyShowStatus,
        HotkeyAction.MuteSpeakers => HotkeySpeakersStatus,
        _ => HotkeyMicStatus
    };

    private void RefreshHotkeyUi()
    {
        if (HotkeyShowButton == null) return;
        foreach (HotkeyAction action in HotkeyActions)
        {
            Button? button = HotkeyButtonFor(action);
            if (button == null) continue;
            if (_recordingAction == action)
            {
                button.Uid = "recording";
                button.Content = global::TouchCenter.Services.Loc.T("请按下组合键…");
                continue;
            }
            button.Uid = "";
            string combo = HotkeyService.GetSetting(action);
            button.Content = string.IsNullOrWhiteSpace(combo) ? global::TouchCenter.Services.Loc.T("未设置") : combo;
            string failure = "";
            if (_hotkeys != null && _hotkeys.Failures.TryGetValue(action, out string? f)) failure = f ?? "";
            ShowHotkeyStatus(action, failure, error: true);
        }
    }

    private void ShowHotkeyStatus(HotkeyAction action, string text, bool error)
    {
        TextBlock? tb = HotkeyStatusFor(action);
        if (tb == null) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            tb.Visibility = Visibility.Collapsed;
            tb.Text = "";
            return;
        }
        tb.Text = text;
        tb.Foreground = new SolidColorBrush(error ? Color.FromRgb(0xFF, 0xB3, 0x8A) : Color.FromRgb(0xBF, 0xDF, 0xFF));
        tb.Visibility = Visibility.Visible;
    }

    private void StartHotkeyRecording(HotkeyAction action)
    {
        _recordingAction = action;
        AppLog.Info("Settings: hotkey recording started for " + action);
        RefreshHotkeyUi();
        ShowHotkeyStatus(action, Loc.T("正在录制：请按下组合键（Esc 取消）"), error: false);
        try { Activate(); } catch { }
    }

    private void CancelHotkeyRecording()
    {
        if (_recordingAction == null) return;
        _recordingAction = null;
        RefreshHotkeyUi();
    }

    private void HotkeyRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not Button { Tag: string tag }) return;
        HotkeyAction? action = HotkeyActionFromTag(tag);
        if (action == null) return;
        if (_recordingAction == action) CancelHotkeyRecording();
        else StartHotkeyRecording(action.Value);
    }

    private void HotkeyClear_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not FrameworkElement { Tag: string tag }) return;
        HotkeyAction? action = HotkeyActionFromTag(tag);
        if (action != null) ClearHotkey(action.Value);
    }

    private void HotkeyClear_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button button) return;
        HotkeyAction? action = HotkeyActionFromTag(button.Tag);
        if (action != null) ClearHotkey(action.Value);
    }

    private void ClearHotkey(HotkeyAction action)
    {
        if (_recordingAction == action) _recordingAction = null;
        if (_hotkeys == null) { RefreshHotkeyUi(); return; }
        string? error = _hotkeys.TrySetHotkey(action, "");
        RefreshHotkeyUi();
        if (error != null)
        {
            ShowHotkeyStatus(action, error, error: true);
            return;
        }
        AppLog.Info($"Settings: hotkey {action} cleared");
        ShowHotkeyStatus(action, global::TouchCenter.Services.Loc.T("已清除快捷键"), error: false);
    }

    private static string DescribeModifiers(ModifierKeys mods)
    {
        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");
        return string.Join("+", parts);
    }

    /// <summary>While a recorder box is waiting: read the next non-modifier key + held modifiers as the new combo.</summary>
    private void Settings_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingAction is not { } action) return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CancelHotkeyRecording();
            return;
        }
        if (HotkeyService.IsModifierKey(key))
        {
            Button? button = HotkeyButtonFor(action);
            string preview = DescribeModifiers(Keyboard.Modifiers);
            if (button != null)
                button.Content = preview.Length > 0 ? preview + "+…" : global::TouchCenter.Services.Loc.T("请按下组合键…");
            return;
        }
        if (!HotkeyService.TryFromWpfKey(key, Keyboard.Modifiers, out _, out string combo))
        {
            ShowHotkeyStatus(action, global::TouchCenter.Services.Loc.T("此按键不支持，请换一个组合"), error: true);
            return;
        }
        _recordingAction = null;
        if (_hotkeys == null)
        {
            RefreshHotkeyUi();
            ShowHotkeyStatus(action, global::TouchCenter.Services.Loc.T("无法注册全局快捷键"), error: true);
            return;
        }
        string? error = _hotkeys.TrySetHotkey(action, combo);
        RefreshHotkeyUi();
        if (error != null)
        {
            AppLog.Info($"Settings: hotkey {action} = {combo} rejected: {error}");
            ShowHotkeyStatus(action, error, error: true);
        }
        else
        {
            AppLog.Info($"Settings: hotkey {action} = {combo}");
            ShowHotkeyStatus(action, global::TouchCenter.Services.Loc.T("已保存快捷键"), error: false);
        }
    }

    // ---- appearance ----

    private void HandleEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.HandleEnabled = HandleEnabledCheck.IsChecked == true;
        AppLog.Info("Settings: handle enabled=" + SettingsStore.Current.HandleEnabled);
        Changed();
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded || ThicknessValue == null) return;
        int thick = (int)Math.Round(Math.Clamp(e.NewValue, 2, 8));
        ThicknessValue.Text = thick.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SettingsStore.Current.HandleThicknessDip = thick;
        Changed();
    }

    private void WidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded || WidthValue == null) return;
        int pct = (int)Math.Round(Math.Clamp(e.NewValue, 20, 100));
        WidthValue.Text = pct.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        SettingsStore.Current.HandleWidthPercent = pct;
        Changed();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded || OpacityValue == null) return;
        int pct = (int)Math.Round(Math.Clamp(e.NewValue, 10, 100));
        OpacityValue.Text = pct.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        SettingsStore.Current.HandleOpacity = pct / 100.0;
        Changed();
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded || PositionValue == null) return;
        int pct = (int)Math.Round(Math.Clamp(e.NewValue, 0, 100));
        PositionValue.Text = pct.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        ScreenLayout.SetHandlePercent(SettingsStore.Current, pct);
        Changed();
    }

    // ---- touch scrolling / slider dragging (same approach as the main panel's sliders) ----

    private Slider? _dragSlider;
    private TouchDevice? _dragTouch;
    private bool _panPausedForSlider;

    private void AttachSliderTouchDrag(Slider slider)
    {
        slider.PreviewTouchDown += Slider_PreviewTouchDown;
        slider.PreviewTouchMove += Slider_PreviewTouchMove;
        slider.PreviewTouchUp += Slider_PreviewTouchUp;
        slider.LostTouchCapture += Slider_LostTouchCapture;
    }

    /// <summary>Tunnel-phase: a touch about to land on a slider must drag that slider, not scroll the page.</summary>
    private void BodyScroll_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (_dragSlider == null && IsInsideSettingsSlider(e.OriginalSource as DependencyObject))
            PausePanningForSlider();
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

    private bool IsInsideSettingsSlider(DependencyObject? source)
    {
        int guard = 0;
        while (source != null && guard++ < 64)
        {
            if (ReferenceEquals(source, OpacitySlider) || ReferenceEquals(source, PositionSlider)
                || ReferenceEquals(source, ThicknessSlider) || ReferenceEquals(source, WidthSlider)) return true;
            source = GetParentSafe(source);
        }
        return false;
    }

    private void PausePanningForSlider()
    {
        if (_panPausedForSlider) return;
        BodyScroll.PanningMode = PanningMode.None;
        _panPausedForSlider = true;
    }

    private void RestorePanningAfterSlider()
    {
        if (!_panPausedForSlider) return;
        BodyScroll.PanningMode = PanningMode.VerticalOnly;
        _panPausedForSlider = false;
    }

    private void Slider_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled) return;
        if (_dragSlider != null)
        {
            e.Handled = true; // one slider drag at a time
            return;
        }
        _dragSlider = slider;
        _dragTouch = e.TouchDevice;
        PausePanningForSlider();
        try { slider.CaptureTouch(e.TouchDevice); } catch { }
        UpdateSliderFromTouch(slider, e.GetTouchPoint(slider).Position.X);
        e.Handled = true;
    }

    private void Slider_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (_dragSlider == null || !ReferenceEquals(e.TouchDevice, _dragTouch) || sender is not Slider slider) return;
        UpdateSliderFromTouch(slider, e.GetTouchPoint(slider).Position.X);
        e.Handled = true;
    }

    private void Slider_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (_dragSlider == null || !ReferenceEquals(e.TouchDevice, _dragTouch)) return;
        if (sender is Slider slider) UpdateSliderFromTouch(slider, e.GetTouchPoint(slider).Position.X);
        EndSliderTouch(e.TouchDevice, releaseCapture: true);
        e.Handled = true;
    }

    private void Slider_LostTouchCapture(object? sender, TouchEventArgs e)
    {
        if (_dragSlider == null || !ReferenceEquals(e.TouchDevice, _dragTouch)) return;
        EndSliderTouch(e.TouchDevice, releaseCapture: false);
    }

    /// <summary>Map the finger's X position on the slider track to its integer value.</summary>
    private void UpdateSliderFromTouch(Slider slider, double x)
    {
        double width = slider.ActualWidth;
        if (width <= 1) return;
        const double thumbWidth = 16.0; // ThinSlider thumb
        double usable = Math.Max(1.0, width - thumbWidth);
        double rel = Math.Clamp((x - thumbWidth / 2.0) / usable, 0.0, 1.0);
        double raw = slider.Minimum + (slider.Maximum - slider.Minimum) * rel;
        double step = slider.TickFrequency > 0 ? slider.TickFrequency : 1;
        double snapped = Math.Round(raw / step) * step;
        snapped = Math.Clamp(snapped, slider.Minimum, slider.Maximum);
        if (Math.Abs(slider.Value - snapped) > 0.0001) slider.Value = snapped;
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
        RestorePanningAfterSlider();
    }

    private void Captions_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.ShowTileCaptions = CaptionsCheck.IsChecked == true;
        AppLog.Info("Settings: tile captions=" + SettingsStore.Current.ShowTileCaptions);
        Changed();
    }

    // ---- guard (防误触 card lives on the 基础设置 page now) ----

    private void GuardCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.CloseGuardEnabled = GuardCheck.IsChecked == true;
        AppLog.Info("Settings: close guard=" + SettingsStore.Current.CloseGuardEnabled);
        Changed();
    }

    // ---- 截图（长按横条截图 / 截图后的图标提示 / 系统通知） ----

    private void LongPressShot_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = LongPressShotCheck.IsChecked == true;
        SettingsStore.Current.LongPressScreenshotEnabled = on;
        ShotBadgeCheck.IsEnabled = on;
        ShotBadgeCheck.Opacity = on ? 1 : 0.4;
        AppLog.Info("Settings: long-press screenshot=" + on);
        Changed();
    }

    private void ShotBadge_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.LongPressScreenshotBadgeEnabled = ShotBadgeCheck.IsChecked == true;
        AppLog.Info("Settings: screenshot badge=" + SettingsStore.Current.LongPressScreenshotBadgeEnabled);
        Changed();
    }

    private void ShotNotify_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.ScreenshotTrayNotificationEnabled = ShotNotifyCheck.IsChecked == true;
        AppLog.Info("Settings: screenshot tray notification=" + SettingsStore.Current.ScreenshotTrayNotificationEnabled);
        Changed();
    }

    // ---- 指定应用：每个系统磁贴可改启动的程序 / 快捷方式 / 协议 ----

    private void TileAppBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || sender is not TextBox { Tag: string name } box) return;
        var map = SettingsStore.Current.TileApps;
        string value = box.Text.Trim();
        if (string.IsNullOrEmpty(value))
        {
            map.Remove(name);
        }
        else
        {
            if (map.TryGetValue(name, out string? old) && old == value) return;
            map[name] = value;
        }
        SettingsStore.Save(); // read live by the panel on the next tile click, no rebuild needed
    }

    private void TileAppBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || !TileAppBoxes.TryGetValue(name, out TextBox? box)) return;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = global::TouchCenter.Services.Loc.T("选择要启动的程序"),
                Filter = global::TouchCenter.Services.Loc.T("程序和快捷方式|*.exe;*.lnk;*.bat;*.cmd;*.com|所有文件|*.*"),
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true
            };
            if (!string.IsNullOrWhiteSpace(box.Text) && File.Exists(box.Text)) dialog.InitialDirectory = Path.GetDirectoryName(box.Text);
            if (dialog.ShowDialog(this) == true)
            {
                box.Text = dialog.FileName;
                box.CaretIndex = box.Text.Length;
                AppLog.Info($"Settings: tile app {name} = {dialog.FileName}");
                SettingsStore.Save();
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Settings: pick tile app failed: " + ex.Message);
        }
    }

    private void TileAppClear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || !TileAppBoxes.TryGetValue(name, out TextBox? box)) return;
        box.Text = "";
        AppLog.Info($"Settings: tile app {name} cleared");
    }

    // ---- about ----

    private void OpenSettingsFolder_Click(object sender, RoutedEventArgs e)
    {
        string dir = Path.GetDirectoryName(SettingsStore.SettingsFilePath) ?? "";
        if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        string log = AppLog.LogPath;
        if (File.Exists(log)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{log}\"") { UseShellExecute = true });
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e)
    {
        UpdateChecker.OpenUrl(UpdateChecker.RepoUrl);
    }

    private void CopyRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(UpdateChecker.RepoUrl);
            _updates.ShowInfo(global::TouchCenter.Services.Loc.T("已复制仓库地址"));
            AppLog.Info("Settings: repo url copied");
        }
        catch (Exception ex)
        {
            AppLog.Info("Settings: copy repo url failed: " + ex.Message);
            _updates.ShowInfo(global::TouchCenter.Services.Loc.T("复制失败，请点「打开仓库」在浏览器地址栏复制"));
        }
    }

    private void ExportSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = global::TouchCenter.Services.Loc.T("导出设置"),
            Filter = global::TouchCenter.Services.Loc.T("触控中心设置 (*.json)|*.json|所有文件|*.*"),
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = global::TouchCenter.Services.Loc.F("TouchCenter-设置-{0:yyyyMMdd}.json",DateTime.Now),
            RestoreDirectory = true
        };
        try
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (Directory.Exists(docs)) dialog.InitialDirectory = docs;
        }
        catch { }
        if (dialog.ShowDialog(this) != true) return;
        if (SettingsStore.TryExport(dialog.FileName, out string error))
        {
            ShowBackupStatus(global::TouchCenter.Services.Loc.T("已导出到：") + dialog.FileName, success: true);
        }
        else
        {
            ShowBackupStatus(global::TouchCenter.Services.Loc.T("导出失败：") + error, success: false);
            MessageBox.Show(this, global::TouchCenter.Services.Loc.T("导出设置失败：\n") + error, global::TouchCenter.Services.Loc.T("触控中心"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = global::TouchCenter.Services.Loc.T("导入设置"),
            Filter = global::TouchCenter.Services.Loc.T("触控中心设置 (*.json)|*.json|所有文件|*.*"),
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != true) return;
        var confirm = MessageBox.Show(this,
            global::TouchCenter.Services.Loc.T("导入后将用该文件的内容替换当前的全部设置（按钮布局、横条固定状态与位置、各类开关、指定应用、快捷启动、界面语言、全屏时隐藏与全局快捷键）。\n\n确定要导入吗？"),
            global::TouchCenter.Services.Loc.T("导入设置"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;
        if (SettingsStore.TryImport(dialog.FileName, out string error))
        {
            Changed();
            LoadUi();
            ShowBackupStatus(global::TouchCenter.Services.Loc.T("已导入并应用：") + dialog.FileName, success: true);
            ShowLanguageRestartHintIfNeeded(SettingsStore.Current.Language);
        }
        else
        {
            ShowBackupStatus(global::TouchCenter.Services.Loc.T("导入失败：") + error, success: false);
            MessageBox.Show(this, global::TouchCenter.Services.Loc.T("导入设置失败：\n") + error, global::TouchCenter.Services.Loc.T("触控中心"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowBackupStatus(string text, bool success)
    {
        if (BackupStatusText == null) return;
        BackupStatusText.Text = text;
        BackupStatusText.Foreground = new SolidColorBrush(success
            ? Color.FromRgb(0x9B, 0xE8, 0xC4)
            : Color.FromRgb(0xFF, 0xB3, 0x8A));
        BackupStatusText.Visibility = Visibility.Visible;
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            global::TouchCenter.Services.Loc.T("确定要清除所有设置并恢复默认吗？\n\n包括：按钮布局与隐藏按钮、横条透明度、横条固定状态与位置、顶边下拉方式、防误触开关、截图与通知开关、指定应用、快捷启动、界面语言、全屏时隐藏与全局快捷键。"),
            global::TouchCenter.Services.Loc.T("重置所有设置"), MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;
        SettingsStore.ResetToDefaults();
        AppLog.Info("Settings: reset to defaults");
        Changed();
        LoadUi();
        ShowLanguageRestartHintIfNeeded(SettingsStore.Current.Language);
    }
}
