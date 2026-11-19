using System.Globalization;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using AirPodsModel = WinPods.Core.Models.AirPodsModel;
using ProximityPairingParser = WinPods.Core.Ble.ProximityPairingParser;

namespace WinPods.Platform.Windows;

/// <summary>
/// Watches paired Bluetooth Classic devices (association endpoints) and reports the connected AirPods.
/// A device counts as AirPods when its name contains "AirPods", or — for renamed devices — when Windows reports an
/// Apple manufacturer together with the Audio/Video class of device. Connection state comes from the AEP
/// <c>System.Devices.Aep.IsConnected</c> property and from <see cref="BluetoothDevice.ConnectionStatusChanged"/>.
/// <para>
/// <see cref="ConnectedDevice.ContainerId"/> is the AEP container id (the PnP container shared with the device's
/// devnodes and audio endpoints). While AirPods are connected, the devnodes in that container are queried right away,
/// after 5 s and then every 60 s for Windows' own battery reading (<see cref="ConnectedDevice.BatteryPercent"/>) and
/// the Apple product id in the hardware id (<see cref="ConnectedDevice.ModelHint"/>);
/// <see cref="ConnectedDeviceChanged"/> is raised again whenever either changes.
/// </para>
/// Fails soft: watcher aborts are logged and retried with exponential backoff; PnP query errors keep the last values.
/// </summary>
public sealed class WindowsConnectionMonitor : IConnectionMonitor
{
    internal const string IsConnectedProperty = "System.Devices.Aep.IsConnected";
    internal const string DeviceAddressProperty = "System.Devices.Aep.DeviceAddress";
    internal const string ContainerIdProperty = "System.Devices.Aep.ContainerId";
    internal const string ManufacturerProperty = "System.Devices.Aep.Manufacturer";
    internal const string MajorClassProperty = "System.Devices.Aep.Bluetooth.Cod.Major";

    /// <summary>Battery level (byte, percent) Windows stores on the hands-free devnode; shown in Settings → Bluetooth.</summary>
    internal const string BatteryProperty = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    /// <summary>DEVPKEY_Device_HardwareIds (string[]), e.g. <c>BTHENUM\{0000111e-…}_VID&amp;0001004C_PID&amp;200A</c>.</summary>
    internal const string HardwareIdsProperty = "System.Devices.HardwareIds";

    private const string DefaultName = "AirPods";

    internal static readonly string[] FullProperties =
        { IsConnectedProperty, DeviceAddressProperty, ContainerIdProperty, ManufacturerProperty, MajorClassProperty };

    /// <summary>Fallback set in case the optional vendor/class properties are rejected on this Windows build.</summary>
    internal static readonly string[] BasicProperties = { IsConnectedProperty, DeviceAddressProperty, ContainerIdProperty };

    /// <summary>Properties read from the devnodes (DeviceInformationKind.Device) in the AirPods' container.</summary>
    internal static readonly string[] PnpProperties = { BatteryProperty, HardwareIdsProperty };

