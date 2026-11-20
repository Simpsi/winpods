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
    private static readonly TimeSpan SearchGracePeriod = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan NoiseControlErrorDuration = TimeSpan.FromSeconds(4);
    private const string DriverMissingText = "Requires the WinPods driver";
    private const string ServiceMissingText = "AirPods noise-control service not found";

    private readonly IDeviceManager _deviceManager;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _noiseControlErrorTimer;

    private DeviceState _state = DeviceState.Disconnected;
    private AppSettings _currentSettings;
    private string _modelName = "AirPods Max";
    private bool _syncingSettings;
    private bool _noiseControlPending;
    private int _noiseControlRequest;
    private bool _disposed;

    // ── Hero ──────────────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected), nameof(ShowBluetoothButton))]
    private bool _isConnected;

    /// <summary>True for a few seconds after start while no device has reported in yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBluetoothButton))]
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
    [NotifyPropertyChangedFor(nameof(IsNoiseControlUnavailable), nameof(ShowNoiseControlReason))]
    [NotifyCanExecuteChangedFor(nameof(SelectOffCommand), nameof(SelectNoiseCancellationCommand),
        nameof(SelectTransparencyCommand), nameof(SelectAdaptiveCommand))]
    private bool _isNoiseControlAvailable;

    [ObservableProperty]
    private string _noiseControlUnavailableReason = string.Empty;

    /// <summary>
    /// Noise control cannot work on this PC until the user acts (the driver or the AirPods' AAP service is missing):
    /// the tile collapses to one row with a button to the Noise Control page instead of mode buttons nobody can use.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoiseControlModes), nameof(ShowNoiseControlReason))]
    private bool _noiseControlNeedsSetup;

    /// <summary>The compact row's one line: what is missing, in the user's words.</summary>
    [ObservableProperty]
    private string _noiseControlSetupText = DriverMissingText;

    /// <summary>The compact row's button: "Set Up…" without a driver, "Learn More…" when only the service is missing.</summary>
    [ObservableProperty]
    private string _noiseControlSetupButtonText = "Set Up…";

    [ObservableProperty]
    private string _noiseControlSetupButtonName = "Set up noise control";

    /// <summary>Brief note after the device rejected a mode change; cleared after a few seconds or the next success.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoiseControlError))]
    private string _noiseControlError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOffSelected), nameof(IsNoiseCancellationSelected),
        nameof(IsTransparencySelected), nameof(IsAdaptiveSelected))]
    private NoiseControlMode? _selectedMode;

    // ── Microphone + audio quality ────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMicrophoneRow))]
    private bool _showMicrophoneStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMicrophoneRow))]
    private bool _isMicrophoneInUse;

    [ObservableProperty]
    private string _microphoneStatusText = string.Empty;

    [ObservableProperty]
    private bool _keepHighQualityAudio;

    /// <summary>What the toggle does: a tooltip and the toggle's HelpText, not text on the surface.</summary>
    [ObservableProperty]
    private string _highQualityHint = "Uses another microphone for calls so sound stays in stereo.";

    /// <summary>The headset microphone is in use and high-quality audio is off, so sound is mono and low quality now.</summary>
    [ObservableProperty]
    private bool _isAudioQualityReduced;

    [ObservableProperty]
    private string _audioQualityWarning = string.Empty;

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
        _currentSettings = settings.Current;

        _searchTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = SearchGracePeriod };
        _searchTimer.Tick += OnSearchTimerTick;
        _noiseControlErrorTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = NoiseControlErrorDuration };
        _noiseControlErrorTimer.Tick += (_, _) => ClearNoiseControlError();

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

    /// <summary>Raised by noise control's "Learn more": open the settings window on the Noise Control page.</summary>
    public event EventHandler? NoiseControlSettingsRequested;

    public bool IsDisconnected => !IsConnected;

    /// <summary>The search is over and nothing connected: now the way out is Bluetooth settings.</summary>
    public bool ShowBluetoothButton => IsDisconnected && !IsSearching;

    public bool IsNoiseControlUnavailable => !IsNoiseControlAvailable;

    public bool ShowNoiseControlModes => !NoiseControlNeedsSetup;

    /// <summary>Temporarily unavailable (e.g. still connecting): the disabled buttons explain why underneath.</summary>
    public bool ShowNoiseControlReason => IsNoiseControlUnavailable && !NoiseControlNeedsSetup;

    public bool HasNoiseControlError => !string.IsNullOrEmpty(NoiseControlError);

    /// <summary>Only while an app records, like the iOS privacy indicator; nothing to report otherwise.</summary>
    public bool ShowMicrophoneRow => ShowMicrophoneStatus && IsMicrophoneInUse;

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
        _noiseControlErrorTimer.Stop();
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
    private void OpenBluetoothSettings() => ShellLauncher.Open(BluetoothSettingsUri);

    [RelayCommand]
    private void OpenNoiseControlSettings() => NoiseControlSettingsRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private async Task ChangeNoiseControlAsync(NoiseControlMode mode)
    {
        if (SelectedMode == mode && !_noiseControlPending)
            return;

        var request = ++_noiseControlRequest;
        _noiseControlPending = true;
        ClearNoiseControlError();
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
        SelectedMode = ok ? mode : _state.NoiseControl;
        if (ok)
            return;

        // The circle snaps back to the device's mode; say why instead of leaving the user to guess.
        Log.Warn($"Device rejected noise control mode {mode}");
        if (IsNoiseControlAvailable)
            ShowNoiseControlError(mode);
    }

    private void ShowNoiseControlError(NoiseControlMode mode)
    {
        NoiseControlError = mode switch
        {
            NoiseControlMode.Off => "Couldn't turn off noise control. Try again.",
            NoiseControlMode.NoiseCancellation => "Couldn't switch to Noise Cancellation. Try again.",
            NoiseControlMode.Transparency => "Couldn't switch to Transparency. Try again.",
            NoiseControlMode.Adaptive => "Couldn't switch to Adaptive. Try again.",
            _ => "Couldn't change noise control. Try again.",
        };
        _noiseControlErrorTimer.Stop();
        _noiseControlErrorTimer.Start();
    }

    private void ClearNoiseControlError()
    {
        _noiseControlErrorTimer.Stop();
        NoiseControlError = string.Empty;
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
        var isHeadset = DeviceText.IsHeadset(state);
        var capabilities = AirPodsModelInfo.GetCapabilities(model);
        _modelName = DeviceText.ModelName(state);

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
        UpdateDisconnectedMessage();

        // Noise control: unknown models show the tile and let the device manager decide availability. The kind tells
        // setup problems (one compact row) from transient states (disabled buttons with the reason underneath).
        var kind = state.NoiseControlAvailable ? NoiseControlUnavailableKind.None : state.NoiseControlUnavailableKind;
        ShowNoiseControl = state.IsConnected && (capabilities.SupportsNoiseCancellation || isUnknownModel)
            && kind != NoiseControlUnavailableKind.NotSupportedByModel;
        ShowAdaptive = capabilities.SupportsAdaptive;
        var reason = string.IsNullOrWhiteSpace(state.NoiseControlUnavailableReason)
            ? null
            : state.NoiseControlUnavailableReason.Trim();
        IsNoiseControlAvailable = state.IsConnected && state.NoiseControlAvailable;
        NoiseControlNeedsSetup = state.IsConnected && !state.NoiseControlAvailable
            && kind is NoiseControlUnavailableKind.DriverNotInstalled or NoiseControlUnavailableKind.ServiceNotFound;
        var serviceMissing = kind == NoiseControlUnavailableKind.ServiceNotFound;
        NoiseControlSetupText = serviceMissing ? ServiceMissingText : DriverMissingText;
        NoiseControlSetupButtonText = serviceMissing ? "Learn More…" : "Set Up…";
        NoiseControlSetupButtonName = serviceMissing ? "Learn more about noise control" : "Set up noise control";
        NoiseControlUnavailableReason = reason ?? (kind == NoiseControlUnavailableKind.Connecting
            ? "Connecting to noise control…"
            : "Noise control isn't available right now.");
        if (!IsNoiseControlAvailable)
            ClearNoiseControlError(); // the reason says it all now
        if (!_noiseControlPending)
            SelectedMode = state.NoiseControl;

        // Microphone
        IsMicrophoneInUse = state.Microphone.InUse;
        MicrophoneStatusText = state.Microphone.InUse ? DescribeMicrophoneUse(state.Microphone) : "Microphone not in use";
        UpdateAudioQuality();

        // Wear detection
        ShowWearDetection = state.IsConnected && (capabilities.SupportsWearDetection || isUnknownModel);
        WearDetectionTitle = isHeadset ? "Automatic Head Detection" : "Automatic Ear Detection";
        UpdateWearDetectionHint();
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

    private void UpdateAudioQuality()
    {
        IsAudioQualityReduced = _state.Microphone.HeadsetMicrophoneInUse && !KeepHighQualityAudio;
        AudioQualityWarning = $"Sound quality is reduced while the {_modelName} microphone is in use.";
    }

    /// <summary>Follows the Settings split: resume is mentioned only while it is on.</summary>
    private void UpdateWearDetectionHint()
    {
        var isHeadset = DeviceText.IsHeadset(_state);
        var pause = isHeadset ? "Pauses media when you take them off" : "Pauses media when you take them out";
        var resume = isHeadset ? " and resumes when you put them back on." : " and resumes when you put them back in.";
        WearDetectionHint = _currentSettings.AutoResumeOnWear ? pause + resume : pause + ".";
    }

    /// <summary>While searching, the title says so and nothing offers Bluetooth settings yet (it would contradict it).</summary>
    private void UpdateDisconnectedMessage()
    {
        DisconnectedTitle = IsSearching ? $"Looking for your {_modelName}…" : $"{_modelName} not connected";
        DisconnectedMessage = IsSearching
            ? string.Empty
            : $"Connect your {_modelName} in Bluetooth settings to see battery and controls.";
    }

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
        _currentSettings = settings;
        _syncingSettings = true;
        try
        {
            KeepHighQualityAudio = settings.KeepHighQualityAudio;
            WearDetectionEnabled = settings.AutoPauseOnRemoval;
            ShowMicrophoneStatus = settings.ShowMicrophoneIndicator;
        }
        finally
        {
            _syncingSettings = false;
        }

        UpdateWearDetectionHint();
    }

    partial void OnKeepHighQualityAudioChanged(bool value)
    {
        UpdateAudioQuality();
        if (!_syncingSettings)
            _settings.Update(s => s.KeepHighQualityAudio = value);
    }

    /// <summary>
    /// The flyout switch is the pause half only. Resume acts only on media WinPods paused, so with pause off it does
    /// nothing, and leaving it alone keeps a Settings choice (resume off) intact: turning the switch off and on again
    /// must never re-enable resume behind the user's back.
    /// </summary>
    partial void OnWearDetectionEnabledChanged(bool value)
    {
        if (!_syncingSettings)
            _settings.Update(s => s.AutoPauseOnRemoval = value);
    }
}
