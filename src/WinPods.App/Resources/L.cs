using System.Globalization;
using System.Resources;
using System.Windows;
using System.Windows.Markup;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Resources;

/// <summary>
/// UI strings from <c>Resources/Strings.resx</c> (English, the neutral language) and <c>Strings.de.resx</c> (German),
/// read through a plain <see cref="ResourceManager"/>: no designer-generated class, so the build needs no Visual Studio
/// tooling. XAML uses <see cref="LocExtension"/> (<c>{l:Loc Key}</c>). The language is chosen once at start-up
/// (<see cref="Initialize"/>): the Windows display language by default, or the user's choice from General → Language,
/// which takes effect after a restart. Thread-safe.
/// </summary>
public static class L
{
    /// <summary>Values of <c>AppUiSettings.Language</c>; null or anything else = follow Windows.</summary>
    public const string English = "en";

    public const string German = "de";

    private static readonly ResourceManager Manager = new("WinPods.App.Resources.Strings", typeof(L).Assembly);
    private static readonly HashSet<string> MissingKeys = new(StringComparer.Ordinal);
    private static CultureInfo? _culture;
    private static CultureInfo? _systemCulture;

    /// <summary>The language WinPods shows. A supported culture (English or German), never an unsupported one.</summary>
    public static CultureInfo Culture => _culture ??= Supported(SystemCulture);

    /// <summary>The Windows display language at start-up, before <see cref="Initialize"/> changed the thread culture.</summary>
    public static CultureInfo SystemCulture => _systemCulture ??= CultureInfo.CurrentUICulture;

    /// <summary>True while WinPods shows English (the language of Core's texts and of install.ps1).</summary>
    public static bool IsEnglish => Culture.TwoLetterISOLanguageName == English;

    /// <summary>
    /// Picks the language from the stored setting (<see cref="English"/>, <see cref="German"/>, or null for the
    /// Windows display language) and makes it the UI culture of every thread and the <c>xml:lang</c> of every element,
    /// so screen readers pick a matching voice. Call once, before the first window or string is created.
    /// </summary>
    public static void Initialize(string? language)
    {
        _systemCulture = CultureInfo.CurrentUICulture;
        _culture = language switch
        {
            English => CultureInfo.GetCultureInfo(English),
            German => CultureInfo.GetCultureInfo(German),
            _ => Supported(_systemCulture),
        };

        CultureInfo.DefaultThreadCurrentUICulture = _culture;
        CultureInfo.CurrentUICulture = _culture;
        try
        {
            FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(_culture.IetfLanguageTag)));
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set the UI language of WPF elements: {ex.Message}");
        }
    }

    /// <summary>The language the "System" choice resolves to: German for any German Windows, else English.</summary>
    public static CultureInfo Supported(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName == German ? culture : CultureInfo.GetCultureInfo(English);

    /// <summary>The string for <paramref name="key"/> in <see cref="Culture"/>; the key itself if it is missing.</summary>
    public static string Get(string key)
    {
        string? value = null;
        try
        {
            value = Manager.GetString(key, Culture);
        }
        catch (Exception ex) when (ex is MissingManifestResourceException or MissingSatelliteAssemblyException)
        {
            Log.Warn($"UI strings could not be loaded: {ex.Message}");
        }

        if (value is not null)
            return value;

        lock (MissingKeys)
        {
            if (MissingKeys.Add(key))
                Log.Warn($"Missing UI string '{key}'");
        }
        return key;
    }

    /// <summary><see cref="Get"/> with <see cref="string.Format(IFormatProvider, string, object[])"/> placeholders.</summary>
    public static string Format(string key, params object?[] args)
    {
        var format = Get(key);
        try
        {
            return string.Format(Culture, format, args);
        }
        catch (FormatException ex)
        {
            Log.Warn($"UI string '{key}' has a bad placeholder: {ex.Message}");
            return format;
        }
    }
}
