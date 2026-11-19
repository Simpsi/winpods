using System.Reflection;

namespace WinPods.Core.Tests;

// TEMPORARY (issue #49): evidence for the PR, removed again before merge.

[CollectionDefinition(nameof(FlakinessProbe), DisableParallelization = true)]
public sealed class FlakinessProbe
{
}

/// <summary>
/// The tests that hold async fakes with gates must pass while the thread pool is completely starved: they never wait
/// for it. (The previous commit showed that the original test pattern does not resume under the same starvation.)
/// Runs alone (non-parallel collection) so the starvation does not affect other tests.
/// </summary>
[Collection(nameof(FlakinessProbe))]
public class FlakinessProbeTests
{
    private static readonly string[] GatedTests =
    {
        nameof(WearDetectionAutomationTests.PutBackOnWhilePauseIsInFlight_ResumesAfterwards),
        nameof(WearDetectionAutomationTests.FlapWhilePauseIsInFlight_OnlyTheLatestTransitionRuns),
        nameof(WearDetectionAutomationTests.TakenOffWhileResumeIsInFlight_PausesAfterwards),
        nameof(WearDetectionAutomationTests.DisconnectWhilePauseIsInFlight_DropsWaitingResumeAndForgetsPause),
        nameof(WearDetectionAutomationTests.DisposeWhilePauseIsInFlight_DoesNotResume),
        nameof(WearDetectionAutomationTests.FailingPauseInFlight_StillRunsTheWaitingTransition),
        nameof(DeviceManagerTests.Aap_WhileConnecting_ReportsReasonThenBecomesAvailable),
        nameof(DeviceManagerTests.AapTransportReconnectingOnItsOwn_RunsSetupAgain),
    };

    [Fact]
    public void GatedTests_PassWhileThreadPoolIsStarved()
    {
        using (ThreadPoolStarvation.Start())
        {
            for (var run = 0; run < 100; run++)
            {
                foreach (var name in GatedTests)
                {
                    var method = typeof(WearDetectionAutomationTests).GetMethod(name)
                        ?? typeof(DeviceManagerTests).GetMethod(name)
                        ?? throw new InvalidOperationException(name);
                    var result = method.Invoke(Activator.CreateInstance(method.DeclaringType!), null);
                    if (result is Task task)
                    {
                        // Completed synchronously: nothing waited for the (starved) thread pool.
                        Assert.True(task.IsCompleted, $"{name} did not complete synchronously");
                        task.GetAwaiter().GetResult();
                    }
                }
            }
        }
    }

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

/// <summary>
/// Runs every parameterless test of the automation and DeviceManager test classes 200 times, in parallel with the rest
/// of the suite (default collection per class), to show they pass repeatedly under load.
/// </summary>
public class FlakinessRepeatTests
{
    public static TheoryData<int> Runs()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < 200; i++)
            data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task AutomationAndDeviceManagerTests_PassRepeatedly(int run)
    {
        _ = run;
        var types = new[]
        {
            typeof(WearDetectionAutomationTests),
            typeof(DeviceManagerTests),
            typeof(AudioAutomationTests),
            typeof(LowBatteryNotifierTests),
        };
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.GetCustomAttribute<FactAttribute>() is null || method.GetParameters().Length != 0)
                    continue;

                var result = method.Invoke(Activator.CreateInstance(type), null);
                if (result is Task task)
                    await task;
            }
        }
    }
}
