using System.Diagnostics;
using System.Globalization;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using AirPodsModelInfo = WinPods.Core.Models.AirPodsModelInfo;
using BatteryLevel = WinPods.Core.Models.BatteryLevel;
using BatteryStatus = WinPods.Core.Models.BatteryStatus;
using MicrophoneUsage = WinPods.Core.Models.MicrophoneUsage;
using ProximityPairingMessage = WinPods.Core.Ble.ProximityPairingMessage;
using ProximityPairingParser = WinPods.Core.Ble.ProximityPairingParser;

namespace WinPods.Platform.Windows;

// Parts of the diagnostics report that run for the whole collection: the BLE capture and the monitor probe.
public sealed partial class WindowsDiagnostics
{
    /// <summary>Distinct payloads kept in memory; further new payloads are only counted.</summary>
    private const int MaxTrackedPayloads = 5000;

    /// <summary>Non-proximity-pairing payloads listed (iPhones nearby rotate their payloads quickly).</summary>
    private const int MaxListedOtherPayloads = 150;

    private const int HexBytesPerLine = 16;

    // ── BLE advertisements ─────────────────────────────────────────────────────

    private static void WritePayload(DiagnosticsReportWriter w, int number, CapturedPayload payload, bool parse)
    {
        w.Line($"[{number}] {WindowsConnectionMonitor.FormatAddress(payload.Address)}  x{payload.Count}  "
            + $"RSSI {payload.LastRssi} dBm (min {payload.MinRssi}, max {payload.MaxRssi})");
        using var indent = w.Indent();
        w.Field("Seen", $"{FormatTime(payload.FirstSeen)} - {FormatTime(payload.LastSeen)}");
        w.Field($"Raw ({payload.Data.Length} bytes)", FormatHex(payload.Data));
        w.Field("Messages", DescribeAppleMessages(payload.Data));
        if (parse) WriteProximityPairing(w, payload.Data);
    }

    /// <summary>The Core parser's view of a payload, field by field.</summary>
    private static void WriteProximityPairing(DiagnosticsReportWriter w, byte[] data)
    {
        if (!ProximityPairingParser.TryParse(data, out var message))
        {
            w.Field("Parsed", "no: ProximityPairingParser rejected it (declared length too short or payload truncated)");
            return;
        }

        var singleBattery = AirPodsModelInfo.GetCapabilities(message.Model).HasSingleBattery;
        w.Field("Model", $"{message.Model} (model id 0x{message.ModelId:X4})");
        w.Field("Status", $"0x{message.StatusFlags:X2}{DescribeStatus(message)}");
        w.Field("Battery", FormatBattery(message.Battery, singleBattery));
        w.Field("Wear", singleBattery
            ? message.Wear.ToString()
            : $"{message.Wear} (left in ear: {YesNo(message.IsLeftInEar)}, right in ear: {YesNo(message.IsRightInEar)})");
        w.Field("Lid counter", $"0x{message.LidOpenCounter:X2}");
        w.Field("Color", $"0x{message.Color:X2}");
    }

    private static string DescribeStatus(ProximityPairingMessage message)
    {
        var flags = new List<string>();
        if (message.IsBroadcasterInEar) flags.Add("broadcaster in ear (0x02)");
        if (message.IsBothInCase) flags.Add("both in case (0x04)");
        if (message.IsOtherInEar) flags.Add("other in ear (0x08)");
        if (message.IsLeftBroadcasting) flags.Add("left broadcasting (0x20)");
        return flags.Count == 0 ? string.Empty : " = " + string.Join(", ", flags);
    }

    private static string FormatBattery(BatteryStatus battery, bool singleBattery) => singleBattery
        ? "headset " + FormatLevel(battery.Headset)
        : $"left {FormatLevel(battery.Left)}, right {FormatLevel(battery.Right)}, case {FormatLevel(battery.Case)}";

    private static string FormatLevel(BatteryLevel level)
    {
        var text = level.Percent is int percent ? $"{percent} %" : "unknown";
        return level.IsCharging ? text + " (charging)" : text;
    }

    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>Apple manufacturer data is a sequence of (type, length, value) messages; lists them one per line.</summary>
    private static string DescribeAppleMessages(byte[] data)
    {
        var parts = new List<string>();
        var offset = 0;
        while (offset < data.Length)
        {
            var type = data[offset];
            var label = $"0x{type:X2} {AppleMessageName(type)}";
            if (offset + 1 >= data.Length)
            {
                parts.Add($"{label} (no length byte)");
                break;
            }

            int length = data[offset + 1];
            var available = data.Length - offset - 2;
            if (length > available)
            {
                parts.Add($"{label} ({length} bytes declared, {available} present)");
                break;
            }

            parts.Add($"{label} ({length} bytes)");
            offset += 2 + length;
        }

        return parts.Count == 0 ? "(empty)" : string.Join("\n", parts);
    }

