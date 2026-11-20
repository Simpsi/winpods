using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinPods.App.Resources;

namespace WinPods.App.Controls;

/// <summary>
/// Capsule battery glyph + percentage. Fill is Red at or below <see cref="LowThreshold"/> %, Green while charging
/// (with a bolt), otherwise Label — see docs/DESIGN.md. Unknown levels show an empty capsule and "—".
/// </summary>
[TemplatePart(Name = FillPartName, Type = typeof(FrameworkElement))]
public class BatteryIndicator : Control
{
    public const int LowThreshold = 20;

    private const string FillPartName = "PART_Fill";

    /// <summary>Inner width of the capsule in the default template (body 25 − border 2 − padding 3).</summary>
    private const double FillTrackWidth = 20;

    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(
        nameof(Percent), typeof(int?), typeof(BatteryIndicator), new FrameworkPropertyMetadata(null, OnLevelChanged));

    public static readonly DependencyProperty IsChargingProperty = DependencyProperty.Register(
        nameof(IsCharging), typeof(bool), typeof(BatteryIndicator), new FrameworkPropertyMetadata(false, OnLevelChanged));

    private static readonly DependencyPropertyKey IsLowPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsLow), typeof(bool), typeof(BatteryIndicator), new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsLowProperty = IsLowPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey PercentTextPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(PercentText), typeof(string), typeof(BatteryIndicator), new FrameworkPropertyMetadata("—"));

    public static readonly DependencyProperty PercentTextProperty = PercentTextPropertyKey.DependencyProperty;

    private FrameworkElement? _fill;

    public BatteryIndicator()
    {
        UpdateLevel();
    }

    /// <summary>Battery level 0–100, or null when unknown.</summary>
    public int? Percent
    {
        get => (int?)GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public bool IsCharging
    {
        get => (bool)GetValue(IsChargingProperty);
        set => SetValue(IsChargingProperty, value);
    }

    /// <summary>True at or below <see cref="LowThreshold"/> % while not charging.</summary>
    public bool IsLow => (bool)GetValue(IsLowProperty);

    public string PercentText => (string)GetValue(PercentTextProperty);

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _fill = GetTemplateChild(FillPartName) as FrameworkElement;
        UpdateLevel();
    }

    private static void OnLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((BatteryIndicator)d).UpdateLevel();

    private void UpdateLevel()
    {
        int? percent = Percent is int p ? Math.Clamp(p, 0, 100) : null;

        SetValue(IsLowPropertyKey, percent is int low && low <= LowThreshold && !IsCharging);
        SetValue(PercentTextPropertyKey, percent is int text ? L.Format("Battery_Percent", text) : "—");

        if (_fill is not null)
        {
            // Keep a sliver visible for 1–9 % so a nearly empty battery doesn't look unknown.
            _fill.Width = percent is int width && width > 0 ? Math.Max(2.0, FillTrackWidth * width / 100.0) : 0.0;
        }

        var name = percent is not int spoken ? L.Get("Battery_Name_Unknown")
            : IsCharging ? L.Format("Battery_Name_Charging", spoken)
            : L.Format("Battery_Name", spoken);
        AutomationProperties.SetName(this, name);
    }
}
