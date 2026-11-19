using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Services;

/// <summary>Switches default output to the AirPods on connect and applies the "keep high-quality audio" policy.</summary>
/// <remarks>
/// <para>
/// The AirPods endpoints are found by name: Windows calls them e.g. <c>Headphones (Simon's AirPods Max)</c> (stereo) and
/// <c>Headset (Simon's AirPods Max Hands-Free)</c> (HFP), see <see cref="IsDeviceEndpoint"/>. Only Bluetooth endpoints
/// whose name matches the connected AirPods are ever disabled or re-enabled.
/// </para>
/// <para>
/// On connect (<see cref="AppSettings.AutoSwitchOutputOnConnect"/>) the stereo render endpoint becomes the default for
/// <see cref="AudioRole.Console"/> and <see cref="AudioRole.Multimedia"/>. With
/// <see cref="AppSettings.KeepHighQualityAudio"/> the AirPods hands-free capture endpoint is disabled (so no app can
/// switch them to HFP) and <see cref="AppSettings.FallbackMicrophoneId"/> becomes the default capture device for
/// <see cref="AudioRole.Console"/> and <see cref="AudioRole.Communications"/>; turning the setting off re-enables the
/// endpoint. Endpoints appear a moment after the Bluetooth connection, so pending work is retried on
/// <see cref="IAudioEndpointService.EndpointsChanged"/> and every <see cref="RetryInterval"/> for <see cref="RetryWindow"/>.
/// </para>
/// <para>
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

    private const int MaxPassesPerRun = 4;

    /// <summary>Suffixes Windows appends to the device name for the hands-free endpoints (English Windows).</summary>
    private static readonly string[] HandsFreeSuffixes = { " Hands-Free AG Audio", " Hands-Free AG", " Hands-Free" };

    private readonly IDeviceManager _deviceManager;
    private readonly IAudioEndpointService _audio;
    private readonly ISettingsService _settings;
    private readonly TimeProvider _time;

    private readonly object _gate = new();

    // ── Guarded by _gate ─────────────────────────────────────────────────────
    private readonly HashSet<string> _disabledByUs = new(StringComparer.OrdinalIgnoreCase);
    private ITimer? _timer;
    private DateTimeOffset? _dueAt;
    private bool _started;
    private bool _disposed;
    private bool _running;
    private bool _rerun;

    private bool _autoSwitch;
    private bool _keepHighQuality;
    private string? _fallbackMicrophoneId;

    private bool _connected;
    private string? _deviceName;        // the connected AirPods, or the last connected ones while disconnected

    private bool _switchPending;
    private bool _fallbackPending;
    private bool _restorePending;
    private int _switchRequest;         // incremented whenever the corresponding pending flag is (re)set,
    private int _fallbackRequest;       // so a pass only clears a flag that was not set again meanwhile
    private int _restoreRequest;
    private DateTimeOffset _retryUntil;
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

    public void Dispose()
    {
        ITimer? timer;
        bool started;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            timer = _timer;
            _timer = null;
            started = _started;
        }

        timer?.Dispose();
        if (!started)
            return;

        _settings.Changed -= OnSettingsChanged;
        _deviceManager.StateChanged -= OnStateChanged;
        _audio.EndpointsChanged -= OnEndpointsChanged;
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
                SetFallbackPending_NoLock();
            }
            else if (keepChanged)
            {
                Log.Info("Audio: keep high-quality audio turned off");
                _fallbackPending = false;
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
            if (!state.IsConnected || name is null)
            {
                if (_connected)
                {
                    _connected = false;
                    _switchPending = false;
                }
                return;
            }

            if (_connected && string.Equals(_deviceName, name, StringComparison.OrdinalIgnoreCase))
                return; // Battery, wear, ... changes: nothing to do.

            _connected = true;
            _deviceName = name;
            _switchPending = _autoSwitch;
            _switchRequest++;
            if (_keepHighQuality)
                SetFallbackPending_NoLock();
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
                        _running = false;
                        return;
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
                _running = false;
                if (!_disposed)
                    ScheduleRetry_NoLock();
            }
        }
    }

    // ── Pass (runs outside the lock, never concurrently) ─────────────────────

    private PassResult RunPass(Snapshot s)
    {
        var render = GetEndpoints(AudioFlow.Render);
        var capture = GetEndpoints(AudioFlow.Capture);
        var all = render.Concat(capture).ToList();
        var result = new PassResult();

        if (s.SwitchPending && s.Connected && s.AutoSwitch && s.DeviceName is { } connectedName)
        {
            var output = render.FirstOrDefault(e => e.IsEnabled && !e.IsHandsFree && IsDeviceEndpoint(e, connectedName, all));
            // Non-short-circuiting '&': both roles are attempted even if one fails.
            if (output is not null && SetDefault(output, AudioRole.Console) & SetDefault(output, AudioRole.Multimedia))
            {
                result.SwitchDone = true;
                Log.Info($"Audio: default output set to '{output.FriendlyName}'");
            }
        }

        if (s.KeepHighQuality)
        {
            if (s.DeviceName is { } name)
            {
                foreach (var endpoint in capture)
                {
                    if (endpoint.IsEnabled && IsDeviceEndpoint(endpoint, name, all) && SetEnabled(endpoint, false))
                        result.Disabled.Add(endpoint.Id);
                }
            }

            if (s.FallbackPending)
                result.FallbackDone = ApplyFallbackMicrophone(s, capture, all);
        }
        else if (s.RestorePending)
        {
            var failed = false;
            var ids = new HashSet<string>(s.DisabledByUs, StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, AudioEndpoint>(StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in capture)
                byId.TryAdd(endpoint.Id, endpoint);
            if (s.DeviceName is { } name)
            {
                foreach (var endpoint in capture)
                {
                    if (!endpoint.IsEnabled && IsDeviceEndpoint(endpoint, name, all))
                        ids.Add(endpoint.Id);
                }
            }

            foreach (var id in ids)
            {
                var endpoint = byId.GetValueOrDefault(id);
                if (endpoint is { IsEnabled: true } || TrySetEnabled(id, true, endpoint?.FriendlyName ?? id))
                    result.Enabled.Add(id);
                else
                    failed = true;
            }

            // Disconnected AirPods may not list their endpoints: keep trying until a pass while connected succeeds.
            result.RestoreDone = s.Connected && !failed;
        }

        return result;
    }

    private bool ApplyFallbackMicrophone(Snapshot s, IReadOnlyList<AudioEndpoint> capture, IReadOnlyList<AudioEndpoint> all)
    {
        if (s.FallbackMicrophoneId is not { } fallbackId)
            return true; // Windows picks another default once the hands-free mic is disabled.

        var microphone = capture.FirstOrDefault(e => string.Equals(e.Id, fallbackId, StringComparison.OrdinalIgnoreCase));
        if (microphone is null || !microphone.IsEnabled)
            return false; // Not present (yet).

        if (s.DeviceName is { } name && IsDeviceEndpoint(microphone, name, all))
        {
            Log.Warn($"Audio: fallback microphone '{microphone.FriendlyName}' belongs to the AirPods; ignored");
            return true;
        }

        if (!(SetDefault(microphone, AudioRole.Console) & SetDefault(microphone, AudioRole.Communications)))
            return false;

        Log.Info($"Audio: default microphone set to '{microphone.FriendlyName}'");
        return true;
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
            if (current is not null && string.Equals(current.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase))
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

    // ── State (all *_NoLock methods require _gate) ───────────────────────────

    private bool HasWork_NoLock() =>
        (_switchPending && _connected) || _fallbackPending || _restorePending || (_keepHighQuality && _deviceName is not null);

    private void SetFallbackPending_NoLock()
    {
        _fallbackPending = true;
        _fallbackRequest++;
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
        var retrying = (_switchPending && _connected) || _fallbackPending;
        if (!retrying)
            return;

        if (_time.GetUtcNow() < _retryUntil)
        {
            Schedule_NoLock(RetryInterval);
            return;
        }

        if (_switchPending && _connected)
            Log.Warn($"Audio: no stereo output endpoint found for '{_deviceName}'");
        if (_fallbackPending)
            Log.Warn("Audio: the fallback microphone is not available");
        _switchPending = false;
        _fallbackPending = false;
    }

    private Snapshot TakeSnapshot_NoLock() => new(
        _connected,
        _deviceName,
        _autoSwitch,
        _keepHighQuality,
        _fallbackMicrophoneId,
        _switchPending,
        _fallbackPending,
        _restorePending,
        _switchRequest,
        _fallbackRequest,
        _restoreRequest,
        _disabledByUs.ToArray());

    private void ApplyResult_NoLock(Snapshot s, PassResult result)
    {
        foreach (var id in result.Disabled)
            _disabledByUs.Add(id);
        foreach (var id in result.Enabled)
            _disabledByUs.Remove(id);

        if (result.SwitchDone && s.SwitchRequest == _switchRequest)
            _switchPending = false;
        if (result.FallbackDone && s.FallbackRequest == _fallbackRequest)
            _fallbackPending = false;
        if (result.RestoreDone && s.RestoreRequest == _restoreRequest)
            _restorePending = false;
    }

    // ── Endpoint matching ────────────────────────────────────────────────────

    /// <summary>
    /// True when <paramref name="endpoint"/> is a Bluetooth endpoint of the device called <paramref name="deviceName"/>:
    /// its friendly name (or the part in parentheses, e.g. <c>Headphones (Simon's AirPods Max)</c>) equals the device name.
    /// Hands-free and capture endpoints may carry a suffix (<c>Simon's AirPods Max Hands-Free</c>); an unknown (e.g.
    /// localized) suffix is accepted unless another Bluetooth stereo endpoint explains the name better (device
    /// <c>AirPods</c> must not match <c>Headset (AirPods Pro Hands-Free)</c>).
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

    /// <summary>Trims and unifies apostrophes ("Simon’s" vs "Simon's").</summary>
    private static string NormalizeName(string? name) =>
        (name ?? string.Empty).Trim().Replace('’', '\'').Replace('‘', '\'').Replace('ʼ', '\'');

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeId(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim();

    private readonly record struct Snapshot(
        bool Connected,
        string? DeviceName,
        bool AutoSwitch,
        bool KeepHighQuality,
        string? FallbackMicrophoneId,
        bool SwitchPending,
        bool FallbackPending,
        bool RestorePending,
        int SwitchRequest,
        int FallbackRequest,
        int RestoreRequest,
        string[] DisabledByUs);

    private sealed class PassResult
    {
        public bool SwitchDone { get; set; }
        public bool FallbackDone { get; set; }
        public bool RestoreDone { get; set; }
        public List<string> Disabled { get; } = new();
        public List<string> Enabled { get; } = new();
    }
}
