using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Services;

/// <summary>Switches default output to the AirPods on connect and applies the "keep high-quality audio" policy.</summary>
/// <remarks>
/// <para>
/// The AirPods endpoints are found by PnP container id (<see cref="DeviceState.ContainerId"/> equals
/// <see cref="AudioEndpoint.ContainerId"/>) and, when either id is unknown, by name: Windows calls them e.g.
/// <c>Headphones (Simon's AirPods Max)</c> (stereo) and <c>Headset (Simon's AirPods Max Hands-Free)</c> (HFP), see
/// <see cref="IsDeviceEndpoint(AudioEndpoint, string, string, IReadOnlyCollection{AudioEndpoint})"/>. Only Bluetooth
/// endpoints of the connected AirPods are ever disabled or re-enabled.
/// </para>
/// <para>
/// On connect (<see cref="AppSettings.AutoSwitchOutputOnConnect"/>) the stereo render endpoint becomes the default for
/// <see cref="AudioRole.Console"/> and <see cref="AudioRole.Multimedia"/>. With
/// <see cref="AppSettings.KeepHighQualityAudio"/> the AirPods hands-free capture endpoint is disabled (so no app can
/// switch them to HFP), the stereo render endpoint becomes the <see cref="AudioRole.Communications"/> default (so call
/// apps do not open the hands-free output) and <see cref="AppSettings.FallbackMicrophoneId"/> becomes the default
/// capture device for <see cref="AudioRole.Console"/> and <see cref="AudioRole.Communications"/>. The defaults are
/// applied once per connect or settings change, so a later choice of the user is respected.
/// </para>
/// <para>
/// Turning the setting on remembers the default capture devices; turning it off re-enables the endpoint and restores
/// them for each role whose default is still the one this automation left (a role the user changed meanwhile is left
/// alone). Nothing is persisted: when the setting was already on at start there is nothing to restore.
/// </para>
/// <para>
/// Exit safety: <see cref="Dispose"/> re-enables every endpoint this automation disabled (or found disabled while the
/// policy was on, e.g. after a crash), so quitting or uninstalling WinPods never leaves the AirPods microphone disabled.
/// The policy is applied again on the next start.
/// </para>
/// <para>
/// Endpoints appear a moment after the Bluetooth connection, so pending work is retried on
/// <see cref="IAudioEndpointService.EndpointsChanged"/> and every <see cref="RetryInterval"/> for <see cref="RetryWindow"/>.
/// Events only update state under one lock and schedule a pass on a timer (<see cref="SettleDelay"/>), which coalesces
/// bursts of endpoint notifications and keeps audio calls off the notification callback. Passes never run concurrently
/// and call the audio service outside the lock.
/// </para>
/// </remarks>
public sealed class AudioAutomation : IDisposable
{
    /// <summary>Delay between a trigger and the pass that handles it.</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>Interval between passes while work is pending.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long after a connect or settings change pending work is retried.</summary>
    internal static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(15);

    /// <summary>How long <see cref="Dispose"/> waits for a running pass before re-enabling endpoints.</summary>
    private static readonly TimeSpan ExitWaitTimeout = TimeSpan.FromSeconds(2);

    private const int MaxPassesPerRun = 4;

    /// <summary>Suffixes Windows appends to the device name for the hands-free endpoints (English Windows).</summary>
    private static readonly string[] HandsFreeSuffixes = { " Hands-Free AG Audio", " Hands-Free AG", " Hands-Free" };

    private readonly IDeviceManager _deviceManager;
    private readonly IAudioEndpointService _audio;
    private readonly ISettingsService _settings;
    private readonly TimeProvider _time;

    private readonly object _gate = new();

    // ── Guarded by _gate ─────────────────────────────────────────────────────
    private readonly Dictionary<string, string> _disabledByUs = new(StringComparer.OrdinalIgnoreCase); // id → friendly name
    private ITimer? _timer;
    private DateTimeOffset? _dueAt;
    private bool _started;
    private bool _disposed;
    private bool _disposeWaiting;       // Dispose waits for the running pass and re-enables endpoints itself
    private bool _running;
    private bool _rerun;

