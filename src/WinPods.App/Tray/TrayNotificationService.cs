using System.Windows.Threading;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Tray;

/// <summary>
/// <see cref="INotificationService"/> backed by the tray icon's balloon tips (shown as toasts on Windows 10/11, no
/// extra packages or app identity needed). <see cref="Show"/> may be called from any thread — core services such as
/// <c>LowBatteryNotifier</c> react to device events on background threads — and is marshalled to the UI thread.
/// </summary>
public sealed class TrayNotificationService : INotificationService
{
    private readonly TrayIcon _trayIcon;
    private readonly Dispatcher _dispatcher;

    public TrayNotificationService(TrayIcon trayIcon, Dispatcher dispatcher)
    {
        _trayIcon = trayIcon;
        _dispatcher = dispatcher;
    }

    public void Show(string title, string message)
    {
        Log.Info($"Notification: {title} | {message}");

        if (_dispatcher.CheckAccess())
        {
            ShowOnUiThread(title, message);
            return;
        }

        if (!_dispatcher.HasShutdownStarted)
            _dispatcher.InvokeAsync(() => ShowOnUiThread(title, message));
    }

    private void ShowOnUiThread(string title, string message)
    {
        try
        {
            _trayIcon.ShowNotification(title, message);
        }
        catch (Exception ex)
        {
            // Notifications are best effort; never let one take the app down.
            Log.Error("Showing a notification failed", ex);
        }
    }
}
