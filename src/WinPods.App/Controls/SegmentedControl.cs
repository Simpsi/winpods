using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WinPods.App.Controls;

/// <summary>
/// iOS segmented control: a rounded TertiaryFill track with a raised thumb that slides (200 ms) behind the selected
/// segment. It is a single-selection <see cref="ListBox"/>, so arrow-key navigation, <c>SelectedItem</c> /
/// <c>SelectedIndex</c> binding and the UIA Selection pattern work out of the box.
/// </summary>
[TemplatePart(Name = ThumbPartName, Type = typeof(FrameworkElement))]
public class SegmentedControl : ListBox
{
    private const string ThumbPartName = "PART_Thumb";
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(200));

    // Created here, not in the template: template Freezables are frozen and cannot be animated from code.
    private readonly TranslateTransform _thumbOffset = new();
    private FrameworkElement? _thumb;

    public SegmentedControl()
    {
        SelectionMode = SelectionMode.Single;
        Loaded += (_, _) => UpdateThumb(animate: false);
        SizeChanged += (_, _) => UpdateThumb(animate: false);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _thumb = GetTemplateChild(ThumbPartName) as FrameworkElement;
        if (_thumb is not null)
            _thumb.RenderTransform = _thumbOffset;
        Dispatcher.InvokeAsync(() => UpdateThumb(animate: false), DispatcherPriority.Loaded);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        UpdateThumb(animate: IsLoaded);
    }

    private void UpdateThumb(bool animate)
    {
        if (_thumb is null || VisualTreeHelper.GetParent(_thumb) is not UIElement host)
            return;

        if (SelectedIndex < 0
            || ItemContainerGenerator.ContainerFromIndex(SelectedIndex) is not FrameworkElement container
            || container.ActualWidth <= 0)
        {
            _thumb.Visibility = Visibility.Hidden;
            return;
        }

        double x;
        try
        {
            x = container.TranslatePoint(new Point(0, 0), host).X;
        }
        catch (InvalidOperationException)
        {
            return; // not in the same visual tree yet; Loaded/SizeChanged will call again
        }

        _thumb.Width = container.ActualWidth;
        _thumb.Visibility = Visibility.Visible;

        if (animate && SystemParameters.ClientAreaAnimation)
        {
            var slide = new DoubleAnimation(x, SlideDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            _thumbOffset.BeginAnimation(TranslateTransform.XProperty, slide);
        }
        else
        {
            _thumbOffset.BeginAnimation(TranslateTransform.XProperty, null);
            _thumbOffset.X = x;
        }
    }
}
