using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Services;

/// <summary>Shows a notification once when battery drops below the configured threshold.</summary>
/// <remarks>
/// The level watched is the lowest known, discharging level of the headset (AirPods Max) or the buds (min of left and
/// right; the case is ignored). One notification per discharge cycle: after notifying, the notifier re-arms only when
/// the low component is charging or the level is back at <see cref="AppSettings.LowBatteryThreshold"/> +
/// <see cref="RearmMargin"/> (charged while disconnected), so flapping between BLE (10 % steps) and exact readings does
/// not notify twice. The first reading at or below the threshold after start-up counts as crossing it.
/// </remarks>
public sealed class LowBatteryNotifier : IDisposable
{
    internal const string Title = "Low battery";

    /// <summary>Percentage points above the threshold at which a discharging level re-arms the notification.</summary>
    internal const int RearmMargin = 10;

    private readonly IDeviceManager _deviceManager;
    private readonly INotificationService _notifications;
    private readonly ISettingsService _settings;

    private readonly object _gate = new();

    // ── Guarded by _gate ─────────────────────────────────────────────────────
    private bool _started;
    private bool _disposed;
    private bool _notified;
    // ─────────────────────────────────────────────────────────────────────────

    public LowBatteryNotifier(IDeviceManager deviceManager, INotificationService notifications, ISettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(deviceManager);
        ArgumentNullException.ThrowIfNull(notifications);
        ArgumentNullException.ThrowIfNull(settings);

        _deviceManager = deviceManager;
        _notifications = notifications;
        _settings = settings;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return;
            _started = true;
        }

        _deviceManager.StateChanged += OnStateChanged;
        OnStateChanged(this, _deviceManager.State);
    }

    public void Dispose()
    {
        bool started;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            started = _started;
        }

        if (started)
            _deviceManager.StateChanged -= OnStateChanged;
    }

    /// <summary>Lowest known level among the headset and the buds that are not charging, and whether any of them charges.</summary>
    internal static (int? Lowest, bool AnyCharging) Evaluate(BatteryStatus battery)
    {
        int? lowest = null;
        var anyCharging = false;
        foreach (var level in new[] { battery.Headset, battery.Left, battery.Right })
        {
            if (level.Percent is not int percent)
                continue;
            if (level.IsCharging)
            {
                anyCharging = true;
                continue;
            }
            if (lowest is null || percent < lowest)
                lowest = percent;
        }
        return (lowest, anyCharging);
    }

    internal static string FormatMessage(DeviceState state, int percent)
    {
        var name = state.Model != AirPodsModel.Unknown
            ? AirPodsModelInfo.GetCapabilities(state.Model).DisplayName
            : string.IsNullOrWhiteSpace(state.Name) ? "AirPods" : state.Name.Trim();
        return $"{name} battery low — {percent} % remaining";
    }

    private void OnStateChanged(object? sender, DeviceState state)
    {
        if (state is null || !state.IsConnected)
            return;

        var (lowest, anyCharging) = Evaluate(state.Battery);
        if (lowest is null && !anyCharging)
            return; // Nothing known.

        var settings = _settings.Current;
        string message;
        lock (_gate)
        {
            if (_disposed)
                return;

            if (lowest is not int percent)
            {
                _notified = false; // Everything known is charging: a new discharge cycle starts.
                return;
            }

            if (percent >= settings.LowBatteryThreshold + RearmMargin)
            {
                _notified = false;
                return;
            }

            if (_notified || percent > settings.LowBatteryThreshold || !settings.LowBatteryNotification)
                return;

            _notified = true;
            message = FormatMessage(state, percent);
        }

        Log.Info($"Low battery notification: {message}");
        try
        {
            _notifications.Show(Title, message);
        }
        catch (Exception ex)
        {
            Log.Error("Failed to show the low battery notification", ex);
        }
    }
}
