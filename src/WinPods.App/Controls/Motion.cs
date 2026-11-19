using System.Windows;
using System.Windows.Media.Animation;

namespace WinPods.App.Controls;

/// <summary>
/// Shared animation helper for the custom controls. Every transition honours the Windows "Show animations"
/// setting (<see cref="SystemParameters.ClientAreaAnimation"/>): with animations off, values jump to their target.
/// </summary>
internal static class Motion
{
    public static bool IsEnabled => SystemParameters.ClientAreaAnimation;

    /// <summary>
    /// Moves <paramref name="property"/> of <paramref name="target"/> to <paramref name="value"/>, animated when
    /// <paramref name="animate"/> is true and Windows animations are on, otherwise immediately.
    /// </summary>
    public static void To(IAnimatable? target, DependencyProperty property, double value, Duration duration, bool animate,
        IEasingFunction? easing = null)
    {
        if (target is not DependencyObject element)
            return;

        if (animate && IsEnabled)
        {
            target.BeginAnimation(property, new DoubleAnimation(value, duration) { EasingFunction = easing });
            return;
        }

        target.BeginAnimation(property, null);
        element.SetValue(property, value);
    }
}
