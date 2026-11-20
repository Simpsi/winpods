using System.Windows.Threading;
using WinPods.App.Native;

namespace WinPods.App.Tray;

/// <summary>
/// Tells the tray icon when the icon size the notification area asks for may have changed: a hidden top-level window
/// (never shown) that receives WM_DPICHANGED for the primary monitor (it sits at 0, 0, like the notification area),
/// the WM_DISPLAYCHANGE and WM_SETTINGCHANGE broadcasts, and "TaskbarCreated" when Explorer restarts. Bursts are
/// coalesced into one <see cref="Changed"/> on the dispatcher, after the message has returned, so the callback never
/// talks to the shell from inside a message the shell sent. Create and dispose on the UI thread.
/// </summary>
internal sealed class TrayDisplayWatcher : System.Windows.Forms.NativeWindow, IDisposable
{
    // Long enough to swallow a burst of WM_SETTINGCHANGE, short enough to feel immediate.
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);

    private readonly uint _taskbarCreated;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    public TrayDisplayWatcher()
    {
        _taskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Debounce };
        _timer.Tick += OnTick;

        CreateHandle(new System.Windows.Forms.CreateParams
        {
            Caption = "WinPods.TrayDisplay",
            Style = unchecked((int)NativeMethods.WS_POPUP),
            ExStyle = (int)NativeMethods.WS_EX_TOOLWINDOW,
        });
    }

    /// <summary>A DPI, display, system-metric or taskbar change happened (UI thread, debounced).</summary>
    public event EventHandler? Changed;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        DestroyHandle();
    }

    protected override void WndProc(ref System.Windows.Forms.Message m)
    {
        if (m.Msg is NativeMethods.WM_DPICHANGED or NativeMethods.WM_DISPLAYCHANGE or NativeMethods.WM_SETTINGCHANGE
            || (_taskbarCreated != 0 && unchecked((uint)m.Msg) == _taskbarCreated))
        {
            if (!_disposed)
            {
                _timer.Stop(); // restart: the check runs once the burst is over
                _timer.Start();
            }
        }

        base.WndProc(ref m);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (!_disposed)
            Changed?.Invoke(this, EventArgs.Empty);
    }
}
