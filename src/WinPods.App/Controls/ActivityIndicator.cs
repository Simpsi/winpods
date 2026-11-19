using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinPods.App.Controls;

/// <summary>
/// Indeterminate activity next to a status text (e.g. "Looking for your AirPods Max…"): a 16 px arc that turns once a
/// second while visible, and stands still when Windows animations are off (see <see cref="Motion"/>). Not focusable;
/// the text beside it carries the meaning. Template in <c>Theme/Controls.xaml</c>.
/// </summary>
[TemplatePart(Name = ArcPartName, Type = typeof(UIElement))]
public class ActivityIndicator : Control
{
    private const string ArcPartName = "PART_Arc";

    private static readonly Duration TurnDuration = new(TimeSpan.FromSeconds(1));

    // Created here, not in the template: template Freezables are frozen and cannot be animated from code.
    private readonly RotateTransform _rotation = new();

    static ActivityIndicator()
    {
        FocusableProperty.OverrideMetadata(typeof(ActivityIndicator), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(ActivityIndicator), new FrameworkPropertyMetadata(false));
    }

    public ActivityIndicator()
    {
        // Spins only while on screen: a hidden flyout costs nothing.
        IsVisibleChanged += (_, _) => UpdateSpin();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild(ArcPartName) is UIElement arc)
        {
            arc.RenderTransformOrigin = new Point(0.5, 0.5);
            arc.RenderTransform = _rotation;
        }

        UpdateSpin();
    }

    private void UpdateSpin()
    {
        if (IsVisible && Motion.IsEnabled)
        {
            _rotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TurnDuration) { RepeatBehavior = RepeatBehavior.Forever });
            return;
        }

        _rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        _rotation.Angle = 0;
    }
}
