using System.Windows;
using System.Windows.Controls;

namespace WinPods.App.Controls;

/// <summary>
/// Lays out a row's text (first child) and its control (second child). Side by side — text on the left, the control
/// right-aligned, both centered vertically — while the text keeps at least <see cref="MinTextWidth"/>. When the row
/// is narrower (a small window, a wide pop-up), the control moves under the text, left-aligned, so the text never
/// squeezes to a word per line. Used by the <see cref="SettingsRow"/> template and the Noise Control page's summary
/// line. The decision depends only on the width and the control's natural width, so it cannot flip back and forth.
/// </summary>
public class RowLayoutPanel : Panel
{
    public static readonly DependencyProperty MinTextWidthProperty = DependencyProperty.Register(
        nameof(MinTextWidth), typeof(double), typeof(RowLayoutPanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(RowLayoutPanel),
        new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty StackedSpacingProperty = DependencyProperty.Register(
        nameof(StackedSpacing), typeof(double), typeof(RowLayoutPanel),
        new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>The control's width when it is not constrained, from the last measure pass.</summary>
    private double _controlNaturalWidth;

    /// <summary>Narrowest the text may get next to the control before the control moves under it (default 200).</summary>
    public double MinTextWidth
    {
        get => (double)GetValue(MinTextWidthProperty);
        set => SetValue(MinTextWidthProperty, value);
    }

    /// <summary>Gap between text and control side by side (default 16).</summary>
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>Gap between text and control when stacked (default 8).</summary>
    public double StackedSpacing
    {
        get => (double)GetValue(StackedSpacingProperty);
        set => SetValue(StackedSpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Child(0);
        var control = Child(1);
        if (control is null)
        {
            text?.Measure(availableSize);
            return text?.DesiredSize ?? default;
        }

        control.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        _controlNaturalWidth = control.DesiredSize.Width;

        if (!IsStacked(availableSize.Width))
        {
            var gap = Gap();
            text?.Measure(new Size(Math.Max(0, availableSize.Width - _controlNaturalWidth - gap), availableSize.Height));
            var textSize = text?.DesiredSize ?? default;
            return new Size(textSize.Width + gap + _controlNaturalWidth, Math.Max(textSize.Height, control.DesiredSize.Height));
        }

        var row = new Size(availableSize.Width, double.PositiveInfinity);
        text?.Measure(row);
        control.Measure(row);
        var stackedText = text?.DesiredSize ?? default;
        var stackedControl = control.DesiredSize;
        return new Size(
            Math.Max(stackedText.Width, stackedControl.Width),
            stackedText.Height + StackedGap(stackedText, stackedControl) + stackedControl.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var text = Child(0);
        var control = Child(1);
        if (control is null)
        {
            text?.Arrange(new Rect(finalSize));
            return finalSize;
        }

        var textSize = text?.DesiredSize ?? default;
        var controlSize = control.DesiredSize;
        if (!IsStacked(finalSize.Width))
        {
            var textWidth = Math.Max(0, finalSize.Width - controlSize.Width - Gap());
            text?.Arrange(new Rect(0, Centered(finalSize.Height, textSize.Height), textWidth, textSize.Height));
            control.Arrange(new Rect(
                Math.Max(0, finalSize.Width - controlSize.Width), Centered(finalSize.Height, controlSize.Height),
                controlSize.Width, controlSize.Height));
            return finalSize;
        }

        text?.Arrange(new Rect(0, 0, finalSize.Width, textSize.Height));
        control.Arrange(new Rect(
            0, textSize.Height + StackedGap(textSize, controlSize),
            Math.Min(controlSize.Width, finalSize.Width), controlSize.Height));
        return finalSize;
    }

    private bool IsStacked(double width) =>
        !double.IsInfinity(width) && width - _controlNaturalWidth - Gap() < MinTextWidth;

    /// <summary>No gap next to a collapsed or empty control.</summary>
    private double Gap() => _controlNaturalWidth > 0 ? Spacing : 0;

    private double StackedGap(Size text, Size control) => text.Height > 0 && control.Height > 0 ? StackedSpacing : 0;

    private static double Centered(double available, double size) => Math.Max(0, (available - size) / 2);

    private UIElement? Child(int index) => InternalChildren.Count > index ? InternalChildren[index] : null;
}
