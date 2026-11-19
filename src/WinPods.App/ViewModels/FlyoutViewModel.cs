using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.App.ViewModels;

/// <summary>
/// Everything the tray flyout shows. Consumes only <see cref="IDeviceManager"/> and <see cref="ISettingsService"/>;
/// their events may fire on any thread and are marshalled to the UI dispatcher. All members are UI-thread only.
/// </summary>
public sealed partial class FlyoutViewModel : ObservableObject, IDisposable
{
    private const string BluetoothSettingsUri = "ms-settings:bluetooth";
    private const string NoiseControlHelpUri = "https://github.com/Simpsi/winpods#readme";
    private static readonly TimeSpan SearchGracePeriod = TimeSpan.FromSeconds(6);

    private readonly IDeviceManager _deviceManager;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _searchTimer;

    private DeviceState _state = DeviceState.Disconnected;
    private string _modelName = "AirPods Max";
    private bool _syncingSettings;
    private bool _noiseControlPending;
    private int _noiseControlRequest;
    private bool _disposed;

    // ── Hero ──────────────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    private bool _isConnected;

    /// <summary>True for a few seconds after start while no device has reported in yet.</summary>
    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _deviceName = "AirPods Max";

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private int? _batteryPercent;

    [ObservableProperty]
    private bool _isCharging;

    [ObservableProperty]
    private string _disconnectedTitle = "AirPods Max not connected";

    [ObservableProperty]
    private string _disconnectedMessage = string.Empty;

    // ── Noise control ─────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _showNoiseControl;

