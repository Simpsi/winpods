using WinPods.Core.Aap;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

/// <summary>
/// AAP session lifecycle (issue #50): late transport availability, retry with backoff, noise control without a session
/// or with failing sends. Time is driven by <see cref="FakeTimeProvider"/>, transport operations by
/// <see cref="TestGate"/>s and <see cref="FakeAapTransport.SendHook"/>; nothing waits on real time.
/// </summary>
public partial class DeviceManagerTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task LateTransport_DeviceAlreadyConnected_StartsSessionOnNextRefresh()
    {
        using var h = new Harness(aapAvailable: false);
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.NoiseCancellation);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);

        h.SetTransportAvailable(true); // the driver interface appears while the AirPods stay connected
        h.Time.Advance(DeviceManager.RefreshInterval - OneSecond);

        Assert.Empty(h.Aap.ConnectCalls); // not re-read yet
        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);

        h.Time.Advance(OneSecond);

        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls);
        Assert.Equal(SetupThen(NoiseControlMode.NoiseCancellation), Hexes(h.Aap.Sent));
        var state = h.Manager.State;
        Assert.True(state.NoiseControlAvailable);
        Assert.Null(state.NoiseControlUnavailableReason);
        Assert.Equal(NoiseControlMode.NoiseCancellation, state.NoiseControl);
        Assert.Same(state, h.LastEvent);
    }

    [Fact]
    public async Task LateTransport_ConnectingWhenRefreshed_ReportsConnectingThenReady()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);

        Assert.Single(h.Aap.ConnectCalls);
        Assert.False(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(DeviceManager.ConnectingReason, h.Manager.State.NoiseControlUnavailableReason);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency)); // no session yet

        connect.Open(true);

        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(SetupThen(), Hexes(h.Aap.Sent));
    }

    [Fact]
    public async Task LateTransport_WithoutDevice_ConnectsOnlyWhenDeviceConnects()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);

        Assert.Empty(h.Aap.ConnectCalls);
        Assert.False(h.Manager.State.IsConnected);
        Assert.Null(h.Manager.State.NoiseControlUnavailableReason);

        h.Connection.Connect(Max);

        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls);
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task LateTransport_SameDeviceUpdate_StartsSessionWithoutWaitingForRefresh()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max with { BatteryPercent = 55 });

        h.SetTransportAvailable(true);
        h.Connection.Connect(Max with { BatteryPercent = 50 }); // same device, new Windows battery reading

        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls);
        Assert.Equal(0, h.Aap.DisconnectCalls);
        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(50, h.Manager.State.Battery.Headset.Percent);
    }

    [Fact]
    public async Task TransportFlapping_WhileSessionIsStarting_DoesNotStartAnother()
    {
        using var h = new Harness();
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        Assert.Single(h.Aap.ConnectCalls);

        h.SetTransportAvailable(false);
        h.Time.Advance(DeviceManager.RefreshInterval);
        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval); // false → true while the first connect is still pending

        Assert.Single(h.Aap.ConnectCalls);
        Assert.Equal(DeviceManager.ConnectingReason, h.Manager.State.NoiseControlUnavailableReason);

        connect.Open(true);

        Assert.Single(h.Aap.ConnectCalls);
        Assert.Equal(SetupThen(), Hexes(h.Aap.Sent));
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task TransportFlapping_WhileSessionIsReady_DoesNotReconnect()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.SetTransportAvailable(false);
        h.Time.Advance(DeviceManager.RefreshInterval);

        Assert.False(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);

        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Single(h.Aap.ConnectCalls);
        Assert.Equal(SetupThen(), Hexes(h.Aap.Sent));
    }

    // ── Retry with backoff ───────────────────────────────────────────────────

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 32)]
    [InlineData(6, 60)]
    [InlineData(7, 60)]
    [InlineData(int.MaxValue, 60)]
    public void RetryDelay_DoublesFrom2SecondsAndIsCappedAt60(int failures, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), DeviceManager.RetryDelay(failures));
    }

    [Fact]
    public async Task ConnectFailure_IsRetriedWithBackoffCappedAt60Seconds()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.Single(h.Aap.ConnectCalls);
        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
        foreach (var seconds in new[] { 2, 4, 8, 16, 32, 60, 60, 60 })
            AssertNextAttemptAfter(h, TimeSpan.FromSeconds(seconds));

        Assert.Equal(9, h.Aap.ConnectCalls.Count);
        Assert.All(h.Aap.ConnectCalls, address => Assert.Equal(MaxAddress, address));
        Assert.Empty(h.Aap.Sent);
        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
        Assert.Equal(2, h.Time.ActiveTimers); // the refresh timer and exactly one armed retry
    }

    [Fact]
    public async Task ConnectFailure_ThenSuccess_BecomesReadyAndRestartsBackoff()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4));

        h.Aap.ConnectResult = true; // e.g. the ACL link is up now (Win32 1167 before)
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(8));

        Assert.Equal(4, h.Aap.ConnectCalls.Count);
        Assert.Equal(SetupThen(), Hexes(h.Aap.Sent));
        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Null(h.Manager.State.NoiseControlUnavailableReason);
        Assert.Equal(1, h.Time.ActiveTimers); // no retry armed

        // Success reset the backoff: a dropped channel is retried after 2 s, not 16 s.
        h.Aap.Drop();
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task ChannelDrop_WhileDeviceConnected_ReconnectsAfterBackoff()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Aap.Receive(Hex.Bytes("04 00 04 00 09 00 0D 03 00 00 00")); // transparency
        h.Aap.ClearSent();

        h.Aap.Drop(); // the driver closed the channel; the AirPods stay connected

        var state = h.Manager.State;
        Assert.True(state.IsConnected);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal(DeviceManager.RetryPendingReason, state.NoiseControlUnavailableReason);
        Assert.Null(state.NoiseControl);
        Assert.Same(state, h.LastEvent);

        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));

        Assert.Equal(new[] { MaxAddress, MaxAddress }, h.Aap.ConnectCalls);
        Assert.Equal(SetupThen(), Hexes(h.Aap.Sent));
        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(0, h.Aap.DisconnectCalls);
    }

    [Fact]
    public async Task ChannelDrop_ReconnectFailing_BacksOff()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Aap.ConnectResult = false;

        h.Aap.Drop();

        foreach (var seconds in new[] { 2, 4, 8, 16 })
            AssertNextAttemptAfter(h, TimeSpan.FromSeconds(seconds));
        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
    }

    [Fact]
    public async Task ChannelDrop_WithTransportGone_WaitsForTransportInsteadOfRetrying()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.SetTransportAvailable(false);
        h.Aap.Drop(); // e.g. the driver was removed

        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);
        Assert.Equal(1, h.Time.ActiveTimers);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(h.Aap.ConnectCalls);

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);

        Assert.Equal(2, h.Aap.ConnectCalls.Count);
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task TransportGone_WhenRetryIsDue_SkipsTheAttempt()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.SetTransportAvailable(false);
        h.Time.Advance(DeviceManager.RetryInitialDelay); // the retry re-reads the transport before connecting

        Assert.Single(h.Aap.ConnectCalls);
        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);
        Assert.Equal(1, h.Time.ActiveTimers);
    }

    [Fact]
    public async Task TransportGone_WhileRetryIsPending_CancelsItUntilTransportReturns()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);                         // t = 0: fails, retry at 2 s
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2)); // fails, retry at 6 s
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4)); // fails, retry at 14 s

        h.SetTransportAvailable(false);
        h.Time.Advance(TimeSpan.FromSeconds(4));           // t = 10: refresh sees no transport

        Assert.Equal(Harness.DriverMissing, h.Manager.State.NoiseControlUnavailableReason);
        Assert.Equal(1, h.Time.ActiveTimers);
        h.Time.Advance(TimeSpan.FromSeconds(10));          // t = 20: no attempt at 14 s
        Assert.Equal(3, h.Aap.ConnectCalls.Count);

        h.Aap.ConnectResult = true;
        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);     // t = 25: the refresh starts a session right away

        Assert.Equal(4, h.Aap.ConnectCalls.Count);
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task Disconnect_CancelsPendingRetryAndRestartsBackoff()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4)); // next retry would be after 8 s

        h.Connection.Disconnect();

        Assert.Equal(1, h.Time.ActiveTimers);
        Assert.False(h.Manager.State.IsConnected);
        Assert.Null(h.Manager.State.NoiseControlUnavailableReason);
        h.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(3, h.Aap.ConnectCalls.Count);

        h.Connection.Connect(Max); // connects at once, then fails: backoff starts over at 2 s

        Assert.Equal(4, h.Aap.ConnectCalls.Count);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DeviceChange_CancelsPendingRetryAndRestartsBackoff()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4)); // next retry for Max would be after 8 s

        h.Connection.Connect(Renamed);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4));

        var renamed = Renamed.BluetoothAddress;
        Assert.Equal(new[] { MaxAddress, MaxAddress, MaxAddress, renamed, renamed, renamed }, h.Aap.ConnectCalls);
        Assert.Equal(2, h.Time.ActiveTimers);
    }

    [Fact]
    public async Task DeviceChange_OwnDisconnectOfPreviousChannel_DoesNotArmRetry()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.Connection.Connect(Renamed); // closes Max's channel (ConnectionChanged(false)), then connects Renamed

        Assert.Equal(1, h.Aap.DisconnectCalls);
        Assert.Equal(new[] { MaxAddress, Renamed.BluetoothAddress }, h.Aap.ConnectCalls);
        Assert.True(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(1, h.Time.ActiveTimers);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, h.Aap.ConnectCalls.Count);
    }

    [Fact]
    public async Task Dispose_CancelsPendingRetry()
    {
        var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        Assert.Equal(2, h.Time.ActiveTimers);

        h.Manager.Dispose();

        Assert.Equal(0, h.Time.ActiveTimers);
        h.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(h.Aap.ConnectCalls);
    }

    [Fact]
    public async Task RetryAttemptInFlight_IsNeverDuplicated()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;

        h.Time.Advance(DeviceManager.RetryInitialDelay); // the retry's connect hangs

        Assert.Equal(2, h.Aap.ConnectCalls.Count);
        Assert.Equal(DeviceManager.ConnectingReason, h.Manager.State.NoiseControlUnavailableReason);
        h.Time.Advance(TimeSpan.FromMinutes(2)); // refreshes and would-be retries while it hangs
        Assert.Equal(2, h.Aap.ConnectCalls.Count);
        Assert.Equal(1, h.Time.ActiveTimers);

        h.Aap.ConnectGate = null;
        h.Aap.ConnectResult = true;
        connect.Open(false); // the hanging attempt fails: the next one follows the backoff

        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4));
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task ChannelDropDuringSetup_IsRetried()
    {
        using var h = new Harness();
        var lastSetupPacket = new TestGate();
        h.Aap.SendHook = packet => IsPacket(packet, AapPackets.RequestNotifications()) ? lastSetupPacket.Task : null;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        Assert.Equal(DeviceManager.ConnectingReason, h.Manager.State.NoiseControlUnavailableReason);

        h.Aap.Drop();           // the channel closes while the last setup packet is in flight...
        h.Aap.SendHook = null;
        lastSetupPacket.Open(); // ...and that send still reports success

        Assert.False(h.Manager.State.NoiseControlAvailable);
        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);

        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));

        Assert.Equal(SetupThen().Concat(SetupThen()), Hexes(h.Aap.Sent));
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task SetupSendFailure_IsRetriedOnTheOpenChannel()
    {
        using var h = new Harness();
        h.Aap.SendHook = packet => IsPacket(packet, AapPackets.EnableExtendedFeatures())
            ? Task.FromException(new IOException("The driver rejected the packet."))
            : null;
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
        Assert.True(h.Aap.IsConnected);

        h.Aap.SendHook = null;
        h.Time.Advance(DeviceManager.RetryInitialDelay);

        Assert.Single(h.Aap.ConnectCalls); // the channel stayed open: only the setup is sent again
        Assert.Equal(SetupThen().Take(2).Concat(SetupThen()), Hexes(h.Aap.Sent));
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    // ── Noise control ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(typeof(IOException))]               // the driver rejected the packet
    [InlineData(typeof(InvalidOperationException))] // no channel open
    public async Task SetNoiseControlAsync_SendThrows_ReturnsFalseAndKeepsPreviousMode(Type exceptionType)
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        Assert.True(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation));
        var events = h.EventCount;
        var error = (Exception)Activator.CreateInstance(exceptionType, "send failed")!;
        h.Aap.SendHook = _ => Task.FromException(error);

        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency));

        var state = h.Manager.State;
        Assert.Equal(NoiseControlMode.NoiseCancellation, state.NoiseControl);
        Assert.True(state.NoiseControlAvailable);
        Assert.Equal(events, h.EventCount);
        Assert.Equal(AapPackets.SetNoiseControl(NoiseControlMode.Transparency), h.Aap.Sent.Last()); // it was attempted
    }

    [Fact]
    public async Task SetNoiseControlAsync_StateChangesOnlyAfterTheSendSucceeds()
    {
        using var h = new Harness();
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Aap.Receive(Hex.Bytes("04 00 04 00 09 00 0D 02 00 00 00")); // noise cancellation
        var send = new TestGate();
        h.Aap.SendHook = _ => send.Task;

        var request = h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency);

        Assert.False(request.IsCompleted);
        Assert.Equal(NoiseControlMode.NoiseCancellation, h.Manager.State.NoiseControl); // no optimistic update yet

        send.Fail(new IOException("The driver rejected the packet."));

        Assert.True(request.IsCompleted); // completed inline by Fail
        Assert.False(await request);
        Assert.Equal(NoiseControlMode.NoiseCancellation, h.Manager.State.NoiseControl);

        var retry = new TestGate();
        h.Aap.SendHook = _ => retry.Task;
        request = h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency);
        Assert.Equal(NoiseControlMode.NoiseCancellation, h.Manager.State.NoiseControl);

        retry.Open();

        Assert.True(await request);
        Assert.Equal(NoiseControlMode.Transparency, h.Manager.State.NoiseControl);
        Assert.Same(h.Manager.State, h.LastEvent);
    }

    [Fact]
    public async Task SetNoiseControlAsync_WithoutSession_ReturnsFalseAndSendsNothing()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();

        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation)); // no device

        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        h.Connection.Connect(Max);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation)); // connecting

        h.Aap.ConnectGate = null;
        connect.Open(false);
        Assert.Equal(DeviceManager.RetryPendingReason, h.Manager.State.NoiseControlUnavailableReason);
        Assert.False(await h.Manager.SetNoiseControlAsync(NoiseControlMode.NoiseCancellation)); // retry pending

        Assert.Empty(h.Aap.Sent);
        Assert.Null(h.Manager.State.NoiseControl);
    }

    [Fact]
    public async Task DefaultNoiseControl_IsAppliedOnlyAfterSetupSucceeds()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.Transparency);
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));

        Assert.Empty(h.Aap.Sent);
        Assert.Null(h.Manager.State.NoiseControl);

        h.Aap.ConnectResult = true;
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4));

        Assert.Equal(SetupThen(NoiseControlMode.Transparency), Hexes(h.Aap.Sent));
        Assert.Equal(NoiseControlMode.Transparency, h.Manager.State.NoiseControl);
    }

    [Fact]
    public async Task DefaultNoiseControl_IsNotReappliedWhenTheChannelIsReestablished()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.NoiseCancellation);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        Assert.True(await h.Manager.SetNoiseControlAsync(NoiseControlMode.Transparency)); // the user's choice
        h.Aap.ClearSent();

        h.Aap.Drop();
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));

        Assert.Equal(SetupThen(), Hexes(h.Aap.Sent)); // the user's mode is not overridden
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Fact]
    public async Task DefaultNoiseControl_IsAppliedAgainForTheNextConnection()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.NoiseCancellation);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        h.Connection.Disconnect();
        h.Aap.ClearSent();

        h.Connection.Connect(Max);

        Assert.Equal(SetupThen(NoiseControlMode.NoiseCancellation), Hexes(h.Aap.Sent));
        Assert.Equal(NoiseControlMode.NoiseCancellation, h.Manager.State.NoiseControl);
    }

    [Fact]
    public async Task DefaultNoiseControl_SendFailure_KeepsSessionUpAndNextSessionTriesAgain()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.DefaultNoiseControlOnConnect = NoiseControlMode.NoiseCancellation);
        var modeCommand = AapPackets.SetNoiseControl(NoiseControlMode.NoiseCancellation);
        h.Aap.SendHook = packet => IsPacket(packet, modeCommand)
            ? Task.FromException(new IOException("The driver rejected the packet."))
            : null;
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        var state = h.Manager.State;
        Assert.True(state.NoiseControlAvailable); // setup succeeded; only the default mode failed
        Assert.Null(state.NoiseControlUnavailableReason);
        Assert.Null(state.NoiseControl);
        Assert.Equal(1, h.Time.ActiveTimers);     // no retry armed

        h.Aap.SendHook = null;
        h.Aap.ClearSent();
        h.Aap.Drop();
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2));

        Assert.Equal(SetupThen(NoiseControlMode.NoiseCancellation), Hexes(h.Aap.Sent));
        Assert.Equal(NoiseControlMode.NoiseCancellation, h.Manager.State.NoiseControl);
    }

    // ── Availability and reason per phase ────────────────────────────────────

    [Fact]
    public async Task NoiseControlAvailability_IsAccurateInEveryPhase()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);                         // t = 0: no driver
        AssertNoiseControl(h, false, Harness.DriverMissing);

        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);     // t = 5: driver appeared, connecting
        AssertNoiseControl(h, false, DeviceManager.ConnectingReason);

        connect.Open(false);                               // connect failed, retry at 7 s
        AssertNoiseControl(h, false, DeviceManager.RetryPendingReason);

        var retry = new TestGate<bool>();
        h.Aap.ConnectGate = retry;
        h.Time.Advance(DeviceManager.RetryInitialDelay);   // t = 7: retrying
        AssertNoiseControl(h, false, DeviceManager.ConnectingReason);

        retry.Open(true);                                  // connected and set up
        AssertNoiseControl(h, true, null);

        h.Aap.ConnectGate = null;
        h.Aap.Drop();                                      // channel closed, retry at 9 s
        AssertNoiseControl(h, false, DeviceManager.RetryPendingReason);

        h.Time.Advance(DeviceManager.RetryInitialDelay);   // t = 9: reconnected
        AssertNoiseControl(h, true, null);

        h.SetTransportAvailable(false);
        h.Time.Advance(OneSecond);                         // t = 10: driver gone
        AssertNoiseControl(h, false, Harness.DriverMissing);

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);     // t = 15: driver back, channel still up
        AssertNoiseControl(h, true, null);

        h.Connection.Disconnect();
        Assert.False(h.Manager.State.IsConnected);
        AssertNoiseControl(h, false, null);

        // Every phase was published exactly once, in order, with the matching kind.
        var expected = new (bool Connected, bool Available, NoiseControlUnavailableKind Kind, string? Reason)[]
        {
            (true, false, NoiseControlUnavailableKind.DriverNotInstalled, Harness.DriverMissing),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.RetryPendingReason),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason),
            (true, true, NoiseControlUnavailableKind.None, null),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.RetryPendingReason),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason),
            (true, true, NoiseControlUnavailableKind.None, null),
            (true, false, NoiseControlUnavailableKind.DriverNotInstalled, Harness.DriverMissing),
            (true, true, NoiseControlUnavailableKind.None, null),
            (false, false, NoiseControlUnavailableKind.NotConnected, null),
        };
        var published = h.Events.Select(s => (
            Connected: s.IsConnected,
            Available: s.NoiseControlAvailable,
            Kind: s.NoiseControlUnavailableKind,
            Reason: s.NoiseControlUnavailableReason));
        Assert.Equal(expected, published);
    }

    [Fact]
    public async Task FailedAttempts_PublishEachPhaseOnce_AndRefreshesPublishNothing()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);                          // t = 0
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2)); // t = 2
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(4)); // t = 6, next attempt at 14 s
        var events = h.EventCount;

        h.Time.Advance(TimeSpan.FromSeconds(7));            // t = 13, across the refresh at 10 s

        Assert.Equal(events, h.EventCount);

        h.Time.Advance(OneSecond);                          // t = 14

        Assert.Equal(
            new[] { DeviceManager.ConnectingReason, DeviceManager.RetryPendingReason },
            h.Events.Skip(events).Select(s => s.NoiseControlUnavailableReason));
    }

    [Fact]
    public async Task ModelWithoutNoiseControl_ReportsModelReasonWhileRetrying()
    {
        using var h = new Harness();
        h.Aap.ConnectResult = false;
        await h.Manager.StartAsync();

        h.Connection.Connect(Renamed with { ModelHint = AirPodsModel.AirPods4 });

        AssertNoiseControl(h, false, "AirPods 4 does not support noise control.");
        AssertNextAttemptAfter(h, TimeSpan.FromSeconds(2)); // still retried: AAP also carries battery and ear data
        AssertNoiseControl(h, false, "AirPods 4 does not support noise control.");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void AssertNoiseControl(Harness h, bool available, string? reason)
    {
        var state = h.Manager.State;
        Assert.Equal(available, state.NoiseControlAvailable);
        Assert.Equal(reason, state.NoiseControlUnavailableReason);
        Assert.Same(state, h.LastEvent);
    }

    /// <summary>Asserts that the next connect attempt happens exactly <paramref name="delay"/> from now.</summary>
    private static void AssertNextAttemptAfter(Harness h, TimeSpan delay)
    {
        var calls = h.Aap.ConnectCalls.Count;
        h.Time.Advance(delay - OneSecond);
        Assert.Equal(calls, h.Aap.ConnectCalls.Count);
        h.Time.Advance(OneSecond);
        Assert.Equal(calls + 1, h.Aap.ConnectCalls.Count);
    }

    private static bool IsPacket(byte[] packet, byte[] expected) =>
        Convert.ToHexString(packet) == Convert.ToHexString(expected);

    /// <summary>Hex of each packet, so lists of packets compare by content.</summary>
    private static string[] Hexes(IEnumerable<byte[]> packets) => packets.Select(Convert.ToHexString).ToArray();

    /// <summary>The setup sequence followed by the given listening mode commands.</summary>
    private static string[] SetupThen(params NoiseControlMode[] modes) =>
        Hexes(AapPackets.SetupSequence().Concat(modes.Select(AapPackets.SetNoiseControl)));
}
