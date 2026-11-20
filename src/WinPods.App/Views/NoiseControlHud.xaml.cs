using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WinPods.App.Controls;
using WinPods.App.Native;
using WinPods.App.Theme;
using WinPods.App.ViewModels;
using WinPods.Core.Models;

namespace WinPods.App.Views;

/// <summary>
/// The noise-control HUD: fades in (150 ms) at the bottom center of the monitor the user is working on (the
/// foreground window's), stays about 1.2 s, fades out (200 ms); a new message while it is up restarts the clock
/// without fading again. With Windows animations off it appears and disappears at once. Never activated and never
/// hit-tested, so it can't steal focus or a click. Material: translucent on Windows 11 with transparency effects on
/// (<c>HudMaterial</c>), solid <c>FlyoutBackground</c> otherwise and in High Contrast (where the tokens are the
/// system colors). The window is created once and hidden, never closed, between messages.
/// </summary>
public partial class NoiseControlHud : Window, INoiseControlHud
{
    private const double BottomGap = 48; // DIPs between the HUD and the bottom of the work area
    private const double ProblemGlyphOpacity = 0.4;
    private static readonly TimeSpan VisibleDuration = TimeSpan.FromMilliseconds(1200);
    private static readonly Duration FadeInDuration = new(TimeSpan.FromMilliseconds(150));
    private static readonly Duration FadeOutDuration = new(TimeSpan.FromMilliseconds(200));

    private readonly DispatcherTimer _hideTimer;
    private System.Drawing.Rectangle _area; // work area of the HUD's monitor (physical pixels), set per message
    private bool _isHiding;
    private int _animationVersion;

    public NoiseControlHud()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = VisibleDuration };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            FadeOut();
        };
    }

    public void ShowMessage(NoiseControlMode? glyph, string message, bool isProblem)
    {
        Glyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, GlyphKey(glyph));
        Glyph.Opacity = isProblem ? ProblemGlyphOpacity : 1;
        Card.SetResourceReference(Border.BackgroundProperty, UseTranslucentMaterial() ? "HudMaterialBrush" : "FlyoutBackgroundBrush");
        Message.Text = message;
        // Soft hyphens are break hints for the 200 px square; screen readers get the plain words.
        AutomationProperties.SetName(Message, message.Replace("\u00AD", string.Empty, StringComparison.Ordinal));

        _hideTimer.Stop();
        _animationVersion++; // a fade-out in progress must not hide the new message
        _isHiding = false;
        if (!IsVisible)
        {
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = 0;
            Show(); // ShowActivated=False + WS_EX_NOACTIVATE: SW_SHOWNA, focus stays where it is
        }

        PlaceOnScreen();
        FadeIn();
        _hideTimer.Start();

        // Cleared first, so the same message twice in a row ("Couldn't switch…") is announced again.
        LiveRegion.SetAnnounce(Message, null);
        LiveRegion.SetAnnounce(Message, message);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Layered already (AllowsTransparency). Transparent + layered = clicks go to the window below; no-activate =
        // never the foreground window; tool window = no taskbar button, no Alt+Tab entry.
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
            (exStyle | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW)
            & ~NativeMethods.WS_EX_APPWINDOW);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (IsVisible)
            Reposition(new Size(ActualWidth, ActualHeight));
    }

    /// <summary>A longer message made the HUD taller: keep its bottom edge where it was.</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (IsVisible)
            Reposition(sizeInfo.NewSize);
    }

    private static string GlyphKey(NoiseControlMode? mode) => mode switch
    {
        NoiseControlMode.Off => "NoiseOffGlyph",
        NoiseControlMode.Transparency => "TransparencyGlyph",
        NoiseControlMode.Adaptive => "AdaptiveGlyph",
        _ => "NoiseCancellationGlyph",
    };

    private static bool UseTranslucentMaterial() =>
        WindowEffects.IsWindows11 && !SystemParameters.HighContrast && ThemeManager.TransparencyEffectsEnabled();

    /// <summary>
    /// The monitor of the foreground window (where the user is working; the primary one without it). Moves there
    /// first, so a DPI change between monitors is applied before the final position is worked out.
    /// </summary>
    private void PlaceOnScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var foreground = NativeMethods.GetForegroundWindow();
        var screen = foreground != IntPtr.Zero
            ? System.Windows.Forms.Screen.FromHandle(foreground)
            : System.Windows.Forms.Screen.PrimaryScreen;
        if (screen is null)
            return;

        var area = screen.WorkingArea;
        if (area != _area)
        {
            _area = area;
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, area.Left + area.Width / 2, area.Top + area.Height / 2,
                0, 0, NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        UpdateLayout();
        Reposition(new Size(ActualWidth, ActualHeight));
    }

    /// <summary>Centered horizontally, <see cref="BottomGap"/> above the bottom of the work area, top of the topmost band.</summary>
    private void Reposition(Size size)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _area.IsEmpty || size.Width <= 0 || size.Height <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (int)Math.Round(size.Width * dpi.DpiScaleX);
        var height = (int)Math.Round(size.Height * dpi.DpiScaleY);
        var x = _area.Left + (_area.Width - width) / 2;
        var y = Math.Max(_area.Top, _area.Bottom - (int)Math.Round(BottomGap * dpi.DpiScaleY) - height);

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private void FadeIn()
    {
        if (!Motion.IsEnabled)
        {
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = 1;
            return;
        }

        Card.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, FadeInDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void FadeOut()
    {
        if (!IsVisible || _isHiding)
            return;

        _isHiding = true;
        var version = ++_animationVersion;
        if (!Motion.IsEnabled)
        {
            CompleteHide();
            return;
        }

        var fade = new DoubleAnimation(0, FadeOutDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (version == _animationVersion && _isHiding)
                CompleteHide();
        };
        Card.BeginAnimation(OpacityProperty, fade);
    }

    private void CompleteHide()
    {
        _isHiding = false;
        Hide();
        Card.BeginAnimation(OpacityProperty, null);
        Card.Opacity = 0;
    }
}
