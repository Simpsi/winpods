using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void Update_PersistsAndReloads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"winpods-{Guid.NewGuid():N}.json");
        try
        {
            var service = new JsonSettingsService(path);
            AppSettings? changed = null;
            service.Changed += (_, s) => changed = s;

            service.Update(s =>
            {
                s.LowBatteryThreshold = 15;
                s.DefaultNoiseControlOnConnect = NoiseControlMode.NoiseCancellation;
            });

            Assert.Equal(15, changed?.LowBatteryThreshold);
            var reloaded = new JsonSettingsService(path).Current;
            Assert.Equal(15, reloaded.LowBatteryThreshold);
            Assert.Equal(NoiseControlMode.NoiseCancellation, reloaded.DefaultNoiseControlOnConnect);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AirPodsMax_HasSingleBatteryAndNoAdaptive()
    {
        var caps = AirPodsModelInfo.GetCapabilities(AirPodsModel.AirPodsMax);
        Assert.True(caps.HasSingleBattery);
        Assert.True(caps.SupportsNoiseCancellation);
        Assert.False(caps.SupportsAdaptive);
    }
}
