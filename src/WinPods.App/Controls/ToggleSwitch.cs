using System.Windows.Controls.Primitives;

namespace WinPods.App.Controls;

/// <summary>
/// iOS-style switch: 44×26 pill, 22 px knob, Green when on, TertiaryFill when off.
/// Behaviour (Space to toggle, UIA Toggle pattern) comes from <see cref="ToggleButton"/>;
/// the look lives in Theme/Controls.xaml. Give each instance an <c>AutomationProperties.Name</c>.
/// </summary>
public class ToggleSwitch : ToggleButton
{
}
