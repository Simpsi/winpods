using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WinPods.App.Controls;

/// <summary>
/// Control Center style mode button: a 56 px circle with a glyph and a caption underneath; the selected one is filled
/// with Accent. Derives from <see cref="RadioButton"/> so siblings form one group and screen readers announce the
/// selection (UIA SelectionItem pattern). Bind <c>IsChecked</c> one-way: ToggleButton uses SetCurrentValue on
/// click, so the binding survives and the view model stays the source of truth.
/// </summary>
public class NoiseControlButton : RadioButton
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(Geometry), typeof(NoiseControlButton), new FrameworkPropertyMetadata(null));

    /// <summary>24×24 glyph geometry (see Theme/Icons.xaml).</summary>
    public Geometry? Glyph
    {
        get => (Geometry?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }
}
