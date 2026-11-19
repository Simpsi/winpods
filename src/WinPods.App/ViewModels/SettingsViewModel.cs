using System.IO;
using System.Reflection;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Services;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.App.ViewModels;

/// <summary>An entry of the "Microphone for calls" pop-up. <see cref="Id"/> null = let Windows choose.</summary>
public sealed record MicrophoneOption(string? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>An entry of the "noise control on connect" pop-up. <see cref="Mode"/> null = leave the device alone.</summary>
public sealed record NoiseModeOption(NoiseControlMode? Mode, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Everything the settings window shows. Reads and writes <see cref="ISettingsService"/>; launch at startup goes
/// through <see cref="IAutostartService"/> (the registry is the source of truth), the microphone list comes from
/// <see cref="IAudioEndpointService"/>. Service events may fire on any thread and are marshalled to the UI
/// dispatcher. All members are UI-thread only. Create one per window and dispose it when the window closes.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private const string RepositoryUri = "https://github.com/Simpsi/winpods";
    private const string NoiseControlHelpUri = "https://github.com/Simpsi/winpods#readme";
    private const string NotificationSettingsUri = "ms-settings:notifications";
    private const int MinLowBatteryThreshold = 5;
    private const int MaxLowBatteryThreshold = 50;

    private static readonly MicrophoneOption WindowsDefaultMicrophone = new(null, "Windows default");

    private readonly IDeviceManager _deviceManager;
    private readonly ISettingsService _settings;
    private readonly IAutostartService _autostart;
    private readonly IAudioEndpointService _audio;
    private readonly INotificationService _notifications;
    private readonly Dispatcher _dispatcher;

    private IReadOnlyList<AudioEndpoint> _captureEndpoints = Array.Empty<AudioEndpoint>();
    private string? _fallbackMicrophoneId;
    private string _modelName = "AirPods Max";
    private bool _microphonesLoaded;
    private int _microphoneRequest;
    private bool _syncing;
    private bool _disposed;

    // ── Device summary (sidebar) ──────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    private bool _isConnected;

    [ObservableProperty]
    private string _deviceName = "AirPods Max";

    [ObservableProperty]
    private int? _batteryPercent;

    [ObservableProperty]
    private bool _isCharging;

    // ── General ───────────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _launchAtStartup;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchAtStartupError))]
    private string _launchAtStartupError = string.Empty;

    /// <summary>Index into System / Light / Dark (matches <see cref="ThemePreference"/>).</summary>
    [ObservableProperty]
    private int _themeIndex;

    // ── Audio ─────────────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _autoSwitchOutput;

    [ObservableProperty]
    private bool _showMicrophoneIndicator;

    [ObservableProperty]
    private bool _keepHighQualityAudio;

    [ObservableProperty]
    private IReadOnlyList<MicrophoneOption> _microphones = new[] { WindowsDefaultMicrophone };

    [ObservableProperty]
    private MicrophoneOption? _selectedMicrophone = WindowsDefaultMicrophone;

    [ObservableProperty]
    private bool _isLoadingMicrophones;

    [ObservableProperty]
    private bool _hasOtherMicrophones;

    [ObservableProperty]
    private bool _canChooseMicrophone;

    [ObservableProperty]
    private string _microphoneHint = string.Empty;

    // ── Wear detection ────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _autoPauseOnRemoval;

    [ObservableProperty]
    private bool _autoResumeOnWear;

    [ObservableProperty]
    private string _autoPauseTitle = "Pause media when you take them off";

    [ObservableProperty]
    private string _autoResumeTitle = "Resume when you put them back on";

    // ── Noise control ─────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private NoiseModeOption? _selectedDefaultNoiseMode;

    /// <summary>Green dot: the device is connected and noise control works.</summary>
    [ObservableProperty]
    private bool _isNoiseControlReady;

    /// <summary>Orange dot: something (usually the missing driver) blocks noise control.</summary>
    [ObservableProperty]
    private bool _isNoiseControlBlocked;

    [ObservableProperty]
    private string _noiseControlStatus = "Not connected";

    [ObservableProperty]
    private string _noiseControlDetail = string.Empty;

    [ObservableProperty]
    private string _defaultNoiseModeHint = string.Empty;

    // ── Notifications ─────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _lowBatteryNotification;

    /// <summary>Slider value (5–50, steps of 5). A double because <c>Slider.Value</c> is one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LowBatteryThresholdText))]
    private double _lowBatteryThreshold = 20;

    public SettingsViewModel(
        IDeviceManager deviceManager,
        ISettingsService settings,
        IAutostartService autostart,
        IAudioEndpointService audio,
        INotificationService notifications,
        IDiagnosticsExporter diagnosticsExporter,
        Dispatcher dispatcher)
    {
        _deviceManager = deviceManager;
        _settings = settings;
        _autostart = autostart;
        _audio = audio;
        _notifications = notifications;
        _dispatcher = dispatcher;
        Diagnostics = new DiagnosticsViewModel(diagnosticsExporter, dispatcher);

        NoiseModeOptions = new NoiseModeOption[]
        {
            new(null, "Don't change"),
            new(NoiseControlMode.Off, "Off"),
            new(NoiseControlMode.NoiseCancellation, "Noise Cancellation"),
            new(NoiseControlMode.Transparency, "Transparency"),
            new(NoiseControlMode.Adaptive, "Adaptive"),
        };
        VersionText = ReadVersion();
        LogFolder = ResolveLogFolder();

        ApplySettings(settings.Current);
        SyncLaunchAtStartup();
        ApplyState(deviceManager.State);
        UpdateMicrophoneHint();

        _deviceManager.StateChanged += OnDeviceStateChanged;
        _settings.Changed += OnSettingsChanged;
        _audio.EndpointsChanged += OnEndpointsChanged;

        _ = RefreshMicrophonesAsync();
    }

    public bool IsDisconnected => !IsConnected;

    public bool HasLaunchAtStartupError => !string.IsNullOrEmpty(LaunchAtStartupError);

    public IReadOnlyList<NoiseModeOption> NoiseModeOptions { get; }

    public string LowBatteryThresholdText => $"{(int)Math.Round(LowBatteryThreshold)}%";

    public string VersionText { get; }

    public string LogFolder { get; }

    /// <summary>About page: "Export Diagnostics…".</summary>
    public DiagnosticsViewModel Diagnostics { get; }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _deviceManager.StateChanged -= OnDeviceStateChanged;
        _settings.Changed -= OnSettingsChanged;
        _audio.EndpointsChanged -= OnEndpointsChanged;
        Diagnostics.Dispose();
    }

    // ── Commands ──────────────────────────────────────────────────────────────────────────────────────────────

    [RelayCommand]
    private void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(LogFolder);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not create the log folder '{LogFolder}': {ex.Message}");
        }
        ShellLauncher.Open(LogFolder);
    }

    [RelayCommand]
    private void OpenRepository() => ShellLauncher.Open(RepositoryUri);

    [RelayCommand]
    private void OpenNoiseControlHelp() => ShellLauncher.Open(NoiseControlHelpUri);

    [RelayCommand]
    private void OpenNotificationSettings() => ShellLauncher.Open(NotificationSettingsUri);

    [RelayCommand]
    private void SendTestNotification() =>
        _notifications.Show("Test notification", "Low battery alerts from WinPods will look like this.");

    // ── Device state → properties ─────────────────────────────────────────────────────────────────────────────

    private void OnDeviceStateChanged(object? sender, DeviceState state) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                ApplyState(state);
        });

    private void ApplyState(DeviceState state)
    {
        _modelName = DeviceText.ModelName(state);
        var isHeadset = DeviceText.IsHeadset(state);

        IsConnected = state.IsConnected;
        DeviceName = state.IsConnected && !string.IsNullOrWhiteSpace(state.Name) ? state.Name.Trim() : _modelName;
        var battery = DeviceText.PrimaryBattery(state.Battery);
        BatteryPercent = battery.Percent;
        IsCharging = battery.IsCharging;

        AutoPauseTitle = isHeadset ? "Pause media when you take them off" : "Pause media when you take them out";
        AutoResumeTitle = isHeadset ? "Resume when you put them back on" : "Resume when you put them back in";

        // The device manager reports a reason while disconnected too when the driver itself is missing.
        var reason = string.IsNullOrWhiteSpace(state.NoiseControlUnavailableReason)
            ? null
            : state.NoiseControlUnavailableReason.Trim();
        IsNoiseControlReady = state.IsConnected && state.NoiseControlAvailable;
        IsNoiseControlBlocked = !IsNoiseControlReady && (state.IsConnected || reason is not null);
        if (IsNoiseControlReady)
        {
            NoiseControlStatus = "Available";
            NoiseControlDetail = "Switch modes from the WinPods panel in the notification area.";
        }
        else if (IsNoiseControlBlocked)
        {
            NoiseControlStatus = "Unavailable";
            NoiseControlDetail = reason ?? "Noise control isn't available right now.";
        }
        else
        {
            NoiseControlStatus = "Not connected";
            NoiseControlDetail = $"Connect your {_modelName} to use noise control.";
        }

        DefaultNoiseModeHint = IsNoiseControlReady
            ? $"Applied each time your {_modelName} connect."
            : $"Applied each time your {_modelName} connect, once noise control is available.";

        UpdateMicrophoneHint();
    }

    // ── Settings ↔ properties ─────────────────────────────────────────────────────────────────────────────────

    private void OnSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                ApplySettings(settings);
        });

    private void ApplySettings(AppSettings settings)
    {
        _syncing = true;
        try
        {
            ThemeIndex = Math.Clamp((int)settings.Theme, 0, 2);
            AutoSwitchOutput = settings.AutoSwitchOutputOnConnect;
            ShowMicrophoneIndicator = settings.ShowMicrophoneIndicator;
            KeepHighQualityAudio = settings.KeepHighQualityAudio;
            AutoPauseOnRemoval = settings.AutoPauseOnRemoval;
            AutoResumeOnWear = settings.AutoResumeOnWear;
            SelectedDefaultNoiseMode = NoiseModeOptions.FirstOrDefault(o => o.Mode == settings.DefaultNoiseControlOnConnect)
                                       ?? NoiseModeOptions[0];
            LowBatteryNotification = settings.LowBatteryNotification;
            LowBatteryThreshold = Math.Clamp(settings.LowBatteryThreshold, MinLowBatteryThreshold, MaxLowBatteryThreshold);
        }
        finally
        {
            _syncing = false;
        }

        if (settings.FallbackMicrophoneId != _fallbackMicrophoneId)
        {
            _fallbackMicrophoneId = settings.FallbackMicrophoneId;
            if (_microphonesLoaded)
                ApplyMicrophones();
        }
    }

    /// <summary>Reads the registry state; "launch at startup" mirrors it rather than the settings file.</summary>
    private void SyncLaunchAtStartup()
    {
        _syncing = true;
        try
        {
            LaunchAtStartup = _autostart.IsEnabled;
        }
        finally
        {
            _syncing = false;
        }
    }

    partial void OnLaunchAtStartupChanged(bool value)
    {
        if (_syncing)
            return;

        _autostart.SetEnabled(value);
        var actual = _autostart.IsEnabled;
        _settings.Update(s => s.LaunchAtStartup = actual);

        if (actual == value)
        {
            LaunchAtStartupError = string.Empty;
            return;
        }

        LaunchAtStartupError = "WinPods couldn't change this setting. The log in the About section has details.";
        // Flip the switch back once the binding has finished pushing the user's value.
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                SyncLaunchAtStartup();
        });
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_syncing || value < 0)
            return;
        var theme = (ThemePreference)Math.Clamp(value, 0, 2);
        _settings.Update(s => s.Theme = theme);
    }

    partial void OnAutoSwitchOutputChanged(bool value)
    {
        if (!_syncing)
            _settings.Update(s => s.AutoSwitchOutputOnConnect = value);
    }

    partial void OnShowMicrophoneIndicatorChanged(bool value)
    {
        if (!_syncing)
            _settings.Update(s => s.ShowMicrophoneIndicator = value);
    }

    partial void OnKeepHighQualityAudioChanged(bool value)
    {
        UpdateMicrophoneHint();
        if (!_syncing)
            _settings.Update(s => s.KeepHighQualityAudio = value);
    }

    partial void OnSelectedMicrophoneChanged(MicrophoneOption? value)
    {
        // Null arrives while the pop-up's items are being replaced; never store that as a choice.
        if (_syncing || value is null || value.Id == _fallbackMicrophoneId)
            return;
        var id = value.Id;
        _fallbackMicrophoneId = id;
        _settings.Update(s => s.FallbackMicrophoneId = id);
    }

    partial void OnAutoPauseOnRemovalChanged(bool value)
    {
        if (!_syncing)
            _settings.Update(s => s.AutoPauseOnRemoval = value);
    }

    partial void OnAutoResumeOnWearChanged(bool value)
    {
        if (!_syncing)
            _settings.Update(s => s.AutoResumeOnWear = value);
    }

    partial void OnSelectedDefaultNoiseModeChanged(NoiseModeOption? value)
    {
        if (_syncing || value is null)
            return;
        var mode = value.Mode;
        _settings.Update(s => s.DefaultNoiseControlOnConnect = mode);
    }

    partial void OnLowBatteryNotificationChanged(bool value)
    {
        if (!_syncing)
            _settings.Update(s => s.LowBatteryNotification = value);
    }

    partial void OnLowBatteryThresholdChanged(double value)
    {
        if (_syncing)
            return;
        var threshold = Math.Clamp((int)Math.Round(value), MinLowBatteryThreshold, MaxLowBatteryThreshold);
        if (threshold != _settings.Current.LowBatteryThreshold)
            _settings.Update(s => s.LowBatteryThreshold = threshold);
    }

    // ── Microphones ───────────────────────────────────────────────────────────────────────────────────────────

    private void OnEndpointsChanged(object? sender, EventArgs e) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                _ = RefreshMicrophonesAsync();
        });

    private async Task RefreshMicrophonesAsync()
    {
        var request = ++_microphoneRequest;
        if (!_microphonesLoaded)
        {
            IsLoadingMicrophones = true;
            UpdateMicrophoneHint();
        }

        IReadOnlyList<AudioEndpoint> endpoints;
        try
        {
            // Core Audio enumeration can take a moment; keep it off the UI thread.
            endpoints = await Task.Run(() => _audio.GetEndpoints(AudioFlow.Capture));
        }
        catch (Exception ex)
        {
            Log.Error("Listing microphones failed", ex);
            endpoints = Array.Empty<AudioEndpoint>();
        }

        if (_disposed || request != _microphoneRequest)
            return; // closed meanwhile, or a newer refresh owns the list

        _captureEndpoints = endpoints;
        _microphonesLoaded = true;
        IsLoadingMicrophones = false;
        ApplyMicrophones();
    }

    private void ApplyMicrophones()
    {
        // The hands-free endpoint is the AirPods mic itself (and drops audio quality), so it is never a fallback.
        var options = new List<MicrophoneOption> { WindowsDefaultMicrophone };
        options.AddRange(_captureEndpoints
            .Where(e => e.Flow == AudioFlow.Capture && e.IsEnabled && !e.IsHandsFree)
            .OrderBy(e => e.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new MicrophoneOption(e.Id, e.FriendlyName)));
        var otherMicrophones = options.Count - 1;

        var selected = _fallbackMicrophoneId is null
            ? WindowsDefaultMicrophone
            : options.FirstOrDefault(o => o.Id == _fallbackMicrophoneId);
        if (selected is null)
        {
            // Keep the choice while that microphone is unplugged instead of silently resetting it.
            selected = new MicrophoneOption(_fallbackMicrophoneId, "Saved microphone (not connected)");
            options.Add(selected);
        }

        _syncing = true;
        try
        {
            Microphones = options;
            SelectedMicrophone = selected;
        }
        finally
        {
            _syncing = false;
        }

        HasOtherMicrophones = otherMicrophones > 0;
        UpdateMicrophoneHint();
    }

    private void UpdateMicrophoneHint()
    {
        CanChooseMicrophone = !IsLoadingMicrophones && KeepHighQualityAudio && HasOtherMicrophones;
        MicrophoneHint = IsLoadingMicrophones ? "Looking for microphones…"
            : !HasOtherMicrophones && KeepHighQualityAudio ? "No other microphone found, so calls have no microphone while high-quality audio is on."
            : !HasOtherMicrophones ? "No other microphone found."
            : !KeepHighQualityAudio ? "Turn on Keep high-quality audio to choose one."
            : $"Used for calls instead of the {_modelName} microphone.";
    }

    // ── About ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static string ReadVersion()
    {
        var assembly = typeof(SettingsViewModel).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // "0.1.0+<commit sha>" → "0.1.0 (abc1234)"
            var plus = informational.IndexOf('+');
            if (plus < 0)
                return informational;
            var version = informational[..plus];
            var commit = informational[(plus + 1)..];
            return commit.Length >= 7 ? $"{version} ({commit[..7]})" : version;
        }

        return assembly.GetName().Version?.ToString(3) ?? "Unknown";
    }

    private static string ResolveLogFolder() =>
        Log.FilePath is { } path && Path.GetDirectoryName(path) is { Length: > 0 } folder
            ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPods");
}
