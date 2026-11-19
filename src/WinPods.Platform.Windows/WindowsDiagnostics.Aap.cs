using System.Globalization;
using Microsoft.Win32;
using Windows.Devices.Enumeration;

namespace WinPods.Platform.Windows;

// AAP sections of the diagnostics report: the transport the app uses and the state of the WinPods kernel driver.
public sealed partial class WindowsDiagnostics
{
    /// <summary>Service UUID of the AirPods' AAP SDP record; BTHENUM names the devnode after it.</summary>
    private const string AapServiceUuid = "74ec2172-0bad-4d01-8f77-997b2be0722a";

    /// <summary>Instance id prefix of the BTHENUM devnode the WinPods AAP driver binds to.</summary>
    private const string AapDevnodePrefix = @"BTHENUM\{" + AapServiceUuid + "}";

    /// <summary>Device interface class the WinPods AAP driver registers for user mode.</summary>
    private const string AapInterfaceClass = "{a049fdf2-309e-496e-a914-5206f78f740c}";

    private const string DeviceInstanceIdProperty = "System.Devices.DeviceInstanceId";
    private const string InterfaceEnabledProperty = "System.Devices.InterfaceEnabled";

    /// <summary>DEVPKEY_Device_DevNodeStatus (DN_* flags).</summary>
    private const string DevNodeStatusProperty = "{4340a6c5-93fa-4706-972c-7b648008a5a7} 2";

    /// <summary>DEVPKEY_Device_ProblemCode (CM_PROB_*).</summary>
    private const string ProblemCodeProperty = "{4340a6c5-93fa-4706-972c-7b648008a5a7} 3";

    /// <summary>DEVPKEY_Device_Service: the bound function driver service.</summary>
    private const string ServiceProperty = "{a45c254e-df1c-4efd-8020-67d146a850e0} 6";

    /// <summary>DEVPKEY_Device_IsPresent.</summary>
    private const string PresentProperty = "{540b947e-8b40-45bc-a8a2-6a0b894cbda2} 5";

    /// <summary>DEVPKEY_Device_DriverInfPath, e.g. <c>oem42.inf</c>.</summary>
    private const string DriverInfPathProperty = "{a8b865dd-2e3d-4094-ad97-e593a70c75d6} 5";

    private static readonly string[] AapDevnodeProperties =
        { PresentProperty, DevNodeStatusProperty, ProblemCodeProperty, ServiceProperty, DriverInfPathProperty };

