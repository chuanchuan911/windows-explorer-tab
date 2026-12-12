using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;

namespace ExplorerTabUtility.Managers;

public sealed class LanguageOption(string code, string nativeName)
{
    public string Code { get; } = code;
    public string NativeName { get; } = nativeName;
}

/// <summary>
/// Runtime language switching for the whole UI.
/// <para>
/// XAML text uses <c>{DynamicResource L_xxx}</c>; code-behind text uses
/// <see cref="Get"/>. English (<c>en.xaml</c>) is always kept loaded as the base fallback
/// dictionary, while non-English locales are merged on top of it so switching languages updates
/// the live UI without restarting and any missing key safely falls back to English.
/// </para>
/// <para>
/// Any UI that is built in code and cannot react to <see cref="DynamicResourceAttribute"/>
/// (the tray menu, the hotkey profile rows) must refresh itself on <see cref="LanguageChanged"/>.
/// </para>
/// </summary>
public static class LocalizationManager
{
    public const string English = "en";
    public const string ChineseSimplified = "zh-CN";
    public const string ChineseTraditional = "zh-TW";
    public const string Japanese = "ja";
    public const string Korean = "ko";
    public const string German = "de";
    public const string French = "fr";
    public const string Spanish = "es";
    public const string PortugueseBrazil = "pt-BR";
    public const string Russian = "ru";

    /// <summary>
    /// Supported display languages in selector order. Native names are kept untranslated so users
    /// can always identify and switch back to their own language.
    /// </summary>
    public static IReadOnlyList<LanguageOption> AvailableLanguages { get; } =
    [
        new(English, "English"),
        new(ChineseSimplified, "简体中文"),
        new(ChineseTraditional, "繁體中文"),
        new(Japanese, "日本語"),
        new(Korean, "한국어"),
        new(German, "Deutsch"),
        new(French, "Français"),
        new(Spanish, "Español"),
        new(PortugueseBrazil, "Português (Brasil)"),
        new(Russian, "Русский"),
    ];

    private const string DictionaryUriFormat = "pack://application:,,,/ExplorerTabUtility;component/Resources/Strings/{0}.xaml";

    private static ResourceDictionary? _fallbackDictionary;
    private static ResourceDictionary? _currentDictionary;
    private static bool _isInitialized;

    /// <summary>Raised after the active language changed, so code-built UI can rebuild itself.</summary>
    public static event Action? LanguageChanged;

    /// <summary>The language currently in effect (never empty).</summary>
    public static string CurrentLanguage { get; private set; } = English;

    /// <summary>
    /// Turns the persisted setting into a supported language code. An empty or unknown value falls
    /// back to the operating system's UI language.
    /// </summary>
    public static string ResolveLanguage(string? configured) => ResolveLanguage(configured, null);

    /// <summary>
    /// Turns a configured language tag (or the supplied/OS UI culture) into a supported language code.
    /// Handles regional subtags such as <c>zh-HK</c>/<c>zh-Hant</c> -> <c>zh-TW</c>,
    /// <c>zh-SG</c>/<c>zh-Hans</c> -> <c>zh-CN</c>, and <c>pt-PT</c> -> <c>pt-BR</c>.
    /// </summary>
    public static string ResolveLanguage(string? configured, CultureInfo? fallbackCulture)
    {
        var fromSetting = MatchLanguageTag(configured);
        if (fromSetting != null) return fromSetting;

        var uiCulture = fallbackCulture ?? CultureInfo.CurrentUICulture;
        var fromCulture = MatchLanguageTag(uiCulture.Name);
        if (fromCulture != null) return fromCulture;

        if (!string.IsNullOrEmpty(uiCulture.Parent.Name))
        {
            var fromParent = MatchLanguageTag(uiCulture.Parent.Name);
            if (fromParent != null) return fromParent;
        }

        return MatchLanguageTag(uiCulture.TwoLetterISOLanguageName) ?? English;
    }

