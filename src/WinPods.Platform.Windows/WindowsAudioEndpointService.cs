using System.Runtime.InteropServices;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Platform.Windows.Interop;

namespace WinPods.Platform.Windows;

/// <summary>
/// Core Audio endpoint enumeration (MMDevice API) plus default-device switching and endpoint enable/disable through
/// the undocumented <c>IPolicyConfig</c> — the same calls the classic Sound control panel makes, no elevation needed.
/// <para>
/// Render endpoints are listed when active; capture endpoints when active <b>or disabled</b>, so a hands-free mic that
/// "Keep high-quality audio" disabled can be found and re-enabled. Bluetooth / hands-free detection: see
/// <see cref="CoreAudioDevices.Classify"/>.
/// </para>
/// <para>
/// <see cref="EndpointsChanged"/> is raised on a thread-pool thread, debounced (300 ms), after devices are added,
/// removed, change state, change name or a default device changes. All COM work runs in the MTA (calls from the UI
/// thread hop to the thread pool). Fails soft: errors are logged and reported as empty/null/false.
/// </para>
/// </summary>
public sealed class WindowsAudioEndpointService : IAudioEndpointService
{
    private static readonly TimeSpan ChangeDebounce = TimeSpan.FromMilliseconds(300);

    private readonly object _gate = new();
    private readonly NotificationClient _notificationClient;
    private readonly LogThrottle _warnings = new(TimeSpan.FromMinutes(1));
    private readonly HashSet<string> _containerLogged = new(StringComparer.OrdinalIgnoreCase);
    private IMMDeviceEnumerator? _notificationEnumerator;
    private Timer? _changeTimer;
    private string? _lastBluetoothSummary;
    private volatile bool _disposed;

    public WindowsAudioEndpointService()
    {
        _notificationClient = new NotificationClient(this);

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = ComApartment.Run<IMMDeviceEnumerator?>(RegisterNotifications);
        }
        catch (Exception ex)
        {
            Log.Warn($"Audio: Core Audio is unavailable; endpoint switching and change notifications disabled: {ex.Describe()}");
        }

        lock (_gate) _notificationEnumerator = enumerator;

