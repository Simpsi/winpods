using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

public class LowBatteryNotifierTests
{
    [Fact]
    public void Max_CrossingThreshold_NotifiesOnceWithMessage()
    {
        using var h = new Harness();

        h.Publish(Max(30));
        h.Publish(Max(21));
        Assert.Empty(h.Notifications.Shown);

        h.Publish(Max(18));

        var (title, message) = Assert.Single(h.Notifications.Shown);
        Assert.Equal(LowBatteryNotifier.Title, title);
        Assert.Equal("AirPods Max battery low — 18 % remaining", message);

        h.Publish(Max(15));
        h.Publish(Max(5));
        Assert.Single(h.Notifications.Shown);
    }

    [Fact]
    public void Charging_RearmsForTheNextDischargeCycle()
    {
        using var h = new Harness();
        h.Publish(Max(18));
        Assert.Single(h.Notifications.Shown);

        h.Publish(Max(19, charging: true));
        h.Publish(Max(19));

        Assert.Equal(2, h.Notifications.Shown.Count);
        Assert.Equal("AirPods Max battery low — 19 % remaining", h.Notifications.Shown[1].Message);
    }

    [Fact]
    public void LevelWellAboveThreshold_Rearms_ButSmallBounceDoesNot()
    {
        using var h = new Harness();
        h.Publish(Max(20));
        Assert.Single(h.Notifications.Shown);

        // BLE (10 % steps) and exact readings may disagree by a few points.
        h.Publish(Max(25));
        h.Publish(Max(18));
        Assert.Single(h.Notifications.Shown);

        // Charged while disconnected.
        h.Publish(DeviceState.Disconnected);
        h.Publish(Max(80));
        h.Publish(Max(20));
        Assert.Equal(2, h.Notifications.Shown.Count);
    }

    [Fact]
    public void Disconnect_DoesNotRearm()
    {
        using var h = new Harness();
        h.Publish(Max(15));

        h.Publish(DeviceState.Disconnected);
        h.Publish(Max(15));

        Assert.Single(h.Notifications.Shown);
    }

    [Fact]
    public void AlreadyLowAtStart_Notifies()
    {
        var h = new Harness(start: false);
        h.DeviceManager.Publish(Max(12));

        h.Notifier.Start();

        Assert.Equal("AirPods Max battery low — 12 % remaining", Assert.Single(h.Notifications.Shown).Message);
        h.Dispose();
    }

    [Fact]
    public void Buds_UseLowestBudAndIgnoreCase()
    {
        using var h = new Harness();

        h.Publish(Buds(left: 60, right: 50, caseLevel: 5));
        Assert.Empty(h.Notifications.Shown);

        h.Publish(Buds(left: 40, right: 15, caseLevel: 5));

        Assert.Equal("AirPods Pro 2 battery low — 15 % remaining", Assert.Single(h.Notifications.Shown).Message);
    }

    [Fact]
    public void Buds_ChargingBudIsIgnored_AndDoesNotRearmWhileOtherStaysLow()
    {
        using var h = new Harness();

        h.Publish(Buds(left: 10, right: 90, leftCharging: true));
        Assert.Empty(h.Notifications.Shown);

        h.Publish(Buds(left: 60, right: 15, leftCharging: true));
        Assert.Single(h.Notifications.Shown);

        h.Publish(Buds(left: 70, right: 14, leftCharging: true));
        Assert.Single(h.Notifications.Shown);
    }

