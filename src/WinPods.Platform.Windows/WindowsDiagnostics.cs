using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using WinPods.Core.Diagnostics;
using ProximityPairingParser = WinPods.Core.Ble.ProximityPairingParser;

namespace WinPods.Platform.Windows;

/// <summary>
/// Collects a plain-text report for verifying WinPods on real hardware (AirPods Max): Windows build, Bluetooth adapter
/// and radio, paired devices with their PnP data (container id, instance/hardware ids, model hint, Windows battery),
/// every audio endpoint and the defaults per role, Apple BLE advertisements captured for a while (decoded with the Core
/// <see cref="ProximityPairingParser"/>), microphone usage, the AAP transport and driver state, and what fresh
/// instances of WinPods' own monitors detected meanwhile.
/// <para>
/// Never throws. Every section catches its own errors and prints them inline as <c>[error] …</c>; a section that runs
/// longer than a minute is cut off with what it wrote so far. Cancelling <c>ct</c> ends the BLE capture early, skips
/// the sections not started yet and returns the partial report. The user profile folder is replaced with <c>~</c>;
/// nothing else is redacted.
/// </para>
/// Uses its own instances of the Platform services, so it can run while the app is running. All work happens on the
/// thread pool; safe to call from the UI thread.
/// </summary>
public sealed partial class WindowsDiagnostics
{
    /// <summary>The PC's own PnP container; querying it would list every built-in device.</summary>
    private const string RootContainerId = "00000000-0000-0000-ffff-ffffffffffff";

