using System.Text.Json;
using System.Text.Json.Serialization;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;

namespace WinPods.Core.Settings;

public sealed class AppSettings
{
    public bool LaunchAtStartup { get; set; } = true;
    public ThemePreference Theme { get; set; } = ThemePreference.System;

    // Wear detection
    public bool AutoPauseOnRemoval { get; set; } = true;
    public bool AutoResumeOnWear { get; set; } = true;

    // Audio
    public bool AutoSwitchOutputOnConnect { get; set; } = true;
    public bool ShowMicrophoneIndicator { get; set; } = true;

    /// <summary>Disable the AirPods hands-free mic endpoint so Windows never drops to low-quality HFP audio.</summary>
    public bool KeepHighQualityAudio { get; set; }
    public string? FallbackMicrophoneId { get; set; }

    // Noise control
    public NoiseControlMode? DefaultNoiseControlOnConnect { get; set; }

    // Notifications
    public bool LowBatteryNotification { get; set; } = true;
    public int LowBatteryThreshold { get; set; } = 20;

    // Advanced
    public int RssiThreshold { get; set; } = -75;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

/// <summary>Persists settings as JSON (default: %APPDATA%\WinPods\settings.json).</summary>
public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();
    private AppSettings _current;

    public JsonSettingsService(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinPods", "settings.json");
        _current = Load();
    }

    public AppSettings Current
    {
        get { lock (_gate) return _current.Clone(); }
    }

    public event EventHandler<AppSettings>? Changed;

    public void Update(Action<AppSettings> mutate)
    {
        AppSettings snapshot;
        lock (_gate)
        {
            var next = _current.Clone();
            mutate(next);
            _current = next;
            snapshot = next.Clone();
            Save(next);
        }
        Changed?.Invoke(this, snapshot);
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), Options) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to load settings, using defaults: {ex.Message}");
        }
        return new AppSettings();
    }

    private void Save(AppSettings settings)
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
            Log.Error($"Failed to save settings: {ex.Message}");
        }
    }
}
