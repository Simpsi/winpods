using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

public class WearDetectionAutomationTests
{
    private static readonly TimeSpan JustBeforeDebounce = WearDetectionAutomation.Debounce - TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan PastDebounce = WearDetectionAutomation.Debounce + TimeSpan.FromMilliseconds(100);

    [Fact]
    public void TakingOff_WhilePlaying_PausesAfterDebounce()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(JustBeforeDebounce);
        Assert.Equal(0, h.Media.PauseCalls);

        h.Time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(1, h.Media.PauseCalls);
        Assert.False(h.Media.IsPlaying);
    }

    [Fact]
    public void PuttingBackOn_ResumesWhatWePaused()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);

        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(1, h.Media.PlayCalls);
        Assert.True(h.Media.IsPlaying);

        // A second cycle where the user paused manually before taking the headset off does not resume.
        h.Media.IsPlaying = false;
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(1, h.Media.PauseCalls);
        Assert.Equal(1, h.Media.PlayCalls);
    }

    [Fact]
    public void TakingOff_WhenNothingPlays_NeitherPausesNorResumes()
    {
        using var h = new Harness();
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(0, h.Media.PauseCalls);
        Assert.Equal(0, h.Media.PlayCalls);
    }

    [Fact]
    public void PauseRejectedByApp_IsNotResumedLater()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Media.AcceptsPause = false;
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(1, h.Media.PauseCalls);
        Assert.Equal(0, h.Media.PlayCalls);
    }

    [Fact]
    public void ShortFlap_WithinDebounce_IsIgnored()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(TimeSpan.FromMilliseconds(500));
        h.Publish(WearState.Worn);
        h.Time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(0, h.Media.PauseCalls);
        Assert.True(h.Media.IsPlaying);
        Assert.Equal(0, h.Time.ActiveTimers);
    }

    [Fact]
    public void RepeatedSameState_DoesNotRestartDebounce()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(TimeSpan.FromMilliseconds(600));
        h.Publish(WearState.NotWorn, battery: 70); // battery update, wear unchanged
        h.Time.Advance(TimeSpan.FromMilliseconds(500));

        Assert.Equal(1, h.Media.PauseCalls);
    }

    [Theory]
    [InlineData(WearState.Unknown)]
    [InlineData(WearState.InCase)]
    public void UnknownAndInCase_AreIgnored(WearState flap)
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);

        h.Publish(flap);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(0, h.Media.PauseCalls);

        // A flap in the middle of a pending transition neither cancels nor restarts it.
        h.Publish(WearState.NotWorn);
        h.Time.Advance(TimeSpan.FromMilliseconds(500));
        h.Publish(flap);
        h.Time.Advance(TimeSpan.FromMilliseconds(600));
        Assert.Equal(1, h.Media.PauseCalls);
    }

    [Fact]
    public void FirstKnownStateAfterConnect_IsOnlyTheBaseline()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;

        h.Publish(WearState.Unknown);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(0, h.Media.PauseCalls);
        Assert.Equal(0, h.Media.PlayCalls);
    }

    [Fact]
    public void AutoPauseDisabled_DoesNotPause()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.AutoPauseOnRemoval = false);
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(0, h.Media.PauseCalls);
        Assert.True(h.Media.IsPlaying);
    }

    [Fact]
    public void AutoResumeDisabled_PausesButDoesNotResume()
    {
        using var h = new Harness();
        h.Settings.Update(s => s.AutoResumeOnWear = false);
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(1, h.Media.PauseCalls);
        Assert.Equal(0, h.Media.PlayCalls);

        // The "we paused" memory was consumed: enabling resume later does not resume an old pause.
        h.Settings.Update(s => s.AutoResumeOnWear = true);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(0, h.Media.PlayCalls);
    }

    [Fact]
    public void Disconnect_ForgetsPauseAndCancelsPendingTransition()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PauseCalls);

        h.DeviceManager.Publish(DeviceState.Disconnected);
        h.Publish(WearState.Worn); // reconnect: new baseline
        h.Time.Advance(PastDebounce);

        Assert.Equal(0, h.Media.PlayCalls);

        h.Media.IsPlaying = true;
        h.Publish(WearState.NotWorn);
        h.DeviceManager.Publish(DeviceState.Disconnected);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PauseCalls);
    }

    // ── Media commands in flight (#49): gates hold a command; opening one runs what waits for it synchronously ──

    [Fact]
    public void PutBackOnWhilePauseIsInFlight_ResumesAfterwards()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        var pause = h.Media.PauseGate = new TestGate();
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PauseCalls); // pause started and is held
        Assert.True(h.Media.IsPlaying);

        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(0, h.Media.PlayCalls); // resume waits for the pause

        pause.Open();

        Assert.Equal(1, h.Media.PlayCalls);
        Assert.True(h.Media.IsPlaying);
        Assert.Equal(1, h.Media.PauseCalls);
    }

    [Fact]
    public void FlapWhilePauseIsInFlight_OnlyTheLatestTransitionRuns()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        var pause = h.Media.PauseGate = new TestGate();
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce); // pause held

        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce); // waits ...
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce); // ... and is replaced: taken off again

        pause.Open();

        Assert.Equal(0, h.Media.PlayCalls);
        Assert.Equal(1, h.Media.PauseCalls); // nothing plays any more: not paused twice
        Assert.False(h.Media.IsPlaying);

        // The replaced resume did not consume "we paused": putting the headset on now resumes.
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PlayCalls);
        Assert.True(h.Media.IsPlaying);
    }

    [Fact]
    public void TakenOffWhileResumeIsInFlight_PausesAfterwards()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PauseCalls);

        var play = h.Media.PlayGate = new TestGate();
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PlayCalls); // resume started and is held

        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.PauseCalls); // pause waits for the resume

        play.Open();

        Assert.Equal(2, h.Media.PauseCalls);
        Assert.False(h.Media.IsPlaying);
    }

    [Fact]
    public void DisconnectWhilePauseIsInFlight_DropsWaitingResumeAndForgetsPause()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        var pause = h.Media.PauseGate = new TestGate();
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce); // pause held
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce); // resume waits

        h.DeviceManager.Publish(DeviceState.Disconnected);
        pause.Open();

        Assert.Equal(0, h.Media.PlayCalls);
        Assert.False(h.Media.IsPlaying);

        // After reconnecting, the pause of the old connection is not resumed.
        h.Publish(WearState.Worn); // baseline
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(0, h.Media.PlayCalls);
    }

    [Fact]
    public void DisposeWhilePauseIsInFlight_DoesNotResume()
    {
        var h = new Harness();
        h.Media.IsPlaying = true;
        var pause = h.Media.PauseGate = new TestGate();
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce); // pause held
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce); // resume waits

        h.Dispose();
        pause.Open();

        Assert.Equal(1, h.Media.PauseCalls);
        Assert.Equal(0, h.Media.PlayCalls);
    }

    [Fact]
    public void FailingPauseInFlight_StillRunsTheWaitingTransition()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        var pause = h.Media.PauseGate = new TestGate();
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce); // pause held
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce); // resume waits

        pause.Fail(new InvalidOperationException("media session gone"));

        Assert.Equal(0, h.Media.PlayCalls); // we did not pause, so nothing is resumed ...
        h.Media.PauseGate = null;
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(2, h.Media.PauseCalls); // ... and later transitions still run
        Assert.False(h.Media.IsPlaying);
    }

    [Fact]
    public void ThrowingMediaController_DoesNotStopLaterTransitions()
    {
        using var h = new Harness();
        h.Media.IsPlaying = true;
        h.Media.IsPlayingFailure = new InvalidOperationException("media session gone");
        h.Publish(WearState.Worn);

        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(1, h.Media.IsPlayingCalls);
        Assert.Equal(0, h.Media.PauseCalls);

        h.Media.IsPlayingFailure = null;
        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        h.Publish(WearState.NotWorn);
        h.Time.Advance(PastDebounce);

        Assert.Equal(1, h.Media.PauseCalls);
        Assert.False(h.Media.IsPlaying);
    }

    [Fact]
    public void ConnectedAtStart_UsesCurrentStateAsBaseline()
    {
        var h = new Harness(start: false);
        h.Media.IsPlaying = true;
        h.Publish(WearState.NotWorn);

        h.Automation.Start();
        h.Time.Advance(PastDebounce);
        Assert.Equal(0, h.Media.PauseCalls);

        h.Publish(WearState.Worn);
        h.Time.Advance(PastDebounce);
        Assert.Equal(0, h.Media.PlayCalls); // we never paused
        h.Dispose();
    }

    [Fact]
    public void Dispose_UnsubscribesAndStopsTimer()
    {
        var h = new Harness();
        h.Media.IsPlaying = true;
        h.Publish(WearState.Worn);
        h.Publish(WearState.NotWorn);
        Assert.Equal(1, h.Time.ActiveTimers);

        h.Dispose();
        h.Time.Advance(PastDebounce);

        Assert.Equal(0, h.DeviceManager.Subscribers);
        Assert.Equal(0, h.Time.ActiveTimers);
        Assert.Equal(0, h.Media.PauseCalls);
    }

    private sealed class Harness : IDisposable
    {
        public Harness(bool start = true)
        {
            Automation = new WearDetectionAutomation(DeviceManager, Media, Settings, Time);
            if (start)
                Automation.Start();
        }

        public FakeDeviceManager DeviceManager { get; } = new();
        public FakeMediaController Media { get; } = new();
        public FakeSettingsService Settings { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public WearDetectionAutomation Automation { get; }

        public void Publish(WearState wear, int battery = 80) =>
            DeviceManager.Publish(new DeviceState
            {
                IsConnected = true,
                Name = "Simon’s AirPods Max",
                Model = AirPodsModel.AirPodsMax,
                Wear = wear,
                Battery = new BatteryStatus { Headset = new BatteryLevel(battery, false) },
            });

        public void Dispose() => Automation.Dispose();
    }
}
