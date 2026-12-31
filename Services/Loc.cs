using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TouchCenter.Services;

/// <summary>
/// Runtime UI language: Simplified Chinese (source strings) and English. The setting is one of
/// "system", "zh-Hans" or "en"; "system" picks Chinese only for zh-CN / zh-Hans system UI cultures
/// and English for everything else. All lookups are keyed by the Simplified Chinese source text.
/// </summary>
public static class Loc
{
    public const string FollowSystem = "system";
    public const string SimplifiedChinese = "zh-Hans";
    public const string English = "en";

    private static string _setting = FollowSystem;
    private static string _effective = SimplifiedChinese;

    public static string Setting => _setting;
    public static string EffectiveLanguage => _effective;
    public static bool IsEnglish => _effective == English;

    public static void Initialize(string? setting)
    {
        _setting = NormalizeSetting(setting);
        _effective = Resolve(_setting);
    }

    /// <summary>The language that would be shown for a stored setting (without changing the live UI).</summary>
    public static string EffectiveFor(string? setting) => Resolve(NormalizeSetting(setting));

    public static string NormalizeSetting(string? setting)
    {
        if (string.Equals(setting, SimplifiedChinese, StringComparison.OrdinalIgnoreCase)) return SimplifiedChinese;
        if (string.Equals(setting, English, StringComparison.OrdinalIgnoreCase)) return English;
        return FollowSystem;
    }

    private static string Resolve(string setting)
    {
        if (setting == SimplifiedChinese) return SimplifiedChinese;
        if (setting == English) return English;
        // The Windows display language (UI culture) decides; regional format alone must not.
        return IsSimplifiedChineseCulture(CultureInfo.CurrentUICulture) ? SimplifiedChinese : English;
    }

    /// <summary>Only zh-CN and zh-Hans (including their sub-cultures) default to Chinese.</summary>
    public static bool IsSimplifiedChineseCulture(CultureInfo? culture)
    {
        if (culture == null) return false;
        string name = culture.Name;
        return string.Equals(name, "zh-CN", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Translate a Simplified Chinese source string to the current language.</summary>
    public static string T(string zh)
    {
        if (!IsEnglish || string.IsNullOrEmpty(zh)) return zh;
        return LocTable.En.TryGetValue(zh, out string? en) ? en : zh;
    }

    /// <summary>Translate a format template and format its arguments.</summary>
    public static string F(string zhFormat, params object?[] args)
    {
        return string.Format(CultureInfo.CurrentCulture, T(zhFormat), args);
    }

    public static string ByHex(string hex) => T(DecodeHex(hex));

    private static string DecodeHex(string hex)
    {
        try
        {
            byte[] bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }
}

/// <summary>Binding source for XAML <see cref="LocExtension"/>: the UI language is fixed for the process lifetime (read at startup).</summary>
public sealed class LocProxy
{
    public static LocProxy Instance { get; } = new();

    public string this[string key] => Loc.ByHex(key.StartsWith("k", StringComparison.Ordinal) ? key.Substring(1) : key);
}

[System.Windows.Markup.MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : System.Windows.Markup.MarkupExtension
{
    public string Key { get; }

    public LocExtension(string key)
    {
        Key = key;
    }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new System.Windows.Data.Binding($"[k{Key}]")
        {
            Source = LocProxy.Instance,
            Mode = System.Windows.Data.BindingMode.OneWay
        };
        return binding.ProvideValue(serviceProvider);
    }
}
