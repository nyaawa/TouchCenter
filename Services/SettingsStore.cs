using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace TouchCenter.Services;

internal sealed class LauncherItem
{
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Glyph { get; set; } = "";
}

internal sealed class AppSettings
{
    public List<LauncherItem> Launchers { get; set; } = new();

    /// <summary>
    /// Per-tile app overrides: tile button name -> program / shortcut / protocol to launch instead of
    /// the tile's built-in action. Tiles missing here (or with an empty value) keep the system default.
    /// </summary>
    public Dictionary<string, string> TileApps { get; set; } = new();

    /// <summary>When true, touch taps on the close button of maximized windows are ignored (mouse still works).</summary>
    public bool CloseGuardEnabled { get; set; } = true;

    /// <summary>Names of switch / action tiles tucked away by long-press / right-click or in arrange mode.</summary>
    public List<string> HiddenTiles { get; set; } = new();

    /// <summary>Display order of the switch / action tiles (button names); the user can drag icons to rearrange.</summary>
    public List<string> TileOrder { get; set; } = new();

    /// <summary>
    /// Button names pinned to the top 3x3 quick grid next to the media card (up to 9, in order).
    /// Null means "not configured yet" (older settings / fresh install) and falls back to the six
    /// switches; an empty list is a deliberate choice to leave the top grid empty.
    /// </summary>
    public List<string>? TopTiles { get; set; }

    /// <summary>Long-press on the top-edge pull bar takes a full-screen screenshot.</summary>
    public bool LongPressScreenshotEnabled { get; set; } = true;

    /// <summary>After a long-press screenshot, pop a full-screen screenshot icon at the bar for 1 second.</summary>
    public bool LongPressScreenshotBadgeEnabled { get; set; } = true;

    /// <summary>Show a Windows tray balloon notification after a full-screen screenshot is saved or fails.</summary>
    public bool ScreenshotTrayNotificationEnabled { get; set; } = true;

    /// <summary>Opacity of the top pull line (0.10 .. 1.00).</summary>
    public double HandleOpacity { get; set; } = 0.35;

    /// <summary>False hides the visible top pull line; the swipe zone stays so touch can still pull the panel out.</summary>
    public bool HandleEnabled { get; set; } = true;

    /// <summary>Thickness of the visible pull line in DIP (2 .. 8).</summary>
    public double HandleThicknessDip { get; set; } = 3.0;

    /// <summary>Width of the visible line as a percentage of the panel width (20 .. 100).</summary>
    public double HandleWidthPercent { get; set; } = 50.0;

    /// <summary>
    /// True: the top-edge bar can be dragged to any monitor's top edge; the panel follows it.
    /// False (default): the bar stays locked at its saved position and the panel stays right below it.
    /// In both modes the panel is centred under the bar (never docked to a screen corner).
    /// </summary>
    public bool HandleMovable { get; set; }

    /// <summary>Saved top-left of the bar in physical screen pixels; int.MinValue = not positioned yet (top-centre default).</summary>
    public int HandleX { get; set; } = int.MinValue;

    /// <summary>Saved top-left of the bar in physical screen pixels; int.MinValue = not positioned yet (top-centre default).</summary>
    public int HandleY { get; set; } = int.MinValue;

    /// <summary>Short name under every launcher icon (touch has no hover for tooltips).</summary>
    public bool ShowTileCaptions { get; set; } = true;

    /// <summary>
    /// How a pull-down opens the panel: "handle" (default) = only from the top-edge pull line's
    /// zone, "global" = a swipe starting anywhere along the top edge of the screen.
    /// </summary>
    public string PullMode { get; set; } = "handle";

    /// <summary>Windows 10: the power mode (overlay GUID) to go back to when the "省电" tile is switched off.</summary>
    public string PowerSaverRestoreOverlay { get; set; } = "";

    /// <summary>
    /// True once the settings window has been opened (the first open lands on the 欢迎 page,
    /// every later open on 基础设置). Missing in older settings files -> false, so the first
    /// open after install/upgrade shows 欢迎 once; the 欢迎 item stays selectable in the left nav.
    /// </summary>
    public bool WelcomePageSeen { get; set; }

    /// <summary>UI language: "system" (follow Windows), "zh-Hans" (Simplified Chinese) or "en" (English).</summary>
    public string Language { get; set; } = "system";

    /// <summary>When true, the top bar and panel step aside while a foreground window is fullscreen.</summary>
    public bool HideInFullscreen { get; set; }

