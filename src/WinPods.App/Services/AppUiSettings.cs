using System.IO;
using System.Text.Json;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Services;

/// <summary>
/// App-only preferences that have no home in Core's <c>AppSettings</c> yet. Kept in their own small file
/// (<c>%APPDATA%\WinPods\app-ui.json</c>) so Core stays untouched; move them to <c>AppSettings</c> once the contract
/// allows it.
/// </summary>
public sealed class AppUiSettings
{
    /// <summary>
    /// Global shortcut that cycles noise control, in <see cref="HotkeyGesture.ToString"/> form ("Ctrl+Alt+N").
    /// Empty = turned off by the user; missing or null = the default.
    /// </summary>
    public string? NoiseControlHotkey { get; set; } = HotkeyGesture.DefaultNoiseControl.ToString();

    /// <summary>
    /// UI language: <see cref="Resources.L.English"/> ("en"), <see cref="Resources.L.German"/> ("de"), or null for the
    /// Windows display language. Read once at start-up, so a change takes effect after restarting WinPods.
    /// </summary>
    public string? Language { get; set; }
}

/// <summary>Reads and writes <see cref="AppUiSettings"/> as JSON. Never throws: failures are logged and defaults used.</summary>
public sealed class AppUiSettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly string _path;

    public AppUiSettingsStore(string path)
    {
        _path = path;
    }

    /// <summary>%APPDATA%\WinPods\app-ui.json, next to Core's settings.json.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinPods", "app-ui.json");

    public AppUiSettings Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<AppUiSettings>(File.ReadAllText(_path), Options) ?? new AppUiSettings();
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to load {_path}, using defaults: {ex.Message}");
        }
        return new AppUiSettings();
    }

    public void Save(AppUiSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to save {_path}: {ex.Message}");
        }
    }
}
