using WinPods.Core.Abstractions;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

/// <summary>
/// BLE battery fallbacks (issue #74): weak broadcasts below the RSSI threshold, the battery held from the last used
/// broadcast, and the bounded diagnostics that tell why no broadcast was used. Time is driven by
/// <see cref="FakeTimeProvider"/>; the refresh timer runs every <see cref="DeviceManager.RefreshInterval"/>.
/// </summary>
public partial class DeviceManagerTests
{
    private const string MaxWornBatteryUnknown = "07 19 01 0A 20 22 FF 0F 05 02 00"; // both battery nibbles 0xF
    private const string MaxCharging50 = "07 19 01 0A 20 20 F5 1F 06 02 00";         // 50 %, charging, not worn

    private static readonly ConnectedDevice NamedPro = new(@"BTHENUM\pro", "AirPods Pro", 0x0066_7788_99AA);

    // ── Weak broadcasts ──────────────────────────────────────────────────────

    [Fact]
    public async Task WeakBroadcast_GivesBatteryButNoWearOrLastAdvertisement()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max); // the name pins the AirPods Max family

        h.Advertise(1, -90, MaxWorn80);

        var state = h.Manager.State;
        Assert.Equal(new BatteryStatus { Headset = new BatteryLevel(80, false) }, state.Battery);
        Assert.Equal(WearState.Unknown, state.Wear);
        Assert.Null(state.LastAdvertisement);
        Assert.Equal(AirPodsModel.AirPodsMax, state.Model);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task WeakBroadcast_DoesNotIdentifyTheModel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(NamedPro); // the name pins the family, not the model

        h.Advertise(1, -90, Pro2InEar);

        var state = h.Manager.State;
        Assert.Equal(AirPodsModel.Unknown, state.Model);
        Assert.Equal(new BatteryLevel(90, false), state.Battery.Left);
        Assert.Equal(new BatteryLevel(90, false), state.Battery.Right);
        Assert.Equal(new BatteryLevel(80, false), state.Battery.Case);
        Assert.Equal(WearState.Unknown, state.Wear);
        Assert.Null(state.LastAdvertisement);

        h.Advertise(1, -60, Pro2InEar); // the same AirPods, now strong

        state = h.Manager.State;
        Assert.Equal(AirPodsModel.AirPodsPro2, state.Model);
        Assert.Equal(WearState.Worn, state.Wear);
        Assert.Equal(h.Time.GetUtcNow(), state.LastAdvertisement);
    }

    [Theory]
    [InlineData(-75, 80, WearState.Worn)]       // at the threshold (default -75 dBm): strong
    [InlineData(-76, 80, WearState.Unknown)]    // below it: weak, battery only
    [InlineData(-100, 80, WearState.Unknown)]   // at the floor: still weak
    [InlineData(-101, null, WearState.Unknown)] // below the floor: ignored
    public async Task Rssi_DecidesBetweenStrongWeakAndIgnored(int rssi, int? percent, WearState wear)
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, (short)rssi, MaxWorn80);

        Assert.Equal(percent, h.Manager.State.Battery.Headset.Percent);
        Assert.Equal(wear, h.Manager.State.Wear);
    }

    [Fact]
    public async Task StrongBroadcast_BeatsWeakBroadcasts()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -90, MaxWorn90);    // weak
        h.Advertise(2, -70, MaxNotWorn60); // strong
        h.Advertise(3, -80, MaxWorn80);    // weak, after the strong one

        var state = h.Manager.State;
        Assert.Equal(new BatteryLevel(60, false), state.Battery.Headset);
        Assert.Equal(WearState.NotWorn, state.Wear);
        Assert.Equal(h.Time.GetUtcNow(), state.LastAdvertisement);
    }

    [Fact]
    public async Task WeakBroadcast_StrongestWins()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -95, MaxNotWorn60);
        h.Advertise(2, -80, MaxWorn90);
        h.Advertise(3, -88, MaxWorn80);

        Assert.Equal(new BatteryLevel(90, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task WindowsBattery_BeatsWeakBroadcast()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max with { BatteryPercent = 55 });

        h.Advertise(1, -85, MaxWorn80);

        Assert.Equal(new BatteryLevel(55, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task WeakBroadcast_IsIgnoredWhenTheModelIsNotPinned()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed); // no PnP model, and the name reveals nothing

        h.Advertise(1, -85, MaxWorn80);

        var state = h.Manager.State;
        Assert.Equal(BatteryStatus.Unknown, state.Battery);
        Assert.Equal(AirPodsModel.Unknown, state.Model);
        Assert.Null(state.LastAdvertisement);
    }

    [Fact]
    public async Task WeakBroadcast_OfAnotherFamily_IsIgnored()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max); // the name pins the AirPods Max family

        h.Advertise(1, -85, Pro2InEar);

        Assert.Equal(BatteryStatus.Unknown, h.Manager.State.Battery);

        h.Advertise(2, -95, MaxUsbCWorn70); // any model of the family

        Assert.Equal(new BatteryLevel(70, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task WeakBroadcast_WithModelHint_NeedsTheExactModel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed with { ModelHint = AirPodsModel.AirPodsMax });

        h.Advertise(1, -85, MaxUsbCWorn70); // same family, another model

        Assert.Equal(BatteryLevel.Unknown, h.Manager.State.Battery.Headset);

        h.Advertise(2, -95, MaxWorn80);

        Assert.Equal(new BatteryLevel(80, false), h.Manager.State.Battery.Headset);
        Assert.Equal(WearState.Unknown, h.Manager.State.Wear);
    }

    // ── Held battery ─────────────────────────────────────────────────────────

    [Fact]
    public async Task HeldBattery_OutlivesTheBroadcastUntilTheHoldDurationEnds()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxCharging50);

        h.Time.Advance(TimeSpan.FromSeconds(35)); // the broadcast expired after 30 s

        var state = h.Manager.State;
        Assert.Equal(new BatteryStatus { Headset = new BatteryLevel(50, true) }, state.Battery); // charging flag included
        Assert.Equal(WearState.Unknown, state.Wear);
        Assert.Null(state.LastAdvertisement);
        Assert.Same(state, h.LastEvent);

        h.Time.Advance(DeviceManager.BatteryHoldDuration - TimeSpan.FromSeconds(40)); // 5 s before the hold ends
        Assert.Equal(new BatteryLevel(50, true), h.Manager.State.Battery.Headset);

        h.Time.Advance(TimeSpan.FromSeconds(10)); // the refresh timer expires it

        state = h.Manager.State;
        Assert.Equal(BatteryStatus.Unknown, state.Battery);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task HeldBattery_IsClearedOnDisconnect()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent); // held

        h.Connection.Disconnect();
        h.Connection.Connect(Max);

        Assert.True(h.Manager.State.IsConnected);
        Assert.Equal(BatteryStatus.Unknown, h.Manager.State.Battery);
    }

    [Fact]
    public async Task HeldBattery_IsClearedOnDeviceChange()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent); // held

        h.Connection.Connect(Max with { DeviceId = @"BTHENUM\max2", BluetoothAddress = 0x0011_2233_4466 });

        var state = h.Manager.State;
        Assert.True(state.IsConnected);
        Assert.Equal(BatteryStatus.Unknown, state.Battery);
    }

    [Fact]
    public async Task WindowsBattery_BeatsHeldBattery()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent); // held

        h.Connection.Connect(Max with { BatteryPercent = 55 }); // Windows reports a level for the same device

        Assert.Equal(new BatteryLevel(55, false), h.Manager.State.Battery.Headset);

        h.Connection.Connect(Max); // ...and stops reporting it: the held level is still there

        Assert.Equal(new BatteryLevel(80, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task AapBattery_BeatsHeldBattery()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(35));

        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 01 01 01 53 02 01")); // single battery, 83 %

        Assert.Equal(new BatteryLevel(83, false), h.Manager.State.Battery.Headset);

        h.Aap.Drop();

        Assert.Equal(new BatteryLevel(80, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task FreshBroadcast_ReplacesTheHeldBattery()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent); // held

        h.Advertise(2, -60, MaxNotWorn60); // strong

        Assert.Equal(new BatteryLevel(60, false), h.Manager.State.Battery.Headset);
        Assert.Equal(WearState.NotWorn, h.Manager.State.Wear);

        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(new BatteryLevel(60, false), h.Manager.State.Battery.Headset); // held now
        Assert.Equal(WearState.Unknown, h.Manager.State.Wear);

        h.Advertise(3, -90, MaxWorn90); // a weak broadcast replaces it too

        Assert.Equal(new BatteryLevel(90, false), h.Manager.State.Battery.Headset);

        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(new BatteryLevel(90, false), h.Manager.State.Battery.Headset);
        Assert.Null(h.Manager.State.LastAdvertisement);
    }

    [Fact]
    public async Task BroadcastWithoutBatteryLevel_KeepsTheHeldLevel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(OneSecond);

        h.Advertise(1, -50, MaxWornBatteryUnknown);

        var state = h.Manager.State;
        Assert.Equal(new BatteryLevel(80, false), state.Battery.Headset);
        Assert.Equal(WearState.Worn, state.Wear);
    }

    [Fact]
    public async Task HeldBattery_OfAnotherModel_IsReplacedAsAWhole()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed); // not pinned: the strongest broadcast of any model is used
        h.Advertise(1, -50, Pro2InEar);
        h.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(90, h.Manager.State.Battery.Left.Percent); // held

        h.Advertise(2, -50, MaxWorn80);

        Assert.Equal(new BatteryStatus { Headset = new BatteryLevel(80, false) }, h.Manager.State.Battery);

        h.Time.Advance(TimeSpan.FromSeconds(35));

        Assert.Equal(new BatteryStatus { Headset = new BatteryLevel(80, false) }, h.Manager.State.Battery);
    }

    // ── Diagnostics (log lines are captured through DeviceManager.LogSink) ───

    [Fact]
    public async Task FirstBroadcastUsed_IsLoggedOncePerConnection()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -85, MaxWorn80); // weak
        h.Advertise(2, -50, MaxWorn90); // strong
        h.Advertise(2, -52, MaxWorn90);

        var first = Assert.Single(h.Logs, line => line.Contains("first broadcast used"));
        Assert.Contains("weak", first);
        Assert.Contains("0x200A", first);
        Assert.Contains("RSSI -85 dBm", first);
        Assert.Contains("headset 80%", first);

        h.Connection.Disconnect();
        h.Connection.Connect(Max); // the strong broadcast is still recent

        var used = h.Logs.Where(line => line.Contains("first broadcast used")).ToList();
        Assert.Equal(2, used.Count);
        Assert.Contains("strong", used[1]);
        Assert.Contains("wear Worn", used[1]);
    }

    [Fact]
    public async Task BatteryFallbackSources_AreLoggedOncePerConnection()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -85, MaxWorn80); // weak
        h.Advertise(1, -86, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(45)); // expired: held
        h.Connection.Connect(Max with { BatteryPercent = 55 }); // Windows
        h.Connection.Connect(Max with { BatteryPercent = 50 });

        Assert.Single(h.Logs, line => line.StartsWith("Battery: showing a weak broadcast", StringComparison.Ordinal));
        Assert.Single(h.Logs, line => line.StartsWith("Battery: showing the held broadcast reading", StringComparison.Ordinal));
        Assert.Single(h.Logs, line => line.StartsWith("Battery: showing Windows' reading", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoUsableBroadcast_LogsOneSummaryAfterTheDelay()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max); // the name pins the AirPods Max family

        h.Advertisements.Raise(new AppleAdvertisement(9, -40, Hex.Bytes("10 05 01 18 1A 2B 3C"), h.Time.GetUtcNow()));
        h.Advertise(1, -50, Pro2InEar);  // another family
        h.Advertise(2, -105, MaxWorn80); // below the floor
        h.Advertise(2, -101, MaxWorn80);

        h.Time.Advance(DeviceManager.NoMatchLogDelay - OneSecond);
        Assert.DoesNotContain(h.Logs, line => line.Contains("no usable broadcast"));

        h.Time.Advance(DeviceManager.RefreshInterval);

        var summary = Assert.Single(h.Logs, line => line.Contains("no usable broadcast"));
        Assert.Contains("name family Max", summary);
        Assert.Contains("4 Apple advertisements, 3 proximity messages", summary);
        Assert.Contains("AirPodsPro2 (0x2014): count 1", summary);
        Assert.Contains("other model", summary);
        Assert.Contains("AirPodsMax (0x200A): count 2, RSSI -105", summary);
        Assert.Contains("-101 dBm, below floor", summary);

        h.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(h.Logs, line => line.Contains("no usable broadcast")); // once per connection
    }

    [Fact]
    public async Task NoMatchSummary_ExplainsAnUnpinnedModel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed);

        h.Advertise(1, -85, MaxWorn80);
        h.Time.Advance(DeviceManager.NoMatchLogDelay + DeviceManager.RefreshInterval);

        var summary = Assert.Single(h.Logs, line => line.Contains("no usable broadcast"));
        Assert.Contains("below threshold with model not pinned", summary);
    }

    [Fact]
    public async Task NoMatchSummary_StartsOverWithEachConnection()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, Pro2InEar); // another family

        h.Connection.Disconnect();
        h.Connection.Connect(Max);
        h.Time.Advance(DeviceManager.NoMatchLogDelay + DeviceManager.RefreshInterval);

        var summary = Assert.Single(h.Logs, line => line.Contains("no usable broadcast"));
        Assert.Contains("0 Apple advertisements, 0 proximity messages", summary);
        Assert.DoesNotContain("0x2014", summary);
    }

    [Fact]
    public async Task NoMatchSummary_KeepsAtMostMaxStatsModelIdsApart()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        var count = DeviceManager.MaxStatsModelIds + 4;
        for (var i = 0; i < count; i++)
            h.Advertise((ulong)i, -50, $"07 19 01 {0x30 + i:X2} 30 22 F8 0F 05 02 00"); // unknown model ids 0x3030…

        h.Time.Advance(DeviceManager.NoMatchLogDelay + DeviceManager.RefreshInterval);

        var summary = Assert.Single(h.Logs, line => line.Contains("no usable broadcast"));
        Assert.Contains($"{count} proximity messages", summary);
        Assert.Contains("; 4 messages of further model ids", summary);
        Assert.Equal(
            DeviceManager.MaxStatsModelIds,
            summary.Split("; ").Count(part => part.StartsWith("Unknown (0x", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task UsedBroadcast_SuppressesTheNoMatchSummary()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -90, MaxWorn80); // a weak broadcast counts as used

        h.Time.Advance(TimeSpan.FromMinutes(2));

        Assert.DoesNotContain(h.Logs, line => line.Contains("no usable broadcast"));
    }
}
