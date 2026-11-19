namespace WinPods.Core.Tests.Fakes;

/// <summary>
/// Holds an async fake operation until the test opens the gate. Opening runs everything that waits on the gate,
/// including <c>ConfigureAwait(false)</c> continuations in production code, synchronously on the calling thread before
/// <see cref="Open"/> returns, so the test asserts right afterwards: no waiting, polling or timeouts.
/// </summary>
internal sealed class TestGate
{
    // Synchronous continuations on purpose: no TaskCreationOptions.RunContinuationsAsynchronously.
    private readonly TaskCompletionSource _completion = new();

    public Task Task => _completion.Task;

    public void Open() => Inline.Run(() => _completion.SetResult());

    public void Fail(Exception exception) => Inline.Run(() => _completion.SetException(exception));
}

/// <summary>Like <see cref="TestGate"/>, completing the held operation with a result.</summary>
internal sealed class TestGate<T>
{
    private readonly TaskCompletionSource<T> _completion = new();

    public Task<T> Task => _completion.Task;

    public void Open(T result) => Inline.Run(() => _completion.SetResult(result));
}

internal static class Inline
{
    /// <summary>
    /// Runs <paramref name="action"/> without a <see cref="SynchronizationContext"/>. The runtime runs a task's
    /// continuations inline only when the completing thread has no custom context; xUnit installs one on test threads,
    /// which would push every continuation to the thread pool and make the test depend on its scheduling.
    /// </summary>
    public static void Run(Action action)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            action();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}

/// <summary>Queues tasks until the test runs them with <see cref="RunPending"/> on its own thread.</summary>
internal sealed class ManualTaskScheduler : TaskScheduler
{
    private readonly object _gate = new();
    private readonly Queue<Task> _queue = new();

    public int Pending
    {
        get
        {
            lock (_gate)
                return _queue.Count;
        }
    }

    /// <summary>Runs queued tasks, including tasks they queue, until none is left. Returns how many ran.</summary>
    public int RunPending()
    {
        var count = 0;
        while (true)
        {
            Task task;
            lock (_gate)
            {
                if (_queue.Count == 0)
                    return count;
                task = _queue.Dequeue();
            }

            Inline.Run(() => TryExecuteTask(task));
            count++;
        }
    }

    protected override void QueueTask(Task task)
    {
        lock (_gate)
            _queue.Enqueue(task);
    }

    // Never inline: queued work runs only when the test says so.
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task> GetScheduledTasks()
    {
        lock (_gate)
            return _queue.ToArray();
    }
}
