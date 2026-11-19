using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Tests.Fakes;
using Xunit.Abstractions;

namespace WinPods.Core.Tests;

// TEMPORARY (issue #49): evidence for the PR, removed again before merge.

[CollectionDefinition(nameof(FlakinessProbe), DisableParallelization = true)]
public sealed class FlakinessProbe
{
}

/// <summary>
/// Reproduces the CI failure of <c>WearDetectionAutomationTests.PutBackOnWhilePauseIsInFlight_ResumesAfterwards</c>
/// (PlayCalls still 0 after the 5 s spin) by starving the thread pool, as a busy CI runner does at the start of a test
/// run. Runs alone (non-parallel collection) so the starvation does not affect other tests.
/// </summary>
[Collection(nameof(FlakinessProbe))]
public class FlakinessProbeTests
{
    private static readonly TimeSpan PastDebounce = WearDetectionAutomation.Debounce + TimeSpan.FromMilliseconds(100);

    private readonly ITestOutputHelper _output;

    public FlakinessProbeTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void OriginalTestPattern_DoesNotResumeWhileThreadPoolIsStarved()
    {
        var deviceManager = new FakeDeviceManager();
        var media = new FakeMediaController { IsPlaying = true };
        var time = new FakeTimeProvider();
        using var automation = new WearDetectionAutomation(deviceManager, media, new FakeSettingsService(), time);
        automation.Start();

        // Exactly the original test up to the release of the gate.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        media.Gate = gate;
        Publish(deviceManager, WearState.Worn);
        Publish(deviceManager, WearState.NotWorn);
        time.Advance(PastDebounce); // pause starts and blocks
        Publish(deviceManager, WearState.Worn);
        time.Advance(PastDebounce); // resume waits for the pause

        bool resumedWhileStarved;
        using (ThreadPoolStarvation.Start())
        {
            gate.SetResult();
            resumedWhileStarved = SpinWait.SpinUntil(() => media.PlayCalls == 1, TimeSpan.FromSeconds(3));
            _output.WriteLine($"While starved: PauseCalls={media.PauseCalls}, IsPlaying={media.IsPlaying}, PlayCalls={media.PlayCalls}");
        }

        // Same symptom as CI: the resume never ran within the spin, because it waits for a thread-pool thread...
        Assert.False(resumedWhileStarved);

        // ...and it runs as soon as the pool has a free thread: the automation's logic itself is right.
        Assert.True(SpinWait.SpinUntil(() => media.PlayCalls == 1 && media.IsPlaying, TimeSpan.FromSeconds(60)));
        _output.WriteLine($"After the starvation: PauseCalls={media.PauseCalls}, IsPlaying={media.IsPlaying}, PlayCalls={media.PlayCalls}");
    }

    private static void Publish(FakeDeviceManager deviceManager, WearState wear) =>
        deviceManager.Publish(new DeviceState
        {
            IsConnected = true,
            Name = "Simon’s AirPods Max",
            Model = AirPodsModel.AirPodsMax,
            Wear = wear,
            Battery = new BatteryStatus { Headset = new BatteryLevel(80, false) },
        });

    /// <summary>Queues many work items that occupy every thread-pool thread until disposed.</summary>
    private sealed class ThreadPoolStarvation : IDisposable
    {
        private int _released;

        public static ThreadPoolStarvation Start(int workItems = 512)
        {
            var starvation = new ThreadPoolStarvation();
            for (var i = 0; i < workItems; i++)
                ThreadPool.QueueUserWorkItem(_ => starvation.Block());
            return starvation;
        }

        // Thread.Sleep is invisible to the pool's blocking detection: only the slow starvation injection adds threads.
        private void Block()
        {
            while (Volatile.Read(ref _released) == 0)
                Thread.Sleep(5);
        }

        public void Dispose() => Volatile.Write(ref _released, 1);
    }
}
