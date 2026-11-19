using System.Runtime.InteropServices;

namespace WinPods.Platform.Windows.Interop;

// ──────────────────────────────────────────────────────────────────────────────
// Classic COM interop for the Core Audio APIs (mmdeviceapi.h, audiopolicy.h, propsys.h) and the undocumented
// IPolicyConfig used by the classic Sound control panel.
//
// Every interface derives from IUnknown and lists its methods in exact vtable order, with inherited methods
// re-declared first. Never reorder or remove a method — not even the ones WinPods never calls.
// Use these objects from MTA threads only (see ComApartment) and release them with CoreAudioDevices.Release.
// ──────────────────────────────────────────────────────────────────────────────

internal enum EDataFlow
{
    Render = 0,
    Capture = 1,
    All = 2,
}

internal enum ERole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}

internal enum AudioSessionState
{
    Inactive = 0,
    Active = 1,
    Expired = 2,
}

/// <summary>DEVICE_STATE_XXX values. An endpoint is in exactly one state; enumeration masks combine them.</summary>
internal static class DeviceStates
{
    public const uint Active = 0x1;
    public const uint Disabled = 0x2;
    public const uint NotPresent = 0x4;
    public const uint Unplugged = 0x8;
    public const uint All = 0xF;
}

internal static class CoreAudioConstants
{
    /// <summary>CLSCTX_INPROC_SERVER | CLSCTX_INPROC_HANDLER | CLSCTX_LOCAL_SERVER | CLSCTX_REMOTE_SERVER.</summary>
    public const uint ClsCtxAll = 0x17;

    public const uint StgmRead = 0x0;

    /// <summary>HRESULT_FROM_WIN32(ERROR_NOT_FOUND): no default device for the requested flow/role.</summary>
    public const int ENotFound = unchecked((int)0x80070490);

    public const int EAccessDenied = unchecked((int)0x80070005);

    public const ushort VtBstr = 8;
    public const ushort VtLpwstr = 31;

    /// <summary>VT_CLSID: the union holds a pointer to a GUID (freed by PropVariantClear).</summary>
    public const ushort VtClsid = 72;
}

/// <summary>PROPERTYKEY.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct PropertyKey
{
    public readonly Guid FormatId;
    public readonly uint PropertyId;

    public PropertyKey(Guid formatId, uint propertyId)
    {
        FormatId = formatId;
        PropertyId = propertyId;
    }

    public bool Matches(PropertyKey other) => FormatId == other.FormatId && PropertyId == other.PropertyId;
}

internal static class PropertyKeys
{
    // Declared first: static initializers run in textual order.
    private static readonly Guid DeviceFormatId = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    /// <summary>PKEY_Device_DeviceDesc, e.g. "Headphones" or "Headset".</summary>
    public static readonly PropertyKey DeviceDescription = new(DeviceFormatId, 2);

    /// <summary>PKEY_Device_FriendlyName, e.g. "Headphones (AirPods Max)".</summary>
    public static readonly PropertyKey DeviceFriendlyName = new(DeviceFormatId, 14);

    /// <summary>
    /// PKEY_Device_EnumeratorName of the devnode behind the endpoint: "BTHENUM" (A2DP), "BTHHFENUM" (Hands-Free),
    /// "USB", "HDAUDIO", …
    /// </summary>
    public static readonly PropertyKey DeviceEnumeratorName = new(DeviceFormatId, 24);

    /// <summary>PKEY_DeviceInterface_FriendlyName (adapter name), e.g. "AirPods Max" or "AirPods Max Hands-Free AG Audio".</summary>
    public static readonly PropertyKey DeviceInterfaceFriendlyName = new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);

    /// <summary>
    /// Undocumented: instance id of the audio controller devnode, e.g. <c>{1}.BTHHFENUM\BthHFPAudio\…</c>
    /// (the value Chromium describes as the endpoint's controller id). Only used as a fallback.
    /// </summary>
    public static readonly PropertyKey AudioEndpointControllerId = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);

    /// <summary>
    /// PKEY_Device_ContainerId (VT_CLSID): PnP container of the physical device behind the endpoint. Shared by all
    /// endpoints of one Bluetooth headset and by its Bluetooth devnodes.
    /// </summary>
    public static readonly PropertyKey DeviceContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    /// <summary>True for the keys that change what <see cref="CoreAudioDevices.Describe"/> reports as the endpoint name.</summary>
    public static bool IsNameKey(PropertyKey key) =>
        key.Matches(DeviceFriendlyName) || key.Matches(DeviceDescription) || key.Matches(DeviceInterfaceFriendlyName);
}

#pragma warning disable CS0649 // Written by native code only.
/// <summary>
/// PROPVARIANT: 8-byte header followed by a pointer-aligned union (16 bytes on x86, 24 bytes on x64/ARM64).
/// Only VT_LPWSTR / VT_BSTR / VT_CLSID values are read. Always free with <see cref="CoreAudioNative.PropVariantClear"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    public ushort VarType;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public IntPtr Pointer;
    public IntPtr Padding;
}
#pragma warning restore CS0649

internal static class CoreAudioNative
{
    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PropVariant value);
}