    private static string? MatchLanguageTag(string? rawTag)
    {
        if (string.IsNullOrWhiteSpace(rawTag)) return null;

        var tag = rawTag!.Trim().Replace('_', '-');

        foreach (var option in AvailableLanguages)
        {
            if (string.Equals(option.Code, tag, StringComparison.OrdinalIgnoreCase))
                return option.Code;
        }

        if (string.Equals(tag, "zh", StringComparison.OrdinalIgnoreCase) ||
            tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase))
        {
            if (tag.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tag.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("zh-CHT", StringComparison.OrdinalIgnoreCase))
            {
                return ChineseTraditional;
            }

            return ChineseSimplified;
        }

        var dashIndex = tag.IndexOf('-');
        var primary = dashIndex > 0 ? tag.Substring(0, dashIndex) : tag;

        if (string.Equals(primary, "en", StringComparison.OrdinalIgnoreCase)) return English;
        if (string.Equals(primary, "ja", StringComparison.OrdinalIgnoreCase)) return Japanese;
        if (string.Equals(primary, "ko", StringComparison.OrdinalIgnoreCase)) return Korean;
        if (string.Equals(primary, "de", StringComparison.OrdinalIgnoreCase)) return German;
        if (string.Equals(primary, "fr", StringComparison.OrdinalIgnoreCase)) return French;
        if (string.Equals(primary, "es", StringComparison.OrdinalIgnoreCase)) return Spanish;
        if (string.Equals(primary, "pt", StringComparison.OrdinalIgnoreCase)) return PortugueseBrazil;
        if (string.Equals(primary, "ru", StringComparison.OrdinalIgnoreCase)) return Russian;

        return null;
    }

    /// <summary>Applies the persisted language. Call once during startup, before the window is built.</summary>
    public static void Initialize() => Apply(SettingsManager.Language);

    /// <summary>Switches the UI language immediately.</summary>
    public static void Apply(string? language)
    {
        var target = ResolveLanguage(language);
        var application = Application.Current;

        // No WPF application (designer, unit test): keep the state consistent but skip the swap.
        if (application == null)
        {
            CurrentLanguage = target;
            return;
        }

        var dictionaries = application.Resources.MergedDictionaries;
        if (_isInitialized && CurrentLanguage == target &&
            _fallbackDictionary != null && dictionaries.Contains(_fallbackDictionary))
            return;

        if (_fallbackDictionary == null || !dictionaries.Contains(_fallbackDictionary))
        {
            try
            {
                _fallbackDictionary = new ResourceDictionary { Source = BuildUri(English) };
                dictionaries.Add(_fallbackDictionary);
            }
            catch (Exception)
            {
                // A missing or broken base dictionary must not take the app down.
                return;
            }
        }

        if (target == English)
        {
            if (_currentDictionary != null)
            {
                dictionaries.Remove(_currentDictionary);
                _currentDictionary = null;
            }

            CurrentLanguage = English;
            _isInitialized = true;
            LanguageChanged?.Invoke();
            return;
        }

        ResourceDictionary dictionary;
        try
        {
            dictionary = new ResourceDictionary { Source = BuildUri(target) };
        }
        catch (Exception)
        {
            // A missing or broken dictionary must not take the app down; keep the previous one
            // (or English fallback during startup).
            if (!_isInitialized)
            {
                CurrentLanguage = English;
                _isInitialized = true;
            }
            return;
        }

        dictionaries.Add(dictionary);
        if (_currentDictionary != null) dictionaries.Remove(_currentDictionary);

        _currentDictionary = dictionary;
        CurrentLanguage = target;
        _isInitialized = true;

        LanguageChanged?.Invoke();
    }

    /// <summary>
    /// Looks up a localized string. Returns the key itself when it is missing, which makes gaps
    /// obvious in the UI instead of silently showing nothing.
    /// </summary>
    public static string Get(string key)
    {
        var value = Application.Current?.TryFindResource(key) as string;
        return value is { Length: > 0 } ? value : key;
    }

    public static string Format(string key, params object?[] args) => string.Format(Get(key), args);

    private static Uri BuildUri(string language) =>
        new(string.Format(CultureInfo.InvariantCulture, DictionaryUriFormat, language), UriKind.Absolute);
}