    [ObservableProperty]
    private bool _showAdaptive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoiseControlUnavailable))]
    [NotifyCanExecuteChangedFor(nameof(SelectOffCommand), nameof(SelectNoiseCancellationCommand),
        nameof(SelectTransparencyCommand), nameof(SelectAdaptiveCommand))]
    private bool _isNoiseControlAvailable;

    [ObservableProperty]
    private string _noiseControlUnavailableReason = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOffSelected), nameof(IsNoiseCancellationSelected),
        nameof(IsTransparencySelected), nameof(IsAdaptiveSelected))]
    private NoiseControlMode? _selectedMode;

    // ── Microphone + audio quality ────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _showMicrophoneStatus;

    [ObservableProperty]
    private bool _isMicrophoneInUse;

    [ObservableProperty]
    private string _microphoneStatusText = "Microphone not in use";

    [ObservableProperty]
    private bool _keepHighQualityAudio;

    [ObservableProperty]
    private string _highQualityHint = string.Empty;

    // ── Wear detection ────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _showWearDetection;

    [ObservableProperty]
    private bool _wearDetectionEnabled;

    [ObservableProperty]
    private string _wearDetectionTitle = "Automatic Head Detection";

    [ObservableProperty]
    private string _wearDetectionHint = string.Empty;

    public FlyoutViewModel(IDeviceManager deviceManager, ISettingsService settings, Dispatcher dispatcher)
    {
        _deviceManager = deviceManager;
        _settings = settings;
        _dispatcher = dispatcher;

        _searchTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = SearchGracePeriod };
        _searchTimer.Tick += OnSearchTimerTick;

        ApplySettings(settings.Current);
        ApplyState(deviceManager.State);
        if (!IsConnected)
        {
            IsSearching = true;
            _searchTimer.Start();
        }

        _deviceManager.StateChanged += OnDeviceStateChanged;
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>Raised when the user asks for the settings window.</summary>
    public event EventHandler? SettingsRequested;

    public bool IsDisconnected => !IsConnected;

    public bool IsNoiseControlUnavailable => !IsNoiseControlAvailable;

    public bool IsOffSelected => SelectedMode == NoiseControlMode.Off;

    public bool IsNoiseCancellationSelected => SelectedMode == NoiseControlMode.NoiseCancellation;

    public bool IsTransparencySelected => SelectedMode == NoiseControlMode.Transparency;

    public bool IsAdaptiveSelected => SelectedMode == NoiseControlMode.Adaptive;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _searchTimer.Stop();
        _deviceManager.StateChanged -= OnDeviceStateChanged;
        _settings.Changed -= OnSettingsChanged;
    }

    // ── Commands ──────────────────────────────────────────────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(CanChangeNoiseControl), AllowConcurrentExecutions = true)]
    private Task SelectOffAsync() => ChangeNoiseControlAsync(NoiseControlMode.Off);

    [RelayCommand(CanExecute = nameof(CanChangeNoiseControl), AllowConcurrentExecutions = true)]
    private Task SelectNoiseCancellationAsync() => ChangeNoiseControlAsync(NoiseControlMode.NoiseCancellation);

    [RelayCommand(CanExecute = nameof(CanChangeNoiseControl), AllowConcurrentExecutions = true)]
    private Task SelectTransparencyAsync() => ChangeNoiseControlAsync(NoiseControlMode.Transparency);

    [RelayCommand(CanExecute = nameof(CanChangeNoiseControl), AllowConcurrentExecutions = true)]
    private Task SelectAdaptiveAsync() => ChangeNoiseControlAsync(NoiseControlMode.Adaptive);

    private bool CanChangeNoiseControl() => IsNoiseControlAvailable;

    [RelayCommand]
    private void OpenBluetoothSettings() => OpenUri(BluetoothSettingsUri);

    [RelayCommand]
    private void OpenNoiseControlHelp() => OpenUri(NoiseControlHelpUri);

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private async Task ChangeNoiseControlAsync(NoiseControlMode mode)
    {
        if (SelectedMode == mode && !_noiseControlPending)
            return;

        var request = ++_noiseControlRequest;
        _noiseControlPending = true;
        SelectedMode = mode; // optimistic: the circle fills immediately, the device catches up

        bool ok;
        try
        {
            ok = await _deviceManager.SetNoiseControlAsync(mode);
        }
        catch (Exception ex)
        {
            Log.Error($"Setting noise control to {mode} failed", ex);
            ok = false;
        }

        if (_disposed || request != _noiseControlRequest)
            return; // a newer click owns the selection now

        _noiseControlPending = false;
        if (!ok)
            Log.Warn($"Device rejected noise control mode {mode}");
        SelectedMode = ok ? mode : _state.NoiseControl;
    }

    // ── State → properties ────────────────────────────────────────────────────────────────────────────────────

    private void OnDeviceStateChanged(object? sender, DeviceState state) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                ApplyState(state);
        });

    private void ApplyState(DeviceState state)
    {
        _state = state;

        var model = state.Model;
        var isUnknownModel = model == AirPodsModel.Unknown;
        var isHeadset = model is AirPodsModel.AirPodsMax or AirPodsModel.AirPodsMaxUsbC
                        || (isUnknownModel && (state.Name is null || state.Name.Contains("Max", StringComparison.OrdinalIgnoreCase)));
        var capabilities = AirPodsModelInfo.GetCapabilities(model);
        _modelName = isUnknownModel ? (isHeadset ? "AirPods Max" : "AirPods") : capabilities.DisplayName;

        IsConnected = state.IsConnected;
        if (state.IsConnected && IsSearching)
        {
            _searchTimer.Stop();
            IsSearching = false;
        }

        // Hero
        DeviceName = string.IsNullOrWhiteSpace(state.Name) ? _modelName : state.Name.Trim();
        var battery = DeviceText.PrimaryBattery(state.Battery);
        BatteryPercent = battery.Percent;
        IsCharging = battery.IsCharging;
        StatusText = state.Wear switch
        {
            WearState.Worn => isHeadset ? "Connected · On head" : "Connected · In ears",
            WearState.NotWorn => "Connected · Not worn",
            WearState.InCase => isHeadset ? "Connected · In Smart Case" : "Connected · In case",
            _ => "Connected",
        };
        DisconnectedTitle = $"{_modelName} not connected";
        UpdateDisconnectedMessage();

        // Noise control: unknown models show the tile and let the device manager decide availability.
        ShowNoiseControl = state.IsConnected && (capabilities.SupportsNoiseCancellation || isUnknownModel);
        ShowAdaptive = capabilities.SupportsAdaptive;
        IsNoiseControlAvailable = state.IsConnected && state.NoiseControlAvailable;
        NoiseControlUnavailableReason = string.IsNullOrWhiteSpace(state.NoiseControlUnavailableReason)
            ? "Noise control isn't available right now."
            : state.NoiseControlUnavailableReason.Trim();
        if (!_noiseControlPending)
            SelectedMode = state.NoiseControl;

        // Microphone
        IsMicrophoneInUse = state.Microphone.InUse;
        MicrophoneStatusText = state.Microphone.InUse ? DescribeMicrophoneUse(state.Microphone) : "Microphone not in use";
        UpdateHighQualityHint();

        // Wear detection
        ShowWearDetection = state.IsConnected && (capabilities.SupportsWearDetection || isUnknownModel);
        WearDetectionTitle = isHeadset ? "Automatic Head Detection" : "Automatic Ear Detection";
        WearDetectionHint = isHeadset
            ? "Pauses media when you take them off and resumes when you put them back on."
            : "Pauses media when you take them out and resumes when you put them back in.";
    }

    private string DescribeMicrophoneUse(MicrophoneUsage microphone)
    {
        var target = microphone.HeadsetMicrophoneInUse ? $"the {_modelName} microphone" : "the microphone";
        var apps = microphone.Applications
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return apps.Count switch
        {
            0 => $"An app is using {target}",
            1 => $"{apps[0]} is using {target}",
            2 => $"{apps[0]} and {apps[1]} are using {target}",
            _ => $"{apps[0]}, {apps[1]} and {apps.Count - 2} more are using {target}",
        };
    }

    private void UpdateHighQualityHint() =>
        HighQualityHint = _state.Microphone.HeadsetMicrophoneInUse && !KeepHighQualityAudio
            ? $"Sound quality is reduced while the {_modelName} microphone is in use."
            : "Uses another microphone for calls so sound stays in stereo.";

    private void UpdateDisconnectedMessage() =>
        DisconnectedMessage = IsSearching
            ? $"Looking for your {_modelName}…"
            : $"Connect your {_modelName} in Bluetooth settings to see battery and controls.";

    partial void OnIsSearchingChanged(bool value) => UpdateDisconnectedMessage();

    private void OnSearchTimerTick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        IsSearching = false;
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
        _syncingSettings = true;
        try
        {
            KeepHighQualityAudio = settings.KeepHighQualityAudio;
            WearDetectionEnabled = settings.AutoPauseOnRemoval || settings.AutoResumeOnWear;
            ShowMicrophoneStatus = settings.ShowMicrophoneIndicator;
        }
        finally
        {
            _syncingSettings = false;
        }
    }

    partial void OnKeepHighQualityAudioChanged(bool value)
    {
        UpdateHighQualityHint();
        if (!_syncingSettings)
            _settings.Update(s => s.KeepHighQualityAudio = value);
    }

    partial void OnWearDetectionEnabledChanged(bool value)
    {
        if (_syncingSettings)
            return;
        _settings.Update(s =>
        {
            s.AutoPauseOnRemoval = value;
            s.AutoResumeOnWear = value;
        });
    }

    private static void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {uri}", ex);
        }
    }
}