    private static async Task WriteAapTransportAsync(DiagnosticsReportWriter w, CancellationToken ct)
    {
        var transport = new DriverAapTransport();
        try
        {
            w.Field("Implementation", nameof(DriverAapTransport));
            w.SafeField("IsAvailable", () => transport.IsAvailable);
            w.SafeField("UnavailableReason", () => transport.UnavailableReason);
            w.SafeField("IsConnected", () => transport.IsConnected);
        }
        finally
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task WriteAapDriverAsync(DiagnosticsReportWriter w, CancellationToken ct)
    {
        try
        {
            await WriteAapDevnodesAsync(w).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            w.Field("AAP devnodes", "[error] " + ex.Describe());
        }

        w.Blank();
        try
        {
            await WriteAapInterfacesAsync(w).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            w.Field("Driver interface", "[error] " + ex.Describe());
        }

        w.Blank();
        try
        {
            WriteTestSigning(w);
        }
        catch (Exception ex)
        {
            w.Field("Test signing", "[error] " + ex.Describe());
        }
    }

    /// <summary>Devnodes whose instance id starts with <see cref="AapDevnodePrefix"/>: status, problem code, bound service.</summary>
    private static async Task WriteAapDevnodesAsync(DiagnosticsReportWriter w)
    {
        var nodes = await FindAapDevnodesAsync(w).ConfigureAwait(false);
        w.Field("AAP devnodes", nodes.Count == 0
            ? $"not present (no devnode whose instance id starts with {AapDevnodePrefix})"
            : $"{nodes.Count} (instance id starts with {AapDevnodePrefix})");

        using var indent = w.Indent();
        foreach (var node in nodes)
        {
            try
            {
                WriteAapDevnode(w, node);
            }
            catch (Exception ex)
            {
                w.Error(ex.Describe());
            }
        }
    }

    /// <summary>
    /// Filtered query first; when it fails or finds nothing, all devnodes are scanned so that "not present" does not
    /// depend on how the AQS filter compares strings.
    /// </summary>
    private static async Task<List<DeviceInformation>> FindAapDevnodesAsync(DiagnosticsReportWriter w)
    {
        try
        {
            var aqs = $"{DeviceInstanceIdProperty}:~~\"{AapServiceUuid}\"";
            var filtered = await DeviceInformation
                .FindAllAsync(aqs, AapDevnodeProperties, DeviceInformationKind.Device)
                .AsTask()
                .ConfigureAwait(false);
            var matches = filtered.Where(IsAapDevnode).ToList();
            if (matches.Count > 0) return matches;
        }
        catch (Exception ex)
        {
            w.Line($"[note] filtered devnode query failed ({ex.Describe()}); scanned all devnodes instead");
        }

        var all = await DeviceInformation
            .FindAllAsync(string.Empty, AapDevnodeProperties, DeviceInformationKind.Device)
            .AsTask()
            .ConfigureAwait(false);
        return all.Where(IsAapDevnode).ToList();
    }

    private static bool IsAapDevnode(DeviceInformation node)
    {
        try
        {
            return node.Id.StartsWith(AapDevnodePrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void WriteAapDevnode(DiagnosticsReportWriter w, DeviceInformation node)
    {
        w.Line("- " + node.Id);
        using var indent = w.Indent();
        w.SafeField("Name", () => node.Name);
        w.Field("Present", WindowsConnectionMonitor.GetProperty(node, PresentProperty) ?? "(not reported)");
        w.Field("Status", DescribeDevNodeStatus(WindowsConnectionMonitor.GetProperty(node, DevNodeStatusProperty)));
        w.Field("Problem code", DescribeProblemCode(WindowsConnectionMonitor.GetProperty(node, ProblemCodeProperty)));
        w.Field("Service", WindowsConnectionMonitor.GetProperty(node, ServiceProperty) ?? "(none bound)");
        w.Field("Driver INF", WindowsConnectionMonitor.GetProperty(node, DriverInfPathProperty) ?? "(none)");
    }

    /// <summary>Instances of the driver's device interface class (present only while the driver runs).</summary>
    private static async Task WriteAapInterfacesAsync(DiagnosticsReportWriter w)
    {
        var aqs = $"System.Devices.InterfaceClassGuid:=\"{AapInterfaceClass}\"";
        var interfaces = await DeviceInformation
            .FindAllAsync(aqs, new[] { InterfaceEnabledProperty }, DeviceInformationKind.DeviceInterface)
            .AsTask()
            .ConfigureAwait(false);

        w.Field("Driver interface", interfaces.Count == 0
            ? $"no instances of {AapInterfaceClass}"
            : $"{interfaces.Count} instance(s) of {AapInterfaceClass}");

        using var indent = w.Indent();
        foreach (var info in interfaces)
        {
            try
            {
                w.Line("- " + info.Id);
                using var entryIndent = w.Indent();
                w.SafeField("Name", () => info.Name);
                w.Field("Enabled", WindowsConnectionMonitor.GetProperty(info, InterfaceEnabledProperty) ?? "(not reported)");
            }
            catch (Exception ex)
            {
                w.Error(ex.Describe());
            }
        }
    }

    /// <summary>TESTSIGNING in the boot options (needed for a test-signed driver build) and the Secure Boot state.</summary>
    private static void WriteTestSigning(DiagnosticsReportWriter w)
    {
        string? options;
        using (var control = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control", writable: false))
        {
            options = control?.GetValue("SystemStartOptions") as string;
        }

        var testSigning = options is not null && options
            .Split(new[] { ' ', '\t', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(option => option.Equals("TESTSIGNING", StringComparison.OrdinalIgnoreCase));
        w.Field("Test signing", options is null
            ? "unknown (SystemStartOptions not readable)"
            : testSigning ? "on (TESTSIGNING in SystemStartOptions)" : "off");
        w.Field("SystemStartOptions", options is null ? "(not set)" : options.Trim());

        w.SafeField("Secure Boot", () =>
        {
            using var state = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", writable: false);
            return state?.GetValue("UEFISecureBootEnabled") switch
            {
                int value when value != 0 => "on (test signing cannot be enabled)",
                int => "off",
                _ => "unknown (legacy BIOS or not reported)",
            };
        });
    }

    private static string DescribeDevNodeStatus(object? value)
    {
        if (value is null) return "(not reported)";
        if (ToUInt(value) is not uint status) return DescribeRaw(value);

        var flags = new List<string>();
        if ((status & 0x2) != 0) flags.Add("driver loaded");
        if ((status & 0x8) != 0) flags.Add("started");
        if ((status & 0x400) != 0) flags.Add("has problem");
        if ((status & 0x8000) != 0) flags.Add("private problem");
        if ((status & 0x4000) != 0) flags.Add("removable");
        return flags.Count == 0 ? $"0x{status:X8}" : $"0x{status:X8} ({string.Join(", ", flags)})";
    }

    private static string DescribeProblemCode(object? value)
    {
        if (value is null) return "(not reported)";
        if (ToUInt(value) is not uint code) return DescribeRaw(value);

        var meaning = code switch
        {
            0 => "none",
            1 => "CM_PROB_NOT_CONFIGURED",
            10 => "CM_PROB_FAILED_START: the device cannot start",
            12 => "CM_PROB_NORMAL_CONFLICT",
            14 => "CM_PROB_NEED_RESTART: restart required",
            18 => "CM_PROB_REINSTALL: reinstall the driver",
            19 => "CM_PROB_REGISTRY",
            21 => "CM_PROB_WILL_BE_REMOVED",
            22 => "CM_PROB_DISABLED: the device is disabled",
            24 => "CM_PROB_DEVICE_NOT_THERE",
            28 => "CM_PROB_FAILED_INSTALL: no driver installed",
            31 => "CM_PROB_FAILED_ADD: the driver failed to add the device",
            32 => "CM_PROB_DISABLED_SERVICE: the driver service is disabled",
            37 => "CM_PROB_FAILED_DRIVER_ENTRY: DriverEntry failed",
            39 => "CM_PROB_DRIVER_FAILED_LOAD: the driver could not be loaded",
            43 => "CM_PROB_FAILED_POST_START: the driver reported a failure",
            45 => "CM_PROB_PHANTOM: the device is not connected",
            48 => "CM_PROB_DRIVER_BLOCKED",
            52 => "CM_PROB_UNSIGNED_DRIVER: driver signature not accepted (test signing off?)",
            _ => "see the CM_PROB_* list",
        };
        return $"{code} ({meaning})";
    }

    private static uint? ToUInt(object value)
    {
        if (value is not IConvertible) return null;
        try
        {
            return Convert.ToUInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
