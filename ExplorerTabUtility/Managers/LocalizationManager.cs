using System;
using System.Globalization;
using System.Windows;

namespace ExplorerTabUtility.Managers;

/// <summary>
/// Runtime language switching for the whole UI.
/// <para>
/// XAML text uses <c>{DynamicResource L_xxx}</c>; code-behind text uses
/// <see cref="Get"/>. Both resolve against the single language <see cref="ResourceDictionary"/>
/// that is merged into <see cref="Application.Resources"/>, so replacing that dictionary switches
/// the language of the live UI without restarting the application.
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

    private static readonly string[] SupportedLanguages = [English, ChineseSimplified];

    private const string DictionaryUriFormat = "pack://application:,,,/ExplorerTabUtility;component/Resources/Strings/{0}.xaml";

    private static ResourceDictionary? _currentDictionary;

    /// <summary>Raised after the active language changed, so code-built UI can rebuild itself.</summary>
    public static event Action? LanguageChanged;

    /// <summary>The language currently in effect (never empty).</summary>
    public static string CurrentLanguage { get; private set; } = English;

    /// <summary>
    /// Turns the persisted setting into a supported language code. An empty or unknown value falls
    /// back to the operating system's UI language.
    /// </summary>
    public static string ResolveLanguage(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            foreach (var supported in SupportedLanguages)
            {
                if (string.Equals(supported, configured, StringComparison.OrdinalIgnoreCase))
                    return supported;
            }
        }

        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            .Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? ChineseSimplified
            : English;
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

        if (_currentDictionary != null && CurrentLanguage == target)
            return;

        ResourceDictionary dictionary;
        try
        {
            dictionary = new ResourceDictionary { Source = BuildUri(target) };
        }
        catch (Exception)
        {
            // A missing or broken dictionary must not take the app down; keep the previous one.
            return;
        }

        var dictionaries = application.Resources.MergedDictionaries;
        dictionaries.Add(dictionary);
        if (_currentDictionary != null) dictionaries.Remove(_currentDictionary);

        _currentDictionary = dictionary;
        CurrentLanguage = target;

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