    private static string AppleMessageName(byte type) => type switch
    {
        0x02 => "iBeacon",
        0x03 => "AirPrint",
        0x05 => "AirDrop",
        0x06 => "HomeKit",
        0x07 => "Proximity Pairing",
        0x08 => "Hey Siri",
        0x09 => "AirPlay Target",
        0x0A => "AirPlay Source",
        0x0B => "Magic Switch",
        0x0C => "Handoff",
        0x0D => "Tethering Target",
        0x0E => "Tethering Source",
        0x0F => "Nearby Action",
        0x10 => "Nearby Info",
        0x12 => "Find My",
        _ => "unknown type",
    };

    private static string FormatHex(byte[] data)
    {
        if (data.Length == 0) return "(empty)";
        var lines = new List<string>();
        for (var offset = 0; offset < data.Length; offset += HexBytesPerLine)
        {
            var count = Math.Min(HexBytesPerLine, data.Length - offset);
            lines.Add(string.Join(" ", data.Skip(offset).Take(count).Select(b => b.ToString("X2", CultureInfo.InvariantCulture))));
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// A fresh <see cref="WindowsAdvertisementSource"/> running for the capture window. Identical payloads from the same
    /// address are folded into one entry with a count, RSSI range and first/last time.
    /// </summary>
    private sealed class BleCapture : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, CapturedPayload> _payloads = new(StringComparer.Ordinal);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private WindowsAdvertisementSource? _source;
        private string? _startError;
        private TimeSpan? _stoppedAfter;
        private long _received;
        private long _untracked;
        private bool _stopped;

        private BleCapture()
        {
        }

        public TimeSpan Elapsed => _clock.Elapsed;

        public static BleCapture Start()
        {
            var capture = new BleCapture();
            try
            {
                var source = new WindowsAdvertisementSource();
                source.AdvertisementReceived += capture.OnReceived;
                capture._source = source;
                source.Start();
            }
            catch (Exception ex)
            {
                capture._startError = ex.Describe();
                Log.Warn($"Diagnostics: could not start the BLE capture: {ex.Describe()}");
            }
            return capture;
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                _stoppedAfter = _clock.Elapsed;
            }

            try
            {
                _source?.Stop();
            }
            catch (Exception ex)
            {
                Log.Warn($"Diagnostics: could not stop the BLE capture: {ex.Describe()}");
            }
        }

        public void Dispose()
        {
            Stop();
            var source = _source;
            _source = null;
            if (source is null) return;

            try
            {
                source.AdvertisementReceived -= OnReceived;
                source.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"Diagnostics: could not release the BLE capture: {ex.Describe()}");
            }
        }

        public void Write(DiagnosticsReportWriter w, TimeSpan requested, bool cancelled)
        {
            List<CapturedPayload> payloads;
            long received;
            long untracked;
            TimeSpan duration;
            lock (_gate)
            {
                // Entries are only mutated under _gate; copies of their values are taken below, after Stop().
                payloads = _payloads.Values.Select(payload => payload.Snapshot()).ToList();
                received = _received;
                untracked = _untracked;
                duration = _stoppedAfter ?? _clock.Elapsed;
            }

            w.Field("Source", "fresh WindowsAdvertisementSource (passive scan, Apple company id 0x004C)");
            if (_startError is not null) w.Error($"could not start: {_startError}");
            w.Field("Captured for", cancelled
                ? $"{FormatSeconds(duration)} of {FormatSeconds(requested)} (cancelled early)"
                : FormatSeconds(duration));

            var addresses = payloads.Select(payload => payload.Address).Distinct().Count();
            w.Field("Advertisements", $"{received} received, {payloads.Count} distinct payload(s) from {addresses} address(es)");
            if (untracked > 0)
                w.Field("Not listed", $"{untracked} advertisement(s) beyond the first {MaxTrackedPayloads} distinct payloads");

            var proximity = payloads
                .Where(payload => payload.MessageType == ProximityPairingParser.MessageType)
                .OrderBy(payload => payload.Address)
                .ThenBy(payload => payload.FirstSeen)
                .ToList();
            var others = payloads
                .Where(payload => payload.MessageType != ProximityPairingParser.MessageType)
                .OrderBy(payload => payload.Address)
                .ThenBy(payload => payload.FirstSeen)
                .ToList();
            w.Field("Proximity pairing", $"{proximity.Count} distinct payload(s) starting with type 0x07 (AirPods status)");

            if (received == 0)
            {
                w.Blank();
                w.Line("No Apple advertisements were received. Check that Bluetooth is on and supports LE (see");
                w.Line("'Bluetooth adapter') and that the AirPods are nearby and awake (AirPods Max: out of the Smart Case).");
                return;
            }

            var number = 0;
            w.Blank();
            w.Line("Proximity pairing messages (0x07), decoded by ProximityPairingParser");
            using (w.Indent())
            {
                if (proximity.Count == 0) w.Line("(none: no AirPods status broadcast was received)");
                foreach (var payload in proximity) WritePayload(w, ++number, payload, parse: true);
            }

            w.Blank();
            w.Line("Other Apple messages");
            using (w.Indent())
            {
                if (others.Count == 0) w.Line("(none)");
                foreach (var payload in others.Take(MaxListedOtherPayloads)) WritePayload(w, ++number, payload, parse: false);
                if (others.Count > MaxListedOtherPayloads)
                    w.Line($"({others.Count - MaxListedOtherPayloads} more distinct payload(s) omitted)");
            }
        }

