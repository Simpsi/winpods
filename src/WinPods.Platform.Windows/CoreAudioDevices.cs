using System.Runtime.InteropServices;
using WinPods.Core.Abstractions;
using WinPods.Platform.Windows.Interop;

namespace WinPods.Platform.Windows;

/// <summary>
/// Helpers shared by the audio endpoint service and the microphone monitor: endpoint description, Bluetooth /
/// hands-free classification and COM object release. Call from MTA threads only (see <see cref="ComApartment"/>).
/// </summary>
internal static class CoreAudioDevices
{
    private const string HandsFreeEnumerator = "BTHHFENUM";
    private const string ClassicEnumerator = "BTHENUM";

    private static readonly string[] HandsFreeNameMarkers = { "Hands-Free", "Handsfree", "Hands Free" };
    private static readonly LogThrottle PropertyWarnings = new(TimeSpan.FromMinutes(1));

    public static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

    public static IPolicyConfig CreatePolicyConfig() => (IPolicyConfig)new PolicyConfigClientComObject();

    public static EDataFlow ToDataFlow(AudioFlow flow) => flow == AudioFlow.Capture ? EDataFlow.Capture : EDataFlow.Render;

    public static ERole ToRole(AudioRole role) => role switch
    {
        AudioRole.Multimedia => ERole.Multimedia,
        AudioRole.Communications => ERole.Communications,
        _ => ERole.Console,
    };

    public static string GetId(IMMDevice device)
    {
        device.GetId(out var id);
        return id;
    }

    public static uint GetState(IMMDevice device)
    {
        device.GetState(out var state);
        return state;
    }

    /// <summary>Data flow from IMMEndpoint, falling back to the id prefix ({0.0.0.…} render, {0.0.1.…} capture).</summary>
    public static AudioFlow? GetFlow(IMMDevice device, string id)
    {
        try
        {
            // Type test = QueryInterface on the same RCW; nothing extra to release.
            if (device is IMMEndpoint endpoint)
            {
                endpoint.GetDataFlow(out var flow);
                return flow == EDataFlow.Capture ? AudioFlow.Capture : AudioFlow.Render;
            }
        }
        catch (Exception)
        {
            // Fall through to the id heuristic.
        }

        if (id.StartsWith("{0.0.0.", StringComparison.Ordinal)) return AudioFlow.Render;
        if (id.StartsWith("{0.0.1.", StringComparison.Ordinal)) return AudioFlow.Capture;
        return null;
    }