        // Log the Bluetooth endpoints once at startup (diagnostics for the hands-free heuristics).
        ThreadPool.QueueUserWorkItem(_ => LogBluetoothEndpoints());
    }

    public event EventHandler? EndpointsChanged;

    public IReadOnlyList<AudioEndpoint> GetEndpoints(AudioFlow flow)
    {
        if (_disposed) return Array.Empty<AudioEndpoint>();
        try
        {
            var stateMask = flow == AudioFlow.Capture ? DeviceStates.Active | DeviceStates.Disabled : DeviceStates.Active;
            return ComApartment.Run(() => EnumerateEndpoints(flow, stateMask))
                .Select(details => details.Endpoint)
                .ToArray();
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Audio: could not enumerate {flow} endpoints: {ex.Describe()}");
            return Array.Empty<AudioEndpoint>();
        }
    }

    public AudioEndpoint? GetDefault(AudioFlow flow, AudioRole role)
    {
        if (_disposed) return null;
        try
        {
            return ComApartment.Run(() => QueryDefault(flow, role));
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Audio: could not read the default {flow}/{role} endpoint: {ex.Describe()}");
            return null;
        }
    }

    public bool TrySetDefault(string endpointId, AudioRole role)
    {
        if (_disposed || string.IsNullOrWhiteSpace(endpointId)) return false;
        try
        {
            return ComApartment.Run(() => SetDefault(endpointId, role));
        }
        catch (Exception ex)
        {
            Log.Warn($"Audio: could not set the default {role} endpoint to '{endpointId}': {ex.Describe()}");
            return false;
        }
    }

    public bool TrySetEnabled(string endpointId, bool enabled)
    {
        if (_disposed || string.IsNullOrWhiteSpace(endpointId)) return false;
        try
        {
            return ComApartment.Run(() => SetEnabled(endpointId, enabled));
        }
        catch (Exception ex)
        {
            Log.Warn($"Audio: could not {(enabled ? "enable" : "disable")} endpoint '{endpointId}': {ex.Describe()}");
            return false;
        }
    }

    public void Dispose()
    {
        IMMDeviceEnumerator? enumerator;
        Timer? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            enumerator = _notificationEnumerator;
            _notificationEnumerator = null;
            timer = _changeTimer;
            _changeTimer = null;
        }

        timer?.Dispose();

        // Never hold _gate here: Unregister waits for in-flight callbacks, and callbacks take _gate briefly.
        if (enumerator is { } registered)
        {
            try
            {
                ComApartment.Run(() =>
                {
                    var hr = registered.UnregisterEndpointNotificationCallback(_notificationClient);
                    if (hr < 0) Log.Warn($"Audio: could not unregister endpoint notifications (0x{hr:X8})");
                    CoreAudioDevices.Release(registered);
                });
            }
            catch (Exception ex)
            {
                Log.Warn($"Audio: error while releasing Core Audio: {ex.Describe()}");
            }
        }

        EndpointsChanged = null;
    }

    // ── COM work (MTA) ─────────────────────────────────────────────────────────

    private IMMDeviceEnumerator? RegisterNotifications()
    {
        var enumerator = CoreAudioDevices.CreateEnumerator();
        var hr = enumerator.RegisterEndpointNotificationCallback(_notificationClient);
        if (hr < 0)
        {
            CoreAudioDevices.Release(enumerator);
            Log.Warn($"Audio: could not register for endpoint notifications (0x{hr:X8}); EndpointsChanged will not fire");
            return null;
        }

        Log.Info("Audio: endpoint service started (Core Audio notifications registered)");
        return enumerator;
    }

    private List<EndpointDetails> EnumerateEndpoints(AudioFlow flow, uint stateMask)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CoreAudioDevices.CreateEnumerator();
            enumerator.EnumAudioEndpoints(CoreAudioDevices.ToDataFlow(flow), stateMask, out collection);
            collection.GetCount(out var count);

            var result = new List<EndpointDetails>((int)count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    collection.Item(i, out device);
                    result.Add(CoreAudioDevices.Describe(device, flow));
                }
                catch (Exception ex)
                {
                    // Skip the one broken endpoint, keep the rest.
                    _warnings.Warn($"Audio: could not read a {flow} endpoint: {ex.Describe()}");
                }
                finally
                {
                    CoreAudioDevices.Release(device);
                }
            }
            return result;
        }
        finally
        {
            CoreAudioDevices.Release(collection);
            CoreAudioDevices.Release(enumerator);
        }
    }

    private AudioEndpoint? QueryDefault(AudioFlow flow, AudioRole role)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = CoreAudioDevices.CreateEnumerator();
            var hr = enumerator.GetDefaultAudioEndpoint(CoreAudioDevices.ToDataFlow(flow), CoreAudioDevices.ToRole(role), out device);
            if (hr == CoreAudioConstants.ENotFound || (hr >= 0 && device is null)) return null;
            if (hr < 0 || device is null)
            {
                _warnings.Warn($"Audio: GetDefaultAudioEndpoint({flow}, {role}) failed (0x{hr:X8})");
                return null;
            }
            return CoreAudioDevices.Describe(device, flow).Endpoint;
        }
        finally
        {
            CoreAudioDevices.Release(device);
            CoreAudioDevices.Release(enumerator);
        }
    }

    private static bool SetDefault(string endpointId, AudioRole role)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IMMDevice? current = null;
        IPolicyConfig? policy = null;
        try
        {
            enumerator = CoreAudioDevices.CreateEnumerator();
            var hr = enumerator.GetDevice(endpointId, out device);
            if (hr < 0 || device is null)
            {
                Log.Warn($"Audio: cannot set default {role} endpoint: '{endpointId}' not found (0x{hr:X8})");
                return false;
            }

            var name = CoreAudioDevices.ReadProperties(device)?.DisplayName ?? endpointId;
            var state = CoreAudioDevices.GetState(device);
            if (state != DeviceStates.Active)
            {
                Log.Warn($"Audio: cannot make '{name}' the default {role} device: it is {CoreAudioDevices.DescribeState(state)}");
                return false;
            }

            // Re-setting the current default would raise a notification for nothing (and could feed a switch loop).
            var flow = CoreAudioDevices.GetFlow(device, endpointId);
            if (flow is AudioFlow knownFlow)
            {
                hr = enumerator.GetDefaultAudioEndpoint(CoreAudioDevices.ToDataFlow(knownFlow), CoreAudioDevices.ToRole(role), out current);
                if (hr >= 0 && current is not null
                    && string.Equals(CoreAudioDevices.GetId(current), endpointId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            policy = CoreAudioDevices.CreatePolicyConfig();
            hr = policy.SetDefaultEndpoint(endpointId, CoreAudioDevices.ToRole(role));
            if (hr < 0)
            {
                Log.Warn($"Audio: IPolicyConfig.SetDefaultEndpoint('{name}', {role}) failed (0x{hr:X8})");
                return false;
            }

            Log.Info($"Audio: '{name}' is now the default {role} {(flow == AudioFlow.Capture ? "input" : "output")} device");
            return true;
        }
        finally
        {
            CoreAudioDevices.Release(policy);
            CoreAudioDevices.Release(current);
            CoreAudioDevices.Release(device);
            CoreAudioDevices.Release(enumerator);
        }
    }

    private static bool SetEnabled(string endpointId, bool enabled)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IPolicyConfig? policy = null;
        try
        {
            enumerator = CoreAudioDevices.CreateEnumerator();
            var hr = enumerator.GetDevice(endpointId, out device);
            if (hr < 0 || device is null)
            {
                Log.Warn($"Audio: cannot {(enabled ? "enable" : "disable")} '{endpointId}': endpoint not found (0x{hr:X8})");
                return false;
            }

            var name = CoreAudioDevices.ReadProperties(device)?.DisplayName ?? endpointId;
            var state = CoreAudioDevices.GetState(device);
            var isEnabled = state != DeviceStates.Disabled;
            if (isEnabled == enabled) return true;

            policy = CoreAudioDevices.CreatePolicyConfig();
            hr = policy.SetEndpointVisibility(endpointId, enabled ? 1 : 0);
            if (hr < 0)
            {
                var hint = hr == CoreAudioConstants.EAccessDenied ? " (access denied)" : string.Empty;
                Log.Warn($"Audio: IPolicyConfig.SetEndpointVisibility('{name}', {enabled}) failed (0x{hr:X8}){hint}");
                return false;
            }

            Log.Info($"Audio: {(enabled ? "enabled" : "disabled")} endpoint '{name}'");
            return true;
        }
        finally
        {
            CoreAudioDevices.Release(policy);
            CoreAudioDevices.Release(device);
            CoreAudioDevices.Release(enumerator);
        }
    }

    // ── notifications ──────────────────────────────────────────────────────────

    /// <summary>Called on the MMDevAPI notification thread: only (re)arms the debounce timer, never blocks.</summary>
    private void OnEndpointNotification()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                _changeTimer ??= new Timer(_ => RaiseEndpointsChanged(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _changeTimer.Change(ChangeDebounce, Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Audio: could not schedule EndpointsChanged: {ex.Describe()}");
        }
    }

    /// <summary>Debounce timer callback (thread pool, MTA).</summary>
    private void RaiseEndpointsChanged()
    {
        if (_disposed) return;
        LogBluetoothEndpoints();

        try
        {
            EndpointsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Error("EndpointsChanged handler failed", ex);
        }
    }

    /// <summary>
    /// Logs the Bluetooth endpoints and how they were classified whenever that set changes, plus each endpoint's PnP
    /// container id once (to verify it matches the container id the connection monitor reports for the AirPods).
    /// </summary>
    private void LogBluetoothEndpoints()
    {
        if (_disposed) return;
        try
        {
            var bluetooth = EnumerateEndpoints(AudioFlow.Render, DeviceStates.Active | DeviceStates.Disabled)
                .Concat(EnumerateEndpoints(AudioFlow.Capture, DeviceStates.Active | DeviceStates.Disabled))
                .Where(details => details.Endpoint.IsBluetooth)
                .ToList();
            var summary = string.Join("; ", bluetooth.Select(details =>
            {
                var endpoint = details.Endpoint;
                var kind = endpoint.IsHandsFree ? "hands-free" : "high quality";
                return $"'{endpoint.FriendlyName}' [{endpoint.Flow}, {kind}, {CoreAudioDevices.DescribeState(details.State)}, enumerator {details.EnumeratorName ?? "?"}]";
            }));

            bool summaryChanged;
            var firstSeen = new List<AudioEndpoint>();
            lock (_gate)
            {
                if (_disposed) return;
                summaryChanged = summary != _lastBluetoothSummary;
                _lastBluetoothSummary = summary;
                foreach (var details in bluetooth)
                {
                    if (_containerLogged.Add(details.Endpoint.Id)) firstSeen.Add(details.Endpoint);
                }
            }

            if (summaryChanged)
                Log.Info(summary.Length == 0 ? "Audio: no Bluetooth audio endpoints" : $"Audio: Bluetooth endpoints: {summary}");

            foreach (var endpoint in firstSeen)
                Log.Info($"Audio: Bluetooth endpoint '{endpoint.FriendlyName}' ({endpoint.Flow}) has container id {endpoint.ContainerId ?? "(none)"}");
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Audio: could not list Bluetooth endpoints: {ex.Describe()}");
        }
    }

    /// <summary>
    /// CCW handed to MMDevAPI. Holds the service strongly while registered; <see cref="Dispose"/> unregisters it.
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly WindowsAudioEndpointService _owner;

        public NotificationClient(WindowsAudioEndpointService owner) => _owner = owner;

        public int OnDeviceStateChanged(string deviceId, uint newState)
        {
            _owner.OnEndpointNotification();
            return 0;
        }

        public int OnDeviceAdded(string deviceId)
        {
            _owner.OnEndpointNotification();
            return 0;
        }

        public int OnDeviceRemoved(string deviceId)
        {
            _owner.OnEndpointNotification();
            return 0;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
        {
            _owner.OnEndpointNotification();
            return 0;
        }

        public int OnPropertyValueChanged(string deviceId, PropertyKey key)
        {
            // Property changes are chatty (formats, volume-related keys); only names matter to consumers.
            if (PropertyKeys.IsNameKey(key)) _owner.OnEndpointNotification();
            return 0;
        }
    }
}
