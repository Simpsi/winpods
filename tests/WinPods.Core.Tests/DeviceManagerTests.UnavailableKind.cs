using WinPods.Core.Abstractions;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

/// <summary>
/// <see cref="DeviceState.NoiseControlUnavailableKind"/> (issue #61): one kind per phase, decided together with the reason
/// text, precedence DriverNotInstalled &gt; ServiceNotFound &gt; NotSupportedByModel &gt; NotConnected &gt; Connecting &gt; Other,
/// and None exactly when noise control is available. Driven by <see cref="FakeTimeProvider"/> and <see cref="TestGate"/>s.
/// </summary>
public partial class DeviceManagerTests
{
    private const string ServiceMissing = "Driver installed, but the AirPods AAP service was not found";
    private const string TransportOff = "Bluetooth is turned off.";
    private const string AirPods4Reason = "AirPods 4 does not support noise control.";

    // A property, not a field: static field initializers of partial class files run in an unspecified order.
    private static ConnectedDevice AirPods4Device =>
        new(@"BTHENUM\airpods4", "AirPods", 0x00A4_A4A4_A4A4, ModelHint: AirPodsModel.AirPods4);

    // ── Disconnected ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Kind_DisconnectedWithTransport_IsNotConnectedWithoutReason()
    {
        using var h = new Harness();

        await h.Manager.StartAsync();

        var state = h.Manager.State;
        Assert.False(state.IsConnected);
        Assert.False(state.NoiseControlAvailable);
        Assert.Equal(NoiseControlUnavailableKind.NotConnected, state.NoiseControlUnavailableKind);
        Assert.Null(state.NoiseControlUnavailableReason);
    }

    [Theory]
    [InlineData(AapUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.DriverNotInstalled)] // setup can be offered now
    [InlineData(AapUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.ServiceNotFound)]
    [InlineData(AapUnavailableKind.Other, NoiseControlUnavailableKind.NotConnected)]
    [InlineData(AapUnavailableKind.None, NoiseControlUnavailableKind.NotConnected)] // contradicts IsAvailable: counts as Other
    public async Task Kind_Disconnected_OnlyDriverAndServiceProblemsRankAboveNotConnected(
        AapUnavailableKind transportKind, NoiseControlUnavailableKind expected)
    {
        using var h = new Harness();
        h.SetTransportUnavailable(transportKind, TransportOff);

        await h.Manager.StartAsync(); // re-reads the transport

        Assert.False(h.Manager.State.IsConnected);
        AssertKind(h, expected, TransportOff); // the transport's text is kept, so the UI knows it before a device connects
    }

    // ── Transport unavailable while connected ────────────────────────────────

