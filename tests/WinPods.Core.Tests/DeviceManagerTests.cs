using WinPods.Core.Aap;
using WinPods.Core.Abstractions;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

public partial class DeviceManagerTests
{
    private const ulong MaxAddress = 0x0011_2233_4455;
    private static readonly ConnectedDevice Max = new(@"BTHENUM\max", "Simon’s AirPods Max", MaxAddress);
    private static readonly ConnectedDevice Renamed = new(@"BTHENUM\renamed", "Studio Headphones", 0x00AA_BBCC_DDEE);

    // Unencrypted headers (offsets 0–10), see ProximityPairingParserTests.
    private const string MaxWorn80 = "07 19 01 0A 20 22 F8 0F 05 02 00";
    private const string MaxNotWorn60 = "07 19 01 0A 20 20 F6 0F 05 02 00";
    private const string MaxWorn90 = "07 19 01 0A 20 22 F9 0F 05 02 00";
    private const string MaxUsbCWorn70 = "07 19 01 1F 20 22 F7 0F 05 02 00";
    private const string Pro2InEar = "07 19 01 14 20 2B 99 08 0C 00 00";
    private const string AirPods3InEar = "07 19 01 13 20 2B 88 08 01 00 00";

    [Fact]
    public async Task Start_StartsSourcesAndStaysDisconnected()
    {
        using var h = new Harness(aapAvailable: false);

        await h.Manager.StartAsync();

        Assert.True(h.Connection.Started);
        Assert.True(h.Advertisements.Started);
        Assert.True(h.Microphone.Started);
        var state = h.Manager.State;
        Assert.False(state.IsConnected);
        Assert.Equal(BatteryStatus.Unknown, state.Battery);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal(Harness.DriverMissing, state.NoiseControlUnavailableReason);
    }

