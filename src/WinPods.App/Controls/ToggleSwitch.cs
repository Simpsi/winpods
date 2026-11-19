using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinPods.App.Controls;

/// <summary>
/// iOS-style switch: 44×26 pill, 22 px knob, Green when on, TertiaryFill when off.
/// Behaviour (Space to toggle, UIA Toggle pattern) comes from <see cref="ToggleButton"/>;
/// the look lives in Theme/Controls.xaml. Give each instance an <c>AutomationProperties.Name</c>.
/// The knob slides in 200 ms (instant when Windows animations are off, see <see cref="Motion"/>).
/// </summary>
[TemplatePart(Name = KnobPartName, Type = typeof(UIElement))]
[TemplatePart(Name = TrackOnPartName, Type = typeof(UIElement))]
public class ToggleSwitch : ToggleButton
{
    private const string KnobPartName = "PART_Knob";
    private const string TrackOnPartName = "PART_TrackOn";

    /// <summary>Track 44 − knob 22 − 2 × 2 px inset.</summary>
    private const double KnobTravel = 18;

    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(200));

    // Created here, not in the template: template Freezables are frozen and cannot be animated from code.
    private readonly TranslateTransform _knobOffset = new();
    private UIElement? _trackOn;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        if (GetTemplateChild(KnobPartName) is UIElement knob)
            knob.RenderTransform = _knobOffset;
        _trackOn = GetTemplateChild(TrackOnPartName) as UIElement;

        UpdateSwitch(animate: false);
    }

    protected override void OnChecked(RoutedEventArgs e)
    {
        base.OnChecked(e);
        UpdateSwitch(animate: IsLoaded);
    }

    protected override void OnUnchecked(RoutedEventArgs e)
    {
        base.OnUnchecked(e);
        UpdateSwitch(animate: IsLoaded);
    }

    protected override void OnIndeterminate(RoutedEventArgs e)
    {
        base.OnIndeterminate(e);
        UpdateSwitch(animate: IsLoaded);
    }

    private void UpdateSwitch(bool animate)
    {
        var on = IsChecked == true;
        Motion.To(_knobOffset, TranslateTransform.XProperty, on ? KnobTravel : 0, SlideDuration, animate,
            new CubicEase { EasingMode = EasingMode.EaseOut });
        Motion.To(_trackOn, OpacityProperty, on ? 1 : 0, SlideDuration, animate);
    }
}
