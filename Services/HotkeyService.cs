using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using TouchCenter.Interop;

namespace TouchCenter.Services;

internal enum HotkeyAction
{
    ShowPanel,
    MuteSpeakers,
    MuteMic
}

/// <summary>
/// System-wide hotkeys (user-recorded, all unbound by default). Uses RegisterHotKey on a message-only
/// window, so it works the same before and after autostart. Registration failures (already taken by
/// Windows or another program) are reported per action instead of silently falling back to another key.
/// </summary>
internal sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int IdShowPanel = 0x7D01;
    private const int IdMuteSpeakers = 0x7D02;
    private const int IdMuteMic = 0x7D03;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private readonly HwndSource? _source;
    private readonly IntPtr _hwnd;
    private readonly Action _showPanel;
    private readonly Action _muteSpeakers;
    private readonly Action _muteMic;
    private readonly Dictionary<int, (uint Mods, uint Vk, HotkeyAction Action)> _registered = new();
    private readonly Dictionary<HotkeyAction, string> _failures = new();
    private bool _disposed;

    /// <summary>Raised after the active bindings changed (tray tooltip / settings UI refresh).</summary>
    public event Action? Changed;

    public IReadOnlyDictionary<HotkeyAction, string> Failures => _failures;

    public HotkeyService(Action showPanel, Action muteSpeakers, Action muteMic)
    {
        _showPanel = showPanel;
        _muteSpeakers = muteSpeakers;
        _muteMic = muteMic;
        try
        {
            var parameters = new HwndSourceParameters("TouchCenterHotkeySink")
            {
                Width = 0,
                Height = 0,
                PositionX = 0,
                PositionY = 0,
                WindowStyle = 0,
                ParentWindow = (IntPtr)(-3) // HWND_MESSAGE
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);
            _hwnd = _source.Handle;
        }
        catch (Exception ex)
        {
            AppLog.Info("Hotkey sink creation failed: " + ex.Message);
            _hwnd = IntPtr.Zero;
        }
        ApplyFromSettings();
    }

    public static string GetSetting(HotkeyAction action)
    {
        var s = SettingsStore.Current;
        return action switch
        {
            HotkeyAction.ShowPanel => s.HotkeyShowPanel ?? "",
            HotkeyAction.MuteSpeakers => s.HotkeyMuteSpeakers ?? "",
            HotkeyAction.MuteMic => s.HotkeyMuteMic ?? "",
            _ => ""
        };
    }

    private static void SetSetting(HotkeyAction action, string value)
    {
        var s = SettingsStore.Current;
        switch (action)
        {
            case HotkeyAction.ShowPanel: s.HotkeyShowPanel = value; break;
            case HotkeyAction.MuteSpeakers: s.HotkeyMuteSpeakers = value; break;
            case HotkeyAction.MuteMic: s.HotkeyMuteMic = value; break;
        }
    }

    public static string ActionName(HotkeyAction action) => action switch
    {
        HotkeyAction.ShowPanel => Loc.T("唤出面板"),
        HotkeyAction.MuteSpeakers => Loc.T("扬声器静音"),
        HotkeyAction.MuteMic => Loc.T("麦克风静音"),
        _ => ""
    };

    /// <summary>Re-register every configured hotkey from the current settings.</summary>
    public void ApplyFromSettings()
    {
        if (_disposed) return;
        UnregisterAll();
        _failures.Clear();
        foreach (HotkeyAction action in new[] { HotkeyAction.ShowPanel, HotkeyAction.MuteSpeakers, HotkeyAction.MuteMic })
        {
            string combo = GetSetting(action);
            if (string.IsNullOrWhiteSpace(combo)) continue;
            if (_hwnd == IntPtr.Zero)
            {
                _failures[action] = Loc.T("无法注册全局快捷键");
                continue;
            }
            if (!TryParse(combo, out uint mods, out uint vk, out _, out string? parseError))
            {
                _failures[action] = parseError ?? Loc.T("快捷键格式无效");
                continue;
            }
            int id = IdFor(action);
            if (NativeMethods.RegisterHotKey(_hwnd, id, mods | NativeMethods.MOD_NOREPEAT, vk))
            {
                _registered[id] = (mods, vk, action);
                AppLog.Info($"Hotkey registered: {action}={combo}");
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                string message = err == ErrorHotkeyAlreadyRegistered
                    ? Loc.T("该快捷键已被系统或其他程序占用")
                    : Loc.F("无法注册快捷键（错误代码 {0}）", err);
                _failures[action] = message;
                AppLog.Info($"Hotkey {action}={combo} not registered: error={err}");
            }
        }
    }

    /// <summary>
    /// Validate and apply a new combination for one action (empty string clears it). Checks format,
    /// system-reserved shortcuts, clashes with the other two actions and real OS registration; on any
    /// failure the previous combination is restored untouched. Returns null on success or the reason.
    /// </summary>
    public string? TrySetHotkey(HotkeyAction action, string? newCombo)
    {
        string combo = (newCombo ?? "").Trim();
        if (combo.Length > 0)
        {
            if (!TryParse(combo, out uint mods, out uint vk, out string? token, out string? parseError))
                return parseError ?? Loc.T("快捷键格式无效");
            combo = Format(mods, token);
            if (IsReservedBySystem(mods, token))
                return Loc.T("该快捷键已被 Windows 系统占用，请换一个组合");
            if (mods == 0 && !IsFunctionKey(token))
                return Loc.T("请至少使用一个修饰键（Ctrl / Alt / Shift / Win），或使用 F1–F24");
            foreach (HotkeyAction other in new[] { HotkeyAction.ShowPanel, HotkeyAction.MuteSpeakers, HotkeyAction.MuteMic })
            {
                if (other == action) continue;
                if (string.Equals(GetSetting(other), combo, StringComparison.OrdinalIgnoreCase))
                    return Loc.F("该快捷键已用于「{0}」，请换一个组合", ActionName(other));
            }
            _ = vk;
        }
        else
        {
            combo = "";
        }

        string old = GetSetting(action);
        if (string.Equals(old, combo, StringComparison.Ordinal) && !_failures.ContainsKey(action))
        {
            Changed?.Invoke();
            return null;
        }
        SetSetting(action, combo);
        SettingsStore.Save();
        ApplyFromSettings();
        if (_failures.TryGetValue(action, out string? failure))
        {
            SetSetting(action, old);
            SettingsStore.Save();
            ApplyFromSettings();
            return failure;
        }
        Changed?.Invoke();
        return null;
    }

    private void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) { _registered.Clear(); return; }
        foreach (int id in _registered.Keys)
        {
            try { NativeMethods.UnregisterHotKey(_hwnd, id); } catch { }
        }
        _registered.Clear();
    }

    private static int IdFor(HotkeyAction action) => action switch
    {
        HotkeyAction.ShowPanel => IdShowPanel,
        HotkeyAction.MuteSpeakers => IdMuteSpeakers,
        _ => IdMuteMic
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _registered.TryGetValue(wParam.ToInt32(), out var entry))
        {
            handled = true;
            AppLog.Info($"Hotkey pressed: {entry.Action}");
            try
            {
                switch (entry.Action)
                {
                    case HotkeyAction.ShowPanel: _showPanel(); break;
                    case HotkeyAction.MuteSpeakers: _muteSpeakers(); break;
                    case HotkeyAction.MuteMic: _muteMic(); break;
                }
            }
            catch (Exception ex)
            {
                AppLog.Info($"Hotkey action {entry.Action} failed: {ex.Message}");
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        try { _source?.RemoveHook(WndProc); } catch { }
        try { _source?.Dispose(); } catch { }
    }

    // ------------------------------------------------------------------ combo parsing / formatting

    public static bool TryParse(string? combo, out uint mods, out uint vk, out string token, out string? error)
    {
        mods = 0; vk = 0; token = ""; error = null;
        if (string.IsNullOrWhiteSpace(combo)) { error = Loc.T("快捷键格式无效"); return false; }
        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) { error = Loc.T("快捷键格式无效"); return false; }
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            bool isLast = i == parts.Length - 1;
            if (!isLast)
            {
                if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("Control", StringComparison.OrdinalIgnoreCase))
                    mods |= NativeMethods.MOD_CONTROL;
                else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                    mods |= NativeMethods.MOD_ALT;
                else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                    mods |= NativeMethods.MOD_SHIFT;
                else if (p.Equals("Win", StringComparison.OrdinalIgnoreCase))
                    mods |= NativeMethods.MOD_WIN;
                else { error = Loc.T("快捷键格式无效"); return false; }
            }
            else
            {
                if (!TryTokenToVk(p, out vk, out string canonical)) { error = Loc.T("快捷键格式无效"); return false; }
                token = canonical;
            }
        }
        return vk != 0;
    }

    public static string Format(uint mods, string token)
    {
        var parts = new List<string>(5);
        if ((mods & NativeMethods.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & NativeMethods.MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & NativeMethods.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((mods & NativeMethods.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(token);
        return string.Join("+", parts);
    }

    private static readonly Dictionary<string, ushort> TokenToVk = BuildTokenMap();
    private static readonly Dictionary<ushort, string> VkToToken = BuildVkMap();

    private static Dictionary<string, ushort> BuildTokenMap()
    {
        var map = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) map[c.ToString()] = (ushort)c;
        for (char c = '0'; c <= '9'; c++) map[c.ToString()] = (ushort)c;
        for (int i = 1; i <= 24; i++) map["F" + i] = (ushort)(0x70 + i - 1);
        map["Space"] = 0x20; map["Tab"] = 0x09; map["Enter"] = 0x0D; map["Backspace"] = 0x08;
        map["Insert"] = 0x2D; map["Delete"] = 0x2E; map["Home"] = 0x24; map["End"] = 0x23;
        map["PageUp"] = 0x21; map["PageDown"] = 0x22;
        map["Up"] = 0x26; map["Down"] = 0x28; map["Left"] = 0x25; map["Right"] = 0x27;
        for (int i = 0; i <= 9; i++) map["Num" + i] = (ushort)(0x60 + i);
        map["NumMultiply"] = 0x6A; map["NumAdd"] = 0x6B; map["NumSubtract"] = 0x6D; map["NumDecimal"] = 0x6E; map["NumDivide"] = 0x6F;
        map["PrintScreen"] = 0x2C; map["Pause"] = 0x13; map["Apps"] = 0x5D;
        return map;
    }

    private static Dictionary<ushort, string> BuildVkMap()
    {
        var map = new Dictionary<ushort, string>();
        foreach (var kv in TokenToVk)
        {
            if (!map.ContainsKey(kv.Value)) map[kv.Value] = CanonicalToken(kv.Key);
        }
        return map;
    }

    private static string CanonicalToken(string token)
    {
        if (token.Length == 1) return token.ToUpperInvariant();
        if (token.StartsWith("F", StringComparison.OrdinalIgnoreCase) && int.TryParse(token.AsSpan(1), out _)) return token.ToUpperInvariant();
        return token switch
        {
            _ when token.StartsWith("Num", StringComparison.OrdinalIgnoreCase) => "Num" + token.Substring(3),
            _ => char.ToUpperInvariant(token[0]) + token.Substring(1)
        };
    }

    private static bool TryTokenToVk(string token, out uint vk, out string canonical)
    {
        vk = 0; canonical = "";
        if (!TokenToVk.TryGetValue(token, out ushort value)) return false;
        vk = value;
        canonical = VkToToken.TryGetValue(value, out string? c) ? c : token;
        return true;
    }

    private static bool IsFunctionKey(string token)
    {
        return token.Length >= 2 && (token[0] == 'F' || token[0] == 'f') && int.TryParse(token.AsSpan(1), out int n) && n >= 1 && n <= 24;
    }

    private static readonly HashSet<string> ReservedWinKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "A", "B", "C", "D", "E", "F", "H", "I", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
        "Tab", "Space", "PrintScreen", "Z"
    };

    /// <summary>Shortcuts Windows keeps for itself (RegisterHotKey may report success but the shell wins).</summary>
    public static bool IsReservedBySystem(uint mods, string token)
    {
        bool win = (mods & NativeMethods.MOD_WIN) != 0;
        bool ctrl = (mods & NativeMethods.MOD_CONTROL) != 0;
        bool alt = (mods & NativeMethods.MOD_ALT) != 0;
        bool shift = (mods & NativeMethods.MOD_SHIFT) != 0;
        if (win && ReservedWinKeys.Contains(token)) return true;
        if (win && !ctrl && !alt && (token is "Left" or "Right" or "Up" or "Down" or "PageUp" or "PageDown" or "Home" or "End")) return true;
        if (alt && !ctrl && !shift && token is "Tab" or "F4" or "Space" or "Escape") return true;
        if (ctrl && !alt && !shift && token is "Escape") return true;
        if (ctrl && alt && token is "Delete") return true;
        if (ctrl && shift && !alt && token is "Escape") return true;
        return false;
    }

    // ------------------------------------------------------------------ recorder helpers (WPF Key → token)

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    /// <summary>Maps a recorded WPF key press (with currently held modifiers) to a canonical combo string.</summary>
    public static bool TryFromWpfKey(Key key, ModifierKeys mods, out uint modValue, out string combo)
    {
        modValue = 0; combo = "";
        if ((mods & ModifierKeys.Control) != 0) modValue |= NativeMethods.MOD_CONTROL;
        if ((mods & ModifierKeys.Alt) != 0) modValue |= NativeMethods.MOD_ALT;
        if ((mods & ModifierKeys.Shift) != 0) modValue |= NativeMethods.MOD_SHIFT;
        if ((mods & ModifierKeys.Windows) != 0) modValue |= NativeMethods.MOD_WIN;

        uint vk = 0;
        Key k = key;
        if (k is >= Key.A and <= Key.Z) vk = (uint)('A' + (k - Key.A));
        else if (k is >= Key.D0 and <= Key.D9) vk = (uint)('0' + (k - Key.D0));
        else if (k is >= Key.NumPad0 and <= Key.NumPad9) vk = (uint)(0x60 + (k - Key.NumPad0));
        else if (k is >= Key.F1 and <= Key.F24) vk = (uint)(0x70 + (k - Key.F1));
        else vk = k switch
        {
            Key.Space => 0x20, Key.Tab => 0x09, Key.Return or Key.Enter => 0x0D, Key.Back => 0x08,
            Key.Insert => 0x2D, Key.Delete => 0x2E, Key.Home => 0x24, Key.End => 0x23,
            Key.PageUp => 0x21, Key.PageDown => 0x22,
            Key.Up => 0x26, Key.Down => 0x28, Key.Left => 0x25, Key.Right => 0x27,
            Key.Multiply => 0x6A, Key.Add => 0x6B, Key.Subtract => 0x6D, Key.Decimal => 0x6E, Key.Divide => 0x6F,
            Key.Snapshot => 0x2C, Key.Pause => 0x13, Key.Apps => 0x5D,
            _ => 0
        };
        if (vk == 0) return false;
        if (!VkToToken.TryGetValue((ushort)vk, out string? token)) return false;
        combo = Format(modValue, token);
        return true;
    }

    public static bool IsSupportedKey(Key key)
    {
        if (IsModifierKey(key)) return false;
        return TryFromWpfKey(key, ModifierKeys.None, out _, out _);
    }
}