    [Theory]
    [InlineData(AapUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.DriverNotInstalled)]
    [InlineData(AapUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.ServiceNotFound)]
    [InlineData(AapUnavailableKind.Other, NoiseControlUnavailableKind.Other)]
    [InlineData(AapUnavailableKind.None, NoiseControlUnavailableKind.Other)]       // contradicts IsAvailable
    [InlineData((AapUnavailableKind)99, NoiseControlUnavailableKind.Other)]        // undefined
    public async Task Kind_Connected_TransportUnavailable_FollowsTheTransportKind(
        AapUnavailableKind transportKind, NoiseControlUnavailableKind expected)
    {
        using var h = new Harness();
        h.SetTransportUnavailable(transportKind, TransportOff);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        AssertKind(h, expected, TransportOff);
        Assert.Empty(h.Aap.ConnectCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Kind_Other_WithoutReasonText_UsesTheDefaultText(string? reason)
    {
        using var h = new Harness();
        h.SetTransportUnavailable(AapUnavailableKind.Other, reason);
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);

        AssertKind(h, NoiseControlUnavailableKind.Other, DeviceManager.DefaultTransportUnavailableReason);
    }

    // ── Model without noise control ──────────────────────────────────────────

    [Theory]
    [InlineData(null, NoiseControlUnavailableKind.NotSupportedByModel)]
    [InlineData(AapUnavailableKind.Other, NoiseControlUnavailableKind.NotSupportedByModel)]
    [InlineData(AapUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.ServiceNotFound)]
    [InlineData(AapUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.DriverNotInstalled)]
    public async Task Kind_ModelWithoutNoiseControl_RanksBelowDriverAndServiceOnly(
        AapUnavailableKind? transportKind, NoiseControlUnavailableKind expected)
    {
        using var h = new Harness();
        if (transportKind is { } kind)
            h.SetTransportUnavailable(kind, TransportOff);
        await h.Manager.StartAsync();

        h.Connection.Connect(AirPods4Device);

        var reason = expected == NoiseControlUnavailableKind.NotSupportedByModel ? AirPods4Reason : TransportOff;
        AssertKind(h, expected, reason);
    }

    [Fact]
    public async Task Kind_ModelWithoutNoiseControl_RanksAboveEverySessionPhase()
    {
        using var h = new Harness();
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        await h.Manager.StartAsync();

        h.Connection.Connect(AirPods4Device);                // connecting
        AssertKind(h, NoiseControlUnavailableKind.NotSupportedByModel, AirPods4Reason);
        var events = h.EventCount;

        h.Aap.ConnectGate = null;
        connect.Open(false);                                // retry pending
        AssertKind(h, NoiseControlUnavailableKind.NotSupportedByModel, AirPods4Reason);

        h.Time.Advance(DeviceManager.RetryInitialDelay);    // session ready (AAP still carries battery and ear data)
        AssertKind(h, NoiseControlUnavailableKind.NotSupportedByModel, AirPods4Reason);
        Assert.True(h.Aap.IsConnected);
        Assert.Equal(events, h.EventCount);                 // nothing visible changed, nothing published
    }

    // ── Session phases ───────────────────────────────────────────────────────

    [Fact]
    public async Task Kind_SessionStartingOrRetryPending_IsConnecting_ReadyIsNone()
    {
        using var h = new Harness();
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        await h.Manager.StartAsync();

        h.Connection.Connect(Max);
        AssertKind(h, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason);

        h.Aap.ConnectGate = null;
        connect.Open(false);
        AssertKind(h, NoiseControlUnavailableKind.Connecting, DeviceManager.RetryPendingReason);

        h.Time.Advance(DeviceManager.RetryInitialDelay);
        AssertKind(h, NoiseControlUnavailableKind.None, null);
        Assert.True(h.Manager.State.NoiseControlAvailable);
    }

    [Theory]
    [InlineData(AapUnavailableKind.Other, NoiseControlUnavailableKind.Connecting, NoiseControlUnavailableKind.Other)]
    [InlineData(AapUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.ServiceNotFound)]
    [InlineData(AapUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.DriverNotInstalled)]
    public async Task Kind_TransportGoneWhileConnecting_ConnectingRanksAboveOtherOnly(
        AapUnavailableKind transportKind, NoiseControlUnavailableKind whileConnecting, NoiseControlUnavailableKind afterAttempt)
    {
        using var h = new Harness();
        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);

        h.SetTransportUnavailable(transportKind, TransportOff);
        h.Time.Advance(DeviceManager.RefreshInterval);      // the transport goes away while the connect is pending

        var reason = whileConnecting == NoiseControlUnavailableKind.Connecting ? DeviceManager.ConnectingReason : TransportOff;
        AssertKind(h, whileConnecting, reason);

        h.Aap.ConnectGate = null;
        connect.Open(false);                                // fails; no retry without a transport

        AssertKind(h, afterAttempt, TransportOff);
        Assert.Equal(1, h.Time.ActiveTimers);
    }

    [Fact]
    public async Task Kind_NoSessionWithTransportAvailable_IsNotConnectedUntilRefreshStartsOne()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();
        h.Connection.Connect(Max);
        AssertKind(h, NoiseControlUnavailableKind.DriverNotInstalled, Harness.DriverMissing);

        // The driver appears and the transport reports a channel close before the next refresh: the manager re-reads
        // availability on every transport event, but only a refresh starts the late session.
        h.SetTransportAvailable(true);
        h.Aap.Drop();

        AssertKind(h, NoiseControlUnavailableKind.NotConnected, DeviceManager.NotConnectedReason);
        Assert.Empty(h.Aap.ConnectCalls);

        h.Time.Advance(DeviceManager.RefreshInterval);

