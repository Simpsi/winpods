using System.ComponentModel;
using WinPods.App.Native;
using WinPods.App.Resources;
using WinPods.App.Theme;
using WinPods.App.ViewModels;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;

namespace WinPods.App.Tray;

/// <summary>
/// Notification-area icon. Left click toggles the flyout; Enter/Space on the keyboard-focused icon opens it; right
/// click (or Shift+F10) opens a menu whose bold default item, "Open WinPods", is the keyboard path to the flyout.
/// The glyph shows the battery live (<see cref="TrayIconRenderer"/>) at the size the notification area asks for, and
/// is rendered again only when what it shows changes (<see cref="TrayGlyph"/>).
/// The menu is painted in the app's light/dark tokens (<see cref="TrayMenuRenderer"/>), with rounded corners on
/// Windows 11. Also shows WinPods' notifications as balloon tips, which Windows 10/11 present as toasts.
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

    // Menu rows: WinForms' own row is 20 logical px for 9 pt text; this padding brings it to 32 (Windows 11 menus).
    private const int MenuRowPadding = 6;

    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly System.Windows.Forms.ContextMenuStrip _menu;
    private readonly System.Drawing.Font _menuFont;
    private readonly System.Drawing.Font _defaultItemFont;
    private readonly TrayDisplayWatcher _displayWatcher;

    // The current HICON, owned here (DestroyIcon on replace and dispose), and the Icon that lends it to NotifyIcon:
    // Icon.FromHandle does not own the handle, so disposing it never destroys an icon the shell may still copy.
    private SafeIconHandle? _iconHandle;
    private System.Drawing.Icon? _icon;
    private TrayGlyph? _glyph;
    private TrayGlyphPalette _glyphPalette;
    private TrayMenuPalette? _menuPalette;
    private bool _connected;
    private BatteryLevel _battery = BatteryLevel.Unknown;
    private bool _showBattery = true;
    private bool _keyboardActivation;
    private bool _disposed;

    public TrayIcon()
    {
        _menuFont = new System.Drawing.Font("Segoe UI", 9f);
        _defaultItemFont = new System.Drawing.Font(_menuFont, System.Drawing.FontStyle.Bold);

        _menu = new System.Windows.Forms.ContextMenuStrip
        {
            Font = _menuFont,
            ShowImageMargin = false,
            ShowCheckMargin = false,
        };
        // Bold first item = the default action (Windows convention), and the keyboard path to the flyout.
        _menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(L.Get("Tray_Open"), null,
            (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty)) { Font = _defaultItemFont });
        _menu.Items.Add(L.Get("Tray_Settings"), null, (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty));
        _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _menu.Items.Add(L.Get("Tray_Quit"), null, (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty));
        _menu.Opening += OnMenuOpening;
        _menu.HandleCreated += OnMenuHandleCreated;
        RefreshMenuTheme();

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "WinPods",
            ContextMenuStrip = _menu,
        };
        _notifyIcon.MouseDown += OnMouseDown;
        _notifyIcon.MouseClick += OnMouseClick;
        _notifyIcon.BalloonTipClicked += OnBalloonTipClicked;

        _glyphPalette = ReadGlyphPalette();
        RenderIfChanged();
        _notifyIcon.Visible = true;

        // DPI, display and taskbar changes can change the size Windows asks for.
        _displayWatcher = new TrayDisplayWatcher();
        _displayWatcher.Changed += OnDisplayChanged;
    }

    /// <summary>Left mouse click on the icon (toggles the flyout).</summary>
    public event EventHandler? Clicked;

    /// <summary>
    /// "Open WinPods" in the menu, or Enter/Space on the keyboard-focused icon. The cursor can be anywhere, so the
    /// flyout should anchor to the notification area rather than to the cursor.
    /// </summary>
    public event EventHandler? OpenRequested;

    public event EventHandler? SettingsRequested;

    public event EventHandler? QuitRequested;

    /// <summary>The user clicked a notification shown with <see cref="ShowNotification"/>.</summary>
    public event EventHandler? NotificationClicked;

    /// <summary>
    /// "Show battery in tray icon" (General, app-ui.json). Off: the plain headset, as before the battery bar existed.
    /// </summary>
    public bool ShowBattery
    {
        get => _showBattery;
        set
        {
            if (_showBattery == value)
                return;
            _showBattery = value;
            RenderIfChanged();
        }
    }

    /// <summary>Updates the tooltip and the glyph (connection, battery level, charging) from a device snapshot.</summary>
    public void Update(DeviceState state)
    {
        if (_disposed)
            return;

        string text;
        var battery = BatteryLevel.Unknown;
        if (state.IsConnected)
        {
            var name = string.IsNullOrWhiteSpace(state.Name) ? "AirPods" : state.Name.Trim();
            battery = DeviceText.PrimaryBattery(state.Battery);
            text = battery.Percent is not int percent ? name
                : battery.IsCharging ? L.Format("Tray_Tooltip_BatteryCharging", name, percent)
                : L.Format("Tray_Tooltip_Battery", name, percent);
        }
        else
        {
            text = L.Get("Tray_Tooltip_NotConnected");
        }

        _notifyIcon.Text = text.Length > MaxTooltipLength ? text[..MaxTooltipLength] : text;

        _connected = state.IsConnected;
        _battery = battery;
        RenderIfChanged();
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

    /// <summary>
    /// Re-reads the taskbar colors (light/dark taskbar, High Contrast) and re-renders the glyph if they changed. Call on
    /// every theme or personalization change: the taskbar can switch independently of the app theme.
    /// </summary>
    public void RefreshIcon()
    {
        if (_disposed)
            return;

        _glyphPalette = ReadGlyphPalette();
        RenderIfChanged();
    }

    /// <summary>
    /// Repaints the menu in the current light/dark tokens (call when the app theme changes). In High Contrast it uses
    /// the system's own menu colors and renderer instead, so the user's theme (and its highlight) is respected.
    /// </summary>
    public void RefreshMenuTheme()
    {
        if (_disposed)
            return;

        if (System.Windows.SystemParameters.HighContrast)
        {
            _menuPalette = null;
            _menu.BackColor = System.Drawing.SystemColors.Menu;
            _menu.ForeColor = System.Drawing.SystemColors.MenuText;
            _menu.Renderer = new System.Windows.Forms.ToolStripSystemRenderer();
            SizeMenuRows();
            if (_menu.IsHandleCreated)
                ApplyMenuChrome();
            return;
        }

        var palette = TrayMenuPalette.FromResources(System.Windows.Application.Current?.Resources);
        _menuPalette = palette;
        _menu.BackColor = palette.Background;
        _menu.ForeColor = palette.Text;
        _menu.Renderer = new TrayMenuRenderer(palette, drawBorder: !WindowEffects.IsWindows11);
        SizeMenuRows(); // before the menu is measured and placed above the taskbar
        if (_menu.IsHandleCreated)
            ApplyMenuChrome();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _displayWatcher.Changed -= OnDisplayChanged;
        _displayWatcher.Dispose();
        _notifyIcon.MouseDown -= OnMouseDown;
        _notifyIcon.MouseClick -= OnMouseClick;
        _notifyIcon.BalloonTipClicked -= OnBalloonTipClicked;
        _menu.Opening -= OnMenuOpening;
        _menu.HandleCreated -= OnMenuHandleCreated;
        _notifyIcon.Visible = false; // removes the icon now instead of leaving a ghost until hover
        _notifyIcon.Dispose();
        _menu.Dispose();
        _defaultItemFont.Dispose();
        _menuFont.Dispose();
        _icon?.Dispose();       // borrowed: leaves the HICON alone
        _iconHandle?.Dispose(); // DestroyIcon, after the shell no longer shows it
    }

    private static TrayGlyphPalette ReadGlyphPalette() =>
        TrayGlyphPalette.ForTaskbar(System.Windows.SystemParameters.HighContrast, ThemeManager.SystemUsesLightTheme());

    /// <summary>
    /// Renders a new icon only when what it shows changed (5 % battery steps, charging, low, connection, size, colors).
    /// The size is read every time, so a DPI change is picked up by the next device update at the latest. The old HICON
    /// is destroyed after NotifyIcon handed the new one to the shell, which keeps its own copy.
    /// </summary>
    private void RenderIfChanged()
    {
        if (_disposed)
            return;

        var glyph = TrayGlyph.Create(Taskbar.NotificationIconSize(), _glyphPalette, _connected, _showBattery, _battery);
        if (glyph == _glyph)
            return;

        SafeIconHandle handle;
        try
        {
            handle = TrayIconRenderer.Render(glyph);
        }
        catch (Exception ex)
        {
            // GDI+ out of handles or memory: keep the icon that is showing rather than none.
            Log.Error("Rendering the tray icon failed", ex);
            return;
        }

        var previousIcon = _icon;
        var previousHandle = _iconHandle;
        _iconHandle = handle;
        _icon = System.Drawing.Icon.FromHandle(handle.DangerousGetHandle());
        _glyph = glyph;
        _notifyIcon.Icon = _icon;
        previousIcon?.Dispose();
        previousHandle?.Dispose();
    }

    private void OnDisplayChanged(object? sender, EventArgs e) => RenderIfChanged();

    /// <summary>
    /// WinForms never opts in to NOTIFYICON_VERSION_4, so the shell reports Enter/Space on the keyboard-focused icon
    /// as a synthetic mouse click (a right click per the Shell_NotifyIcon docs). A real click always has a mouse
    /// button down at this point and never Enter/Space, so the physical key state tells the two apart. If the shell
    /// only reports the key after it is released, the menu opens instead, and its default item opens WinPods.
    /// </summary>
    private static bool IsKeyboardActivation() =>
        (NativeMethods.IsKeyDown(NativeMethods.VK_RETURN) || NativeMethods.IsKeyDown(NativeMethods.VK_SPACE))
        && !NativeMethods.IsKeyDown(NativeMethods.VK_LBUTTON)
        && !NativeMethods.IsKeyDown(NativeMethods.VK_RBUTTON);

    private void OnMouseDown(object? sender, System.Windows.Forms.MouseEventArgs e) =>
        _keyboardActivation = IsKeyboardActivation();

    private void OnMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button != System.Windows.Forms.MouseButtons.Left)
            return;

        if (_keyboardActivation)
        {
            _keyboardActivation = false;
            OpenRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        Clicked?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised by WinForms on WM_RBUTTONUP, before the menu shows: Enter/Space opens WinPods instead.</summary>
    private void OnMenuOpening(object? sender, CancelEventArgs e)
    {
        var keyboard = _keyboardActivation || IsKeyboardActivation();
        _keyboardActivation = false;
        if (!keyboard)
        {
            SizeMenuRows(); // no-op unless the DPI changed since the last open
            return;
        }

        e.Cancel = true;
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>32 px rows at the menu's current DPI (WinForms adds item padding to its own row height).</summary>
    private void SizeMenuRows()
    {
        var padding = (int)Math.Round(MenuRowPadding * _menu.DeviceDpi / 96.0);
        foreach (System.Windows.Forms.ToolStripItem item in _menu.Items)
        {
            var rowPadding = new System.Windows.Forms.Padding(0, padding, 0, padding);
            if (item is System.Windows.Forms.ToolStripMenuItem && item.Padding != rowPadding)
                item.Padding = rowPadding;
        }
    }

    private void OnMenuHandleCreated(object? sender, EventArgs e) => ApplyMenuChrome();

    /// <summary>Windows 11: small rounded corners like native menus, with the DWM border in the token color.</summary>
    private void ApplyMenuChrome()
    {
        if (!WindowEffects.IsWindows11)
            return;

        WindowEffects.SetCorners(_menu.Handle, WindowCorner.RoundSmall);
        if (_menuPalette is { } palette)
        {
            WindowEffects.SetBorderColor(_menu.Handle,
                System.Windows.Media.Color.FromRgb(palette.Border.R, palette.Border.G, palette.Border.B));
        }
    }

    private void OnBalloonTipClicked(object? sender, EventArgs e) => NotificationClicked?.Invoke(this, EventArgs.Empty);

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
}