    private bool _autoSwitch;
    private bool _keepHighQuality;
    private string? _fallbackMicrophoneId;

    private bool _connected;
    private string? _deviceName;        // the connected AirPods, or the last connected ones while disconnected
    private string? _deviceContainerId; // normalized, see ContainerIds

    private bool _switchPending;
    private bool _communicationsPending;
    private bool _fallbackPending;
    private bool _restorePending;
    private bool _rememberPending;
    private int _switchRequest;         // incremented whenever the corresponding pending flag is (re)set,
    private int _communicationsRequest; // so a pass only clears a flag that was not set again meanwhile
    private int _fallbackRequest;
    private int _restoreRequest;
    private DateTimeOffset _retryUntil;

    private CaptureDefaults? _previousDefaults; // capture defaults before the setting was turned on; null = unknown
    private CaptureDefaults _expectedDefaults;  // capture defaults the policy left behind (null role = not recorded)
    private RoleFlags _observe;                 // roles whose expected default Windows had not assigned yet
    // ─────────────────────────────────────────────────────────────────────────

    public AudioAutomation(IDeviceManager deviceManager, IAudioEndpointService audio, ISettingsService settings)
        : this(deviceManager, audio, settings, TimeProvider.System)
    {
    }

    internal AudioAutomation(IDeviceManager deviceManager, IAudioEndpointService audio, ISettingsService settings, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(deviceManager);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _deviceManager = deviceManager;
        _audio = audio;
        _settings = settings;
        _time = timeProvider;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return;
            _started = true;
        }

        var timer = _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var initial = _settings.Current;
        lock (_gate)
        {
            if (_disposed)
            {
                timer.Dispose();
                return;
            }
            _timer = timer;
            // Baseline without transitions: a policy that is already on is applied on the next connect.
            _autoSwitch = initial.AutoSwitchOutputOnConnect;
            _keepHighQuality = initial.KeepHighQualityAudio;
            _fallbackMicrophoneId = NormalizeId(initial.FallbackMicrophoneId);
        }

        _settings.Changed += OnSettingsChanged;
        _deviceManager.StateChanged += OnStateChanged;
        _audio.EndpointsChanged += OnEndpointsChanged;