        AssertKind(h, NoiseControlUnavailableKind.None, null);
        Assert.Equal(new[] { MaxAddress }, h.Aap.ConnectCalls);
    }

    // ── Transitions and publication ──────────────────────────────────────────

    [Fact]
    public async Task Kind_Transitions_ArePublishedOnceEachAndNoneOnlyWhenAvailable()
    {
        using var h = new Harness(aapAvailable: false);
        await h.Manager.StartAsync();                                       // t = 0: driver not installed
        Assert.Equal(NoiseControlUnavailableKind.DriverNotInstalled, h.Manager.State.NoiseControlUnavailableKind);

        h.SetTransportUnavailable(AapUnavailableKind.ServiceNotFound, ServiceMissing);
        h.Time.Advance(DeviceManager.RefreshInterval);                      // t = 5: driver installed, no AAP service

        h.Connection.Connect(Max);

        var connect = new TestGate<bool>();
        h.Aap.ConnectGate = connect;
        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);                      // t = 10: service found, connecting

        h.Aap.ConnectGate = null;
        connect.Open(false);                                                // retry at 12 s

        h.Time.Advance(DeviceManager.RetryInitialDelay);                    // t = 12: retrying, ready

        h.Aap.Drop();                                                       // retry at 14 s

        h.SetTransportUnavailable(AapUnavailableKind.Other, TransportOff);
        h.Time.Advance(DeviceManager.RetryInitialDelay);                    // t = 14: the retry finds no transport

        h.SetTransportUnavailable(AapUnavailableKind.DriverNotInstalled, Harness.DriverMissing);
        h.Time.Advance(OneSecond);                                          // t = 15: refresh, driver removed

        h.Connection.Disconnect();

        h.SetTransportAvailable(true);
        h.Time.Advance(DeviceManager.RefreshInterval);                      // t = 20: driver back

        h.Connection.Connect(Max);                                          // connecting, ready

        h.Connection.Connect(AirPods4Device);                               // another device without noise control

        var expected = new (bool Connected, bool Available, NoiseControlUnavailableKind Kind, string? Reason)[]
        {
            (false, false, NoiseControlUnavailableKind.ServiceNotFound, ServiceMissing),
            (true, false, NoiseControlUnavailableKind.ServiceNotFound, ServiceMissing),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.RetryPendingReason),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason),
            (true, true, NoiseControlUnavailableKind.None, null),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.RetryPendingReason),
            (true, false, NoiseControlUnavailableKind.Other, TransportOff),
            (true, false, NoiseControlUnavailableKind.DriverNotInstalled, Harness.DriverMissing),
            (false, false, NoiseControlUnavailableKind.DriverNotInstalled, Harness.DriverMissing),
            (false, false, NoiseControlUnavailableKind.NotConnected, null),
            (true, false, NoiseControlUnavailableKind.Connecting, DeviceManager.ConnectingReason),
            (true, true, NoiseControlUnavailableKind.None, null),
            (true, false, NoiseControlUnavailableKind.NotSupportedByModel, AirPods4Reason),
        };
        var published = h.Events.Select(s => (
            Connected: s.IsConnected,
            Available: s.NoiseControlAvailable,
            Kind: s.NoiseControlUnavailableKind,
            Reason: s.NoiseControlUnavailableReason));
        Assert.Equal(expected, published);
        Assert.All(h.Events, s =>
            Assert.Equal(s.NoiseControlAvailable, s.NoiseControlUnavailableKind == NoiseControlUnavailableKind.None));
        Assert.Same(h.Manager.State, h.LastEvent);
    }

    [Theory]
    [InlineData(true, AapUnavailableKind.DriverNotInstalled, AapUnavailableKind.ServiceNotFound,
        NoiseControlUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.ServiceNotFound)]
    [InlineData(true, AapUnavailableKind.ServiceNotFound, AapUnavailableKind.Other,
        NoiseControlUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.Other)]
    [InlineData(false, AapUnavailableKind.ServiceNotFound, AapUnavailableKind.DriverNotInstalled,
        NoiseControlUnavailableKind.ServiceNotFound, NoiseControlUnavailableKind.DriverNotInstalled)]
    [InlineData(false, AapUnavailableKind.DriverNotInstalled, AapUnavailableKind.Other,
        NoiseControlUnavailableKind.DriverNotInstalled, NoiseControlUnavailableKind.NotConnected)]
    public async Task KindChangeAlone_RaisesStateChanged(
        bool connected,
        AapUnavailableKind from,
        AapUnavailableKind to,
        NoiseControlUnavailableKind expectedFrom,
        NoiseControlUnavailableKind expectedTo)
    {
        using var h = new Harness();
        h.SetTransportUnavailable(from, TransportOff);
        await h.Manager.StartAsync();
        if (connected)
            h.Connection.Connect(Max);
        AssertKind(h, expectedFrom, TransportOff);
        var before = h.Manager.State;
        var events = h.EventCount;

        h.SetTransportUnavailable(to, TransportOff);          // same text, different kind
        h.Time.Advance(DeviceManager.RefreshInterval);

        var after = h.Manager.State;
        Assert.Equal(events + 1, h.EventCount);
        Assert.Same(after, h.LastEvent);
        Assert.Equal(before with { NoiseControlUnavailableKind = expectedTo }, after); // nothing else changed

        h.Time.Advance(DeviceManager.RefreshInterval);        // unchanged: nothing published
        Assert.Equal(events + 1, h.EventCount);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Asserts kind and reason of the current state, that it was published, and that None means available.</summary>
    private static void AssertKind(Harness h, NoiseControlUnavailableKind kind, string? reason)
    {
        var state = h.Manager.State;
        Assert.Equal(kind, state.NoiseControlUnavailableKind);
        Assert.Equal(reason, state.NoiseControlUnavailableReason);
        Assert.Equal(kind == NoiseControlUnavailableKind.None, state.NoiseControlAvailable);
        Assert.Same(state, h.LastEvent);
    }
}
