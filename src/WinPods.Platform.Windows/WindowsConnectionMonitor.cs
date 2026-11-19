using System.Globalization;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.Platform.Windows;

/// <summary>
/// Watches paired Bluetooth Classic devices (association endpoints) and reports the connected AirPods.
/// A device counts as AirPods when its name contains "AirPods", or — for renamed devices — when Windows reports an
/// Apple manufacturer together with the Audio/Video class of device. Connection state comes from the AEP
/// <c>System.Devices.Aep.IsConnected</c> property and from <see cref="BluetoothDevice.ConnectionStatusChanged"/>.
/// Fails soft: watcher aborts are logged and retried with exponential backoff.
/// </summary>
public sealed class WindowsConnectionMonitor : IConnectionMonitor
{
    private const string IsConnectedProperty = "System.Devices.Aep.IsConnected";
    private const string DeviceAddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string ContainerIdProperty = "System.Devices.Aep.ContainerId";
    private const string ManufacturerProperty = "System.Devices.Aep.Manufacturer";
    private const string MajorClassProperty = "System.Devices.Aep.Bluetooth.Cod.Major";

    /// <summary>Battery level (byte, percent) Windows stores on the hands-free devnode; shown in Settings → Bluetooth.</summary>
    private const string BatteryProperty = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    private static readonly string[] FullProperties =
        { IsConnectedProperty, DeviceAddressProperty, ContainerIdProperty, ManufacturerProperty, MajorClassProperty };

    /// <summary>Fallback set in case the optional vendor/class properties are rejected on this Windows build.</summary>
    private static readonly string[] BasicProperties = { IsConnectedProperty, DeviceAddressProperty, ContainerIdProperty };

    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BatteryReadDelay = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly object _publishGate = new();
    private readonly Dictionary<string, TrackedDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private WatcherSession? _session;
    private Timer? _restartTimer;
    private int _restartGeneration;
    private TimeSpan _backoff = InitialBackoff;
    private bool _useBasicProperties;
    private int _pass;
    private bool _running;
    private bool _disposed;
    private ConnectedDevice? _current;

    public event EventHandler<ConnectedDevice?>? ConnectedDeviceChanged;

