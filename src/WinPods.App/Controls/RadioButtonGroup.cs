using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WinPods.App.Controls;

/// <summary>
/// A row of radio buttons (e.g. the noise-control modes) that behaves as one control: a single Tab stop that lands on
/// the selected button, arrow keys (and Home/End) move between the visible, enabled buttons, Space or Enter selects.
/// Arrows only move focus, as with WPF radio buttons, so browsing the modes does not switch the device each time.
/// UI Automation sees a Group (name it with <c>AutomationProperties.Name</c>) with the Selection pattern, so screen
/// readers can report the selected mode from the group too.
/// </summary>
public class RadioButtonGroup : UniformGrid
{
    static RadioButtonGroup()
    {
        KeyboardNavigation.TabNavigationProperty.OverrideMetadata(typeof(RadioButtonGroup),
            new FrameworkPropertyMetadata(KeyboardNavigationMode.Once));
        KeyboardNavigation.DirectionalNavigationProperty.OverrideMetadata(typeof(RadioButtonGroup),
            new FrameworkPropertyMetadata(KeyboardNavigationMode.Cycle));
    }

    /// <summary>The checked button, or null (e.g. while the device has not reported its mode).</summary>
    public ToggleButton? SelectedButton =>
        Children.OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true && b.IsVisible);

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is not ToggleButton current)
            return;

        var buttons = Navigable();
        var index = buttons.IndexOf(current);
        if (index < 0)
            return;

        var target = e.Key switch
        {
            Key.Left or Key.Up => (index - 1 + buttons.Count) % buttons.Count,
            Key.Right or Key.Down => (index + 1) % buttons.Count,
            Key.Home => 0,
            Key.End => buttons.Count - 1,
            _ => -1,
        };
        if (target < 0)
            return;

        buttons[target].Focus();
        e.Handled = true;
    }

    /// <summary>Tab (or the flyout's initial focus) entering the group lands on the selected button.</summary>
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);

        var cameFromInside = e.OldFocus is Visual old && IsAncestorOf(old);
        if (cameFromInside || Mouse.LeftButton == MouseButtonState.Pressed)
            return; // moving within the group, or a click that focuses the button it hits

        if (SelectedButton is { IsEnabled: true, Focusable: true } selected && !ReferenceEquals(selected, e.NewFocus))
            selected.Focus();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RadioButtonGroupAutomationPeer(this);

    private List<ToggleButton> Navigable() =>
        Children.OfType<ToggleButton>().Where(b => b.IsVisible && b.IsEnabled && b.Focusable).ToList();

    private sealed class RadioButtonGroupAutomationPeer : FrameworkElementAutomationPeer, ISelectionProvider
    {
        public RadioButtonGroupAutomationPeer(RadioButtonGroup owner)
            : base(owner)
        {
        }

        bool ISelectionProvider.CanSelectMultiple => false;

        // Nothing is selected while the device has not reported its mode.
        bool ISelectionProvider.IsSelectionRequired => false;

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Selection ? this : base.GetPattern(patternInterface);

        IRawElementProviderSimple[] ISelectionProvider.GetSelection()
        {
            if (((RadioButtonGroup)Owner).SelectedButton is { } selected
                && UIElementAutomationPeer.CreatePeerForElement(selected) is { } peer)
            {
                return new[] { ProviderFromPeer(peer) };
            }

            return Array.Empty<IRawElementProviderSimple>();
        }

        protected override string GetClassNameCore() => nameof(RadioButtonGroup);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }
}