    /// <summary>Global hotkeys (e.g. "Ctrl+Alt+C"); empty = not bound.</summary>
    public string HotkeyShowPanel { get; set; } = "";
    public string HotkeyMuteSpeakers { get; set; } = "";
    public string HotkeyMuteMic { get; set; } = "";
}

internal static class SettingsStore
{
    /// <summary>Tiles whose app launch can be overridden in 基础设置 → 指定应用 (must match MainWindow's button names).</summary>
    internal static readonly string[] CustomTileAppNames =
    {
        "ScreenshotButton", "CalcButton", "CameraButton", "PhotosButton", "MagnifierButton",
        "ControlPanelButton", "TerminalButton", "TaskManagerButton", "SettingsButton"
    };

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TouchCenter");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        bool loaded = false;
        try
        {
            if (File.Exists(FilePath))
            {
                var text = File.ReadAllText(FilePath);
                var parsed = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
                if (parsed != null)
                {
                    Current = parsed;
                    loaded = true;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Settings load failed: " + ex.Message);
        }

        Normalize(Current);
        if (!loaded && Current.Launchers.Count == 0)
        {
            AddDefaults();
            Save();
        }
    }

    private static void Normalize(AppSettings s)
    {
        s.HiddenTiles ??= new List<string>();
        s.HiddenTiles.RemoveAll(string.IsNullOrWhiteSpace);
        s.HiddenTiles = s.HiddenTiles.Distinct(StringComparer.Ordinal).ToList();

        s.TileOrder ??= new List<string>();
        s.TileOrder.RemoveAll(string.IsNullOrWhiteSpace);
        s.TileOrder = s.TileOrder.Distinct(StringComparer.Ordinal).ToList();

        if (s.TopTiles != null)
        {
            s.TopTiles.RemoveAll(string.IsNullOrWhiteSpace);
            s.TopTiles = s.TopTiles.Distinct(StringComparer.Ordinal).ToList();
        }

        if (double.IsNaN(s.HandleOpacity) || s.HandleOpacity < 0.10 || s.HandleOpacity > 1.0)
            s.HandleOpacity = 0.35;
        if (double.IsNaN(s.HandleThicknessDip) || s.HandleThicknessDip < 2.0 || s.HandleThicknessDip > 8.0)
            s.HandleThicknessDip = 3.0;
        if (double.IsNaN(s.HandleWidthPercent) || s.HandleWidthPercent < 20.0 || s.HandleWidthPercent > 100.0)
            s.HandleWidthPercent = 50.0;
        bool hasHandlePos = s.HandleX != int.MinValue && s.HandleY != int.MinValue
            && s.HandleX >= -32000 && s.HandleX <= 32000 && s.HandleY >= -32000 && s.HandleY <= 32000;
        if (!hasHandlePos)
        {
            s.HandleX = int.MinValue;
            s.HandleY = int.MinValue;
        }

        s.PullMode = string.Equals(s.PullMode, "global", StringComparison.OrdinalIgnoreCase) ? "global" : "handle";
        s.PowerSaverRestoreOverlay ??= "";

        s.Language = Loc.NormalizeSetting(s.Language);
        s.HotkeyShowPanel = CleanHotkey(s.HotkeyShowPanel);
        s.HotkeyMuteSpeakers = CleanHotkey(s.HotkeyMuteSpeakers);
        s.HotkeyMuteMic = CleanHotkey(s.HotkeyMuteMic);
        // The three actions must not share a hotkey; the first one (in UI order) keeps it.
        if (s.HotkeyMuteSpeakers.Length > 0 && s.HotkeyMuteSpeakers == s.HotkeyShowPanel) s.HotkeyMuteSpeakers = "";
        if (s.HotkeyMuteMic.Length > 0 && (s.HotkeyMuteMic == s.HotkeyShowPanel || s.HotkeyMuteMic == s.HotkeyMuteSpeakers)) s.HotkeyMuteMic = "";

        s.TileApps ??= new Dictionary<string, string>();
        var tileApps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string tileName in CustomTileAppNames)
        {
            if (s.TileApps.TryGetValue(tileName, out string? app) && !string.IsNullOrWhiteSpace(app))
                tileApps[tileName] = app.Trim();
        }
        s.TileApps = tileApps;

        s.Launchers ??= new List<LauncherItem>();
        s.Launchers.RemoveAll(l => l == null || string.IsNullOrWhiteSpace(l.Target));
        foreach (var l in s.Launchers)
        {
            l.Name ??= "";
            l.Target ??= "";
            l.Arguments ??= "";
            l.Glyph ??= "";
            if (string.IsNullOrWhiteSpace(l.Name))
            {
                try { l.Name = Path.GetFileNameWithoutExtension(l.Target); } catch { l.Name = l.Target; }
            }
        }
    }

