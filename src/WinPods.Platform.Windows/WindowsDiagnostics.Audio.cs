using System.Globalization;
using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Platform.Windows.Interop;

namespace WinPods.Platform.Windows;

// Audio endpoint and microphone sections of the diagnostics report (Core Audio COM, consent store).
public sealed partial class WindowsDiagnostics
{
    private static readonly AudioFlow[] Flows = { AudioFlow.Render, AudioFlow.Capture };
    private static readonly AudioRole[] Roles = { AudioRole.Console, AudioRole.Multimedia, AudioRole.Communications };

    // ── audio endpoints ────────────────────────────────────────────────────────

    /// <summary>
    /// Every render and capture endpoint (active, disabled, unplugged; not-present ones only when Bluetooth) with all
    /// <see cref="AudioEndpoint"/> fields and the raw properties behind the classification, then the defaults per role.
    /// </summary>
    private static void WriteAudioEndpoints(DiagnosticsReportWriter w, ReportContext context)
    {
        ComApartment.Run(() =>
        {
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                enumerator = CoreAudioDevices.CreateEnumerator();
                foreach (var flow in Flows)
                {
                    try
                    {
                        WriteEndpoints(w, enumerator, flow, context);
                    }
                    catch (Exception ex)
                    {
                        w.Error($"could not enumerate {flow} endpoints: {ex.Describe()}");
                    }
                    w.Blank();
                }

                WriteDefaultEndpoints(w, enumerator);
            }
            finally
            {
                CoreAudioDevices.Release(enumerator);
            }
        });
    }

    private static void WriteEndpoints(DiagnosticsReportWriter w, IMMDeviceEnumerator enumerator, AudioFlow flow, ReportContext context)
    {
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator.EnumAudioEndpoints(CoreAudioDevices.ToDataFlow(flow), DeviceStates.All, out collection);
            collection.GetCount(out var count);
            w.Line($"{flow} endpoints ({count} in any state)");

            using var indent = w.Indent();
            var listed = 0;
            var omitted = 0;
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    collection.Item(i, out device);
                    var details = CoreAudioDevices.Describe(device, flow);
                    if (details.State == DeviceStates.NotPresent && !details.Endpoint.IsBluetooth)
                    {
                        omitted++;
                        continue;
                    }

                    var properties = CoreAudioDevices.ReadProperties(device) ?? EndpointProperties.Empty;
                    context.Endpoints.Enqueue(details);
                    listed++;
                    WriteEndpoint(w, listed, details, properties, context);
                }
                catch (Exception ex)
                {
                    w.Error($"endpoint {i}: {ex.Describe()}");
                }
                finally
                {
                    CoreAudioDevices.Release(device);
                }
            }

            if (listed == 0) w.Line("(none)");
            if (omitted > 0) w.Line($"({omitted} not-present, non-Bluetooth endpoint(s) omitted)");
        }
        finally
        {
            CoreAudioDevices.Release(collection);
        }
    }

    private static void WriteEndpoint(
        DiagnosticsReportWriter w,
        int number,
        EndpointDetails details,
        EndpointProperties properties,
        ReportContext context)
    {
        var endpoint = details.Endpoint;
        w.Line($"[{number}] {endpoint.FriendlyName}");
        using var indent = w.Indent();

        // AudioEndpoint (contract) fields.
        w.Field("Id", endpoint.Id);
        w.Field("FriendlyName", endpoint.FriendlyName);
        w.Field("Flow", endpoint.Flow);
        w.Field("IsBluetooth", endpoint.IsBluetooth);
        w.Field("IsHandsFree", endpoint.IsHandsFree);
        w.Field("IsEnabled", endpoint.IsEnabled);
        w.Field("ContainerId", DescribeContainer(endpoint.ContainerId, context));

        // What the classification is based on.
        w.Field("State", CoreAudioDevices.DescribeState(details.State));
        w.Field("Enumerator", details.EnumeratorName ?? "(not reported)");
        w.Field("Name (PKEY)", properties.FriendlyName);
        w.Field("Description (PKEY)", properties.Description);
        w.Field("Interface (PKEY)", properties.InterfaceName);
        w.Field("Controller id", properties.ControllerId);
    }

    private static string DescribeContainer(string? containerId, ReportContext context)
    {
        if (containerId is null) return "(none)";
        return context.PairedContainers.TryGetValue(containerId, out var device)
            ? $"{containerId}\n= container of paired device '{device}'"
            : containerId;
    }

    private static void WriteDefaultEndpoints(DiagnosticsReportWriter w, IMMDeviceEnumerator enumerator)
    {
        w.Line("Default endpoints");
        using var indent = w.Indent();
        foreach (var flow in Flows)
        {
            foreach (var role in Roles)
            {
                var key = $"{flow} / {role}";
                IMMDevice? device = null;
                try
                {
                    var hr = enumerator.GetDefaultAudioEndpoint(CoreAudioDevices.ToDataFlow(flow), CoreAudioDevices.ToRole(role), out device);
                    if (hr == CoreAudioConstants.ENotFound || (hr >= 0 && device is null))
                    {
                        w.Field(key, "(none)");
                    }
                    else if (hr < 0 || device is null)
                    {
                        w.Field(key, $"[error] GetDefaultAudioEndpoint failed (0x{hr:X8})");
                    }
                    else
                    {
                        var id = CoreAudioDevices.GetId(device);
                        var name = CoreAudioDevices.ReadProperties(device)?.DisplayName ?? id;
                        w.Field(key, $"{name}\n{id}");
                    }
                }
                catch (Exception ex)
                {
                    w.Field(key, "[error] " + ex.Describe());
                }
                finally
                {
                    CoreAudioDevices.Release(device);
                }
            }
        }
    }

    // ── microphone ─────────────────────────────────────────────────────────────

    private static void WriteMicrophone(DiagnosticsReportWriter w)
    {
        try
        {
            WriteConsentStore(w);
        }
        catch (Exception ex)
        {
            w.Error($"could not read the consent store: {ex.Describe()}");
        }

        w.Blank();
        try
        {
            ComApartment.Run(() => WriteCaptureSessions(w));
        }
        catch (Exception ex)
        {
            w.Error($"could not inspect capture sessions: {ex.Describe()}");
        }
    }

    /// <summary>
    /// The CapabilityAccessManager consent store as <see cref="WindowsMicrophoneUsageMonitor"/> reads it: access
    /// settings, entry counts, the entries recording right now and the most recently stopped one.
    /// </summary>
    private static void WriteConsentStore(DiagnosticsReportWriter w)
    {
        const string path = WindowsMicrophoneUsageMonitor.ConsentStorePath;
        const string nonPackagedName = WindowsMicrophoneUsageMonitor.NonPackagedKeyName;

        w.Field("Consent store", @"HKCU\" + path);
        w.SafeField("Access (machine)", () => ReadConsentValue(Registry.LocalMachine, path));

        using var root = Registry.CurrentUser.OpenSubKey(path, writable: false);
        if (root is null)
        {
            w.Field("Access (user)", "(consent store not found; per-app usage unavailable)");
            return;
        }

        using var nonPackaged = root.OpenSubKey(nonPackagedName, writable: false);
        w.Field("Access (user)", root.GetValue("Value") as string ?? "(not set)");
        w.Field("Access (desktop apps)", nonPackaged?.GetValue("Value") as string ?? "(not set)");

        var names = new AppNameResolver();
        var inUse = new List<ConsentEntry>();
        var packagedCount = 0;
        var desktopCount = 0;
        string? lastStoppedEntry = null;
        long lastStopped = 0;

        void TrackStop(RegistryKey parent, string keyName, string display)
        {
            try
            {
                using var key = parent.OpenSubKey(keyName, writable: false);
                if (key is null) return;
                if (WindowsMicrophoneUsageMonitor.ReadQword(key, "LastUsedTimeStop") is long stop && stop > lastStopped)
                {
                    lastStopped = stop;
                    lastStoppedEntry = display;
                }
            }
            catch (Exception)
            {
                // Key vanished or is not readable; skip it.
            }
        }

        foreach (var keyName in root.GetSubKeyNames())
        {
            if (keyName.Equals(nonPackagedName, StringComparison.OrdinalIgnoreCase)) continue;
            packagedCount++;
            TrackStop(root, keyName, keyName);
            if (WindowsMicrophoneUsageMonitor.TryGetActiveStart(root, keyName, out var started))
                inUse.Add(new ConsentEntry("packaged", keyName, names.ForPackage(keyName), started, null));
        }

        if (nonPackaged is not null)
        {
            foreach (var keyName in nonPackaged.GetSubKeyNames())
            {
                desktopCount++;
                var exePath = keyName.Replace('#', '\\');
                TrackStop(nonPackaged, keyName, exePath);
                if (WindowsMicrophoneUsageMonitor.TryGetActiveStart(nonPackaged, keyName, out var started))
                {
                    var running = WindowsMicrophoneUsageMonitor.IsProcessRunning(exePath);
                    inUse.Add(new ConsentEntry("desktop", exePath, names.ForExecutable(exePath), started, running));
                }
            }
        }

        w.Field("Entries", $"{packagedCount} packaged app(s), {desktopCount} desktop app(s)");
        w.Field("Last stopped", lastStoppedEntry is null ? "(none)" : $"{lastStoppedEntry}\nat {FormatFileTime(lastStopped)}");
        w.Field("In use now", inUse.Count == 0 ? "none" : inUse.Count.ToString(CultureInfo.InvariantCulture));

        using var indent = w.Indent();
        foreach (var entry in inUse.OrderByDescending(e => e.Started))
        {
            w.Line($"[{entry.Kind}] {entry.DisplayName}");
            using var entryIndent = w.Indent();
            w.Field("Key", entry.Key);
            w.Field("Started", FormatFileTime(entry.Started));
            if (entry.ProcessRunning is bool running)
                w.Field("Process running", running ? "yes" : "no (stale entry; WinPods ignores it)");
        }
    }

    private static string ReadConsentValue(RegistryKey hive, string path)
    {
        using var key = hive.OpenSubKey(path, writable: false);
        return key?.GetValue("Value") as string ?? "(not set)";
    }

    /// <summary>Active sessions on each active capture endpoint (the monitor's source for HeadsetMicrophoneInUse). MTA only.</summary>
    private static void WriteCaptureSessions(DiagnosticsReportWriter w)
    {
        w.Line("Active capture endpoints and their active sessions");
        using var indent = w.Indent();

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CoreAudioDevices.CreateEnumerator();
            enumerator.EnumAudioEndpoints(EDataFlow.Capture, DeviceStates.Active, out collection);
            collection.GetCount(out var count);
            if (count == 0) w.Line("(no active capture endpoints)");

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    collection.Item(i, out device);
                    var endpoint = CoreAudioDevices.Describe(device, AudioFlow.Capture).Endpoint;
                    var processIds = new List<int>();
                    var active = WindowsMicrophoneUsageMonitor.HasActiveSession(device, processIds);
                    var kind = !endpoint.IsBluetooth ? "not Bluetooth" : endpoint.IsHandsFree ? "Bluetooth hands-free" : "Bluetooth";

                    w.Line($"- {endpoint.FriendlyName} [{kind}]");
                    using var endpointIndent = w.Indent();
                    w.Field("Active sessions", !active
                        ? "none"
                        : processIds.Count == 0
                            ? "yes (process unknown)"
                            : string.Join("\n", processIds.Distinct().Select(DescribeProcess)));
                }
                catch (Exception ex)
                {
                    w.Error($"capture endpoint {i}: {ex.Describe()}");
                }
                finally
                {
                    CoreAudioDevices.Release(device);
                }
            }
        }
        finally
        {
            CoreAudioDevices.Release(collection);
            CoreAudioDevices.Release(enumerator);
        }
    }

    private static string DescribeProcess(int processId) =>
        $"pid {processId}: {AppNameResolver.TryGetProcessPath(processId) ?? "(path unavailable)"}";

    /// <summary>A consent-store entry that is recording right now.</summary>
    /// <param name="ProcessRunning">Desktop apps only: whether a process with that executable name runs.</param>
    private sealed record ConsentEntry(string Kind, string Key, string DisplayName, long Started, bool? ProcessRunning);
}
