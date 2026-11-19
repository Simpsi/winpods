namespace WinPods.Core.Models;

public enum AirPodsModel
{
    Unknown = 0,
    AirPods1,
    AirPods2,
    AirPods3,
    AirPods4,
    AirPods4Anc,
    AirPodsPro,
    AirPodsPro2,
    AirPodsPro2UsbC,
    AirPodsPro3,
    AirPodsMax,
    AirPodsMaxUsbC,
}

/// <summary>Listening mode. Byte values match the AAP wire format (control command 0x0D).</summary>
public enum NoiseControlMode : byte
{
    Off = 0x01,
    NoiseCancellation = 0x02,
    Transparency = 0x03,
    Adaptive = 0x04,
}

public enum WearState
{
    Unknown = 0,
    Worn,
    NotWorn,
    InCase,
}

public enum ThemePreference
{
    System = 0,
    Light,
    Dark,
}

public readonly record struct BatteryLevel(int? Percent, bool IsCharging)
{
    public static BatteryLevel Unknown => new(null, false);
    public bool IsKnown => Percent is not null;
}

public sealed record BatteryStatus
{
    public BatteryLevel Left { get; init; } = BatteryLevel.Unknown;
    public BatteryLevel Right { get; init; } = BatteryLevel.Unknown;
    public BatteryLevel Case { get; init; } = BatteryLevel.Unknown;

    /// <summary>Headset battery for single-battery devices such as AirPods Max.</summary>
    public BatteryLevel Headset { get; init; } = BatteryLevel.Unknown;

    public static BatteryStatus Unknown { get; } = new();
}

public sealed record MicrophoneUsage(bool InUse, IReadOnlyList<string> Applications, bool HeadsetMicrophoneInUse)
{
    public static MicrophoneUsage Idle { get; } = new(false, Array.Empty<string>(), false);
}

/// <summary>Why noise control can't be used right now. Lets the UI tell setup problems from transient states.</summary>
public enum NoiseControlUnavailableKind
{
    None = 0,
    /// <summary>Permanent until the user acts: WinPods driver not installed.</summary>
    DriverNotInstalled,
    /// <summary>Driver installed but the AirPods AAP service/devnode wasn't found.</summary>
    ServiceNotFound,
    /// <summary>The connected model has no noise control.</summary>
    NotSupportedByModel,
    NotConnected,
    /// <summary>Transient: AAP session starting or a retry is pending.</summary>
    Connecting,
    Other,
}

public sealed record ModelCapabilities(
    string DisplayName,
    bool HasSingleBattery,
    bool SupportsNoiseCancellation,
    bool SupportsTransparency,
    bool SupportsAdaptive,
    bool SupportsConversationAwareness,
    bool SupportsWearDetection);

/// <summary>Immutable snapshot of everything the UI needs to render. Produced by <see cref="Abstractions.IDeviceManager"/>.</summary>
public sealed record DeviceState
{
    public bool IsConnected { get; init; }
    public string? Name { get; init; }
    public AirPodsModel Model { get; init; } = AirPodsModel.Unknown;
    public BatteryStatus Battery { get; init; } = BatteryStatus.Unknown;
    public WearState Wear { get; init; } = WearState.Unknown;

    /// <summary>Current listening mode, or null when unknown.</summary>
    public NoiseControlMode? NoiseControl { get; init; }
    public bool NoiseControlAvailable { get; init; }

    /// <summary>Human-readable reason shown in the UI when noise control cannot be used (e.g. driver missing).</summary>
    public string? NoiseControlUnavailableReason { get; init; }

    /// <summary>Machine-readable counterpart of <see cref="NoiseControlUnavailableReason"/>.</summary>
    public NoiseControlUnavailableKind NoiseControlUnavailableKind { get; init; }

    public MicrophoneUsage Microphone { get; init; } = MicrophoneUsage.Idle;
    public DateTimeOffset? LastAdvertisement { get; init; }

    /// <summary>PnP container id of the connected device (from <see cref="Abstractions.ConnectedDevice.ContainerId"/>); matches its audio endpoints.</summary>
    public string? ContainerId { get; init; }

    public static DeviceState Disconnected { get; } = new();
}
