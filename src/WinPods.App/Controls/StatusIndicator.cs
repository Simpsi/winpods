using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace WinPods.App.Controls;

/// <summary>Color of a <see cref="StatusIndicator"/> dot. The text always carries the meaning too.</summary>
public enum StatusLevel
{
    /// <summary>Idle / off / not found: <c>TertiaryLabel</c> dot.</summary>
    Neutral,

    /// <summary>Done / on / found: <c>Green</c> dot.</summary>
    Positive,

    /// <summary>Needs attention (restart required, Secure Boot on, an error): <c>Orange</c> dot.</summary>
    Warning,
}

/// <summary>
/// An 8 px status dot plus a short Callout label in <c>SecondaryLabel</c>, e.g. the right side of a status row
/// ("● Installed"). Not focusable. UI Automation sees one Text element named after <see cref="Text"/>, so it can be a
/// live region (<c>AutomationProperties.LiveSetting</c>). Template in <c>Theme/Controls.xaml</c>.
/// </summary>
public class StatusIndicator : Control
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(StatusLevel), typeof(StatusIndicator), new FrameworkPropertyMetadata(StatusLevel.Neutral));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusIndicator), new FrameworkPropertyMetadata(string.Empty));

    static StatusIndicator()
    {
        FocusableProperty.OverrideMetadata(typeof(StatusIndicator), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(StatusIndicator), new FrameworkPropertyMetadata(false));
    }

    public StatusLevel Level
    {
        get => (StatusLevel)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StatusIndicatorAutomationPeer(this);

    private sealed class StatusIndicatorAutomationPeer : FrameworkElementAutomationPeer
    {
        public StatusIndicatorAutomationPeer(StatusIndicator owner)
            : base(owner)
        {
        }

        protected override string GetClassNameCore() => nameof(StatusIndicator);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrEmpty(name) ? ((StatusIndicator)Owner).Text : name;
        }

        // The label is the name; exposing the inner TextBlock too would make screen readers read it twice.
        protected override List<AutomationPeer> GetChildrenCore() => new();
    }
}
