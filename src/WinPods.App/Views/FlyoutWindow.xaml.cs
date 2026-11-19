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

    public void ShowFlyout()
    {
        if (IsOpen)
        {
            Activate();
            return;
        }

        var wasVisible = IsVisible;
        _isClosing = false;
        _animationVersion++; // cancels a pending hide
        _anchor = System.Windows.Forms.Cursor.Position;

        if (!wasVisible)
        {
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = 0;
            Show();
            UpdateLayout();
        }

        PositionNearTray();
        Activate();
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
            HideFlyout();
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
            HideFlyout();
        }

        base.OnClosing(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (IsVisible)
            PositionNearTray();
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
    /// monitor where the flyout was invoked. Works in physical pixels (the app is per-monitor DPI aware).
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