// ── coclasses ─────────────────────────────────────────────────────────────────

/// <summary>CLSID_MMDeviceEnumerator; cast to <see cref="IMMDeviceEnumerator"/>.</summary>
[ComImport]
[Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorComObject
{
}

/// <summary>CPolicyConfigClient (undocumented, Windows 7 and later); cast to <see cref="IPolicyConfig"/>.</summary>
[ComImport]
[Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
internal class PolicyConfigClientComObject
{
}

// ── mmdeviceapi.h ─────────────────────────────────────────────────────────────

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? endpoint);

    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IMMNotificationClient client);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
}

[ComImport]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    void GetCount(out uint count);

    void Item(uint index, out IMMDevice device);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);

    void OpenPropertyStore(uint storageAccess, out IPropertyStore properties);

    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

    void GetState(out uint state);
}

[ComImport]
[Guid("1BE09788-6894-4089-8586-9A2A6C265AC5")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMEndpoint
{
    void GetDataFlow(out EDataFlow dataFlow);
}

/// <summary>
/// Implemented by WinPods. Called on an MMDevAPI worker thread: never block, never call back into the enumerator,
/// and never (un)register from inside a callback.
/// </summary>
[ComImport]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMNotificationClient
{
    [PreserveSig]
    int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);

    [PreserveSig]
    int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig]
    int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig]
    int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string? defaultDeviceId);

    [PreserveSig]
    int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
}

// ── propsys.h ─────────────────────────────────────────────────────────────────

[ComImport]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    void GetCount(out uint count);

    void GetAt(uint index, out PropertyKey key);

    [PreserveSig]
    int GetValue(ref PropertyKey key, out PropVariant value);

    [PreserveSig]
    int SetValue(ref PropertyKey key, ref PropVariant value);

    [PreserveSig]
    int Commit();
}

// ── undocumented: PolicyConfig.h (Windows 7+ variant) ────────────────────────

/// <summary>
/// IPolicyConfig (Windows 7 and later). Only <see cref="SetDefaultEndpoint"/> and <see cref="SetEndpointVisibility"/>
/// are called; the ten methods before them exist to keep the vtable slots right (slots 3–12 after IUnknown).
/// </summary>
[ComImport]
[Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    [PreserveSig]
    int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IntPtr format);

    [PreserveSig]
    int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int useDefault, out IntPtr format);

    [PreserveSig]
    int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig]
    int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr endpointFormat, IntPtr mixFormat);

    [PreserveSig]
    int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int useDefault, out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ref long period);

    [PreserveSig]
    int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr shareMode);

    [PreserveSig]
    int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr shareMode);

    [PreserveSig]
    int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int fxStore, ref PropertyKey key, out PropVariant value);

    [PreserveSig]
    int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int fxStore, ref PropertyKey key, ref PropVariant value);

    [PreserveSig]
    int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ERole role);

    [PreserveSig]
    int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
}

// ── audiopolicy.h ─────────────────────────────────────────────────────────────

[ComImport]
[Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    // IAudioSessionManager
    [PreserveSig]
    int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IntPtr sessionControl);

    [PreserveSig]
    int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out IntPtr audioVolume);

    // IAudioSessionManager2
    void GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);

    [PreserveSig]
    int RegisterSessionNotification(IntPtr sessionNotification);

    [PreserveSig]
    int UnregisterSessionNotification(IntPtr sessionNotification);

    [PreserveSig]
    int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);

    [PreserveSig]
    int UnregisterDuckNotification(IntPtr duckNotification);
}

[ComImport]
[Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    void GetCount(out int count);

    void GetSession(int index, out IAudioSessionControl session);
}

[ComImport]
[Guid("F4B1A599-7266-4319-A8C1-E70ACB11E8CD")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl
{
    void GetState(out AudioSessionState state);

    [PreserveSig]
    int GetDisplayName(out IntPtr displayName);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

    [PreserveSig]
    int GetIconPath(out IntPtr iconPath);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid groupingParam);

    [PreserveSig]
    int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(IntPtr notifications);

    [PreserveSig]
    int UnregisterAudioSessionNotification(IntPtr notifications);
}

/// <summary>Obtained by casting an <see cref="IAudioSessionControl"/> RCW (QueryInterface); release only the original.</summary>
[ComImport]
[Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    // IAudioSessionControl
    void GetState(out AudioSessionState state);

    [PreserveSig]
    int GetDisplayName(out IntPtr displayName);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

    [PreserveSig]
    int GetIconPath(out IntPtr iconPath);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid groupingParam);

    [PreserveSig]
    int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(IntPtr notifications);

    [PreserveSig]
    int UnregisterAudioSessionNotification(IntPtr notifications);

    // IAudioSessionControl2
    [PreserveSig]
    int GetSessionIdentifier(out IntPtr identifier);

    [PreserveSig]
    int GetSessionInstanceIdentifier(out IntPtr identifier);

    /// <summary>S_OK, or AUDCLNT_S_NO_SINGLE_PROCESS (0x08890010) for sessions spanning several processes.</summary>
    [PreserveSig]
    int GetProcessId(out uint processId);

    [PreserveSig]
    int IsSystemSoundsSession();

    [PreserveSig]
    int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}
