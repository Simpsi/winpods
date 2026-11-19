using System.Windows;
using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.App.Theme;

public enum AppTheme
{
    Light,
    Dark,
}

/// <summary>
/// Follows <see cref="AppSettings.Theme"/> and, for <see cref="ThemePreference.System"/>, the Windows app theme
/// (<c>AppsUseLightTheme</c>). Switching swaps the Tokens.Light/Dark dictionary in the application resources, so
/// everything bound with DynamicResource restyles live. Also keeps framed windows' title bars in sync.
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private readonly Application _app;
    private readonly ISettingsService _settings;
    private ThemePreference _preference;
    private bool _disposed;

    public ThemeManager(Application app, ISettingsService settings)
    {
        _app = app;
        _settings = settings;
        _preference = settings.Current.Theme;

        // App.xaml merges Tokens.Light.xaml, so that is what is live before the first Apply.
        CurrentTheme = AppTheme.Light;
        Apply(notify: false);

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _settings.Changed += OnSettingsChanged;
    }

    public AppTheme CurrentTheme { get; private set; }

    /// <summary>
    /// Raised on the UI thread after the app theme or a Windows personalization setting changed (the taskbar theme
    /// can change independently of the app theme, so tray-icon owners should re-render on every event).
    /// </summary>
    public event EventHandler? ThemeChanged;

    /// <summary>Windows "app mode" (light/dark) — drives our windows.</summary>
    public static bool AppsUseLightTheme() => ReadPersonalizeFlag("AppsUseLightTheme", fallback: true);

    /// <summary>Windows "system mode" — drives the taskbar, and therefore the tray glyph color.</summary>
    public static bool SystemUsesLightTheme() => ReadPersonalizeFlag("SystemUsesLightTheme", fallback: false);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _settings.Changed -= OnSettingsChanged;
    }

    private void Apply(bool notify)
    {
        var theme = _preference switch
        {
            ThemePreference.Light => AppTheme.Light,
            ThemePreference.Dark => AppTheme.Dark,
            _ => AppsUseLightTheme() ? AppTheme.Light : AppTheme.Dark,
        };

        if (theme != CurrentTheme)
        {
            SwapTokens(theme);
            CurrentTheme = theme;
            Log.Info($"Theme switched to {theme}");
        }

        foreach (Window window in _app.Windows)
        {
            if (!window.AllowsTransparency)
                WindowEffects.SetDarkMode(window, theme == AppTheme.Dark);
        }

        if (notify)
            ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SwapTokens(AppTheme theme)
    {
        var tokens = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Theme/Tokens.{theme}.xaml", UriKind.Absolute),
        };

        var merged = _app.Resources.MergedDictionaries;
        for (var i = 0; i < merged.Count; i++)
        {
            if (merged[i].Source?.OriginalString.Contains("Tokens.", StringComparison.OrdinalIgnoreCase) == true)
            {
                merged[i] = tokens;
                return;
            }
        }

        merged.Insert(0, tokens);
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // Light/dark switches arrive as "ImmersiveColorSet", which SystemEvents reports as General.
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        _app.Dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                Apply(notify: true);
        });
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        var preference = settings.Theme;
        _app.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed || preference == _preference)
                return;
            _preference = preference;
            Apply(notify: true);
        });
    }

    private static bool ReadPersonalizeFlag(string name, bool fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(name) is int value ? value != 0 : fallback;
        }
        catch (Exception ex)
        {
            Log.Warn($"Reading {name} failed: {ex.Message}");
            return fallback;
        }
    }
}
