using System.Text.RegularExpressions;
using System.Windows.Threading;
using WinPods.App.Resources;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Tray;

/// <summary>
/// <see cref="INotificationService"/> backed by the tray icon's balloon tips (shown as toasts on Windows 10/11, no
/// extra packages or app identity needed). <see cref="Show"/> may be called from any thread — core services such as
/// <c>LowBatteryNotifier</c> react to device events on background threads — and is marshalled to the UI thread.
/// Core writes its notifications in English; the known ones are shown in the UI language (<see cref="Localize"/>).
/// </summary>
public sealed class TrayNotificationService : INotificationService
{
    // LowBatteryNotifier's title and message ("AirPods Max battery low — 15 % remaining"), matched instead of changing Core.
    private const string CoreLowBatteryTitle = "Low battery";

    private static readonly Regex CoreLowBatteryMessage = new(
        "^(?<name>.+) battery low — (?<percent>[0-9]+) % remaining$", RegexOptions.CultureInvariant);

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
        (title, message) = Localize(title, message);

        if (_dispatcher.CheckAccess())
        {
            ShowOnUiThread(title, message);
            return;
        }

        if (!_dispatcher.HasShutdownStarted)
            _dispatcher.InvokeAsync(() => ShowOnUiThread(title, message));
    }

    /// <summary>Core's low-battery notification in the UI language; anything else as it is.</summary>
    internal static (string Title, string Message) Localize(string title, string message)
    {
        if (!string.Equals(title, CoreLowBatteryTitle, StringComparison.Ordinal))
            return (title, message);

        var match = CoreLowBatteryMessage.Match(message ?? string.Empty);
        var text = match.Success
            ? L.Format("Notify_LowBattery_Message", match.Groups["name"].Value, match.Groups["percent"].Value)
            : message ?? string.Empty;
        return (L.Get("Notify_LowBattery_Title"), text);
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
