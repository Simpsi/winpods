using WinPods.Core.Models;

namespace WinPods.App.ViewModels;

/// <summary>Presentation helpers shared by the flyout and the tray icon.</summary>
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
}