    /// <summary>
    /// Bluetooth Device ID profile in a hardware/instance id: vendor id source + Apple's vendor id 0x004C, then the
    /// product id, which equals the proximity-pairing model id (<c>…_VID&amp;0001004C_PID&amp;200A</c> → AirPods Max).
    /// </summary>
    private static readonly Regex AppleProductIdPattern = new(
        @"VID&[0-9A-F]{0,4}004C_PID&(?<pid>[0-9A-F]{4})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    /// <summary>The hands-free devnode publishes the battery level a few seconds after the connection.</summary>
    private static readonly TimeSpan BatteryReadDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly object _publishGate = new();
    private readonly Dictionary<string, TrackedDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly LogThrottle _pnpWarnings = new(TimeSpan.FromMinutes(5));
    private WatcherSession? _session;
    private Timer? _restartTimer;
    private int _restartGeneration;
    private TimeSpan _backoff = InitialBackoff;
    private bool _useBasicProperties;
    private int _pass;
    private bool _running;
    private bool _disposed;
    private ConnectedDevice? _current;

    // PnP polling of the connected AirPods (battery, model hint). Guarded by _gate.
    private Timer? _pollTimer;
    private string? _pollDeviceId;
    private int _pollGeneration;
    private int _pollCount;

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
            StopPollingLocked();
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

    private static bool LooksLikeAirPods(TrackedDevice device) =>
        LooksLikeAirPods(device.Name, device.Manufacturer, device.MajorClass);

    /// <summary>Name contains "AirPods", or Apple manufacturer + Audio/Video major class (renamed AirPods).</summary>
    internal static bool LooksLikeAirPods(string? name, string? manufacturer, int? majorClass)
    {
        if (name?.Contains("AirPods", StringComparison.OrdinalIgnoreCase) == true) return true;

        var isApple = manufacturer?.Contains("Apple", StringComparison.OrdinalIgnoreCase) == true;
        var isAudio = majorClass == (int)BluetoothMajorClass.AudioVideo;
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
            bool newConnection;
            lock (_gate)
            {
                if (_disposed) return;
                var best = SelectConnectedLocked();
                UpdatePollingLocked(best);
                next = best?.ToConnectedDevice();
                if (Equals(next, _current)) return;

                newConnection = next is not null && (_current is null || _current.DeviceId != next.DeviceId);
                _current = next;
            }

            // Battery and model hint updates are logged by the poll; only connection changes are logged here.
            if (next is null)
                Log.Info("Bluetooth: AirPods disconnected");
            else if (newConnection)
                Log.Info($"Bluetooth: AirPods connected: '{next.Name}' ({FormatAddress(next.BluetoothAddress)})");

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

    // ── PnP polling: Windows battery level and model hint (thread pool) ────────────

    /// <summary>Starts polling the newly selected AirPods, or stops when none (or other AirPods) are connected.</summary>
    private void UpdatePollingLocked(TrackedDevice? connected)
    {
        if (string.Equals(connected?.Id, _pollDeviceId, StringComparison.OrdinalIgnoreCase)) return;

        StopPollingLocked();
        if (connected is null || _disposed) return;

        _pollDeviceId = connected.Id;
        _pollCount = 0;
        var generation = _pollGeneration;
        try
        {
            // First poll right away: the model hint is available as soon as the device is paired.
            _pollTimer = new Timer(_ => OnPollTimer(generation), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex)
        {
            _pollDeviceId = null;
            Log.Warn($"Bluetooth: could not start the battery poll for '{connected.DisplayName}': {ex.Describe()}");
        }
    }

    private void StopPollingLocked()
    {
        _pollGeneration++;
        _pollDeviceId = null;
        _pollTimer?.Dispose();
        _pollTimer = null;
    }

    private bool IsPollCurrentLocked(int generation) =>
        !_disposed && generation == _pollGeneration && _pollDeviceId is not null;

    private void OnPollTimer(int generation) => _ = PollAsync(generation);

    private async Task PollAsync(int generation)
    {
        try
        {
            TrackedDevice? device;
            Guid? containerId;
            string name;
            lock (_gate)
            {
                if (!IsPollCurrentLocked(generation)) return;

                // Removed devices end the poll: removal republishes, which restarts or stops polling.
                if (!_devices.TryGetValue(_pollDeviceId!, out device)) return;
                containerId = device.ContainerId;
                name = device.DisplayName;
                _pollCount++;

                if (containerId is null && !device.MissingContainerLogged)
                {
                    device.MissingContainerLogged = true;
                    Log.Info($"Bluetooth: '{name}' has no PnP container id yet; Windows battery level and model hint unavailable");
                }
            }

            var snapshot = containerId is Guid container ? await QueryPnpAsync(container, name).ConfigureAwait(false) : null;

            var changed = false;
            lock (_gate)
            {
                if (!IsPollCurrentLocked(generation)) return;

                if (snapshot is not null
                    && device.Connected
                    && _devices.TryGetValue(device.Id, out var tracked)
                    && ReferenceEquals(tracked, device))
                {
                    changed = ApplySnapshotLocked(device, snapshot);
                }

                var delay = _pollCount <= 1 ? BatteryReadDelay : BatteryPollInterval;
                _pollTimer?.Change(delay, Timeout.InfiniteTimeSpan);
            }

            if (changed) PublishIfChanged();
        }
        catch (Exception ex)
        {
            _pnpWarnings.Warn($"Bluetooth: battery poll failed: {ex.Describe()}");
        }
    }

    /// <summary>Stores battery level and model hint; returns true when the published device changes.</summary>
    private static bool ApplySnapshotLocked(TrackedDevice device, PnpSnapshot snapshot)
    {
        var changed = false;
        var name = device.DisplayName;

        // Hardware ids never change; keep a known hint even if a later query misses the node.
        var model = snapshot.ProductId is ushort productId ? ProximityPairingParser.GetModel(productId) : AirPodsModel.Unknown;
        if (model != AirPodsModel.Unknown && model != device.ModelHint)
        {
            device.ModelHint = model;
            changed = true;
        }

        var firstReport = !device.PnpLogged;
        if (snapshot.BatteryPercent != device.BatteryPercent)
        {
            device.BatteryPercent = snapshot.BatteryPercent;
            changed = true;
            if (!firstReport)
            {
                Log.Info(snapshot.BatteryPercent is int percent
                    ? $"Bluetooth: Windows reports {percent} % battery for '{name}'"
                    : $"Bluetooth: Windows battery level for '{name}' is no longer available");
            }
        }

        if (firstReport)
        {
            // Once per device, to verify on real hardware that the container matches the audio endpoints'.
            device.PnpLogged = true;
            var product = snapshot.ProductId is ushort id
                ? $"Apple product id 0x{id:X4} from '{snapshot.ProductIdSource}'"
                : "no Apple product id in the hardware ids";
            var battery = snapshot.BatteryPercent is int level ? $"{level} %" : "not available yet";
            Log.Info($"Bluetooth: '{name}' container id {device.ContainerIdText ?? "(none)"}, model hint {device.ModelHint} "
                + $"({product}), Windows battery {battery}, {snapshot.NodeCount} PnP node(s)");
        }

        return changed;
    }

    /// <summary>
    /// Reads the battery level Windows itself tracks (hands-free devnode) and the Apple product id from the
    /// hardware/instance ids of the devnodes in the given container. Null when the query fails.
    /// </summary>
    private async Task<PnpSnapshot?> QueryPnpAsync(Guid containerId, string name)
    {
        try
        {
            var aqs = $"System.Devices.ContainerId:=\"{containerId:B}\"";
            var nodes = await DeviceInformation
                .FindAllAsync(aqs, PnpProperties, DeviceInformationKind.Device)
                .AsTask()
                .ConfigureAwait(false);

            int? battery = null;
            ushort? productId = null;
            string? productIdSource = null;
            foreach (var node in nodes)
            {
                battery ??= ToPercent(GetProperty(node, BatteryProperty));
                if (productId is null && TryFindAppleProductId(node, out var id, out var source))
                {
                    productId = id;
                    productIdSource = source;
                }
            }

            return new PnpSnapshot(battery, productId, productIdSource, nodes.Count);
        }
        catch (Exception ex)
        {
            _pnpWarnings.Warn($"Bluetooth: could not read the PnP properties (battery, hardware ids) of '{name}': {ex.Describe()}");
            return null;
        }
    }

    /// <summary>Looks for the Apple product id in the devnode's instance id, then in its hardware ids.</summary>
    internal static bool TryFindAppleProductId(DeviceInformation node, out ushort productId, out string? source)
    {
        string? instanceId = null;
        try
        {
            instanceId = node.Id;
        }
        catch
        {
            // Fall back to the hardware ids.
        }

        if (instanceId is not null && TryParseAppleProductId(instanceId, out productId))
        {
            source = instanceId;
            return true;
        }

        if (GetProperty(node, HardwareIdsProperty) is IEnumerable<string> hardwareIds)
        {
            foreach (var hardwareId in hardwareIds)
            {
                if (hardwareId is not null && TryParseAppleProductId(hardwareId, out productId))
                {
                    source = hardwareId;
                    return true;
                }
            }
        }

        productId = 0;
        source = null;
        return false;
    }

    /// <summary><c>BTHENUM\{0000110b-…}_VID&amp;0001004C_PID&amp;200A\7&amp;…</c> → <c>0x200A</c>.</summary>
    private static bool TryParseAppleProductId(string text, out ushort productId)
    {
        productId = 0;
        var match = AppleProductIdPattern.Match(text);
        return match.Success
            && ushort.TryParse(match.Groups["pid"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out productId);
    }

    internal static int? ToPercent(object? value) =>
        ToInt(value) is int percent && percent is >= 0 and <= 100 ? (int?)percent : null;

    // ── property helpers ────────────────────────────────────────────────────────

    internal static object? GetProperty(DeviceInformation info, string key)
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

    internal static int? ToInt(object? value)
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

    internal static string FormatAddress(ulong address)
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

        /// <summary>Windows' battery reading; cleared on disconnect so a reconnect never shows a stale level.</summary>
        public int? BatteryPercent { get; set; }

        /// <summary>From the Apple product id in the hardware ids; kept across reconnects.</summary>
        public AirPodsModel ModelHint { get; set; }

        public bool PnpLogged { get; set; }
        public bool MissingContainerLogged { get; set; }

        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName : Name;

        public string? ContainerIdText => ContainerId is Guid id ? ContainerIds.FromGuid(id) : null;

        public ConnectedDevice ToConnectedDevice() =>
            new(Id, DisplayName, Address, BatteryPercent, ModelHint, ContainerIdText);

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
            if (!connected) BatteryPercent = null;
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

    /// <summary>Result of one PnP query of the AirPods' container.</summary>
    /// <param name="ProductId">Apple product id (= proximity-pairing model id) from a hardware/instance id.</param>
    private sealed record PnpSnapshot(int? BatteryPercent, ushort? ProductId, string? ProductIdSource, int NodeCount);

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