        // Settings or state may have changed before we subscribed.
        OnSettingsChanged(this, _settings.Current);
        OnStateChanged(this, _deviceManager.State);
    }

    /// <summary>Stops the automation and re-enables the endpoints it disabled (see the exit safety remarks).</summary>
    public void Dispose()
    {
        ITimer? timer;
        bool started;
        KeyValuePair<string, string>[] leftovers = Array.Empty<KeyValuePair<string, string>>();
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            timer = _timer;
            _timer = null;
            started = _started;

            // A running pass may still disable an endpoint: let it finish first (bounded, Dispose runs on app exit).
            if (_running)
            {
                _disposeWaiting = true;
                var deadline = Environment.TickCount64 + (long)ExitWaitTimeout.TotalMilliseconds;
                while (_running)
                {
                    var remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0 || !Monitor.Wait(_gate, (int)remaining))
                        break;
                }
                _disposeWaiting = false;
            }

            // Otherwise the running pass re-enables them when it finishes.
            if (!_running)
                leftovers = TakeDisabledByUs_NoLock();
        }

        timer?.Dispose();
        if (started)
        {
            _settings.Changed -= OnSettingsChanged;
            _deviceManager.StateChanged -= OnStateChanged;
            _audio.EndpointsChanged -= OnEndpointsChanged;
        }

        ReenableOnExit(leftovers);
    }

    // ── Event handlers ───────────────────────────────────────────────────────

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (settings is null)
            return;

        lock (_gate)
        {
            if (_disposed || _timer is null)
                return;

            var fallbackId = NormalizeId(settings.FallbackMicrophoneId);
            var keepChanged = settings.KeepHighQualityAudio != _keepHighQuality;
            var fallbackChanged = !string.Equals(fallbackId, _fallbackMicrophoneId, StringComparison.OrdinalIgnoreCase);

            _autoSwitch = settings.AutoSwitchOutputOnConnect;
            _keepHighQuality = settings.KeepHighQualityAudio;
            _fallbackMicrophoneId = fallbackId;

            if (keepChanged && _keepHighQuality)
            {
                Log.Info("Audio: keep high-quality audio turned on");
                _restorePending = false;
                _restoreRequest++; // a restore pass in progress must not forget the remembered defaults
                // Still remembered when a restore did not complete: those are the defaults from before our changes.
                if (_previousDefaults is null)
                    _rememberPending = true;
                SetFallbackPending_NoLock();
                if (_connected)
                    SetCommunicationsPending_NoLock();
            }
            else if (keepChanged)
            {
                Log.Info("Audio: keep high-quality audio turned off");
                _fallbackPending = false;
                _communicationsPending = false;
                _rememberPending = false;
                _restorePending = true;
                _restoreRequest++;
            }
            else if (fallbackChanged && _keepHighQuality)
            {
                SetFallbackPending_NoLock();
            }
            else
            {
                return;
            }

            ExtendRetryWindow_NoLock();
            Schedule_NoLock(SettleDelay);
        }
    }

    private void OnStateChanged(object? sender, DeviceState state)
    {
        if (state is null)
            return;

        lock (_gate)
        {
            if (_disposed || _timer is null)
                return;

            var name = string.IsNullOrWhiteSpace(state.Name) ? null : state.Name.Trim();
            var containerId = ContainerIds.Normalize(state.ContainerId);
            if (!state.IsConnected || (name is null && containerId is null))
            {
                if (_connected)
                {
                    _connected = false;
                    _switchPending = false;
                    _communicationsPending = false;
                }
                return;
            }

            if (_connected && IsSameDevice(_deviceName, _deviceContainerId, name, containerId))
            {
                // Keep what is known about this connection when a later snapshot lacks it.
                var nextName = name ?? _deviceName;
                var nextContainerId = containerId ?? _deviceContainerId;
                if (NamesEqual(_deviceName, nextName) && string.Equals(_deviceContainerId, nextContainerId, StringComparison.Ordinal))
                    return; // Battery, wear, ... changes: nothing to do.

                // Same connection, identified better (container id learned, device renamed): matching changes, the
                // policies are not triggered again.
                _deviceName = nextName;
                _deviceContainerId = nextContainerId;
                if (HasWork_NoLock())
                    Schedule_NoLock(SettleDelay);
                return;
            }

            _connected = true;
            _deviceName = name;
            _deviceContainerId = containerId;
            _switchPending = _autoSwitch;
            _switchRequest++;
            if (_keepHighQuality)
            {
                SetFallbackPending_NoLock();
                SetCommunicationsPending_NoLock();
            }
            ExtendRetryWindow_NoLock();
            Schedule_NoLock(SettleDelay);
        }
    }

    private void OnEndpointsChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || _timer is null || !HasWork_NoLock())
                return;
            Schedule_NoLock(SettleDelay);
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            _dueAt = null;
            if (_disposed)
                return;
            if (_running)
            {
                _rerun = true; // The running pass loops once more.
                return;
            }
            _running = true;
        }

        KeyValuePair<string, string>[]? leftovers = null;
        var passes = 0;
        try
        {
            while (true)
            {
                Snapshot snapshot;
                lock (_gate)
                {
                    _rerun = false;
                    snapshot = TakeSnapshot_NoLock();
                }

                var result = RunPass(snapshot);

                lock (_gate)
                {
                    ApplyResult_NoLock(snapshot, result);
                    if (_disposed)
                    {
                        leftovers = FinishAfterDispose_NoLock();
                        break;
                    }
                    if (!_rerun || ++passes >= MaxPassesPerRun)
                    {
                        _running = false;
                        if (_rerun)
                            Schedule_NoLock(SettleDelay);
                        ScheduleRetry_NoLock();
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Audio automation pass failed", ex);
            lock (_gate)
            {
                if (_disposed)
                {
                    leftovers = FinishAfterDispose_NoLock();
                }
                else
                {
                    _running = false;
                    ScheduleRetry_NoLock();
                }
            }
        }

        if (leftovers is not null)
            ReenableOnExit(leftovers);
    }

    // ── Pass (runs outside the lock, never concurrently) ─────────────────────

    private PassResult RunPass(Snapshot s)
    {
        var render = GetEndpoints(AudioFlow.Render);
        var capture = GetEndpoints(AudioFlow.Capture);
        var all = render.Concat(capture).ToList();
        var result = new PassResult();
        var hasDevice = s.DeviceName is not null || s.DeviceContainerId is not null;

        bool IsAirPods(AudioEndpoint endpoint) => IsDeviceEndpoint(endpoint, s.DeviceContainerId, s.DeviceName, all);

        var stereo = s.Connected && hasDevice
            ? render.FirstOrDefault(e => e.IsEnabled && !e.IsHandsFree && IsAirPods(e))
            : null;

        // Non-short-circuiting '&': both roles are attempted even if one fails.
        if (s.SwitchPending && s.AutoSwitch && stereo is not null
            && (SetDefault(stereo, AudioRole.Console) & SetDefault(stereo, AudioRole.Multimedia)))
        {
            result.SwitchDone = true;
            Log.Info($"Audio: default output set to '{stereo.FriendlyName}'");
        }

        if (s.KeepHighQuality)
        {
            if (s.RememberPending)
                result.Remembered = ReadCaptureDefaults(); // before anything below changes them

            if (s.CommunicationsPending && stereo is not null && SetDefault(stereo, AudioRole.Communications))
            {
                result.CommunicationsDone = true;
                Log.Info($"Audio: communications output set to '{stereo.FriendlyName}'");
            }

            var disabled = new List<AudioEndpoint>();
            CaptureDefaults? before = null;
            if (hasDevice)
            {
                foreach (var endpoint in capture)
                {
                    if (!IsAirPods(endpoint))
                        continue;
                    if (!endpoint.IsEnabled)
                    {
                        result.Owned.Add(endpoint); // disabled earlier (another session, a crash): re-enabled on exit too
                        continue;
                    }
                    before ??= ReadCaptureDefaults();
                    if (SetEnabled(endpoint, false))
                    {
                        result.Owned.Add(endpoint);
                        disabled.Add(endpoint);
                    }
                }
            }

            string? applied = null;
            if (s.FallbackPending)
                (result.FallbackDone, applied) = ApplyFallbackMicrophone(s.FallbackMicrophoneId, capture, IsAirPods);

            if (applied is not null)
            {
                result.Expected = new CaptureDefaults(applied, applied);
                result.Observe = new RoleFlags(false, false);
            }
            else
            {
                // Roles whose default was a microphone we just disabled: record what Windows picked instead. Windows may
                // assign it a moment later, so an unknown result is observed again by the next pass.
                var console = s.Observe.Console || (before is { } b1 && ContainsId(disabled, b1.Console));
                var communications = s.Observe.Communications || (before is { } b2 && ContainsId(disabled, b2.Communications));
                if (console || communications)
                {
                    var after = ReadCaptureDefaults();
                    result.Expected = new CaptureDefaults(console ? after.Console : null, communications ? after.Communications : null);
                    result.Observe = new RoleFlags(console && after.Console is null, communications && after.Communications is null);
                }
            }
        }
        else if (s.RestorePending)
        {
            var failed = false;
            var byId = new Dictionary<string, AudioEndpoint>(StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in capture)
                byId.TryAdd(endpoint.Id, endpoint);

            var ids = new Dictionary<string, string>(s.DisabledByUs, StringComparer.OrdinalIgnoreCase);
            if (hasDevice)
            {
                foreach (var endpoint in capture)
                {
                    if (!endpoint.IsEnabled && IsAirPods(endpoint))
                        ids.TryAdd(endpoint.Id, endpoint.FriendlyName);
                }
            }

            foreach (var (id, name) in ids)
            {
                var endpoint = byId.GetValueOrDefault(id);
                if (endpoint is { IsEnabled: true } || TrySetEnabled(id, true, endpoint?.FriendlyName ?? name))
                    result.Enabled.Add(id);
                else
                    failed = true;
            }

            if (s.PreviousDefaults is { } previous)
            {
                // Listed again: the previous default may be the microphone that was just re-enabled.
                var current = GetEndpoints(AudioFlow.Capture);
                failed |= !RestoreDefault(AudioRole.Console, previous.Console, s.ExpectedDefaults.Console, current);
                failed |= !RestoreDefault(AudioRole.Communications, previous.Communications, s.ExpectedDefaults.Communications, current);
            }

            // Disconnected AirPods may not list their endpoints: keep trying until a pass while connected succeeds.
            result.RestoreDone = s.Connected && !failed;
        }

        return result;
    }

    /// <returns>Whether the work is done, and the id of the microphone that is now the default (null when none was set).</returns>
    private (bool Done, string? AppliedId) ApplyFallbackMicrophone(
        string? fallbackId, IReadOnlyList<AudioEndpoint> capture, Func<AudioEndpoint, bool> isDeviceEndpoint)
    {
        if (fallbackId is null)
            return (true, null); // Windows picks another default once the hands-free mic is disabled.

        var microphone = capture.FirstOrDefault(e => IdsEqual(e.Id, fallbackId));
        if (microphone is null || !microphone.IsEnabled)
            return (false, null); // Not present (yet).

        if (isDeviceEndpoint(microphone))
        {
            Log.Warn($"Audio: fallback microphone '{microphone.FriendlyName}' belongs to the AirPods; ignored");
            return (true, null);
        }

        if (!(SetDefault(microphone, AudioRole.Console) & SetDefault(microphone, AudioRole.Communications)))
            return (false, null);

        Log.Info($"Audio: default microphone set to '{microphone.FriendlyName}'");
        return (true, microphone.Id);
    }

    /// <summary>
    /// Makes <paramref name="previousId"/> the <paramref name="role"/> capture default again, unless the current default
    /// is neither missing nor the one the policy left behind (<paramref name="expectedId"/>), i.e. the user changed it.
    /// </summary>
    /// <returns>False when restoring failed and should be retried.</returns>
    private bool RestoreDefault(AudioRole role, string? previousId, string? expectedId, IReadOnlyList<AudioEndpoint> capture)
    {
        if (previousId is null)
            return true;

        AudioEndpoint? current;
        try
        {
            current = _audio.GetDefault(AudioFlow.Capture, role);
        }
        catch (Exception ex)
        {
            Log.Error($"Audio: failed to read the {role} microphone", ex);
            return false;
        }

        if (current is not null)
        {
            if (IdsEqual(current.Id, previousId))
                return true;
            if (expectedId is null || !IdsEqual(current.Id, expectedId))
            {
                Log.Info($"Audio: {role} microphone was changed to '{current.FriendlyName}'; previous default not restored");
                return true;
            }
        }

        var previous = capture.FirstOrDefault(e => IdsEqual(e.Id, previousId));
        if (previous is null || !previous.IsEnabled)
        {
            Log.Info($"Audio: previous {role} microphone is not available; not restored");
            return true;
        }

        if (!SetDefault(previous, role))
            return false;

        Log.Info($"Audio: {role} microphone restored to '{previous.FriendlyName}'");
        return true;
    }

    private CaptureDefaults ReadCaptureDefaults() =>
        new(ReadDefaultId(AudioFlow.Capture, AudioRole.Console), ReadDefaultId(AudioFlow.Capture, AudioRole.Communications));

    private string? ReadDefaultId(AudioFlow flow, AudioRole role)
    {
        try
        {
            return _audio.GetDefault(flow, role) is { Id: { Length: > 0 } id } ? id : null;
        }
        catch (Exception ex)
        {
            Log.Error($"Audio: failed to read the {role} {flow} default", ex);
            return null;
        }
    }

    private IReadOnlyList<AudioEndpoint> GetEndpoints(AudioFlow flow)
    {
        try
        {
            return (_audio.GetEndpoints(flow) ?? Array.Empty<AudioEndpoint>())
                .Where(e => e is not null && !string.IsNullOrEmpty(e.Id) && e.Flow == flow)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Error($"Audio: failed to list {flow} endpoints", ex);
            return Array.Empty<AudioEndpoint>();
        }
    }

    private bool SetDefault(AudioEndpoint endpoint, AudioRole role)
    {
        try
        {
            var current = _audio.GetDefault(endpoint.Flow, role);
            if (current is not null && IdsEqual(current.Id, endpoint.Id))
                return true;
            if (_audio.TrySetDefault(endpoint.Id, role))
                return true;
            Log.Warn($"Audio: could not make '{endpoint.FriendlyName}' the {role} default");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error($"Audio: failed to make '{endpoint.FriendlyName}' the {role} default", ex);
            return false;
        }
    }

    private bool SetEnabled(AudioEndpoint endpoint, bool enabled) => TrySetEnabled(endpoint.Id, enabled, endpoint.FriendlyName);

    private bool TrySetEnabled(string id, bool enabled, string displayName)
    {
        var verb = enabled ? "enable" : "disable";
        try
        {
            if (_audio.TrySetEnabled(id, enabled))
            {
                Log.Info($"Audio: {verb}d '{displayName}'");
                return true;
            }
            Log.Warn($"Audio: could not {verb} '{displayName}'");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error($"Audio: failed to {verb} '{displayName}'", ex);
            return false;
        }
    }

    /// <summary>Exit/uninstall safety: never leave an endpoint disabled while WinPods is not running.</summary>
    private void ReenableOnExit(IReadOnlyCollection<KeyValuePair<string, string>> endpoints)
    {
        if (endpoints.Count == 0)
            return;

        Log.Info($"Audio: re-enabling {endpoints.Count} endpoint(s) on exit");
        foreach (var (id, name) in endpoints)
            TrySetEnabled(id, true, name);
    }

    // ── State (all *_NoLock methods require _gate) ───────────────────────────

    private bool HasDevice_NoLock() => _deviceName is not null || _deviceContainerId is not null;

    private bool HasWork_NoLock() =>
        (_switchPending && _connected)
        || (_communicationsPending && _connected)
        || _fallbackPending
        || _restorePending
        || _rememberPending
        || (_keepHighQuality && HasDevice_NoLock());

    private void SetFallbackPending_NoLock()
    {
        _fallbackPending = true;
        _fallbackRequest++;
    }

    private void SetCommunicationsPending_NoLock()
    {
        _communicationsPending = true;
        _communicationsRequest++;
    }

    private void ExtendRetryWindow_NoLock()
    {
        var until = _time.GetUtcNow() + RetryWindow;
        if (until > _retryUntil)
            _retryUntil = until;
    }

    private void Schedule_NoLock(TimeSpan delay)
    {
        if (_timer is null)
            return;
        var due = _time.GetUtcNow() + delay;
        if (_dueAt is { } existing && existing <= due)
            return;
        _dueAt = due;
        _timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void ScheduleRetry_NoLock()
    {
        var outputPending = (_switchPending || _communicationsPending) && _connected;
        if (!outputPending && !_fallbackPending)
            return;

        if (_time.GetUtcNow() < _retryUntil)
        {
            Schedule_NoLock(RetryInterval);
            return;
        }

        if (outputPending)
            Log.Warn($"Audio: no stereo output endpoint found for '{_deviceName ?? _deviceContainerId}'");
        if (_fallbackPending)
            Log.Warn("Audio: the fallback microphone is not available");
        _switchPending = false;
        _communicationsPending = false;
        _fallbackPending = false;
    }

    private KeyValuePair<string, string>[] TakeDisabledByUs_NoLock()
    {
        var endpoints = _disabledByUs.ToArray();
        _disabledByUs.Clear();
        return endpoints;
    }

    /// <summary>Ends a pass that noticed <see cref="Dispose"/>; returns the endpoints to re-enable, unless Dispose does it.</summary>
    private KeyValuePair<string, string>[]? FinishAfterDispose_NoLock()
    {
        _running = false;
        if (_disposeWaiting)
        {
            Monitor.PulseAll(_gate);
            return null;
        }
        return TakeDisabledByUs_NoLock();
    }

    private Snapshot TakeSnapshot_NoLock() => new(
        _connected,
        _deviceName,
        _deviceContainerId,
        _autoSwitch,
        _keepHighQuality,
        _fallbackMicrophoneId,
        _switchPending,
        _communicationsPending,
        _fallbackPending,
        _restorePending,
        _rememberPending,
        _switchRequest,
        _communicationsRequest,
        _fallbackRequest,
        _restoreRequest,
        new Dictionary<string, string>(_disabledByUs, StringComparer.OrdinalIgnoreCase),
        _previousDefaults,
        _expectedDefaults,
        _observe);

    private void ApplyResult_NoLock(Snapshot s, PassResult result)
    {
        foreach (var endpoint in result.Owned)
            _disabledByUs[endpoint.Id] = endpoint.FriendlyName;
        foreach (var id in result.Enabled)
            _disabledByUs.Remove(id);

        if (result.SwitchDone && s.SwitchRequest == _switchRequest)
            _switchPending = false;
        if (result.CommunicationsDone && s.CommunicationsRequest == _communicationsRequest)
            _communicationsPending = false;
        if (result.FallbackDone && s.FallbackRequest == _fallbackRequest)
            _fallbackPending = false;

        if (result.Remembered is { } remembered)
        {
            // Kept even if the setting was turned off meanwhile: this pass may have changed the defaults.
            _rememberPending = false;
            _previousDefaults ??= remembered;
        }
        if (result.Expected is { } expected)
        {
            _expectedDefaults = new CaptureDefaults(
                expected.Console ?? _expectedDefaults.Console,
                expected.Communications ?? _expectedDefaults.Communications);
        }
        if (result.Observe is { } observe)
            _observe = observe;

        if (result.RestoreDone && s.RestoreRequest == _restoreRequest)
        {
            _restorePending = false;
            _previousDefaults = null;
            _expectedDefaults = default;
            _observe = default;
        }
    }

    // ── Endpoint matching ────────────────────────────────────────────────────

    /// <summary>
    /// True when <paramref name="endpoint"/> is a Bluetooth endpoint of the connected device: when both container ids
    /// are known they decide (case-insensitive, braces ignored); otherwise the name heuristic of
    /// <see cref="IsDeviceEndpoint(AudioEndpoint, string, IReadOnlyCollection{AudioEndpoint})"/> applies.
    /// </summary>
    internal static bool IsDeviceEndpoint(
        AudioEndpoint endpoint, string? deviceContainerId, string? deviceName, IReadOnlyCollection<AudioEndpoint> allEndpoints)
    {
        if (endpoint is null || !endpoint.IsBluetooth)
            return false;

        var deviceContainer = ContainerIds.Normalize(deviceContainerId);
        var endpointContainer = ContainerIds.Normalize(endpoint.ContainerId);
        if (deviceContainer is not null && endpointContainer is not null)
            return string.Equals(deviceContainer, endpointContainer, StringComparison.Ordinal);

        return deviceName is not null && IsDeviceEndpoint(endpoint, deviceName, allEndpoints);
    }

    /// <summary>
    /// Name heuristic: true when <paramref name="endpoint"/> is a Bluetooth endpoint of the device called
    /// <paramref name="deviceName"/>: its friendly name (or the part in parentheses, e.g.
    /// <c>Headphones (Simon's AirPods Max)</c>) equals the device name. Hands-free and capture endpoints may carry a
    /// suffix (<c>Simon's AirPods Max Hands-Free</c>); an unknown (e.g. localized) suffix is accepted unless another
    /// Bluetooth stereo endpoint explains the name better (device <c>AirPods</c> must not match
    /// <c>Headset (AirPods Pro Hands-Free)</c>).
    /// </summary>
    /// <param name="allEndpoints">All known endpoints (both flows), used to disambiguate unknown suffixes.</param>
    internal static bool IsDeviceEndpoint(AudioEndpoint endpoint, string deviceName, IReadOnlyCollection<AudioEndpoint> allEndpoints)
    {
        if (endpoint is null || !endpoint.IsBluetooth || string.IsNullOrWhiteSpace(endpoint.FriendlyName))
            return false;

        var name = NormalizeName(deviceName);
        if (name.Length == 0)
            return false;

        if (NamesEqual(NormalizeName(endpoint.FriendlyName), name))
            return true;

        var inner = EndpointDeviceName(endpoint.FriendlyName);
        if (inner is null)
            return false;
        if (NamesEqual(inner, name))
            return true;

        if (!endpoint.IsHandsFree && endpoint.Flow != AudioFlow.Capture)
            return false;
        if (!inner.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var suffix in HandsFreeSuffixes)
        {
            if (NamesEqual(inner, name + suffix))
                return true;
        }

        foreach (var other in allEndpoints)
        {
            if (other is null || !other.IsBluetooth || other.IsHandsFree || other.Flow != AudioFlow.Render)
                continue;
            var otherName = EndpointDeviceName(other.FriendlyName);
            if (otherName is null || otherName.Length <= name.Length)
                continue;
            if (NamesEqual(inner, otherName) || inner.StartsWith(otherName + " ", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>The device part of an endpoint name: the text inside the outermost parentheses, or the whole name.</summary>
    internal static string? EndpointDeviceName(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
            return null;

        var open = friendlyName.IndexOf('(');
        var close = friendlyName.LastIndexOf(')');
        var inner = open >= 0 && close > open ? friendlyName.Substring(open + 1, close - open - 1) : friendlyName;
        inner = NormalizeName(inner);
        return inner.Length == 0 ? null : inner;
    }

    /// <summary>
    /// Same physical device: decided by the container ids when both are known, otherwise by the name.
    /// </summary>
    private static bool IsSameDevice(string? name, string? containerId, string? otherName, string? otherContainerId)
    {
        if (containerId is not null && otherContainerId is not null)
            return string.Equals(containerId, otherContainerId, StringComparison.Ordinal);
        return name is not null && NamesEqual(name, otherName);
    }

    /// <summary>Trims and unifies apostrophes ("Simon’s" vs "Simon's").</summary>
    private static string NormalizeName(string? name) =>
        (name ?? string.Empty).Trim().Replace('’', '\'').Replace('‘', '\'').Replace('ʼ', '\'');

    private static bool NamesEqual(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IdsEqual(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsId(IEnumerable<AudioEndpoint> endpoints, string? id) =>
        id is not null && endpoints.Any(e => IdsEqual(e.Id, id));

    private static string? NormalizeId(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim();

    /// <summary>Default capture endpoint ids for the roles the policy changes; null = none / not recorded.</summary>
    private readonly record struct CaptureDefaults(string? Console, string? Communications);

    private readonly record struct RoleFlags(bool Console, bool Communications);

    private readonly record struct Snapshot(
        bool Connected,
        string? DeviceName,
        string? DeviceContainerId,
        bool AutoSwitch,
        bool KeepHighQuality,
        string? FallbackMicrophoneId,
        bool SwitchPending,
        bool CommunicationsPending,
        bool FallbackPending,
        bool RestorePending,
        bool RememberPending,
        int SwitchRequest,
        int CommunicationsRequest,
        int FallbackRequest,
        int RestoreRequest,
        IReadOnlyDictionary<string, string> DisabledByUs,
        CaptureDefaults? PreviousDefaults,
        CaptureDefaults ExpectedDefaults,
        RoleFlags Observe);

    private sealed class PassResult
    {
        public bool SwitchDone { get; set; }
        public bool CommunicationsDone { get; set; }
        public bool FallbackDone { get; set; }
        public bool RestoreDone { get; set; }
        public CaptureDefaults? Remembered { get; set; }
        public CaptureDefaults? Expected { get; set; }

        /// <summary>When set, replaces the roles to observe again (see <see cref="Expected"/>).</summary>
        public RoleFlags? Observe { get; set; }

        /// <summary>Endpoints that are disabled on our behalf now (re-enabled on turn-off and exit).</summary>
        public List<AudioEndpoint> Owned { get; } = new();
        public List<string> Enabled { get; } = new();
    }
}