    public ConnectedDevice? Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _running) return;
            _running = true;
            StartSessionLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            CancelRestartLocked();
            CloseSessionLocked();
            foreach (var device in _devices.Values)
                device.CloseBluetooth();
            _devices.Clear();
            _current = null;
        }
        ConnectedDeviceChanged = null;
    }

    // ── watcher lifecycle ───────────────────────────────────────────────────────

    private void StartSessionLocked()
    {
        CloseSessionLocked();
        try
        {
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var properties = _useBasicProperties ? BasicProperties : FullProperties;
            var watcher = DeviceInformation.CreateWatcher(selector, properties, DeviceInformationKind.AssociationEndpoint);
            var session = new WatcherSession(this, watcher, ++_pass);
            _session = session;
            watcher.Start();
            Log.Info("Bluetooth connection monitor started");
        }
        catch (Exception ex)
        {
            CloseSessionLocked();
            if (!_useBasicProperties)
            {
                Log.Warn($"Bluetooth connection monitor: watcher rejected, retrying without vendor properties: {ex.Describe()}");
                _useBasicProperties = true;
                StartSessionLocked();
                return;
            }

            Log.Warn($"Bluetooth connection monitor could not start: {ex.Describe()}");
            ScheduleRestartLocked();
        }
    }

    private void CloseSessionLocked()
    {
        var session = _session;
        _session = null;
        session?.Close();
    }

    private void ScheduleRestartLocked()
    {
        if (!_running || _disposed) return;
        CancelRestartLocked();

        var delay = _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBackoff.Ticks));
        var generation = _restartGeneration;
        _restartTimer = new Timer(_ => RestartFromTimer(generation), null, delay, Timeout.InfiniteTimeSpan);
        Log.Info($"Bluetooth connection monitor restart scheduled in {delay.TotalSeconds:0} s");
    }

    private void CancelRestartLocked()
    {
        _restartGeneration++;
        _restartTimer?.Dispose();
        _restartTimer = null;
    }

    private void RestartFromTimer(int generation)
    {
        lock (_gate)
        {
            if (generation != _restartGeneration || !_running || _disposed) return;
            CancelRestartLocked();
            StartSessionLocked();
        }
    }

    private bool IsActiveLocked(WatcherSession session) => !_disposed && _running && ReferenceEquals(session, _session);

    // ── watcher events (thread pool) ────────────────────────────────────────────

    private void HandleAdded(WatcherSession session, DeviceInformation info)
    {
        TrackedDevice? toOpen;
        lock (_gate)
        {
            if (!IsActiveLocked(session)) return;
            if (!_devices.TryGetValue(info.Id, out var device))
            {
                device = new TrackedDevice(this, info.Id);
                _devices[info.Id] = device;
            }
            device.SeenPass = session.Pass;
            device.Refresh(info);
            toOpen = ApplyCandidacyLocked(device);
        }

        if (toOpen is not null) _ = OpenAsync(toOpen);
        PublishIfChanged();
    }

    private void HandleUpdated(WatcherSession session, DeviceInformationUpdate update)
    {
        TrackedDevice? toOpen;
        lock (_gate)
        {
            if (!IsActiveLocked(session)) return;
            if (!_devices.TryGetValue(update.Id, out var device) || device.Info is null) return;
            device.Info.Update(update);
            device.Refresh(device.Info);
            toOpen = ApplyCandidacyLocked(device);
        }

        if (toOpen is not null) _ = OpenAsync(toOpen);
        PublishIfChanged();
    }

    private void HandleRemoved(WatcherSession session, DeviceInformationUpdate update)
    {
        lock (_gate)
        {
            if (!IsActiveLocked(session)) return;
            if (!_devices.Remove(update.Id, out var device)) return;
            device.CloseBluetooth();
            if (device.IsCandidate) Log.Info($"Bluetooth: AirPods '{device.Name}' are no longer paired");
        }
        PublishIfChanged();
    }

    private void HandleEnumerationCompleted(WatcherSession session)
    {
        lock (_gate)
        {
            if (!IsActiveLocked(session)) return;
            session.EnumerationCompleted = true;
            _backoff = InitialBackoff;

            // After a watcher restart, drop devices that were unpaired while the previous watcher was down.
            var stale = _devices.Values.Where(d => d.SeenPass != session.Pass).ToList();
            foreach (var device in stale)
            {
                _devices.Remove(device.Id);
                device.CloseBluetooth();
            }

            var candidates = _devices.Values.Count(d => d.IsCandidate);
            Log.Info($"Bluetooth: {_devices.Count} paired device(s), {candidates} AirPods candidate(s)");
        }
        PublishIfChanged();
    }

    private void HandleStopped(WatcherSession session)
    {
        lock (_gate)
        {
            if (!IsActiveLocked(session)) return;

            string status;
            try
            {
                status = session.Watcher.Status.ToString();
            }
            catch (Exception ex)
            {
                status = ex.Describe();
            }
            Log.Warn($"Bluetooth device watcher stopped unexpectedly (status: {status})");

            // An abort before the first enumeration finished may be caused by the optional properties.
            if (!session.EnumerationCompleted) _useBasicProperties = true;

            CloseSessionLocked();
            ScheduleRestartLocked();
        }
    }

    private void HandleConnectionStatusChanged(TrackedDevice device, BluetoothDevice sender)
    {
        bool connected;
        try
        {
            connected = sender.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth: could not read connection status of '{device.Name}': {ex.Describe()}");
            return;
        }

        lock (_gate)
        {
            if (_disposed || !device.IsCandidate || device.Bluetooth is null) return;
            if (!_devices.TryGetValue(device.Id, out var tracked) || !ReferenceEquals(tracked, device)) return;
            device.SetConnected(connected);
        }
        PublishIfChanged();
    }

    // ── candidates ──────────────────────────────────────────────────────────────

    /// <summary>Updates the AirPods flag; returns the device when a <see cref="BluetoothDevice"/> should be opened for it.</summary>
    private TrackedDevice? ApplyCandidacyLocked(TrackedDevice device)
    {
        var isCandidate = LooksLikeAirPods(device);
        if (isCandidate && !device.IsCandidate)
        {
            device.IsCandidate = true;
            Log.Info($"Bluetooth: found paired AirPods '{device.Name}'");
        }
        else if (!isCandidate && device.IsCandidate)
        {
            device.IsCandidate = false;
            device.CloseBluetooth();
        }

        if (!device.IsCandidate || device.Bluetooth is not null || device.Opening) return null;
        device.Opening = true;
        return device;
    }

    private static bool LooksLikeAirPods(TrackedDevice device)
    {
        if (device.Name.Contains("AirPods", StringComparison.OrdinalIgnoreCase)) return true;

        var isApple = device.Manufacturer?.Contains("Apple", StringComparison.OrdinalIgnoreCase) == true;
        var isAudio = device.MajorClass == (int)BluetoothMajorClass.AudioVideo;
        return isApple && isAudio;
    }

    private async Task OpenAsync(TrackedDevice device)
    {
        BluetoothDevice? bluetooth = null;
        try
        {
            bluetooth = await BluetoothDevice.FromIdAsync(device.Id).AsTask().ConfigureAwait(false);
            if (bluetooth is null) Log.Warn($"Bluetooth: could not open '{device.Name}' (no device returned)");
        }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth: could not open '{device.Name}': {ex.Describe()}");
        }

        var attached = false;
        lock (_gate)
        {
            device.Opening = false;
            if (bluetooth is not null
                && !_disposed
                && device.IsCandidate
                && device.Bluetooth is null
                && _devices.TryGetValue(device.Id, out var tracked)
                && ReferenceEquals(tracked, device))
            {
                device.Attach(bluetooth);
                attached = true;
            }
        }

        if (attached)
        {
            PublishIfChanged();
        }
        else if (bluetooth is not null)
        {
            try
            {
                bluetooth.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"Bluetooth: error while releasing '{device.Name}': {ex.Describe()}");
            }
        }
    }

    // ── publishing ──────────────────────────────────────────────────────────────

    private void PublishIfChanged()
    {
        // _publishGate keeps notifications in order without holding _gate while subscribers run.
        lock (_publishGate)
        {
            ConnectedDevice? next;
            Guid? containerId;
            bool newConnection;
            lock (_gate)
            {
                if (_disposed) return;
                var best = SelectConnectedLocked();
                next = best is null
                    ? null
                    : new ConnectedDevice(best.Id, string.IsNullOrWhiteSpace(best.Name) ? "AirPods" : best.Name, best.Address);
                if (Equals(next, _current)) return;

                newConnection = next is not null && (_current is null || _current.DeviceId != next.DeviceId);
                containerId = best?.ContainerId;
                _current = next;
            }

            if (next is null)
            {
                Log.Info("Bluetooth: AirPods disconnected");
            }
            else
            {
                Log.Info($"Bluetooth: AirPods connected: '{next.Name}' ({FormatAddress(next.BluetoothAddress)})");
                if (newConnection && containerId is Guid id) _ = LogWindowsBatteryAsync(id, next.Name);
            }

            try
            {
                ConnectedDeviceChanged?.Invoke(this, next);
            }
            catch (Exception ex)
            {
                Log.Error("ConnectedDeviceChanged handler failed", ex);
            }
        }
    }

    /// <summary>Most recently connected AirPods candidate, if any.</summary>
    private TrackedDevice? SelectConnectedLocked()
    {
        TrackedDevice? best = null;
        foreach (var device in _devices.Values)
        {
            if (!device.IsCandidate || !device.Connected) continue;
            if (best is null || device.ConnectedAt > best.ConnectedAt) best = device;
        }
        return best;
    }

    /// <summary>
    /// Reads the battery level Windows itself tracks (hands-free devnode in the same device container).
    /// Log only for now — exposing it needs a contract extension.
    /// </summary>
    private static async Task LogWindowsBatteryAsync(Guid containerId, string name)
    {
        try
        {
            await Task.Delay(BatteryReadDelay).ConfigureAwait(false);

            var aqs = $"System.Devices.ContainerId:=\"{containerId:B}\"";
            var nodes = await DeviceInformation
                .FindAllAsync(aqs, new[] { BatteryProperty }, DeviceInformationKind.Device)
                .AsTask()
                .ConfigureAwait(false);

            foreach (var node in nodes)
            {
                if (!node.Properties.TryGetValue(BatteryProperty, out var value) || value is null) continue;
                var percent = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                Log.Info($"Bluetooth: Windows reports {percent} % battery for '{name}' (devnode '{node.Name}')");
                return;
            }

            Log.Info($"Bluetooth: Windows battery property not available for '{name}'");
        }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth: could not read the Windows battery property for '{name}': {ex.Describe()}");
        }
    }

    // ── property helpers ────────────────────────────────────────────────────────

    private static object? GetProperty(DeviceInformation info, string key)
    {
        try
        {
            return info.Properties.TryGetValue(key, out var value) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static int? ToInt(object? value)
    {
        if (value is not IConvertible) return null;
        try
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseAddress(string text, out ulong address)
    {
        var hex = text.Replace(":", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        address = 0;
        return hex.Length == 12
            && ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    private static string FormatAddress(ulong address)
    {
        var hex = address.ToString("X12", CultureInfo.InvariantCulture);
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>A paired device known to the watcher. Mutated only under the monitor's lock.</summary>
    private sealed class TrackedDevice
    {
        private readonly WindowsConnectionMonitor _owner;

        public TrackedDevice(WindowsConnectionMonitor owner, string id)
        {
            _owner = owner;
            Id = id;
        }

        public string Id { get; }
        public DeviceInformation? Info { get; private set; }
        public string Name { get; private set; } = string.Empty;
        public ulong Address { get; private set; }
        public Guid? ContainerId { get; private set; }
        public string? Manufacturer { get; private set; }
        public int? MajorClass { get; private set; }
        public bool Connected { get; private set; }
        public DateTimeOffset ConnectedAt { get; private set; }
        public bool IsCandidate { get; set; }
        public bool Opening { get; set; }
        public int SeenPass { get; set; }
        public BluetoothDevice? Bluetooth { get; private set; }

        public void Refresh(DeviceInformation info)
        {
            Info = info;

            string? name = null;
            try
            {
                name = info.Name;
            }
            catch
            {
                // Keep the previous name.
            }
            if (!string.IsNullOrWhiteSpace(name)) Name = name;

            if (GetProperty(info, IsConnectedProperty) is bool connected) SetConnected(connected);

            // The classic BluetoothDevice address is authoritative once the device is open.
            if (Bluetooth is null
                && GetProperty(info, DeviceAddressProperty) is string addressText
                && TryParseAddress(addressText, out var address))
            {
                Address = address;
            }

            switch (GetProperty(info, ContainerIdProperty))
            {
                case Guid container:
                    ContainerId = container;
                    break;
                case string containerText when Guid.TryParse(containerText, out var parsed):
                    ContainerId = parsed;
                    break;
            }

            if (GetProperty(info, ManufacturerProperty) is string manufacturer) Manufacturer = manufacturer;
            if (ToInt(GetProperty(info, MajorClassProperty)) is int majorClass) MajorClass = majorClass;
        }

        public void SetConnected(bool connected)
        {
            if (connected && !Connected) ConnectedAt = DateTimeOffset.UtcNow;
            Connected = connected;
        }

        public void Attach(BluetoothDevice device)
        {
            Bluetooth = device;
            try
            {
                device.ConnectionStatusChanged += OnConnectionStatusChanged;
                Address = device.BluetoothAddress;
                if (string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(device.Name)) Name = device.Name;
                MajorClass = (int)device.ClassOfDevice.MajorClass;
                SetConnected(device.ConnectionStatus == BluetoothConnectionStatus.Connected);
            }
            catch (Exception ex)
            {
                Log.Warn($"Bluetooth: could not read device details of '{Name}': {ex.Describe()}");
            }
        }

        public void CloseBluetooth()
        {
            var device = Bluetooth;
            Bluetooth = null;
            if (device is null) return;
            try
            {
                device.ConnectionStatusChanged -= OnConnectionStatusChanged;
                device.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"Bluetooth: error while releasing '{Name}': {ex.Describe()}");
            }
        }

        private void OnConnectionStatusChanged(BluetoothDevice sender, object args)
            => _owner.HandleConnectionStatusChanged(this, sender);
    }

    /// <summary>One DeviceWatcher plus its event subscriptions; a fresh session is created for every (re)start.</summary>
    private sealed class WatcherSession
    {
        private readonly WindowsConnectionMonitor _owner;

        public WatcherSession(WindowsConnectionMonitor owner, DeviceWatcher watcher, int pass)
        {
            _owner = owner;
            Watcher = watcher;
            Pass = pass;
            watcher.Added += OnAdded;
            watcher.Updated += OnUpdated;
            watcher.Removed += OnRemoved;
            watcher.EnumerationCompleted += OnEnumerationCompleted;
            watcher.Stopped += OnStopped;
        }

        public DeviceWatcher Watcher { get; }
        public int Pass { get; }
        public bool EnumerationCompleted { get; set; }

        public void Close()
        {
            try
            {
                Watcher.Added -= OnAdded;
                Watcher.Updated -= OnUpdated;
                Watcher.Removed -= OnRemoved;
                Watcher.EnumerationCompleted -= OnEnumerationCompleted;
                Watcher.Stopped -= OnStopped;

                var status = Watcher.Status;
                if (status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    Watcher.Stop();
            }
            catch (Exception ex)
            {
                Log.Warn($"Bluetooth: error while stopping the device watcher: {ex.Describe()}");
            }
        }

        private void OnAdded(DeviceWatcher sender, DeviceInformation args) => Guard(() => _owner.HandleAdded(this, args));
        private void OnUpdated(DeviceWatcher sender, DeviceInformationUpdate args) => Guard(() => _owner.HandleUpdated(this, args));
        private void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate args) => Guard(() => _owner.HandleRemoved(this, args));
        private void OnEnumerationCompleted(DeviceWatcher sender, object args) => Guard(() => _owner.HandleEnumerationCompleted(this));
        private void OnStopped(DeviceWatcher sender, object args) => Guard(() => _owner.HandleStopped(this));

        private static void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Warn($"Bluetooth: device watcher event handling failed: {ex.Describe()}");
            }
        }
    }
}