    [Fact]
    public async Task ConnectedDevice_WithMatchingBroadcast_PublishesBatteryWearAndModel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);

        var state = h.Manager.State;
        Assert.True(state.IsConnected);
        Assert.Equal(Max.Name, state.Name);
        Assert.Equal(AirPodsModel.AirPodsMax, state.Model);
        Assert.Equal(new BatteryLevel(80, false), state.Battery.Headset);
        Assert.Equal(WearState.Worn, state.Wear);
        Assert.Equal(h.Time.GetUtcNow(), state.LastAdvertisement);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task Broadcasts_AreIgnoredWhileDisconnected()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        var events = h.EventCount;

        h.Advertise(1, -40, MaxWorn80);

        Assert.False(h.Manager.State.IsConnected);
        Assert.Equal(BatteryStatus.Unknown, h.Manager.State.Battery);
        Assert.Equal(events, h.EventCount);
    }

    [Fact]
    public async Task Broadcast_BelowRssiThreshold_GivesOnlyBatteryUntilThresholdChanges()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -80, MaxWorn80); // default threshold is -75: a weak broadcast, the name pins the family

        var state = h.Manager.State;
        Assert.Equal(new BatteryLevel(80, false), state.Battery.Headset);
        Assert.Equal(WearState.Unknown, state.Wear);
        Assert.Null(state.LastAdvertisement);

        h.Settings.Update(s => s.RssiThreshold = -85);

        state = h.Manager.State;
        Assert.Equal(new BatteryLevel(80, false), state.Battery.Headset);
        Assert.Equal(WearState.Worn, state.Wear);
        Assert.Equal(h.Time.GetUtcNow(), state.LastAdvertisement);
    }

    [Fact]
    public async Task StrongestMatchingBroadcast_Wins()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -70, MaxNotWorn60);
        h.Advertise(2, -55, MaxWorn90);
        h.Advertise(3, -65, MaxWorn80);

        Assert.Equal(90, h.Manager.State.Battery.Headset.Percent);
    }

    [Fact]
    public async Task DeviceNameHint_FiltersBroadcastsOfOtherFamilies()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Advertise(1, -40, Pro2InEar);   // stronger, but an AirPods Pro nearby
        h.Advertise(2, -70, MaxWorn80);

        Assert.Equal(AirPodsModel.AirPodsMax, h.Manager.State.Model);
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent);
    }

    [Fact]
    public async Task UninformativeName_AcceptsStrongestBroadcastOfAnyModel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed);

        h.Advertise(1, -40, Pro2InEar);
        h.Advertise(2, -70, MaxWorn80);

        var state = h.Manager.State;
        Assert.Equal(AirPodsModel.AirPodsPro2, state.Model);
        Assert.Equal(90, state.Battery.Left.Percent);
        Assert.Equal(90, state.Battery.Right.Percent);
        Assert.Equal(80, state.Battery.Case.Percent);
    }

    [Fact]
    public async Task StaleBroadcast_ExpiresButModelAndHeldBatteryAreKept()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed);
        h.Advertise(1, -50, MaxWorn80);

        h.Time.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent);

        h.Time.Advance(TimeSpan.FromSeconds(10)); // 35 s after the broadcast; refresh timer runs every 5 s

        var state = h.Manager.State;
        Assert.True(state.IsConnected);
        Assert.Equal(new BatteryStatus { Headset = new BatteryLevel(80, false) }, state.Battery); // held for 10 min
        Assert.Equal(WearState.Unknown, state.Wear);
        Assert.Null(state.LastAdvertisement);
        Assert.Equal(AirPodsModel.AirPodsMax, state.Model);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task IdenticalBroadcasts_DoNotRaiseStateChanged_UntilLastSeenResolutionPasses()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        var firstSeen = h.Manager.State.LastAdvertisement;
        var events = h.EventCount;

        h.Time.Advance(TimeSpan.FromSeconds(2));
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromSeconds(3));
        h.Advertise(1, -52, MaxWorn80);

        Assert.Equal(events, h.EventCount);
        Assert.Equal(firstSeen, h.Manager.State.LastAdvertisement);

        h.Time.Advance(TimeSpan.FromSeconds(6)); // 11 s after the first publication
        h.Advertise(1, -50, MaxWorn80);

        Assert.Equal(events + 1, h.EventCount);
        Assert.Equal(h.Time.GetUtcNow(), h.Manager.State.LastAdvertisement);
    }

    [Fact]
    public async Task ChangedBroadcast_RaisesStateChangedImmediately()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        var events = h.EventCount;

        h.Time.Advance(TimeSpan.FromSeconds(1));
        h.Advertise(1, -50, MaxNotWorn60);

        Assert.Equal(events + 1, h.EventCount);
        Assert.Equal(WearState.NotWorn, h.LastEvent!.Wear);
        Assert.Equal(60, h.LastEvent.Battery.Headset.Percent);
    }

    [Fact]
    public async Task Aap_OnConnect_SendsSetupAndDefaultNoiseControl()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.NoiseCancellation);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls);
        var sent = h.Aap.Sent;
        Assert.Equal(4, sent.Count);
        Assert.Equal(AapPackets.Handshake(), sent[0]);
        Assert.Equal(AapPackets.EnableExtendedFeatures(), sent[1]);
        Assert.Equal(AapPackets.RequestNotifications(), sent[2]);
        Assert.Equal(AapPackets.SetNoiseControl(NoiseControlMode.NoiseCancellation), sent[3]);

        var state = h.Manager.State;
        Assert.True(state.NoiseControlAvailable);
        Assert.Null(state.NoiseControlUnavailableReason);
        Assert.Equal(NoiseControlMode.NoiseCancellation, state.NoiseControl);
    }

    [Fact]
    public async Task Aap_DefaultNoiseControl_UnsupportedByModel_IsNotSent()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.Adaptive); // Max has no adaptive mode
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.Equal(3, h.Aap.Sent.Count);
        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Null(h.Manager.State.NoiseControl);
    }

    [Fact]
    public async Task Aap_DeviceAlreadyConnectedAtStart_ConnectsDuringStart()
    {
        using var h = new Harness();
        h.Connection.Current = Max;

        await h.Manager.StartAsync();

        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls);
        Assert.True(h.Manager.State.IsConnected);
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task Aap_WhileConnecting_ReportsReasonThenBecomesAvailable()
    {
        using var h = new Harness();
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.False(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(DeviceManager.ConnectingReason, h.Manager.State.NoiseControlUnavailableReason);
        Assert.Empty(h.Aap.Sent);

        connect.Open(true); // the session continues synchronously on this thread

        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Null(h.Manager.State.NoiseControlUnavailableReason);
        Assert.Equal(3, h.Aap.Sent.Count);
        Assert.Same(h.Manager.State, h.LastEvent);
    }

    [Fact]
    public async Task Aap_ConnectFailure_ReportsRetryPending()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.False(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
        Assert.Empty(h.Aap.Sent);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation));
    }

    [Fact]
    public async Task AapNotifications_WinOverBle()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);

        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 01 01 01 53 02 01")); // single battery, 83 %, discharging
        Assert.Equal(new BatteryLevel(83, false), h.Manager.State.Battery.Headset);

        h.Aap.Receive(Hex.Bytes("04 00 04 00 06 00 01 01")); // out of ear
        Assert.Equal(WearState.NotWorn, h.Manager.State.Wear);

        h.Aap.Receive(Hex.Bytes("04 00 04 00 09 00 0D 03 00 00 00")); // transparency
        Assert.Equal(NoiseControlMode.Transparency, h.Manager.State.NoiseControl);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        h.Advertise(1, -50, MaxWorn90); // BLE still says worn / 90 %

        var state = h.Manager.State;
        Assert.Equal(new BatteryLevel(83, false), state.Battery.Headset);
        Assert.Equal(WearState.NotWorn, state.Wear);
        Assert.Equal(NoiseControlMode.Transparency, state.NoiseControl);
    }

    [Fact]
    public async Task AapBattery_Type02_MapsToHeadsetForSingleBatteryModels()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 01 02 01 2A 01 01")); // type 02, 42 %, charging

        Assert.Equal(new BatteryLevel(42, true), h.Manager.State.Battery.Headset);
        Assert.Equal(BatteryLevel.Unknown, h.Manager.State.Battery.Right);
    }

    [Fact]
    public async Task AapBattery_ThreeComponents_MapToLeftRightCase()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed);
        h.Advertise(1, -50, Pro2InEar);

        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 03 02 01 64 02 01 04 01 63 01 01 08 01 11 04 01"));

        var battery = h.Manager.State.Battery;
        Assert.Equal(new BatteryLevel(100, false), battery.Right);
        Assert.Equal(new BatteryLevel(99, true), battery.Left);
        Assert.Equal(new BatteryLevel(80, false), battery.Case); // AAP says disconnected → BLE value stays
    }

    [Fact]
    public async Task AapConnectionLost_FallsBackToBle()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 01 01 01 53 02 01"));
        h.Aap.Receive(Hex.Bytes("04 00 04 00 09 00 0D 02 00 00 00"));

        h.Aap.Drop();

        var state = h.Manager.State;
        Assert.Equal(80, state.Battery.Headset.Percent);
        Assert.Null(state.NoiseControl);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal(DeviceManager.RetryPendingReason, state.NoiseControlUnavailableReason);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency));
    }

    [Fact]
    public async Task AapTransportReconnectingOnItsOwn_RunsSetupAgain()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Aap.Drop();
        h.Aap.ClearSent();

        h.Aap.Reconnect();

        // The setup runs off the transport's callback thread: queued, not run inline.
        Assert.Empty(h.Aap.Sent);
        Assert.Equal(DeviceManager.ConnectingReason, h.Manager.State.NoiseControlUnavailableReason);

        Assert.Equal(1, h.Background.RunPending());

        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls); // no second ConnectAsync
        Assert.Equal(3, h.Aap.Sent.Count);
    }

    [Fact]
    public async Task TransportUnavailable_ReportsReasonAndNeverConnects()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        var state = h.Manager.State;
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal(Harness.DriverMissing, state.NoiseControlUnavailableReason);
        Assert.Empty(h.Aap.ConnectCalls);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation));
        Assert.Empty(h.Aap.Sent);
    }

    [Fact]
    public async Task ModelWithoutNoiseControl_IsUnavailable()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed);

        h.Advertise(1, -50, AirPods3InEar);

        var state = h.Manager.State;
        Assert.Equal(AirPodsModel.AirPods3, state.Model);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal("AirPods 3 does not support noise control.", state.NoiseControlUnavailableReason);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation));
    }

    [Fact]
    public async Task ModelHint_FiltersBroadcastsByExactModel()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed with { ModelHint = AirPodsModel.AirPodsMax });

        h.Advertise(1, -40, Pro2InEar);      // stronger, but another model
        h.Advertise(2, -45, MaxUsbCWorn70);  // same family, different model
        h.Advertise(3, -70, MaxWorn80);

        var state = h.Manager.State;
        Assert.Equal(AirPodsModel.AirPodsMax, state.Model);
        Assert.Equal(new BatteryLevel(80, false), state.Battery.Headset);
        Assert.Equal(WearState.Worn, state.Wear);
    }

    [Fact]
    public async Task ModelHint_WinsOverNameAndBroadcasts()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        // Named like an AirPods Pro, but the PnP product id says AirPods 3.
        h.Connection.Connect(new ConnectedDevice(@"BTHENUM\a3", "AirPods Pro", 0x0012_3456_789A, ModelHint: AirPodsModel.AirPods3));

        h.Advertise(1, -40, Pro2InEar);
        h.Advertise(2, -60, AirPods3InEar);

        var state = h.Manager.State;
        Assert.Equal(AirPodsModel.AirPods3, state.Model);
        Assert.Equal(80, state.Battery.Left.Percent); // from the AirPods 3 broadcast, not the stronger Pro 2 one
        Assert.False(state.NoiseControlAvailable);
    }

    [Fact]
    public async Task ModelHint_GivesModelWithoutAnyBroadcast()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();

        h.Connection.Connect(Renamed with { ModelHint = AirPodsModel.AirPods4 });

        var state = h.Manager.State;
        Assert.Equal(AirPodsModel.AirPods4, state.Model);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal("AirPods 4 does not support noise control.", state.NoiseControlUnavailableReason);
    }

    [Fact]
    public async Task UndefinedModelHint_IsIgnored()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max with { ModelHint = (AirPodsModel)99 });

        h.Advertise(1, -50, MaxWorn80);

        Assert.Equal(AirPodsModel.AirPodsMax, h.Manager.State.Model);
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent);
    }

    [Fact]
    public async Task WindowsBattery_IsHeadsetFallbackForSingleBatteryModels()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max with { BatteryPercent = 55 });

        var state = h.Manager.State;
        Assert.Equal(new BatteryLevel(55, false), state.Battery.Headset);
        Assert.Null(state.LastAdvertisement);
        Assert.Same(state, h.LastEvent);

        h.Advertise(1, -50, MaxWorn80); // a matching broadcast wins
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent);

        h.Time.Advance(TimeSpan.FromSeconds(35)); // broadcast expired
        Assert.Equal(new BatteryLevel(55, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task WindowsBattery_UpdatesForSameDevice()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max with { BatteryPercent = 55 });
        var events = h.EventCount;

        h.Connection.Connect(Max with { BatteryPercent = 50 });

        Assert.Equal(50, h.Manager.State.Battery.Headset.Percent);
        Assert.Equal(events + 1, h.EventCount);
        Assert.Single(h.Aap.ConnectCalls); // not treated as a new connection
        Assert.Equal(0, h.Aap.DisconnectCalls);
    }

    [Fact]
    public async Task ContainerId_IsPublishedNormalizedAndClearedOnDisconnect()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max with { ContainerId = "{3F2504E0-4F89-11D3-9A0C-0305E82C3301}" });

        var state = h.Manager.State;
        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", state.ContainerId);
        Assert.Same(state, h.LastEvent);

        h.Connection.Disconnect();

        state = h.Manager.State;
        Assert.False(state.IsConnected);
        Assert.Null(state.ContainerId);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task ContainerId_IsNullWhenUnknown()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.True(h.Manager.State.IsConnected);
        Assert.Null(h.Manager.State.ContainerId);
    }

    [Fact]
    public async Task ContainerId_UpdatesForSameDevice()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        var events = h.EventCount;

        h.Connection.Connect(Max with { ContainerId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301" });

        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", h.Manager.State.ContainerId);
        Assert.Equal(events + 1, h.EventCount);
        Assert.Single(h.Aap.ConnectCalls); // not treated as a new connection
        Assert.Equal(0, h.Aap.DisconnectCalls);
    }

    [Fact]
    public async Task WindowsBattery_UsesModelHintForRenamedMax()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Renamed with { BatteryPercent = 40, ModelHint = AirPodsModel.AirPodsMaxUsbC });

        Assert.Equal(AirPodsModel.AirPodsMaxUsbC, h.Manager.State.Model);
        Assert.Equal(40, h.Manager.State.Battery.Headset.Percent);
    }

    [Theory]
    [InlineData(AirPodsModel.AirPodsPro2)] // buds: one value cannot be attributed to left or right
    [InlineData(AirPodsModel.Unknown)]     // unknown model: may be buds
    public async Task WindowsBattery_LeavesBudsUnknown(AirPodsModel hint)
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Renamed with { BatteryPercent = 70, ModelHint = hint });

        Assert.Equal(BatteryStatus.Unknown, h.Manager.State.Battery);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task WindowsBattery_OutOfRange_IsIgnored(int percent)
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max with { BatteryPercent = percent });

        Assert.Equal(BatteryLevel.Unknown, h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task AapBattery_WinsOverWindowsBattery()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max with { BatteryPercent = 55 });

        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 01 01 01 53 02 01")); // single battery, 83 %

        Assert.Equal(new BatteryLevel(83, false), h.Manager.State.Battery.Headset);

        h.Aap.Drop();
        Assert.Equal(new BatteryLevel(55, false), h.Manager.State.Battery.Headset);
    }

    [Fact]
    public async Task SetNoiseControlAsync_SendsPacketAndUpdatesState()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Aap.ClearSent();

        Assert.True(await h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency));

        Assert.Equal(AapPackets.SetNoiseControl(NoiseControlMode.Transparency), Assert.Single(h.Aap.Sent));
        Assert.Equal(NoiseControlMode.Transparency, h.Manager.State.NoiseControl);
        Assert.Equal(NoiseControlMode.Transparency, h.LastEvent!.NoiseControl);
    }

    [Theory]
    [InlineData(NoiseControlMode.Adaptive)] // not supported by AirPods Max
    [InlineData((NoiseControlMode)0x09)]   // undefined
    public async Task SetNoiseControlAsync_RejectsUnsupportedModes(NoiseControlMode mode)
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Aap.ClearSent();

        Assert.False(await h.Manager.SetNoiseControlAsync(mode));
        Assert.Empty(h.Aap.Sent);
    }

    [Fact]
    public async Task Disconnect_ResetsStateAndClosesAap()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Aap.Receive(Hex.Bytes("04 00 04 00 04 00 01 01 01 53 02 01"));

        h.Connection.Disconnect();

        var state = h.Manager.State;
        Assert.False(state.IsConnected);
        Assert.Null(state.Name);
        Assert.Equal(AirPodsModel.Unknown, state.Model);
        Assert.Equal(BatteryStatus.Unknown, state.Battery);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal(1, h.Aap.DisconnectCalls);
        Assert.False(h.Aap.IsConnected);

        // Reconnecting starts from fresh AAP data; the BLE broadcast is still recent.
        h.Connection.Connect(Max);
        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent);
        Assert.Equal(2, h.Aap.ConnectCalls.Count);
    }

    [Fact]
    public async Task SameDeviceRenamed_UpdatesNameWithoutReconnecting()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Connection.Connect(Max with { Name = "Kitchen Max" });

        Assert.Equal("Kitchen Max", h.Manager.State.Name);
        Assert.Single(h.Aap.ConnectCalls);
        Assert.Equal(0, h.Aap.DisconnectCalls);
    }

    [Fact]
    public async Task MicrophoneUsage_IsMergedAndDeduplicated()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        var events = h.EventCount;

        h.Microphone.Raise(new MicrophoneUsage(true, new[] { "Teams" }, true));

        Assert.True(h.Manager.State.Microphone.InUse);
        Assert.Equal(new[] { "Teams" }, h.Manager.State.Microphone.Applications);
        Assert.Equal(events + 1, h.EventCount);

        h.Microphone.Raise(new MicrophoneUsage(true, new List<string> { "Teams" }, true)); // same content, new instance

        Assert.Equal(events + 1, h.EventCount);
    }

    [Fact]
    public async Task ThrowingSubscriber_DoesNotBreakUpdates()
    {
        using var h = new Harness(aapAvailable: false);
        h.Manager.StateChanged += (_, _) => throw new InvalidOperationException("subscriber bug");
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);

        Assert.Equal(80, h.Manager.State.Battery.Headset.Percent);
    }

    [Fact]
    public async Task ReentrantSubscriber_SeesEventsInOrder()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        var observed = new List<NoiseControlMode?>();
        Task<bool>? request = null;
        h.Manager.StateChanged += (_, s) =>
        {
            lock (observed)
                observed.Add(s.NoiseControl);
            if (s.NoiseControlAvailable && request is null)
            {
                // Re-enters the manager from inside a StateChanged handler.
                request = h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation);
            }
        };

        h.Connection.Connect(Max);

        // The request waits for the AAP session that raised the event. Its completion is the explicit signal that it
        // ran: the new mode is published before SetNoiseControlAsync returns.
        Assert.NotNull(request);
        Assert.True(await request);
        lock (observed)
        {
            // Snapshots arrive in order: the mode is unknown until the command is sent, then stays set.
            var firstSet = observed.IndexOf(NoiseControlMode.NoiseCancellation);
            Assert.All(observed.Take(firstSet), mode => Assert.Null(mode));
            Assert.All(observed.Skip(firstSet), mode => Assert.Equal(NoiseControlMode.NoiseCancellation, mode));
        }
        Assert.Same(h.Manager.State, h.LastEvent);
    }

    [Fact]
    public async Task ConcurrentUpdates_AreSerialized()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Renamed);

        Parallel.For(0, 2_000, i =>
        {
            h.Advertise((ulong)(i % 8), (short)(-40 - (i % 8)), i % 2 == 0 ? MaxWorn80 : MaxNotWorn60);
            if (i % 50 == 0)
                h.Microphone.Raise(new MicrophoneUsage(i % 100 == 0, Array.Empty<string>(), false));
            _ = h.Manager.State;
        });

        var state = h.Manager.State;
        Assert.True(state.Battery.Headset.Percent is 80 or 60);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task Dispose_UnsubscribesAndStopsTimer()
    {
        var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        Assert.Equal(1, h.Time.ActiveTimers);

        h.Manager.Dispose();
        var events = h.EventCount;
        h.Connection.Connect(Max);
        h.Advertise(1, -50, MaxWorn80);
        h.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(h.Manager.State.IsConnected);
        Assert.Equal(events, h.EventCount);
        Assert.Equal(0, h.Connection.Subscribers);
        Assert.Equal(0, h.Advertisements.Subscribers);
        Assert.True(h.Advertisements.Stopped);
        Assert.Equal(0, h.Time.ActiveTimers);
    }

    private sealed class Harness : IDisposable
    {
        public const string DriverMissing = "Noise control requires the WinPods driver.";

        private readonly object _eventsGate = new();
        private readonly List<DeviceState> _events = new();
        private readonly List<string> _logs = new();

        public Harness(bool aapAvailable = true)
        {
            SetTransportAvailable(aapAvailable);
            Manager = new DeviceManager(Connection, Advertisements, Aap, Microphone, Settings, Time, Background);
            Manager.StateChanged += (_, state) =>
            {
                lock (_eventsGate)
                    _events.Add(state);
            };
            Manager.LogSink = line =>
            {
                lock (_eventsGate)
                    _logs.Add(line);
            };
        }

        public FakeConnectionMonitor Connection { get; } = new();
        public FakeAdvertisementSource Advertisements { get; } = new();
        public FakeAapTransport Aap { get; } = new();
        public FakeMicrophoneMonitor Microphone { get; } = new();
        public FakeSettingsService Settings { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public ManualTaskScheduler Background { get; } = new();
        public DeviceManager Manager { get; }

        public int EventCount
        {
            get
            {
                lock (_eventsGate)
                    return _events.Count;
            }
        }

        public DeviceState? LastEvent
        {
            get
            {
                lock (_eventsGate)
                    return _events.Count == 0 ? null : _events[^1];
            }
        }

        /// <summary>The snapshots raised so far, oldest first.</summary>
        public IReadOnlyList<DeviceState> Events
        {
            get
            {
                lock (_eventsGate)
                    return _events.ToList();
            }
        }

        /// <summary>The lines the manager logged through its queue (<see cref="DeviceManager.LogSink"/>), oldest first.</summary>
        public IReadOnlyList<string> Logs
        {
            get
            {
                lock (_eventsGate)
                    return _logs.ToList();
            }
        }

        /// <summary>
        /// What the transport reports (unavailable: the driver is missing); the manager re-reads it on its refresh timer
        /// and on device events.
        /// </summary>
        public void SetTransportAvailable(bool available)
        {
            if (available)
            {
                Aap.IsAvailable = true;
                Aap.UnavailableReason = null;
                Aap.UnavailableKind = AapUnavailableKind.None;
            }
            else
            {
                SetTransportUnavailable(AapUnavailableKind.DriverNotInstalled, DriverMissing);
            }
        }

        /// <summary>Makes the transport report itself unavailable with the given kind and reason.</summary>
        public void SetTransportUnavailable(AapUnavailableKind kind, string? reason)
        {
            Aap.IsAvailable = false;
            Aap.UnavailableReason = reason;
            Aap.UnavailableKind = kind;
        }

        public void Advertise(ulong address, short rssi, string header) =>
            Advertisements.Raise(new AppleAdvertisement(
                address, rssi, ProximityPairingParserTests.Message(header), Time.GetUtcNow()));

        public void Dispose() => Manager.Dispose();
    }
}