    private static string CleanHotkey(string? value)
    {
        string v = (value ?? "").Trim();
        return v.Length > 64 ? "" : v;
    }

    private static void AddDefaults()
    {
        string snip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "SnippingTool.exe");
        // Canonical Simplified Chinese names; they are translated at display time (LauncherVm.Name).
        Current.Launchers.Add(new LauncherItem
        {
            Name = "截图工具",
            Target = File.Exists(snip) ? snip : "ms-screenclip:",
            Glyph = "\uE8C6"
        });
        Current.Launchers.Add(new LauncherItem
        {
            Name = "此电脑",
            Target = "shell:MyComputerFolder",
            Glyph = "\uE977"
        });
    }

    /// <summary>Delete the settings file and go back to the defaults (also restores the default quick launch).</summary>
    public static void ResetToDefaults()
    {
        // Keep the "欢迎 page already shown" flag so resetting settings doesn't re-run the first-open page.
        bool welcomeSeen = Current.WelcomePageSeen;
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch (Exception ex) { AppLog.Info("Settings reset failed: " + ex.Message); }
        Current = new AppSettings { WelcomePageSeen = welcomeSeen };
        AddDefaults();
        Save();
    }

    public static string SettingsFilePath => FilePath;

    /// <summary>Write the current settings to a user-chosen JSON file (backup / move to another PC).</summary>
    public static bool TryExport(string path, out string error)
    {
        error = "";
        try
        {
            string full = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(full, JsonSerializer.Serialize(Current, JsonOptions));
            AppLog.Info("Settings exported: " + full);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLog.Info("Settings export failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Replace the current settings with a previously exported file. The file must be a JSON object
    /// with at least one known TouchCenter setting; missing fields fall back to defaults, illegal
    /// values are normalised, and the "欢迎 page already shown" flag is kept from the current settings.
    /// </summary>
    public static bool TryImport(string path, out string error)
    {
        error = "";
        try
        {
            string full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            if (!info.Exists)
            {
                error = global::TouchCenter.Services.Loc.T("找不到要导入的设置文件");
                return false;
            }
            if (info.Length > 4 * 1024 * 1024)
            {
                error = global::TouchCenter.Services.Loc.T("设置文件过大，不像是触控中心的设置文件");
                return false;
            }
            string text = File.ReadAllText(full);
            using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = global::TouchCenter.Services.Loc.T("设置文件格式无效：根节点必须是一个 JSON 对象");
                    AppLog.Info("Settings import rejected: root is " + doc.RootElement.ValueKind);
                    return false;
                }
                bool known = false;
                foreach (var prop in typeof(AppSettings).GetProperties())
                {
                    if (doc.RootElement.TryGetProperty(prop.Name, out JsonElement val)
                        && val.ValueKind != JsonValueKind.Null && val.ValueKind != JsonValueKind.Undefined)
                    {
                        known = true;
                        break;
                    }
                }
                if (!known)
                {
                    error = global::TouchCenter.Services.Loc.T("这不是触控中心的设置文件（没有找到可识别的设置项）");
                    AppLog.Info("Settings import rejected: unknown JSON shape");
                    return false;
                }
            }

            // Deserialize into a fresh instance and normalise it before touching Current, so a bad
            // file can never leave the live settings half-mutated.
            var parsed = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
            if (parsed == null)
            {
                error = global::TouchCenter.Services.Loc.T("设置文件为空或格式无效");
                return false;
            }
            parsed.WelcomePageSeen = Current.WelcomePageSeen;
            Normalize(parsed);
            Current = parsed;
            Save();
            AppLog.Info("Settings imported: " + full);
            return true;
        }
        catch (JsonException ex)
        {
            error = global::TouchCenter.Services.Loc.T("设置文件内容无效：") + ex.Message;
            AppLog.Info("Settings import failed (json): " + ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            error = global::TouchCenter.Services.Loc.T("设置文件内容无效：") + ex.Message;
            AppLog.Info("Settings import failed: " + ex.Message);
            return false;
        }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Info("Settings save failed: " + ex.Message);
        }
    }
}
