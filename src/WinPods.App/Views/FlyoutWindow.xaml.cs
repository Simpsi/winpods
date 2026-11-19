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
/// <para>
/// Placement: next to the taskbar edge reported by <see cref="Taskbar"/> (auto-hide included), never taller than the
/// work area; when the content does not fit, the tiles below the device hero scroll and the hero stays visible.
/// </para>
/// </summary>
public partial class FlyoutWindow : Window
{
    private const double EdgeGap = 12;       // DIPs between the card and the work-area edges (Windows 11 flyout spacing)
    private const double SlideDistance = 8;  // DESIGN: fade + 8 px slide
    private const double MinCardHeight = 200; // never cap below this, even on absurd work areas
    private const double AutoHideTaskbarFallback = 48; // DIPs, when an auto-hide taskbar reports no thickness
    private static readonly Duration OpenDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly Duration CloseDuration = new(TimeSpan.FromMilliseconds(150));

    // A tray click first deactivates (and so hides) an open flyout; that same click must not reopen it.
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(400);

    private readonly TranslateTransform _slide = new();
    private DateTime _lastHiddenUtc = DateTime.MinValue;
    private System.Drawing.Point _anchor;
    private IntPtr _returnFocusTo;
    private TaskbarEdge _edge = TaskbarEdge.Bottom;
    private System.Drawing.Rectangle _area; // usable area on the flyout's monitor (physical pixels), set per open
    private bool _isClosing;
    private int _animationVersion;

    public FlyoutWindow(FlyoutViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Card.RenderTransform = _slide;
        Card.Opacity = 0;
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
    /// every open that does not come from a click on the tray icon (keyboard, menu, notification, start-up), where the
    /// cursor can be anywhere.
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
        }

        // Cap the height for this monitor before measuring, so a tall card scrolls instead of leaving the screen.
        ResolvePlacement();
        UpdateMaxHeight();
        UpdateLayout();
        PositionNearTray(new Size(ActualWidth, ActualHeight));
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
        if (!IsVisible)
            return;