    [Fact]
    public void Disabled_DoesNotNotify_UntilEnabled()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.LowBatteryNotification = false);

        h.Publish(Max(15));
        Assert.Empty(h.Notifications.Shown);

        h.Settings.Update(s => s.LowBatteryNotification = true);
        h.Publish(Max(14));
        Assert.Single(h.Notifications.Shown);
    }

    [Fact]
    public void CustomThreshold_IsHonoured()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.LowBatteryThreshold = 30);

        h.Publish(Max(31));
        Assert.Empty(h.Notifications.Shown);

        h.Publish(Max(30));
        Assert.Single(h.Notifications.Shown);
    }

    [Fact]
    public void UnknownBatteryAndDisconnectedStates_AreIgnored()
    {
        using var h = new Harness();

        h.Publish(DeviceState.Disconnected);
        h.Publish(new DeviceState { IsConnected = true, Name = "AirPods", Battery = BatteryStatus.Unknown });
        h.Publish(new DeviceState { IsConnected = false, Battery = new BatteryStatus { Headset = new BatteryLevel(5, false) } });

        Assert.Empty(h.Notifications.Shown);
    }

    [Fact]
    public void UnknownModel_UsesDeviceName()
    {
        using var h = new Harness();

        h.Publish(new DeviceState
        {
            IsConnected = true,
            Name = "Studio Headphones",
            Battery = new BatteryStatus { Headset = new BatteryLevel(10, false) },
        });

        Assert.Equal("Studio Headphones battery low — 10 % remaining", Assert.Single(h.Notifications.Shown).Message);
    }

    [Theory]
    [InlineData(80, false, 70, false, 70, false)]
    [InlineData(80, true, 70, false, 70, true)]
    [InlineData(80, true, 70, true, null, true)]
    [InlineData(null, false, 40, false, 40, false)]
    public void Evaluate_ReturnsLowestDischargingLevel(int? left, bool leftCharging, int? right, bool rightCharging, int? lowest, bool anyCharging)
    {
        var battery = new BatteryStatus
        {
            Left = new BatteryLevel(left, leftCharging),
            Right = new BatteryLevel(right, rightCharging),
            Case = new BatteryLevel(1, false),
        };

        Assert.Equal((lowest, anyCharging), LowBatteryNotifier.Evaluate(battery));
    }

    [Fact]
    public void ThrowingNotificationService_DoesNotEscape()
    {
        var deviceManager = new FakeDeviceManager();
        using var notifier = new LowBatteryNotifier(deviceManager, new ThrowingNotifications(), new FakeSettingsService());
        notifier.Start();

        deviceManager.Publish(Max(10)); // must not throw
    }

    [Fact]
    public void Dispose_Unsubscribes()
    {
        var h = new Harness();
        h.Dispose();

        h.Publish(Max(10));

        Assert.Equal(0, h.DeviceManager.Subscribers);
        Assert.Empty(h.Notifications.Shown);
    }

    private static DeviceState Max(int percent, bool charging = false) => new()
    {
        IsConnected = true,
        Name = "Simon’s AirPods Max",
        Model = AirPodsModel.AirPodsMax,
        Battery = new BatteryStatus { Headset = new BatteryLevel(percent, charging) },
    };

    private static DeviceState Buds(int left, int right, int? caseLevel = null, bool leftCharging = false) => new()
    {
        IsConnected = true,
        Name = "Simon’s AirPods Pro",
        Model = AirPodsModel.AirPodsPro2,
        Battery = new BatteryStatus
        {
            Left = new BatteryLevel(left, leftCharging),
            Right = new BatteryLevel(right, false),
            Case = new BatteryLevel(caseLevel, false),
        },
    };

    private sealed class ThrowingNotifications : WinPods.Core.Abstractions.INotificationService
    {
        public void Show(string title, string message) => throw new InvalidOperationException("toast failed");
    }

    private sealed class Harness : IDisposable
    {
        public Harness(bool start = true)
        {
            Notifier = new LowBatteryNotifier(DeviceManager, Notifications, Settings);
            if (start)
                Notifier.Start();
        }

        public FakeDeviceManager DeviceManager { get; } = new();
        public FakeNotificationService Notifications { get; } = new();
        public FakeSettingsService Settings { get; } = new();
        public LowBatteryNotifier Notifier { get; }

        public void Publish(DeviceState state) => DeviceManager.Publish(state);

        public void Dispose() => Notifier.Dispose();
    }
}
