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

    /// <summary>Product name for copy such as "AirPods Max not connected".</summary>
    public static string ModelName(DeviceState state) =>
        state.Model == AirPodsModel.Unknown
            ? (IsHeadset(state) ? "AirPods Max" : "AirPods")
            : AirPodsModelInfo.GetCapabilities(state.Model).DisplayName;
}