        // The cap is in DIPs, so it changes with the scale; the new size then re-anchors in OnRenderSizeChanged.
        ResolvePlacement();
        UpdateMaxHeight();
        PositionNearTray(new Size(ActualWidth, ActualHeight));
    }

    /// <summary>
    /// The content grew or shrank (e.g. the device connected while open). Runs during layout, before WPF's
    /// SizeToContent resize (HwndSource, on LayoutUpdated, which keeps the top-left corner) and before the frame is
    /// rendered: moving to the position for the new size here keeps the card's bottom edge anchored to the corner
    /// instead of growing past it and jumping back. The size itself is left to WPF; resizing the window from outside
    /// would turn SizeToContent off.
    /// </summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (IsVisible && !_area.IsEmpty)
            PositionNearTray(sizeInfo.NewSize);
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
        if (Taskbar.Query() is { } info)
            return CenterOf(info.Bounds);

        var taskbar = NativeMethods.FindWindow(NativeMethods.TaskbarClassName, null);
        if (taskbar != IntPtr.Zero && NativeMethods.GetWindowRect(taskbar, out var rect))
            return CenterOf(System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));

        // No taskbar (e.g. Explorer restarting): the notification area lives on the primary monitor.
        var primary = System.Windows.Forms.Screen.PrimaryScreen?.Bounds;
        return primary is { } bounds ? CenterOf(bounds) : System.Windows.Forms.Cursor.Position;
    }

    private static System.Drawing.Point CenterOf(System.Drawing.Rectangle rect) =>
        new(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);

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
    /// Picks the monitor of the anchor point (the cursor, or the taskbar for keyboard and menu opens), the taskbar
    /// edge and the area the card must stay inside. The edge comes from <see cref="Taskbar"/> when the taskbar is on
    /// that monitor; an auto-hide taskbar leaves the work area at full size, so its thickness is taken off that edge
    /// to keep the card clear of the revealed taskbar. Physical pixels (the app is per-monitor DPI aware).
    /// </summary>
    private void ResolvePlacement()
    {
        var screen = System.Windows.Forms.Screen.FromPoint(_anchor);
        var work = screen.WorkingArea;
        var bounds = screen.Bounds;

        // Fallback for a taskbar on another monitor or unreadable: whichever edge the work area is short of.
        var edge = work.Top > bounds.Top ? TaskbarEdge.Top
            : work.Left > bounds.Left ? TaskbarEdge.Left
            : work.Right < bounds.Right ? TaskbarEdge.Right
            : TaskbarEdge.Bottom;
        var area = work;

        if (Taskbar.Query() is { } taskbar
            && System.Windows.Forms.Screen.FromRectangle(taskbar.Bounds).DeviceName == screen.DeviceName)
        {
            edge = taskbar.Edge;
            if (taskbar.AutoHide)
                area = ExcludeAutoHideTaskbar(work, taskbar);
        }

        _edge = edge;
        _area = area;
    }

    private System.Drawing.Rectangle ExcludeAutoHideTaskbar(System.Drawing.Rectangle work, TaskbarInfo taskbar)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var vertical = taskbar.Edge is TaskbarEdge.Left or TaskbarEdge.Right;
        var thickness = vertical ? taskbar.Bounds.Width : taskbar.Bounds.Height;
        if (thickness < 8) // reported as the hidden sliver: assume the Windows 11 taskbar height
            thickness = (int)Math.Round(AutoHideTaskbarFallback * (vertical ? dpi.DpiScaleX : dpi.DpiScaleY));

        return taskbar.Edge switch
        {
            TaskbarEdge.Top => System.Drawing.Rectangle.FromLTRB(work.Left, work.Top + thickness, work.Right, work.Bottom),
            TaskbarEdge.Left => System.Drawing.Rectangle.FromLTRB(work.Left + thickness, work.Top, work.Right, work.Bottom),
            TaskbarEdge.Right => System.Drawing.Rectangle.FromLTRB(work.Left, work.Top, work.Right - thickness, work.Bottom),
            _ => System.Drawing.Rectangle.FromLTRB(work.Left, work.Top, work.Right, work.Bottom - thickness),
        };
    }

    /// <summary>
    /// The window may be as tall as the usable area minus <see cref="EdgeGap"/> at both ends, plus the transparent
    /// shadow margin around the card. Beyond that, the content's ScrollViewer scrolls.
    /// </summary>
    private void UpdateMaxHeight()
    {
        if (_area.IsEmpty)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var shadow = Card.Margin;
        var cardHeight = Math.Max(MinCardHeight, _area.Height / dpi.DpiScaleY - 2 * EdgeGap);
        var maxHeight = cardHeight + shadow.Top + shadow.Bottom;
        if (Math.Abs(MaxHeight - maxHeight) > 0.5)
            MaxHeight = maxHeight;
    }

    /// <summary>
    /// Places the card <see cref="EdgeGap"/> DIPs from the corner of the usable area next to the notification area,
    /// for a window of <paramref name="size"/> DIPs. Never above the top of the area, so the device hero stays on
    /// screen even while a DPI change is still being applied.
    /// </summary>
    private void PositionNearTray(Size size)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _area.IsEmpty || size.Width <= 0 || size.Height <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        int ToPxX(double dip) => (int)Math.Round(dip * dpi.DpiScaleX);
        int ToPxY(double dip) => (int)Math.Round(dip * dpi.DpiScaleY);

        var width = ToPxX(size.Width);
        var height = ToPxY(size.Height);
        var shadow = Card.Margin; // transparent room around the card
        var area = _area;
        var top = area.Top + ToPxY(EdgeGap) - ToPxY(shadow.Top);

        var x = _edge == TaskbarEdge.Left
            ? area.Left + ToPxX(EdgeGap) - ToPxX(shadow.Left)
            : area.Right - ToPxX(EdgeGap) - (width - ToPxX(shadow.Right));
        var y = _edge == TaskbarEdge.Top
            ? top
            : Math.Max(top, area.Bottom - ToPxY(EdgeGap) - (height - ToPxY(shadow.Bottom)));

        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }
}
