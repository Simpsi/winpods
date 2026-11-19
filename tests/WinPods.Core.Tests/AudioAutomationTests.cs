using WinPods.Core.Abstractions;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

public class AudioAutomationTests
{
    private const string MaxName = "Simon’s AirPods Max";
    private const string MaxContainer = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string MaxContainerBraced = "{3F2504E0-4F89-11D3-9A0C-0305E82C3301}";
    private const string OtherContainer = "a1b2c3d4-0000-4000-8000-000000000001";
    private const string RootContainer = "{00000000-0000-0000-FFFF-FFFFFFFFFFFF}";

    // Names as Windows 11 shows them for AirPods Max ("Headphones" = A2DP stereo, "Headset" = hands-free).
    private static readonly AudioEndpoint Speakers = new("spk", "Speakers (Realtek(R) Audio)", AudioFlow.Render, false, false, true);
    private static readonly AudioEndpoint MaxStereo = new("max-stereo", "Headphones (Simon’s AirPods Max)", AudioFlow.Render, true, false, true);
    private static readonly AudioEndpoint MaxHfpOut = new("max-hfp-out", "Headset (Simon’s AirPods Max Hands-Free)", AudioFlow.Render, true, true, true);
    private static readonly AudioEndpoint MaxHfpMic = new("max-hfp-mic", "Headset (Simon’s AirPods Max Hands-Free)", AudioFlow.Capture, true, true, true);
    private static readonly AudioEndpoint BuiltInMic = new("builtin-mic", "Microphone Array (Realtek(R) Audio)", AudioFlow.Capture, false, false, true);
    private static readonly AudioEndpoint UsbMic = new("usb-mic", "Microphone (USB Audio Device)", AudioFlow.Capture, false, false, true);
    private static readonly AudioEndpoint JabraMic = new("jabra-mic", "Headset (Jabra Evolve2 65 Hands-Free)", AudioFlow.Capture, true, true, true);

