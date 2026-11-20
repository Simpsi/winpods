using WinPods.App.Resources;
using WinPods.Core.Models;

namespace WinPods.App.ViewModels;

/// <summary>Presentation helpers shared by the flyout, the settings window and the tray icon.</summary>
internal static class DeviceText
{
    /// <summary>
    /// The one battery level worth showing: the headset battery for single-battery devices (AirPods Max),
    /// otherwise the lower of the two buds.
    /// </summary>
    public static BatteryLevel PrimaryBattery(BatteryStatus battery)
    {
        if (battery.Headset.IsKnown)
            return battery.Headset;

        var buds = new[] { battery.Left, battery.Right }.Where(b => b.IsKnown).ToArray();
        return buds.Length == 0
            ? BatteryLevel.Unknown
            : new BatteryLevel(buds.Min(b => b.Percent), buds.Any(b => b.IsCharging));
    }

    /// <summary>
    /// True for over-ear headsets (AirPods Max). Unknown models count as a headset unless the name says otherwise,
    /// because AirPods Max are WinPods' focus device.
    /// </summary>
    public static bool IsHeadset(DeviceState state) =>
        state.Model is AirPodsModel.AirPodsMax or AirPodsModel.AirPodsMaxUsbC
        || (state.Model == AirPodsModel.Unknown
            && (state.Name is null || state.Name.Contains("Max", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Product name for copy such as "AirPods Max not connected". Product names are never translated.</summary>
    public static string ModelName(DeviceState state) =>
        state.Model == AirPodsModel.Unknown
            ? (IsHeadset(state) ? "AirPods Max" : "AirPods")
            : AirPodsModelInfo.GetCapabilities(state.Model).DisplayName;

    /// <summary>A listening mode's name ("Noise Cancellation", "Off") in the UI language.</summary>
    public static string ModeName(NoiseControlMode mode) => mode switch
    {
        NoiseControlMode.Off => L.Get("Mode_Off"),
        NoiseControlMode.NoiseCancellation => L.Get("Mode_NoiseCancellation"),
        NoiseControlMode.Transparency => L.Get("Mode_Transparency"),
        NoiseControlMode.Adaptive => L.Get("Mode_Adaptive"),
        _ => L.Get("NoiseControl_Title"),
    };

    /// <summary>
    /// Why noise control can't be used, as a sentence in the UI language. Core's
    /// <see cref="DeviceState.NoiseControlUnavailableReason"/> is English, so the text is chosen by
    /// <paramref name="kind"/> and by Core's known texts (<see cref="CoreReasons"/>) instead. An unknown reason of
    /// kind Other is shown as it is in English and as a general "not available right now" in other languages.
    /// </summary>
    public static string NoiseControlReason(NoiseControlUnavailableKind kind, string? coreReason)
    {
        var reason = string.IsNullOrWhiteSpace(coreReason) ? null : coreReason.Trim();
        return kind switch
        {
            NoiseControlUnavailableKind.DriverNotInstalled => L.Get("Noise_Reason_DriverMissing"),
            NoiseControlUnavailableKind.ServiceNotFound => L.Get("Noise_Reason_ServiceMissing"),
            NoiseControlUnavailableKind.NotSupportedByModel => L.Get("Noise_Reason_NotSupported"),
            NoiseControlUnavailableKind.Connecting => reason == CoreReasons.StillConnecting
                ? L.Get("Noise_Reason_StillConnecting")
                : reason == CoreReasons.Connecting ? L.Get("Noise_Reason_Connecting") : L.Get("Noise_Reason_ConnectingShort"),
            NoiseControlUnavailableKind.NotConnected => L.Get("Noise_Reason_NotConnected"),
            _ when reason == CoreReasons.NotAvailableOnPc => L.Get("Noise_Reason_NotAvailableOnPc"),
            _ when reason == CoreReasons.NotConnected => L.Get("Noise_Reason_NotConnected"),
            _ => reason is not null && L.IsEnglish ? reason : L.Get("Noise_Reason_Unavailable"),
        };
    }

    /// <summary>
    /// The English reason texts of Core's <c>DeviceManager</c>, matched to show them in the UI language without changing
    /// Core. If Core rewords one, the UI falls back to the kind's general text, never to a wrong one.
    /// </summary>
    private static class CoreReasons
    {
        public const string Connecting = "Connecting to AirPods noise control…";
        public const string StillConnecting = "Still connecting to AirPods noise control…";
        public const string NotConnected = "Noise control is not connected.";
        public const string NotAvailableOnPc = "Noise control is not available on this PC.";
    }
}