        private void OnReceived(object? sender, AppleAdvertisement advertisement)
        {
            try
            {
                var data = advertisement.ManufacturerData ?? Array.Empty<byte>();
                var key = advertisement.Address.ToString("X12", CultureInfo.InvariantCulture) + "/" + Convert.ToHexString(data);
                lock (_gate)
                {
                    if (_stopped) return;
                    _received++;
                    if (_payloads.TryGetValue(key, out var payload))
                        payload.Add(advertisement);
                    else if (_payloads.Count < MaxTrackedPayloads)
                        _payloads.Add(key, new CapturedPayload(advertisement.Address, data.ToArray(), advertisement));
                    else
                        _untracked++;
                }
            }
            catch (Exception)
            {
                // Never throw into the watcher callback.
            }
        }
    }

    /// <summary>One distinct payload from one address, with how often and how strong it was received.</summary>
    private sealed class CapturedPayload
    {
        public CapturedPayload(ulong address, byte[] data, AppleAdvertisement first)
        {
            Address = address;
            Data = data;
            Count = 1;
            FirstSeen = first.Timestamp;
            LastSeen = first.Timestamp;
            MinRssi = first.Rssi;
            MaxRssi = first.Rssi;
            LastRssi = first.Rssi;
        }

        private CapturedPayload(CapturedPayload other)
        {
            Address = other.Address;
            Data = other.Data;
            Count = other.Count;
            FirstSeen = other.FirstSeen;
            LastSeen = other.LastSeen;
            MinRssi = other.MinRssi;
            MaxRssi = other.MaxRssi;
            LastRssi = other.LastRssi;
        }

        public ulong Address { get; }
        public byte[] Data { get; }
        public int Count { get; private set; }
        public DateTimeOffset FirstSeen { get; private set; }
        public DateTimeOffset LastSeen { get; private set; }
        public short MinRssi { get; private set; }
        public short MaxRssi { get; private set; }
        public short LastRssi { get; private set; }

        /// <summary>First message type (what <see cref="ProximityPairingParser"/> looks at), or null for an empty payload.</summary>
        public int? MessageType => Data.Length > 0 ? (int?)Data[0] : null;

        public void Add(AppleAdvertisement advertisement)
        {
            Count++;
            LastRssi = advertisement.Rssi;
            if (advertisement.Rssi < MinRssi) MinRssi = advertisement.Rssi;
            if (advertisement.Rssi > MaxRssi) MaxRssi = advertisement.Rssi;
            if (advertisement.Timestamp < FirstSeen) FirstSeen = advertisement.Timestamp;
            if (advertisement.Timestamp > LastSeen) LastSeen = advertisement.Timestamp;
        }

        public CapturedPayload Snapshot() => new(this);
    }

    // ── monitors ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Fresh <see cref="WindowsConnectionMonitor"/> and <see cref="WindowsMicrophoneUsageMonitor"/> running while the
    /// report is collected, so the report shows what WinPods itself concludes on this machine.
    /// </summary>
    private sealed class MonitorProbe : IDisposable
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private WindowsConnectionMonitor? _connection;
        private WindowsMicrophoneUsageMonitor? _microphone;
        private string? _connectionError;
        private string? _microphoneError;
        private int _connectionChanges;
        private int _microphoneChanges;

        private MonitorProbe()
        {
        }

        public TimeSpan Elapsed => _clock.Elapsed;

        public static MonitorProbe Start()
        {
            var probe = new MonitorProbe();
            try
            {
                var connection = new WindowsConnectionMonitor();
                connection.ConnectedDeviceChanged += probe.OnConnectionChanged;
                probe._connection = connection;
                connection.Start();
            }
            catch (Exception ex)
            {
                probe._connectionError = ex.Describe();
            }

            try
            {
                var microphone = new WindowsMicrophoneUsageMonitor();
                microphone.UsageChanged += probe.OnMicrophoneChanged;
                probe._microphone = microphone;
                microphone.Start();
            }
            catch (Exception ex)
            {
                probe._microphoneError = ex.Describe();
            }

            return probe;
        }

        public void Write(DiagnosticsReportWriter w, ReportContext context)
        {
            w.Field("Observed for", $"{FormatSeconds(Elapsed)} (own instances, started with the report)");
            w.Blank();
            WriteConnectionMonitor(w, context);
            w.Blank();
            WriteMicrophoneMonitor(w);
        }

        public void Dispose()
        {
            var connection = _connection;
            _connection = null;
            if (connection is not null)
            {
                try
                {
                    connection.ConnectedDeviceChanged -= OnConnectionChanged;
                    connection.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warn($"Diagnostics: could not release the connection monitor: {ex.Describe()}");
                }
            }

            var microphone = _microphone;
            _microphone = null;
            if (microphone is not null)
            {
                try
                {
                    microphone.UsageChanged -= OnMicrophoneChanged;
                    microphone.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warn($"Diagnostics: could not release the microphone monitor: {ex.Describe()}");
                }
            }
        }

        private void WriteConnectionMonitor(DiagnosticsReportWriter w, ReportContext context)
        {
            if (_connectionError is not null)
            {
                w.Field("Connection monitor", "[error] " + _connectionError);
                return;
            }

            var device = _connection?.Current;
            w.Field("Connection monitor", device is null ? "no AirPods connected" : "AirPods connected");
            w.Field("Changes observed", Volatile.Read(ref _connectionChanges));
            if (device is null) return;

            using var indent = w.Indent();
            w.Field("DeviceId", device.DeviceId);
            w.Field("Name", device.Name);
            w.Field("BluetoothAddress", WindowsConnectionMonitor.FormatAddress(device.BluetoothAddress));
            w.Field("BatteryPercent", device.BatteryPercent is int percent ? $"{percent} %" : "(not reported)");
            w.Field("ModelHint", device.ModelHint);
            w.Field("ContainerId", device.ContainerId);

            var endpoints = device.ContainerId is null
                ? new List<EndpointDetails>()
                : context.Endpoints
                    .Where(details => string.Equals(details.Endpoint.ContainerId, device.ContainerId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            w.Field("Endpoints in container", endpoints.Count == 0
                ? "(none of the endpoints listed under 'Audio endpoints')"
                : string.Join("\n", endpoints.Select(DescribeEndpointShort)));
        }

        private void WriteMicrophoneMonitor(DiagnosticsReportWriter w)
        {
            if (_microphoneError is not null)
            {
                w.Field("Microphone monitor", "[error] " + _microphoneError);
                return;
            }

            var usage = _microphone?.Current ?? MicrophoneUsage.Idle;
            w.Field("Microphone monitor", usage.InUse ? "in use" : "idle");
            w.Field("Changes observed", Volatile.Read(ref _microphoneChanges));

            using var indent = w.Indent();
            w.Field("Applications", usage.Applications.Count == 0 ? "(none)" : string.Join("\n", usage.Applications));
            w.Field("HeadsetMicrophoneInUse", usage.HeadsetMicrophoneInUse);
        }

        private static string DescribeEndpointShort(EndpointDetails details)
        {
            var endpoint = details.Endpoint;
            var quality = endpoint.IsHandsFree ? "hands-free" : "high quality";
            return $"{endpoint.FriendlyName} [{endpoint.Flow}, {quality}, {CoreAudioDevices.DescribeState(details.State)}]";
        }

        private void OnConnectionChanged(object? sender, ConnectedDevice? device) => Interlocked.Increment(ref _connectionChanges);

        private void OnMicrophoneChanged(object? sender, MicrophoneUsage usage) => Interlocked.Increment(ref _microphoneChanges);
    }
}