    [Fact]
    public void Connect_SetsStereoEndpointAsConsoleAndMultimediaDefault()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic, BuiltInMic);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Console, Speakers.Id);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Multimedia, Speakers.Id);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Communications, Speakers.Id);

        h.Connect();
        Assert.Empty(h.Audio.SetDefaultCalls); // debounced

        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Multimedia));
        Assert.Equal(Speakers.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
        Assert.Empty(h.Audio.SetEnabledCalls); // keep high-quality audio is off by default

        // Later state changes of the same connection (battery, wear, ...) do not switch again.
        h.Audio.ClearCalls();
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Console, Speakers.Id);
        h.Connect(battery: 70);
        h.Settle();
        Assert.Empty(h.Audio.SetDefaultCalls);
    }

    [Fact]
    public void Connect_WhenAlreadyDefault_DoesNotCallSetDefault()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Console, MaxStereo.Id);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Multimedia, MaxStereo.Id);

        h.Connect();
        h.Settle();

        Assert.Empty(h.Audio.SetDefaultCalls);
    }

    [Fact]
    public void EndpointsAppearingAfterConnect_AreSwitchedOnEndpointsChanged()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers);
        h.Connect();
        h.Settle();
        Assert.Empty(h.Audio.SetDefaultCalls);

        h.Audio.Add(MaxStereo, MaxHfpOut, MaxHfpMic);
        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Multimedia));
    }

    [Fact]
    public void EndpointsAppearingWithoutNotification_AreFoundByRetry()
    {
        using var h = new Harness();
        h.Connect();
        h.Settle();

        h.Audio.Add(raise: false, MaxStereo);
        h.Time.Advance(AudioAutomation.RetryInterval);

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
    }

    [Fact]
    public void Retry_GivesUpAfterRetryWindow()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers);
        h.Connect();

        h.Time.Advance(AudioAutomation.RetryWindow + TimeSpan.FromSeconds(2));
        Assert.Equal(0, h.Time.ActiveTimers);

        h.Audio.Add(MaxStereo);
        h.Settle();

        Assert.Empty(h.Audio.SetDefaultCalls);
    }

    [Fact]
    public void AutoSwitchDisabled_LeavesDefaultsAlone()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.AutoSwitchOutputOnConnect = false);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo);

        h.Connect();
        h.Time.Advance(TimeSpan.FromSeconds(5));

        Assert.Empty(h.Audio.SetDefaultCalls);
    }

    [Fact]
    public void ConnectedAtStart_SwitchesOutput()
    {
        using var h = new Harness(start: false);
        h.Audio.Add(Speakers, MaxStereo);
        h.Connect();

        h.Automation.Start();
        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
    }

    [Fact]
    public void Reconnect_SwitchesAgain()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo);
        h.Connect();
        h.Settle();

        h.DeviceManager.Publish(DeviceState.Disconnected);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Console, Speakers.Id);
        h.Connect();
        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
    }

    [Fact]
    public void KeepHighQuality_OnConnect_DisablesHandsFreeMicAndSetsFallbackMicrophone()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic, BuiltInMic, JabraMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, MaxHfpMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, MaxHfpMic.Id);

        h.Connect();
        h.Settle();

        Assert.Equal((MaxHfpMic.Id, false), Assert.Single(h.Audio.SetEnabledCalls));
        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.True(h.Audio.Get(JabraMic.Id).IsEnabled);
        Assert.True(h.Audio.Get(MaxHfpOut.Id).IsEnabled);
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
    }

    [Fact]
    public void KeepHighQuality_TogglingWhileConnected_DisablesThenReenables()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic, BuiltInMic);
        h.Connect();
        h.Settle();
        Assert.Empty(h.Audio.SetEnabledCalls);

        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Settle();

        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(new[] { (MaxHfpMic.Id, false), (MaxHfpMic.Id, true) }, h.Audio.SetEnabledCalls);

        // Nothing is disabled again afterwards.
        h.Audio.Raise();
        h.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(2, h.Audio.SetEnabledCalls.Count);
    }

    [Fact]
    public void KeepHighQuality_TurnedOff_ReenablesMicDisabledInAnEarlierSession()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic with { IsEnabled = false }, BuiltInMic);
        h.Connect();
        h.Settle();
        Assert.Empty(h.Audio.SetEnabledCalls);

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.Equal((MaxHfpMic.Id, true), Assert.Single(h.Audio.SetEnabledCalls));
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
    }

    [Fact]
    public void KeepHighQuality_TurnedOffWhileDisconnected_Reenables()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic);
        h.Connect();
        h.Settle();
        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);

        h.DeviceManager.Publish(DeviceState.Disconnected);
        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);

        h.Connect();
        h.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(2, h.Audio.SetEnabledCalls.Count);
    }

    [Fact]
    public void KeepHighQuality_MicReenabledBehindOurBack_IsDisabledAgain()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic);
        h.Connect();
        h.Settle();

        Assert.True(h.Audio.TrySetEnabled(MaxHfpMic.Id, true)); // raises EndpointsChanged
        h.Settle();

        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
    }

    [Fact]
    public void KeepHighQuality_FallbackChanged_SetsNewDefault()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Connect();
        h.Settle();
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));

        h.Settings.Update(s => s.FallbackMicrophoneId = UsbMic.Id);
        h.Settle();

        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_MissingFallbackMicrophone_IsSetWhenItAppears()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = UsbMic.Id;
        });
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic);
        h.Connect();
        h.Settle();
        Assert.DoesNotContain(h.Audio.SetDefaultCalls, call => call.Id == UsbMic.Id);

        h.Audio.Add(UsbMic);
        h.Settle();

        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_UserChoosingAnotherMicrophoneLater_IsRespected()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Connect();
        h.Settle();

        Assert.True(h.Audio.TrySetDefault(UsbMic.Id, AudioRole.Communications));
        h.Time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void SimilarlyNamedAirPods_AreNeverTouched()
    {
        var proStereo = new AudioEndpoint("pro-stereo", "Headphones (AirPods Pro)", AudioFlow.Render, true, false, true);
        var proMic = new AudioEndpoint("pro-mic", "Headset (AirPods Pro Hands-Free)", AudioFlow.Capture, true, true, true);
        var stereo = new AudioEndpoint("stereo", "Headphones (AirPods)", AudioFlow.Render, true, false, true);
        var mic = new AudioEndpoint("mic", "Headset (AirPods Hands-Free)", AudioFlow.Capture, true, true, true);
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, proStereo, proMic, stereo, mic, JabraMic);

        h.Connect("AirPods");
        h.Settle();

        Assert.Equal(("mic", false), Assert.Single(h.Audio.SetEnabledCalls));
        Assert.Equal("stereo", h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
    }

    [Fact]
    public void FailingAudioService_DoesNotThrowAndRetries()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.CanSetEnabled = false;
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic);
        h.Connect();
        h.Settle();
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);

        h.Audio.CanSetEnabled = true;
        h.Audio.Raise();
        h.Settle();

        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
    }

    [Fact]
    public void Dispose_UnsubscribesAndStopsTimer()
    {
        var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo);
        h.Connect();
        Assert.Equal(1, h.Time.ActiveTimers);

        h.Dispose();
        h.Time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(0, h.Time.ActiveTimers);
        Assert.Equal(0, h.DeviceManager.Subscribers);
        Assert.Equal(0, h.Audio.Subscribers);
        Assert.Empty(h.Audio.SetDefaultCalls);
    }

    // ── Container id matching (#28) ──────────────────────────────────────────

    [Fact]
    public void ContainerId_MatchesEndpointsWhoseNamesDoNotMatch()
    {
        // The device was renamed to "Studio"; Windows still calls its endpoints by the old name.
        var stereo = new AudioEndpoint("c-stereo", "Headphones (AirPods Max)", AudioFlow.Render, true, false, true, MaxContainerBraced);
        var hfpOut = new AudioEndpoint("c-hfp-out", "Headset (AirPods Max Hands-Free)", AudioFlow.Render, true, true, true, MaxContainer);
        var mic = new AudioEndpoint("c-mic", "Headset (AirPods Max Hands-Free)", AudioFlow.Capture, true, true, true, MaxContainer.ToUpperInvariant());
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, stereo, hfpOut, mic, BuiltInMic, JabraMic);

        h.Connect("Studio", containerId: MaxContainer);
        h.Settle();

        Assert.Equal(stereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
        Assert.Equal(stereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Multimedia));
        Assert.Equal(stereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
        Assert.Equal((mic.Id, false), Assert.Single(h.Audio.SetEnabledCalls));
    }

    [Fact]
    public void ContainerId_OtherDeviceWithTheSameName_IsNeverTouched()
    {
        // Two pairs called "AirPods": the name cannot tell them apart, the container id can.
        var otherStereo = new AudioEndpoint("other-stereo", "Headphones (AirPods)", AudioFlow.Render, true, false, true, OtherContainer);
        var otherMic = new AudioEndpoint("other-mic", "Headset (AirPods Hands-Free)", AudioFlow.Capture, true, true, true, OtherContainer);
        var stereo = new AudioEndpoint("stereo", "Headphones (AirPods)", AudioFlow.Render, true, false, true, MaxContainer);
        var mic = new AudioEndpoint("mic", "Headset (AirPods Hands-Free)", AudioFlow.Capture, true, true, true, MaxContainer);
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, otherStereo, otherMic, stereo, mic);

        h.Connect("AirPods", containerId: MaxContainerBraced);
        h.Settle();

        Assert.Equal(("mic", false), Assert.Single(h.Audio.SetEnabledCalls));
        Assert.Equal("stereo", h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
        Assert.Equal("stereo", h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
        Assert.True(h.Audio.Get(otherMic.Id).IsEnabled);
    }

    [Fact]
    public void ContainerIdLearnedLater_IsUsedForPendingWork()
    {
        var stereo = new AudioEndpoint("c-stereo", "Headphones (AirPods Max)", AudioFlow.Render, true, false, true, MaxContainer);
        var mic = new AudioEndpoint("c-mic", "Headset (AirPods Max Hands-Free)", AudioFlow.Capture, true, true, true, MaxContainer);
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, stereo, mic, BuiltInMic);

        h.Connect("Studio"); // the name matches nothing
        h.Settle();
        Assert.Empty(h.Audio.SetEnabledCalls);
        Assert.Empty(h.Audio.SetDefaultCalls);

        h.Connect("Studio", containerId: MaxContainer);
        h.Settle();

        Assert.Equal((mic.Id, false), Assert.Single(h.Audio.SetEnabledCalls));
        Assert.Equal(stereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));
        Assert.Equal(stereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
    }

    [Fact]
    public void ContainerId_RenameWhileConnected_DoesNotSwitchAgain()
    {
        var stereo = MaxStereo with { ContainerId = MaxContainer };
        using var h = new Harness();
        h.Audio.Add(Speakers, stereo);
        h.Connect(containerId: MaxContainer);
        h.Settle();
        Assert.Equal(stereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console));

        h.Audio.ClearCalls();
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Console, Speakers.Id);
        h.Connect("Studio", containerId: MaxContainerBraced);
        h.Time.Advance(TimeSpan.FromSeconds(30));

        Assert.Empty(h.Audio.SetDefaultCalls);
    }

    [Theory]
    [InlineData(MaxContainer, MaxContainer, "Headphones (Studio)", true, true)]                      // container decides over the name
    [InlineData(MaxContainerBraced, MaxContainer, "Headphones (Studio)", true, true)]                // braces and case are ignored
    [InlineData(MaxContainer, MaxContainerBraced, "Headphones (Studio)", true, true)]
    [InlineData(OtherContainer, MaxContainer, "Headphones (Simon’s AirPods Max)", true, false)]      // same name, other device
    [InlineData(null, MaxContainer, "Headphones (Simon’s AirPods Max)", true, true)]                 // endpoint id unknown: name
    [InlineData(null, MaxContainer, "Headphones (Studio)", true, false)]
    [InlineData(MaxContainer, null, "Headphones (Simon’s AirPods Max)", true, true)]                 // device id unknown: name
    [InlineData(MaxContainer, null, "Headphones (Studio)", true, false)]
    [InlineData(MaxContainer, MaxContainer, "Headphones (Simon’s AirPods Max)", false, false)]       // never non-Bluetooth
    [InlineData(RootContainer, RootContainer, "Speakers (Realtek(R) Audio)", true, false)]           // the PC's container is no match
    [InlineData(RootContainer, RootContainer, "Headphones (Simon’s AirPods Max)", true, true)]       // ... the name decides
    public void IsDeviceEndpoint_PrefersContainerId(string? endpointContainer, string? deviceContainer, string friendlyName, bool bluetooth, bool expected)
    {
        var endpoint = new AudioEndpoint("id", friendlyName, AudioFlow.Render, bluetooth, false, true, endpointContainer);

        Assert.Equal(expected, AudioAutomation.IsDeviceEndpoint(endpoint, deviceContainer, MaxName, new[] { endpoint, MaxStereo, Speakers }));
    }

    [Fact]
    public void IsDeviceEndpoint_WithoutNameOrContainer_MatchesNothing()
    {
        var endpoint = MaxStereo with { ContainerId = MaxContainer };

        Assert.False(AudioAutomation.IsDeviceEndpoint(endpoint, null, null, new[] { endpoint }));
        Assert.True(AudioAutomation.IsDeviceEndpoint(endpoint, MaxContainer, null, new[] { endpoint }));
    }

    // ── Exit safety (#37) ────────────────────────────────────────────────────

    [Fact]
    public void Dispose_ReenablesTheMicrophoneItDisabled()
    {
        var userDisabledMic = UsbMic with { IsEnabled = false };
        var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic, BuiltInMic, userDisabledMic);
        h.Connect();
        h.Settle();
        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        h.Audio.ClearCalls();

        h.Dispose();

        Assert.Equal((MaxHfpMic.Id, true), Assert.Single(h.Audio.SetEnabledCalls));
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.False(h.Audio.Get(userDisabledMic.Id).IsEnabled);
        Assert.Equal(0, h.Audio.Subscribers);
        Assert.Equal(0, h.Time.ActiveTimers);

        h.Dispose(); // idempotent
        Assert.Single(h.Audio.SetEnabledCalls);
    }

    [Fact]
    public void Dispose_ReenablesMicrophoneFoundDisabledWhilePolicyIsOn()
    {
        // Left disabled by an earlier session that did not exit cleanly.
        var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic with { IsEnabled = false }, BuiltInMic);
        h.Connect();
        h.Settle();
        Assert.Empty(h.Audio.SetEnabledCalls);

        h.Dispose();

        Assert.Equal((MaxHfpMic.Id, true), Assert.Single(h.Audio.SetEnabledCalls));
    }

    [Fact]
    public void Dispose_AfterPolicyWasTurnedOff_ChangesNothing()
    {
        var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic);
        h.Connect();
        h.Settle();
        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        h.Audio.ClearCalls();

        h.Dispose();

        Assert.Empty(h.Audio.SetEnabledCalls);
    }

    [Fact]
    public void Dispose_WithoutPolicy_DoesNotTouchEndpoints()
    {
        var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic with { IsEnabled = false });
        h.Connect();
        h.Settle();

        h.Dispose();

        Assert.Empty(h.Audio.SetEnabledCalls);
        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
    }

    [Fact]
    public void NextStart_DisablesTheMicrophoneAgain()
    {
        var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic);
        h.Connect();
        h.Settle();
        h.Dispose();
        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);

        using var next = new AudioAutomation(h.DeviceManager, h.Audio, h.Settings, h.Time);
        next.Start();
        h.Settle();

        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
    }

    // ── Restoring the default microphone (#37) ───────────────────────────────

    [Fact]
    public void KeepHighQuality_TurnedOff_RestoresPreviousDefaultMicrophones()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic, BuiltInMic, UsbMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, UsbMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, MaxHfpMic.Id);
        h.Connect();
        h.Settle();

        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Settle();
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(MaxHfpMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));

        // Restored once: a later choice is left alone.
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, BuiltInMic.Id);
        h.Audio.Raise();
        h.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_TurnedOff_KeepsMicrophoneTheUserChoseMeanwhile()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic, JabraMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, UsbMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, UsbMic.Id);
        h.Connect();
        h.Settle();
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Settle();

        Assert.True(h.Audio.TrySetDefault(JabraMic.Id, AudioRole.Communications));
        h.Settle();
        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(JabraMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_TurnedOff_PreviousMicrophoneGone_IsNotRestored()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, UsbMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, UsbMic.Id);
        h.Connect();
        h.Settle();
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Settle();

        h.Audio.Remove(UsbMic.Id);
        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Time.Advance(TimeSpan.FromSeconds(30));

        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
        Assert.DoesNotContain(h.Audio.SetDefaultCalls, call => call.Id == UsbMic.Id);
    }

    [Fact]
    public void KeepHighQuality_WithoutFallback_RestoresHandsFreeMicWhenWindowsPickedAnother()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, BuiltInMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, MaxHfpMic.Id);
        h.Connect();
        h.Settle();

        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Settle();
        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Null(h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));

        // Windows assigns a new communications microphone a moment after the default one was disabled.
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, BuiltInMic.Id);
        h.Audio.Raise();
        h.Settle();

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(MaxHfpMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
    }

    [Fact]
    public void KeepHighQuality_WithoutFallback_UserChoiceAfterWindowsPick_IsKept()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, MaxHfpMic.Id);
        h.Connect();
        h.Settle();
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Settle();
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, BuiltInMic.Id);
        h.Audio.Raise();
        h.Settle();

        Assert.True(h.Audio.TrySetDefault(UsbMic.Id, AudioRole.Communications));
        h.Settle();
        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_AlreadyOnAtStart_TurnedOff_LeavesDefaultMicrophonesAlone()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, UsbMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, UsbMic.Id);
        h.Connect();
        h.Settle();
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.True(h.Audio.Get(MaxHfpMic.Id).IsEnabled);
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_ToggledBeforeRestoreRan_RestoresTheOriginalMicrophones()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpMic, BuiltInMic, UsbMic);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Console, UsbMic.Id);
        h.Audio.SetInitialDefault(AudioFlow.Capture, AudioRole.Communications, UsbMic.Id);
        h.Connect();
        h.Settle();
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.FallbackMicrophoneId = BuiltInMic.Id;
        });
        h.Settle();

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true); // before any pass ran
        h.Settle();
        Assert.Equal(BuiltInMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.False(h.Audio.Get(MaxHfpMic.Id).IsEnabled);

        h.Settings.Update(s => s.KeepHighQualityAudio = false);
        h.Settle();

        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Console));
        Assert.Equal(UsbMic.Id, h.Audio.DefaultId(AudioFlow.Capture, AudioRole.Communications));
    }

    // ── Communications output (#37) ──────────────────────────────────────────

    [Fact]
    public void KeepHighQuality_MakesStereoOutputTheCommunicationsDefault()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s =>
        {
            s.KeepHighQualityAudio = true;
            s.AutoSwitchOutputOnConnect = false;
        });
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic, BuiltInMic);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Console, Speakers.Id);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Communications, MaxHfpOut.Id);

        h.Connect();
        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
        Assert.Equal(Speakers.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Console)); // auto-switch is off
        Assert.True(h.Audio.Get(MaxHfpOut.Id).IsEnabled);

        // A later choice of the user is respected.
        Assert.True(h.Audio.TrySetDefault(Speakers.Id, AudioRole.Communications));
        h.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(Speakers.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_TurnedOnWhileConnected_SetsCommunicationsOutput()
    {
        using var h = new Harness();
        h.Audio.Add(Speakers, MaxStereo, MaxHfpOut, MaxHfpMic);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Communications, MaxHfpOut.Id);
        h.Connect();
        h.Settle();
        Assert.Equal(MaxHfpOut.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));

        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
    }

    [Fact]
    public void KeepHighQuality_StereoOutputAppearingLater_BecomesCommunicationsDefault()
    {
        using var h = new Harness(start: false);
        h.Settings.Update(s => s.KeepHighQualityAudio = true);
        h.Automation.Start();
        h.Audio.Add(Speakers, MaxHfpOut);
        h.Audio.SetInitialDefault(AudioFlow.Render, AudioRole.Communications, MaxHfpOut.Id);
        h.Connect();
        h.Settle();

        h.Audio.Add(MaxStereo);
        h.Settle();

        Assert.Equal(MaxStereo.Id, h.Audio.DefaultId(AudioFlow.Render, AudioRole.Communications));
    }

    [Theory]
    [InlineData("Headphones (Simon’s AirPods Max)", AudioFlow.Render, true, false, true)]
    [InlineData("Headphones (Simon's AirPods Max)", AudioFlow.Render, true, false, true)]                  // straight apostrophe
    [InlineData("headphones (simon’s airpods max)", AudioFlow.Render, true, false, true)]                  // case-insensitive
    [InlineData("Simon’s AirPods Max", AudioFlow.Render, true, false, true)]                               // no prefix
    [InlineData("Headset (Simon’s AirPods Max Hands-Free)", AudioFlow.Capture, true, true, true)]
    [InlineData("Headset (Simon’s AirPods Max Hands-Free AG Audio)", AudioFlow.Capture, true, true, true)] // Windows 10
    [InlineData("Headset (Simon’s AirPods Max Hands-Free)", AudioFlow.Render, true, true, true)]
    [InlineData("Headset (Simon’s AirPods Max)", AudioFlow.Capture, true, true, true)]
    [InlineData("Headset (Simon’s AirPods Max Freisprechen)", AudioFlow.Capture, true, true, true)]        // localized suffix
    [InlineData("Headset (Simon’s AirPods Max Hands-Free)", AudioFlow.Render, true, false, false)]         // stereo must match exactly
    [InlineData("Headphones (Simon’s AirPods Max)", AudioFlow.Render, false, false, false)]                // not Bluetooth
    [InlineData("Headphones (Simon’s AirPods Max 2)", AudioFlow.Render, true, false, false)]
    [InlineData("Headphones (AirPods Max)", AudioFlow.Render, true, false, false)]
    [InlineData("Headset (Jabra Evolve2 65 Hands-Free)", AudioFlow.Capture, true, true, false)]
    [InlineData("Speakers (Realtek(R) Audio)", AudioFlow.Render, false, false, false)]
    [InlineData("", AudioFlow.Render, true, false, false)]
    public void IsDeviceEndpoint_MatchesWindowsEndpointNames(string friendlyName, AudioFlow flow, bool bluetooth, bool handsFree, bool expected)
    {
        var endpoint = new AudioEndpoint("id", friendlyName, flow, bluetooth, handsFree, true);

        Assert.Equal(expected, AudioAutomation.IsDeviceEndpoint(endpoint, MaxName, new[] { endpoint, MaxStereo, Speakers }));
    }

    [Fact]
    public void IsDeviceEndpoint_UnknownSuffix_PrefersTheLongerDeviceName()
    {
        var proStereo = new AudioEndpoint("pro-stereo", "Headphones (AirPods Pro)", AudioFlow.Render, true, false, true);
        var proMic = new AudioEndpoint("pro-mic", "Headset (AirPods Pro Freisprechen)", AudioFlow.Capture, true, true, true);
        var stereo = new AudioEndpoint("stereo", "Headphones (AirPods)", AudioFlow.Render, true, false, true);
        var mic = new AudioEndpoint("mic", "Headset (AirPods Freisprechen)", AudioFlow.Capture, true, true, true);
        var all = new[] { proStereo, proMic, stereo, mic };

        Assert.False(AudioAutomation.IsDeviceEndpoint(proStereo, "AirPods", all));
        Assert.False(AudioAutomation.IsDeviceEndpoint(proMic, "AirPods", all));
        Assert.True(AudioAutomation.IsDeviceEndpoint(stereo, "AirPods", all));
        Assert.True(AudioAutomation.IsDeviceEndpoint(mic, "AirPods", all));
        Assert.True(AudioAutomation.IsDeviceEndpoint(proMic, "AirPods Pro", all));
    }

    [Theory]
    [InlineData("Headphones (Simon’s AirPods Max)", "Simon's AirPods Max")]
    [InlineData("Headphones (AirPods (Kitchen))", "AirPods (Kitchen)")]
    [InlineData("  AirPods  ", "AirPods")]
    [InlineData("Headset ()", null)]
    [InlineData("   ", null)]
    public void EndpointDeviceName_ExtractsThePartInParentheses(string friendlyName, string? expected)
    {
        Assert.Equal(expected, AudioAutomation.EndpointDeviceName(friendlyName));
    }

    private sealed class Harness : IDisposable
    {
        public Harness(bool start = true)
        {
            Automation = new AudioAutomation(DeviceManager, Audio, Settings, Time);
            if (start)
                Automation.Start();
        }

        public FakeDeviceManager DeviceManager { get; } = new();
        public FakeAudioEndpointService Audio { get; } = new();
        public FakeSettingsService Settings { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public AudioAutomation Automation { get; }

        public void Connect(string name = MaxName, int battery = 80, string? containerId = null) =>
            DeviceManager.Publish(new DeviceState
            {
                IsConnected = true,
                Name = name,
                Model = AirPodsModel.AirPodsMax,
                Battery = new BatteryStatus { Headset = new BatteryLevel(battery, false) },
                ContainerId = containerId,
            });

        /// <summary>Lets the pass scheduled by the last trigger run.</summary>
        public void Settle() => Time.Advance(AudioAutomation.SettleDelay);

        public void Dispose() => Automation.Dispose();
    }
}
