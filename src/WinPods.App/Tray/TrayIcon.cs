using WinPods.App.Theme;
using WinPods.App.ViewModels;
using WinPods.Core.Models;

namespace WinPods.App.Tray;

/// <summary>
/// Notification-area icon. Left click toggles the flyout; right click opens a menu (Settings…, Quit WinPods).
/// Also shows WinPods' notifications as balloon tips, which Windows 10/11 present as toasts.
/// WinForms <see cref="System.Windows.Forms.NotifyIcon"/> is used only here and is fully qualified on purpose.
/// Create, update and dispose on the UI thread.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    // NotifyIcon.Text throws above its limit; stay under the most conservative one.
    private const int MaxTooltipLength = 63;

    // NOTIFYICONDATA szInfoTitle / szInfo buffer sizes, minus the terminator.
    private const int MaxBalloonTitleLength = 63;
    private const int MaxBalloonTextLength = 255;

    // Ignored since Windows Vista (the system decides how long a notification stays), but must be positive.
    private const int BalloonTimeoutMs = 5000;

    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly System.Windows.Forms.ContextMenuStrip _menu;
    private System.Drawing.Icon? _icon;
    private bool _connected;
    private bool _disposed;

    public TrayIcon()
    {
        _menu = new System.Windows.Forms.ContextMenuStrip();
        _menu.Items.Add("Settings…", null, (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty));
        _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _menu.Items.Add("Quit WinPods", null, (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty));

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "WinPods",
            ContextMenuStrip = _menu,
        };
        _notifyIcon.MouseClick += OnMouseClick;
        _notifyIcon.BalloonTipClicked += OnBalloonTipClicked;

        RefreshIcon();
        _notifyIcon.Visible = true;
    }

    /// <summary>Left click on the icon.</summary>
    public event EventHandler? Clicked;

    public event EventHandler? SettingsRequested;

    public event EventHandler? QuitRequested;

    /// <summary>The user clicked a notification shown with <see cref="ShowNotification"/>.</summary>
    public event EventHandler? NotificationClicked;

    /// <summary>Updates tooltip and connected/dimmed glyph from a device snapshot.</summary>
    public void Update(DeviceState state)
    {
        if (_disposed)
            return;

        string text;
        if (state.IsConnected)
        {
            var name = string.IsNullOrWhiteSpace(state.Name) ? "AirPods" : state.Name.Trim();
            var battery = DeviceText.PrimaryBattery(state.Battery);
            text = battery.Percent is int percent
                ? $"{name} · {percent}%{(battery.IsCharging ? " · Charging" : string.Empty)}"
                : name;
        }
        else
        {
            text = "WinPods · Not connected";
        }

        _notifyIcon.Text = text.Length > MaxTooltipLength ? text[..MaxTooltipLength] : text;

        if (state.IsConnected != _connected)
        {
            _connected = state.IsConnected;
            RefreshIcon();
        }
    }

    /// <summary>Shows a notification from the tray icon (a toast on Windows 10/11). UI thread only.</summary>
    public void ShowNotification(string title, string message)
    {
        if (_disposed)
            return;

        title = string.IsNullOrWhiteSpace(title) ? "WinPods" : title.Trim();
        message = string.IsNullOrWhiteSpace(message) ? title : message.Trim(); // empty text throws
        _notifyIcon.ShowBalloonTip(
            BalloonTimeoutMs,
            Truncate(title, MaxBalloonTitleLength),
            Truncate(message, MaxBalloonTextLength),
            System.Windows.Forms.ToolTipIcon.None);
    }

    /// <summary>Re-renders the glyph (call when the taskbar theme changes).</summary>
    public void RefreshIcon()
    {
        if (_disposed)
            return;

        var previous = _icon;
        _icon = TrayIconRenderer.Render(ThemeManager.SystemUsesLightTheme(), _connected);
        _notifyIcon.Icon = _icon;
        previous?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _notifyIcon.MouseClick -= OnMouseClick;
        _notifyIcon.BalloonTipClicked -= OnBalloonTipClicked;
        _notifyIcon.Visible = false; // removes the icon now instead of leaving a ghost until hover
        _notifyIcon.Dispose();
        _menu.Dispose();
        _icon?.Dispose();
    }

    private void OnMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Left)
            Clicked?.Invoke(this, EventArgs.Empty);
    }

    private void OnBalloonTipClicked(object? sender, EventArgs e) => NotificationClicked?.Invoke(this, EventArgs.Empty);

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
}