    /// <summary>Reads the naming, enumerator and container properties; null when the property store cannot be opened.</summary>
    public static EndpointProperties? ReadProperties(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            device.OpenPropertyStore(CoreAudioConstants.StgmRead, out store);
            return new EndpointProperties(
                ReadString(store, PropertyKeys.DeviceFriendlyName),
                ReadString(store, PropertyKeys.DeviceDescription),
                ReadString(store, PropertyKeys.DeviceInterfaceFriendlyName),
                ReadString(store, PropertyKeys.DeviceEnumeratorName),
                ReadString(store, PropertyKeys.AudioEndpointControllerId),
                ReadContainerId(store));
        }
        catch (Exception ex)
        {
            PropertyWarnings.Warn($"Audio: could not read endpoint properties: {ex.Describe()}");
            return null;
        }
        finally
        {
            Release(store);
        }
    }

    public static EndpointDetails Describe(IMMDevice device, AudioFlow flow)
    {
        var id = GetId(device);
        var state = GetState(device);
        var properties = ReadProperties(device) ?? EndpointProperties.Empty;
        var (isBluetooth, isHandsFree) = Classify(id, properties, flow);
        var endpoint = new AudioEndpoint(
            id,
            properties.DisplayName ?? id,
            flow,
            isBluetooth,
            isHandsFree,
            IsEnabled: state == DeviceStates.Active,
            ContainerId: properties.ContainerId);
        return new EndpointDetails(endpoint, properties.EnumeratorName, state);
    }

    /// <summary>
    /// Bluetooth: enumerator name starts with "BTH" (BTHENUM = A2DP/HSP, BTHHFENUM = Hands-Free, BTHLE… = LE Audio),
    /// or the controller instance id / endpoint id names a Bluetooth enumerator.
    /// Hands-free: BTHHFENUM, a "Hands-Free" name (Windows 10 naming), or any Bluetooth capture endpoint — classic
    /// Bluetooth headsets can only record through HFP/HSP, which drops playback to mono/low quality.
    /// </summary>
    public static (bool IsBluetooth, bool IsHandsFree) Classify(string id, EndpointProperties properties, AudioFlow flow)
    {
        var enumerator = properties.EnumeratorName ?? string.Empty;
        var controller = StripControllerPrefix(properties.ControllerId);

        var handsFreeEnumerator =
            enumerator.Equals(HandsFreeEnumerator, StringComparison.OrdinalIgnoreCase)
            || controller.StartsWith(HandsFreeEnumerator + "\\", StringComparison.OrdinalIgnoreCase)
            || id.Contains(HandsFreeEnumerator, StringComparison.OrdinalIgnoreCase);

        var handsFreeName = ContainsHandsFreeMarker(properties.FriendlyName) || ContainsHandsFreeMarker(properties.InterfaceName);

        var isBluetooth =
            enumerator.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)
            || controller.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)
            || id.Contains(ClassicEnumerator, StringComparison.OrdinalIgnoreCase)
            || handsFreeEnumerator
            || handsFreeName;

        var isHandsFree = isBluetooth && (handsFreeEnumerator || handsFreeName || flow == AudioFlow.Capture);
        return (isBluetooth, isHandsFree);
    }

    public static string DescribeState(uint state) => state switch
    {
        DeviceStates.Active => "active",
        DeviceStates.Disabled => "disabled",
        DeviceStates.NotPresent => "not present",
        DeviceStates.Unplugged => "unplugged",
        _ => $"state 0x{state:X}",
    };

    /// <summary>Releases one reference of an RCW. Call exactly once per interface pointer received (not per cast).</summary>
    public static void Release(object? comObject)
    {
        if (comObject is null) return;
        try
        {
            if (Marshal.IsComObject(comObject)) Marshal.ReleaseComObject(comObject);
        }
        catch (Exception)
        {
            // Already released or detached; nothing left to do.
        }
    }

    private static string? ReadString(IPropertyStore store, PropertyKey key)
    {
        var hr = store.GetValue(ref key, out var value);
        if (hr < 0) return null;

        try
        {
            if (value.Pointer == IntPtr.Zero) return null;
            var text = value.VarType switch
            {
                CoreAudioConstants.VtLpwstr => Marshal.PtrToStringUni(value.Pointer),
                CoreAudioConstants.VtBstr => Marshal.PtrToStringBSTR(value.Pointer),
                _ => null,
            };
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        finally
        {
            CoreAudioNative.PropVariantClear(ref value);
        }
    }

    /// <summary>PKEY_Device_ContainerId, normalized by <see cref="ContainerIds"/>; null when missing or unreadable.</summary>
    private static string? ReadContainerId(IPropertyStore store)
    {
        var key = PropertyKeys.DeviceContainerId;
        PropVariant value;
        try
        {
            if (store.GetValue(ref key, out value) < 0) return null;
        }
        catch (Exception ex)
        {
            PropertyWarnings.Warn($"Audio: could not read an endpoint container id: {ex.Describe()}");
            return null;
        }

        try
        {
            if (value.Pointer == IntPtr.Zero) return null;
            return value.VarType switch
            {
                CoreAudioConstants.VtClsid => ContainerIds.FromGuid(Marshal.PtrToStructure<Guid>(value.Pointer)),
                CoreAudioConstants.VtLpwstr => ContainerIds.FromValue(Marshal.PtrToStringUni(value.Pointer)),
                CoreAudioConstants.VtBstr => ContainerIds.FromValue(Marshal.PtrToStringBSTR(value.Pointer)),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            PropertyWarnings.Warn($"Audio: could not decode an endpoint container id: {ex.Describe()}");
            return null;
        }
        finally
        {
            CoreAudioNative.PropVariantClear(ref value);
        }
    }

    /// <summary>"{1}.BTHHFENUM\BthHFPAudio\…" → "BTHHFENUM\BthHFPAudio\…".</summary>
    private static string StripControllerPrefix(string? controllerId)
    {
        if (string.IsNullOrEmpty(controllerId)) return string.Empty;
        if (controllerId[0] != '{') return controllerId;
        var end = controllerId.IndexOf("}.", StringComparison.Ordinal);
        return end < 0 ? controllerId : controllerId[(end + 2)..];
    }

    private static bool ContainsHandsFreeMarker(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var marker in HandsFreeNameMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// <summary>String properties of an endpoint's property store (any of them may be missing).</summary>
/// <param name="ContainerId">PKEY_Device_ContainerId as a lowercase GUID without braces.</param>
internal sealed record EndpointProperties(
    string? FriendlyName,
    string? Description,
    string? InterfaceName,
    string? EnumeratorName,
    string? ControllerId,
    string? ContainerId)
{
    public static EndpointProperties Empty { get; } = new(null, null, null, null, null, null);

    /// <summary>"Headphones (AirPods Max)" — composed from description + adapter name when the friendly name is missing.</summary>
    public string? DisplayName
    {
        get
        {
            if (FriendlyName is not null) return FriendlyName;
            if (Description is not null && InterfaceName is not null) return $"{Description} ({InterfaceName})";
            return Description ?? InterfaceName;
        }
    }
}

/// <summary>An endpoint plus diagnostics that are not part of the contract.</summary>
internal sealed record EndpointDetails(AudioEndpoint Endpoint, string? EnumeratorName, uint State);
