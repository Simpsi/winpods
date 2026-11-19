using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinPods.App.Controls;

/// <summary>
/// Control Center style mode button: a 56 px circle with a glyph and a caption underneath; the selected one is filled
/// with Accent. Derives from <see cref="RadioButton"/> so siblings form one group and screen readers announce the
/// selection (UIA SelectionItem pattern). Bind <c>IsChecked</c> one-way: ToggleButton uses SetCurrentValue on
/// click, so the binding survives and the view model stays the source of truth.
/// <para>
/// Selecting fades the Accent fill and the white glyph in together (200 ms), deselecting fades them out (150 ms);
/// both are instant when Windows animations are off (see <see cref="Motion"/>).
/// </para>
/// </summary>
[TemplatePart(Name = SelectedPartName, Type = typeof(UIElement))]
[TemplatePart(Name = GlyphPartName, Type = typeof(UIElement))]
[TemplatePart(Name = SelectedGlyphPartName, Type = typeof(UIElement))]
public class NoiseControlButton : RadioButton
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(Geometry), typeof(NoiseControlButton), new FrameworkPropertyMetadata(null));

    private const string SelectedPartName = "PART_Selected";
    private const string GlyphPartName = "PART_Glyph";
    private const string SelectedGlyphPartName = "PART_SelectedGlyph";

    private static readonly Duration SelectDuration = new(TimeSpan.FromMilliseconds(200));
    private static readonly Duration DeselectDuration = new(TimeSpan.FromMilliseconds(150));

    private UIElement? _selected;
    private UIElement? _glyph;
    private UIElement? _selectedGlyph;

    /// <summary>24×24 glyph geometry (see Theme/Icons.xaml).</summary>
    public Geometry? Glyph
    {
        get => (Geometry?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _selected = GetTemplateChild(SelectedPartName) as UIElement;
        _glyph = GetTemplateChild(GlyphPartName) as UIElement;
        _selectedGlyph = GetTemplateChild(SelectedGlyphPartName) as UIElement;
        UpdateSelection(animate: false);
    }

    protected override void OnChecked(RoutedEventArgs e)
    {
        base.OnChecked(e);
        UpdateSelection(animate: IsLoaded);
    }

    protected override void OnUnchecked(RoutedEventArgs e)
    {
        base.OnUnchecked(e);
        UpdateSelection(animate: IsLoaded);
    }

    protected override void OnIndeterminate(RoutedEventArgs e)
    {
        base.OnIndeterminate(e);
        UpdateSelection(animate: IsLoaded);
    }

    private void UpdateSelection(bool animate)
    {
        var on = IsChecked == true;
        var duration = on ? SelectDuration : DeselectDuration;
        IEasingFunction? easing = on ? new CubicEase { EasingMode = EasingMode.EaseOut } : null;

        // The white glyph cross-fades with the Label glyph on the same curve as the fill, so it never shows
        // white-on-grey before the blue has arrived.
        Motion.To(_selected, OpacityProperty, on ? 1 : 0, duration, animate, easing);
        Motion.To(_selectedGlyph, OpacityProperty, on ? 1 : 0, duration, animate, easing);
        Motion.To(_glyph, OpacityProperty, on ? 0 : 1, duration, animate, easing);
    }
}
