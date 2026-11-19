using WinPods.Core.Diagnostics;

namespace WinPods.Platform.Windows;

/// <summary>Rate-limits warnings from code that runs repeatedly (polling, per-call queries) to one per interval.</summary>
internal sealed class LogThrottle
{
    private readonly long _intervalTicks;
    private long _lastTicks;

    public LogThrottle(TimeSpan interval) => _intervalTicks = interval.Ticks;

    public void Warn(string message)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastTicks);
        if (last != 0 && now - last < _intervalTicks) return;
        if (Interlocked.CompareExchange(ref _lastTicks, now, last) != last) return;
        Log.Warn(message);
    }
}
