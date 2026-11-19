using WinPods.Core.Aap;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

/// <summary>
/// AAP session lifecycle (issue #50): late transport availability. Time is driven by <see cref="FakeTimeProvider"/>,
/// transport operations by <see cref="TestGate"/>s; nothing waits on real time.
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

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Hex of each packet, so lists of packets compare by content.</summary>
    private static string[] Hexes(IEnumerable<byte[]> packets) => packets.Select(Convert.ToHexString).ToArray();

    /// <summary>The setup sequence followed by the given listening mode commands.</summary>
    private static string[] SetupThen(params NoiseControlMode[] modes) =>
        Hexes(AapPackets.SetupSequence().Concat(modes.Select(AapPackets.SetNoiseControl)));
}
