using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WinPods.App.Native;
using WinPods.App.ViewModels;

namespace WinPods.App.Views;

/// <summary>
/// Control Center style flyout anchored above the notification area. Opens with a 220 ms fade + 8 px slide,
/// closes with a 150 ms fade when it loses activation or on Esc (instant when Windows animations are off).
/// Keyboard focus moves to the first control on open and goes back to the previous window on Esc / Alt+F4.
/// The window is hidden, never closed, so it can be reopened cheaply.
/// </summary>
public partial class FlyoutWindow : Window
{
    private const double EdgeGap = 12;       // DIPs between the card and the work-area edges (Windows 11 flyout spacing)
    private const double SlideDistance = 8;  // DESIGN: fade + 8 px slide
    private static readonly Duration OpenDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly Duration CloseDuration = new(TimeSpan.FromMilliseconds(150));

    // A tray click first deactivates (and so hides) an open flyout; that same click must not reopen it.
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(400);

    private readonly TranslateTransform _slide = new();
    private DateTime _lastHiddenUtc = DateTime.MinValue;
    private System.Drawing.Point _anchor;
    private IntPtr _returnFocusTo;
    private TaskbarEdge _edge = TaskbarEdge.Bottom;
    private bool _isClosing;
    private int _animationVersion;

    public FlyoutWindow(FlyoutViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Card.RenderTransform = _slide;
        Card.Opacity = 0;

        // Content grew or shrank while open (e.g. the device connected): keep the card anchored to the corner.
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
                PositionNearTray();
        };
    }

    private enum TaskbarEdge
    {
        Bottom,
        Top,
        Left,
        Right,
    }

    /// <summary>Set before <see cref="Application.Shutdown()"/>; otherwise closing only hides the flyout.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Visible and not fading out.</summary>
    public bool IsOpen => IsVisible && !_isClosing;

    public void Toggle()
    {
        if (IsOpen)
        {
            HideFlyout();
            return;
        }

        if (DateTime.UtcNow - _lastHiddenUtc < ReopenGuard)
            return;

        ShowFlyout();
    }

    /// <param name="anchorToTray">
    /// Place the flyout on the monitor that hosts the notification area instead of the cursor's monitor. Use it for
    /// keyboard and menu opens, where the cursor can be anywhere.
    /// </param>
    public void ShowFlyout(bool anchorToTray = false)
    {
        if (IsOpen)
        {
            Activate();
            return;
        }

        var wasVisible = IsVisible;
        _isClosing = false;
        _animationVersion++; // cancels a pending hide
        _anchor = anchorToTray ? NotificationAreaAnchor() : System.Windows.Forms.Cursor.Position;
        _returnFocusTo = FocusReturnTarget(anchorToTray);

        if (!wasVisible)
        {
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = 0;
            Show();
            UpdateLayout();
        }

        PositionNearTray();
        Activate();

        // Keyboard users land on the first control. WPF only draws the focus ring after keyboard input, so pointer
        // opens stay clean.
        MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        AnimateIn(fromHidden: !wasVisible);
    }

    public void HideFlyout()
    {
        if (!IsVisible || _isClosing)
            return;

        _isClosing = true;
        _lastHiddenUtc = DateTime.UtcNow;
        var version = ++_animationVersion;

        if (!SystemParameters.ClientAreaAnimation)
        {
            CompleteHide();
            return;
        }

        var fade = new DoubleAnimation(0, CloseDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (version == _animationVersion && _isClosing)
                CompleteHide();
        };
        Card.BeginAnimation(OpacityProperty, fade);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Tool window: no taskbar button and no Alt+Tab entry.
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
            (exStyle | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        HideFlyout();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true; // Alt+F4 just hides; the tray icon owns the lifetime
            Dismiss();
        }

        base.OnClosing(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (IsVisible)
            PositionNearTray();
    }

    /// <summary>
    /// The user closed the flyout from the keyboard: hide it and hand focus back to where it came from. Not used when
    /// it hides because another window took activation (that window keeps focus) or a command opened a window.
    /// </summary>
    private void Dismiss()
    {
        var target = _returnFocusTo;
        _returnFocusTo = IntPtr.Zero;
        HideFlyout();

        if (target != IntPtr.Zero && NativeMethods.IsWindowVisible(target))
            NativeMethods.SetForegroundWindow(target);
    }

    /// <summary>
    /// The window that had focus before the flyout opened. Opened from the tray by keyboard or menu, the foreground
    /// window is WinPods' own hidden tray window by then, so focus goes back to the taskbar (notification area).
    /// </summary>
    private IntPtr FocusReturnTarget(bool fromTray)
    {
        var foreground = NativeMethods.GetForegroundWindow();
        var own = new WindowInteropHelper(this).Handle;
        if (foreground != IntPtr.Zero && foreground != own && NativeMethods.IsWindowVisible(foreground))
            return foreground;

        return fromTray ? NativeMethods.FindWindow(NativeMethods.TaskbarClassName, null) : IntPtr.Zero;
    }

    /// <summary>A point on the taskbar that hosts the notification area (physical pixels).</summary>
    private static System.Drawing.Point NotificationAreaAnchor()
    {
        var taskbar = NativeMethods.FindWindow(NativeMethods.TaskbarClassName, null);
        if (taskbar != IntPtr.Zero && NativeMethods.GetWindowRect(taskbar, out var rect))
            return new System.Drawing.Point(rect.Left + (rect.Right - rect.Left) / 2, rect.Top + (rect.Bottom - rect.Top) / 2);

        // No taskbar (e.g. Explorer restarting): the notification area lives on the primary monitor.
        var primary = System.Windows.Forms.Screen.PrimaryScreen?.Bounds;
        return primary is { } bounds
            ? new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2)
            : System.Windows.Forms.Cursor.Position;
    }

    private void CompleteHide()
    {
        Hide();
        _isClosing = false;
        Card.BeginAnimation(OpacityProperty, null);
        Card.Opacity = 0;
    }

    private void AnimateIn(bool fromHidden)
    {
        var offset = _edge == TaskbarEdge.Top ? -SlideDistance : SlideDistance;

        if (!SystemParameters.ClientAreaAnimation)
        {
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = 1;
            _slide.BeginAnimation(TranslateTransform.YProperty, null);
            _slide.Y = 0;
            return;
        }

        if (fromHidden)
        {
            _slide.BeginAnimation(TranslateTransform.YProperty, null);
            _slide.Y = offset;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, OpenDuration) { EasingFunction = ease });
        _slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, OpenDuration) { EasingFunction = ease });
    }

    /// <summary>
    /// Places the card <see cref="EdgeGap"/> DIPs from the work-area corner next to the notification area, on the
    /// monitor of the anchor point (the cursor, or the taskbar for keyboard and menu opens). Works in physical
    /// pixels (the app is per-monitor DPI aware).
    /// </summary>
    private void PositionNearTray()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var screen = System.Windows.Forms.Screen.FromPoint(_anchor);
        var work = screen.WorkingArea;
        var bounds = screen.Bounds;
        var dpi = VisualTreeHelper.GetDpi(this);

        int ToPxX(double dip) => (int)Math.Round(dip * dpi.DpiScaleX);
        int ToPxY(double dip) => (int)Math.Round(dip * dpi.DpiScaleY);

        var width = ToPxX(ActualWidth);
        var height = ToPxY(ActualHeight);
        var shadow = Card.Margin; // transparent room around the card

        _edge = work.Top > bounds.Top ? TaskbarEdge.Top
            : work.Left > bounds.Left ? TaskbarEdge.Left
            : work.Right < bounds.Right ? TaskbarEdge.Right
            : TaskbarEdge.Bottom;

        var x = _edge == TaskbarEdge.Left
            ? work.Left + ToPxX(EdgeGap) - ToPxX(shadow.Left)
            : work.Right - ToPxX(EdgeGap) - (width - ToPxX(shadow.Right));
        var y = _edge == TaskbarEdge.Top
            ? work.Top + ToPxY(EdgeGap) - ToPxY(shadow.Top)
            : work.Bottom - ToPxY(EdgeGap) - (height - ToPxY(shadow.Bottom));

        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }
}