    private static readonly TimeSpan MaxCaptureDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SectionTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Minimum time the monitors run before their state is reported (device enumeration, first poll).</summary>
    private static readonly TimeSpan MinMonitorWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Builds the report. Takes about <paramref name="bleCaptureDuration"/> (clamped to 0 … 10 min): the BLE capture
    /// and the monitors run while the other sections are collected.
    /// </summary>
    public async Task<string> CollectAsync(TimeSpan bleCaptureDuration, CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(() => CollectCoreAsync(bleCaptureDuration, ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Diagnostics: report generation failed: {ex.Describe()}");
            return RedactUserProfile(
                "WinPods diagnostics report" + Environment.NewLine
                + "[error] report generation failed: " + ex.Describe() + Environment.NewLine);
        }
    }

    private static async Task<string> CollectCoreAsync(TimeSpan requestedCapture, CancellationToken ct)
    {
        var generated = DateTimeOffset.Now;
        var clock = Stopwatch.StartNew();
        var captureDuration = ClampCapture(requestedCapture);
        var context = new ReportContext();
        var sections = new List<string>();

        Log.Info($"Diagnostics: collecting report (BLE capture {FormatSeconds(captureDuration)})");

        using var monitors = MonitorProbe.Start();
        using var capture = BleCapture.Start();

        sections.Add(await RunSectionAsync("System", WriteSystem, ct).ConfigureAwait(false));
        sections.Add(await RunSectionAsync("Bluetooth adapter", WriteAdapterAsync, ct).ConfigureAwait(false));
        sections.Add(await RunSectionAsync("Paired Bluetooth devices", (w, c) => WritePairedDevicesAsync(w, context, c), ct).ConfigureAwait(false));
        sections.Add(await RunSectionAsync("Audio endpoints", w => WriteAudioEndpoints(w, context), ct).ConfigureAwait(false));

        var captureCompleted = await DelayAsync(captureDuration - capture.Elapsed, ct).ConfigureAwait(false);
        capture.Stop();

        // Rendering already-collected data stays quick, so it runs even after cancellation.
        sections.Add(await RunSectionAsync("Apple BLE advertisements", w => capture.Write(w, captureDuration, !captureCompleted), CancellationToken.None).ConfigureAwait(false));
        sections.Add(await RunSectionAsync("Microphone", WriteMicrophone, ct).ConfigureAwait(false));
        sections.Add(await RunSectionAsync("AAP transport", WriteAapTransportAsync, ct).ConfigureAwait(false));
        sections.Add(await RunSectionAsync("AAP driver", WriteAapDriverAsync, ct).ConfigureAwait(false));

        await DelayAsync(MinMonitorWindow - monitors.Elapsed, ct).ConfigureAwait(false);
        sections.Add(await RunSectionAsync("WinPods monitors", w => monitors.Write(w, context), CancellationToken.None).ConfigureAwait(false));

        var header = new DiagnosticsReportWriter();
        WriteHeader(header, generated, requestedCapture, captureDuration, clock.Elapsed, ct.IsCancellationRequested);

        Log.Info($"Diagnostics: report collected in {FormatSeconds(clock.Elapsed)}");
        return RedactUserProfile(header.Seal() + Environment.NewLine + string.Join(Environment.NewLine, sections));
    }

    // ── sections ───────────────────────────────────────────────────────────────

    private static Task<string> RunSectionAsync(string title, Action<DiagnosticsReportWriter> body, CancellationToken ct) =>
        RunSectionAsync(title, (writer, _) =>
        {
            body(writer);
            return Task.CompletedTask;
        }, ct);

    /// <summary>Runs one section on the thread pool with its own writer; never throws.</summary>
    private static async Task<string> RunSectionAsync(
        string title,
        Func<DiagnosticsReportWriter, CancellationToken, Task> body,
        CancellationToken ct)
    {
        var writer = new DiagnosticsReportWriter();
        writer.Section(title);
        if (ct.IsCancellationRequested) return Finish(writer, "[skipped] diagnostics were cancelled");

        try
        {
            await Task.Run(() => body(writer, ct), CancellationToken.None).WaitAsync(SectionTimeout, ct).ConfigureAwait(false);
            return writer.Seal();
        }
        catch (TimeoutException)
        {
            Log.Warn($"Diagnostics: section '{title}' timed out");
            return Finish(writer, $"[error] timed out after {FormatSeconds(SectionTimeout)}; the output above is incomplete");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Finish(writer, "[cancelled] the output above is incomplete");
        }
        catch (Exception ex)
        {
            Log.Warn($"Diagnostics: section '{title}' failed: {ex.Describe()}");
            return Finish(writer, "[error] " + ex.Describe());
        }
    }

    /// <summary>Seals the writer (a timed-out body may still be running) and appends one unindented line.</summary>
    private static string Finish(DiagnosticsReportWriter writer, string message) =>
        writer.Seal() + message + Environment.NewLine;

    private static void WriteHeader(
        DiagnosticsReportWriter w,
        DateTimeOffset generated,
        TimeSpan requestedCapture,
        TimeSpan capture,
        TimeSpan took,
        bool cancelled)
    {
        const string title = "WinPods diagnostics report";
        w.Line(title);
        w.Line(new string('=', title.Length));
        w.Field("Generated", generated.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        w.SafeField("WinPods version", GetVersion);
        w.Field("BLE capture", capture == requestedCapture
            ? FormatSeconds(capture)
            : $"{FormatSeconds(capture)} (requested {FormatSeconds(requestedCapture)})");
        w.Field("Collected in", FormatSeconds(took) + (cancelled ? " (cancelled, report is partial)" : string.Empty));
        w.Field("Privacy", "the user profile folder is shown as ~; nothing else is redacted");
    }

    private static object? GetVersion()
    {
        var assembly = typeof(WindowsDiagnostics).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();
    }

    private static void WriteSystem(DiagnosticsReportWriter w)
    {
        string? productName = null;
        string? displayVersion = null;
        string? edition = null;
        string? currentBuild = null;
        int? ubr = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
            if (key is not null)
            {
                productName = key.GetValue("ProductName") as string;
                displayVersion = key.GetValue("DisplayVersion") as string ?? key.GetValue("ReleaseId") as string;
                edition = key.GetValue("EditionID") as string;
                currentBuild = key.GetValue("CurrentBuild") as string ?? key.GetValue("CurrentBuildNumber") as string;
                if (key.GetValue("UBR") is int revision) ubr = revision;
            }
        }
        catch (Exception ex)
        {
            w.Error($"could not read the Windows version from the registry: {ex.Describe()}");
        }

        var osVersion = Environment.OSVersion.Version;
        var build = currentBuild ?? osVersion.Build.ToString(CultureInfo.InvariantCulture);
        var family = osVersion.Build >= 22000 ? "Windows 11" : "Windows 10";

        w.Field("Windows", displayVersion is null ? family : $"{family} {displayVersion}");
        w.Field("Build", ubr is int u ? $"{build}.{u}" : build);
        w.Field("Edition", edition ?? "(not reported)");
        w.Field("Product name", productName is null ? "(not reported)" : $"{productName} (registry; says Windows 10 on Windows 11)");
        w.SafeField("OS description", () => RuntimeInformation.OSDescription);
        w.SafeField("Architecture", () => $"OS {RuntimeInformation.OSArchitecture}, process {RuntimeInformation.ProcessArchitecture}");
        w.SafeField(".NET runtime", () => RuntimeInformation.FrameworkDescription);
        w.SafeField("UI language", () => CultureInfo.CurrentUICulture.Name);
        w.SafeField("Uptime", () => FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64)));
    }

    private static async Task WriteAdapterAsync(DiagnosticsReportWriter w, CancellationToken ct)
    {
        BluetoothAdapter? adapter = null;
        try
        {
            adapter = await BluetoothAdapter.GetDefaultAsync().AsTask().ConfigureAwait(false);
            if (adapter is null)
                w.Field("Default adapter", "none (no Bluetooth adapter, or the Bluetooth Support Service is not running)");
        }
        catch (Exception ex)
        {
            w.Field("Default adapter", "[error] BluetoothAdapter.GetDefaultAsync failed: " + ex.Describe());
        }

        if (adapter is { } a)
        {
            string? deviceId = null;
            try
            {
                deviceId = a.DeviceId;
            }
            catch (Exception ex)
            {
                w.Error($"could not read the adapter id: {ex.Describe()}");
            }

            var name = deviceId is null ? null : await GetDeviceNameAsync(deviceId).ConfigureAwait(false);
            w.Field("Default adapter", name ?? "present (name unavailable)");
            w.Field("Device id", deviceId);
            w.SafeField("Address", () => WindowsConnectionMonitor.FormatAddress(a.BluetoothAddress));
            w.SafeField("Classic (BR/EDR)", () => a.IsClassicSupported);
            w.SafeField("Low Energy", () => a.IsLowEnergySupported);
            w.SafeField("Central role", () => a.IsCentralRoleSupported);
            w.SafeField("Peripheral role", () => a.IsPeripheralRoleSupported);
            w.SafeField("Advertisement offload", () => a.IsAdvertisementOffloadSupported);

            try
            {
                var radio = await a.GetRadioAsync().AsTask().ConfigureAwait(false);
                w.Field("Radio", radio is null ? "(none returned)" : $"{radio.State} ('{radio.Name}', {radio.Kind})");
            }
            catch (Exception ex)
            {
                w.Field("Radio", "[error] " + ex.Describe());
            }
        }

        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask().ConfigureAwait(false);
            w.Field("All radios", radios.Count == 0
                ? "(none)"
                : string.Join("\n", radios.Select(radio => $"{radio.Kind} '{radio.Name}': {radio.State}")));
        }
        catch (Exception ex)
        {
            w.Field("All radios", "[error] " + ex.Describe());
        }
    }

    private static async Task WritePairedDevicesAsync(DiagnosticsReportWriter w, ReportContext context, CancellationToken ct)
    {
        IReadOnlyList<DeviceInformation> devices;
        try
        {
            devices = await FindAssociationEndpointsAsync(w, BluetoothDevice.GetDeviceSelectorFromPairingState(true)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            w.Field("Classic devices", "[error] " + ex.Describe());
            devices = Array.Empty<DeviceInformation>();
        }

        w.Field("Classic devices", devices.Count);
        using (w.Indent())
        {
            var index = 0;
            foreach (var info in devices)
            {
                index++;
                w.Blank();
                if (ct.IsCancellationRequested)
                {
                    w.Line("[cancelled]");
                    break;
                }

                try
                {
                    await WritePairedDeviceAsync(w, info, index, context).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    w.Error($"device {index}: {ex.Describe()}");
                }
            }
        }

        w.Blank();
        try
        {
            var le = await FindAssociationEndpointsAsync(w, BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)).ConfigureAwait(false);
            w.Field("LE devices", le.Count);
            using (w.Indent())
            {
                foreach (var info in le)
                {
                    try
                    {
                        WritePairedLeDevice(w, info, context);
                    }
                    catch (Exception ex)
                    {
                        w.Error(ex.Describe());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            w.Field("LE devices", "[error] " + ex.Describe());
        }
    }

    /// <summary>Paired association endpoints with the monitor's property set (basic set when vendor properties are rejected).</summary>
    private static async Task<IReadOnlyList<DeviceInformation>> FindAssociationEndpointsAsync(DiagnosticsReportWriter w, string selector)
    {
        try
        {
            return await DeviceInformation
                .FindAllAsync(selector, WindowsConnectionMonitor.FullProperties, DeviceInformationKind.AssociationEndpoint)
                .AsTask()
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            w.Line($"[note] query with vendor/class properties failed ({ex.Describe()}); retried without them");
            return await DeviceInformation
                .FindAllAsync(selector, WindowsConnectionMonitor.BasicProperties, DeviceInformationKind.AssociationEndpoint)
                .AsTask()
                .ConfigureAwait(false);
        }
    }

    private static async Task WritePairedDeviceAsync(DiagnosticsReportWriter w, DeviceInformation info, int index, ReportContext context)
    {
        var name = GetName(info);
        w.Line($"[{index}] {name ?? "(no name)"}");
        using var indent = w.Indent();

        w.SafeField("AEP id", () => info.Id);
        w.Field("Connected (AEP)", WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.IsConnectedProperty) ?? "(not reported)");
        w.Field("Address (AEP)", WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.DeviceAddressProperty) ?? "(not reported)");

        var manufacturer = WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.ManufacturerProperty) as string;
        w.Field("Manufacturer (AEP)", manufacturer ?? "(not reported)");

        var majorClass = WindowsConnectionMonitor.ToInt(WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.MajorClassProperty));
        w.Field("Major class (AEP)", majorClass is int major ? $"{(BluetoothMajorClass)major} ({major})" : "(not reported)");

        var containerId = ContainerIds.FromValue(WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.ContainerIdProperty));
        w.Field("ContainerId", containerId ?? "(not reported)");
        if (containerId is not null && IsDeviceContainer(containerId))
            context.PairedContainers[containerId] = name ?? "(no name)";

        BluetoothDevice? device = null;
        try
        {
            device = await BluetoothDevice.FromIdAsync(info.Id).AsTask().ConfigureAwait(false);
            if (device is null) w.Field("BluetoothDevice", "(FromIdAsync returned null)");
        }
        catch (Exception ex)
        {
            w.Field("BluetoothDevice", "[error] FromIdAsync failed: " + ex.Describe());
        }

        if (device is { } bluetooth)
        {
            try
            {
                w.SafeField("Connection status", () => bluetooth.ConnectionStatus);
                w.SafeField("Address", () => WindowsConnectionMonitor.FormatAddress(bluetooth.BluetoothAddress));
                w.SafeField("Class of device", () => DescribeClassOfDevice(bluetooth.ClassOfDevice));
                if (majorClass is null)
                {
                    try
                    {
                        majorClass = (int)bluetooth.ClassOfDevice.MajorClass;
                    }
                    catch (Exception)
                    {
                        // Already reported by the "Class of device" line.
                    }
                }
            }
            finally
            {
                try
                {
                    bluetooth.Dispose();
                }
                catch (Exception)
                {
                    // Nothing left to release.
                }
            }
        }

        w.Field("AirPods candidate", WindowsConnectionMonitor.LooksLikeAirPods(name, manufacturer, majorClass)
            ? "yes (WinPods tracks this device)"
            : "no");

        await WritePnpNodesAsync(w, containerId).ConfigureAwait(false);
    }

    private static void WritePairedLeDevice(DiagnosticsReportWriter w, DeviceInformation info, ReportContext context)
    {
        var name = GetName(info) ?? "(no name)";
        var address = WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.DeviceAddressProperty);
        var connected = WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.IsConnectedProperty);
        var containerId = ContainerIds.FromValue(WindowsConnectionMonitor.GetProperty(info, WindowsConnectionMonitor.ContainerIdProperty));
        if (containerId is not null && IsDeviceContainer(containerId))
            context.PairedContainers.TryAdd(containerId, name + " (LE)");

        w.Line($"- {name}");
        using var indent = w.Indent();
        w.Field("Address (AEP)", address ?? "(not reported)");
        w.Field("Connected (AEP)", connected ?? "(not reported)");
        w.Field("ContainerId", containerId ?? "(not reported)");
    }

    /// <summary>Devnodes in the device's container: Apple model hint, Windows battery level, instance and hardware ids.</summary>
    private static async Task WritePnpNodesAsync(DiagnosticsReportWriter w, string? containerId)
    {
        if (containerId is null || !IsDeviceContainer(containerId) || !Guid.TryParse(containerId, out var container))
        {
            w.Field("PnP nodes", "(skipped: no device container id)");
            return;
        }

        IReadOnlyList<DeviceInformation> nodes;
        try
        {
            var aqs = $"System.Devices.ContainerId:=\"{container:B}\"";
            nodes = await DeviceInformation
                .FindAllAsync(aqs, WindowsConnectionMonitor.PnpProperties, DeviceInformationKind.Device)
                .AsTask()
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            w.Field("PnP nodes", "[error] " + ex.Describe());
            return;
        }

        ushort? productId = null;
        string? productIdSource = null;
        int? battery = null;
        object? unrecognizedBattery = null;
        foreach (var node in nodes)
        {
            if (productId is null && WindowsConnectionMonitor.TryFindAppleProductId(node, out var id, out var source))
            {
                productId = id;
                productIdSource = source;
            }

            var raw = WindowsConnectionMonitor.GetProperty(node, WindowsConnectionMonitor.BatteryProperty);
            if (raw is null || battery is not null) continue;
            battery = WindowsConnectionMonitor.ToPercent(raw);
            if (battery is null) unrecognizedBattery ??= raw;
        }

        w.Field("ModelHint", productId is ushort pid
            ? $"{ProximityPairingParser.GetModel(pid)} (Apple product id 0x{pid:X4})\nfrom {productIdSource}"
            : "Unknown (no Apple VID&004C_PID in the instance or hardware ids)");
        w.Field("PnP battery", battery is int percent
            ? $"{percent} %"
            : unrecognizedBattery is not null ? "unrecognized value " + DescribeRaw(unrecognizedBattery) : "(not reported)");
        w.Field("PnP nodes", nodes.Count);

        using var indent = w.Indent();
        foreach (var node in nodes)
        {
            try
            {
                WritePnpNode(w, node);
            }
            catch (Exception ex)
            {
                w.Error(ex.Describe());
            }
        }
    }

    private static void WritePnpNode(DiagnosticsReportWriter w, DeviceInformation node)
    {
        string instanceId;
        try
        {
            instanceId = node.Id;
        }
        catch (Exception ex)
        {
            instanceId = "[error] " + ex.Describe();
        }

        w.Line("- " + instanceId);
        using var indent = w.Indent();
        w.SafeField("Name", () => node.Name);
        w.SafeField("Enabled", () => node.IsEnabled);
        w.Field("Hardware ids", WindowsConnectionMonitor.GetProperty(node, WindowsConnectionMonitor.HardwareIdsProperty) is IEnumerable<string> ids
            ? string.Join("\n", ids)
            : "(none)");

        var battery = WindowsConnectionMonitor.GetProperty(node, WindowsConnectionMonitor.BatteryProperty);
        if (battery is not null) w.Field("Battery property", DescribeRaw(battery));
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static string DescribeClassOfDevice(BluetoothClassOfDevice cod) =>
        $"{cod.MajorClass} (major 0x{(int)cod.MajorClass:X2}), minor 0x{(int)cod.MinorClass:X2}, raw 0x{cod.RawValue:X6}";

    private static async Task<string?> GetDeviceNameAsync(string deviceId)
    {
        try
        {
            var info = await DeviceInformation.CreateFromIdAsync(deviceId).AsTask().ConfigureAwait(false);
            var name = info?.Name;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? GetName(DeviceInformation info)
    {
        try
        {
            var name = info.Name;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsDeviceContainer(string containerId) =>
        !string.Equals(containerId, RootContainerId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Value plus its runtime type, e.g. <c>80 (Byte)</c>; arrays are joined.</summary>
    private static string DescribeRaw(object value)
    {
        var text = value is Array array && value is not string
            ? string.Join(", ", array.Cast<object?>().Select(DiagnosticsReportWriter.FormatValue))
            : DiagnosticsReportWriter.FormatValue(value);
        return $"{text} ({value.GetType().Name})";
    }

    private static string FormatSeconds(TimeSpan duration) =>
        duration.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s";

    private static string FormatUptime(TimeSpan uptime) =>
        uptime.TotalDays >= 1
            ? $"{(int)uptime.TotalDays} d {uptime.Hours} h {uptime.Minutes} min"
            : $"{uptime.Hours} h {uptime.Minutes} min";

    private static string FormatTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string FormatFileTime(long fileTime)
    {
        try
        {
            return DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return $"(raw value {fileTime})";
        }
    }

    private static TimeSpan ClampCapture(TimeSpan requested)
    {
        if (requested < TimeSpan.Zero) return TimeSpan.Zero;
        return requested > MaxCaptureDuration ? MaxCaptureDuration : requested;
    }

    /// <summary>True when the delay elapsed (or was not positive), false when <paramref name="ct"/> was cancelled.</summary>
    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (delay <= TimeSpan.Zero) return true;
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Replaces the user profile folder (e.g. <c>C:\Users\name</c>) with <c>~</c>, also in the <c>#</c>-separated
    /// spelling used by consent-store keys. Only whole folder names match, so <c>C:\Users\name2</c> stays untouched.
    /// </summary>
    internal static string RedactUserProfile(string text)
    {
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile)) profile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (string.IsNullOrWhiteSpace(profile)) return text;

            profile = profile.TrimEnd('\\', '/');

            // Never replace a drive or root ("C:", "\"): that would mangle every path in the report.
            if (profile.Length < 4 || profile.IndexOfAny(new[] { '\\', '/' }) < 0) return text;

            text = ReplaceFolder(text, profile);
            return ReplaceFolder(text, profile.Replace('\\', '#'));
        }
        catch (Exception ex)
        {
            Log.Warn($"Diagnostics: could not redact the user profile path: {ex.Describe()}");
            return text;
        }
    }

    private static string ReplaceFolder(string text, string folder) =>
        Regex.Replace(
            text,
            Regex.Escape(folder) + @"(?![\w.\-])",
            "~",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Data shared between sections of one report.</summary>
    private sealed class ReportContext
    {
        /// <summary>Container id → paired device name (paired-devices section), used to annotate audio endpoints.</summary>
        public ConcurrentDictionary<string, string> PairedContainers { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Endpoints listed by the audio section, used to cross-check the connection monitor's container id.</summary>
        public ConcurrentQueue<EndpointDetails> Endpoints { get; } = new();
    }
}
