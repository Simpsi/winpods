using WinPods.App.Theme;
using WinPods.App.ViewModels;
using WinPods.Core.Models;

namespace WinPods.App.Tray;

/// <summary>
/// Notification-area icon. Left click toggles the flyout; right click opens a menu (Settings…, Quit WinPods).
/// WinForms <see cref="System.Windows.Forms.NotifyIcon"/> is used only here and is fully qualified on purpose.
/// Create, update and dispose on the UI thread.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    // NotifyIcon.Text throws above its limit; stay under the most conservative one.
    private const int MaxTooltipLength = 63;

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

        RefreshIcon();
        _notifyIcon.Visible = true;
    }

    /// <summary>Left click on the icon.</summary>
    public event EventHandler? Clicked;

    public event EventHandler? SettingsRequested;

    public event EventHandler? QuitRequested;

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
}
