using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;

namespace WinPods.App.Controls;

/// <summary>
/// Lets screen readers announce a status text when it changes. Bind <c>controls:LiveRegion.Announce</c> to the same
/// value as the element's text and set <c>AutomationProperties.LiveSetting="Polite"</c> on it:
/// <code>
/// &lt;TextBlock Text="{Binding Status}" AutomationProperties.LiveSetting="Polite"
///            controls:LiveRegion.Announce="{Binding Status}" /&gt;
/// </code>
/// WPF does not raise <see cref="AutomationEvents.LiveRegionChanged"/> by itself; this does, once layout has run
/// (the element may become visible in the same update) and only while the element is on screen.
/// </summary>
public static class LiveRegion
{
    public static readonly DependencyProperty AnnounceProperty = DependencyProperty.RegisterAttached(
        "Announce", typeof(string), typeof(LiveRegion), new PropertyMetadata(null, OnAnnounceChanged));

    public static string? GetAnnounce(DependencyObject element) => (string?)element.GetValue(AnnounceProperty);

    public static void SetAnnounce(DependencyObject element, string? value) => element.SetValue(AnnounceProperty, value);

    private static void OnAnnounceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UIElement element && !string.IsNullOrEmpty(e.NewValue as string))
            element.Dispatcher.InvokeAsync(() => Raise(element), DispatcherPriority.Loaded);
    }

    private static void Raise(UIElement element)
    {
        if (!element.IsVisible || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;

        var peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
