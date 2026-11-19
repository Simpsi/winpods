using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WinPods.App.Controls;

/// <summary>
/// A page in the macOS System Settings style sidebar: a rounded, colored icon tile plus the page name
/// (<c>Header</c>, a string). It is a <see cref="TabItem"/>, so the settings window gets arrow-key / Ctrl+Tab
/// navigation and the UIA Tab pattern for free. The icon is either a Segoe Fluent Icons / Segoe MDL2 Assets code
/// point (<see cref="Glyph"/>) or a geometry (<see cref="IconGeometry"/>, which wins when set).
/// </summary>
public class SidebarItem : TabItem
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(SidebarItem), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty IconGeometryProperty = DependencyProperty.Register(
        nameof(IconGeometry), typeof(Geometry), typeof(SidebarItem), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty IconBackgroundProperty = DependencyProperty.Register(
        nameof(IconBackground), typeof(Brush), typeof(SidebarItem), new FrameworkPropertyMetadata(null));

    /// <summary>Icon font code point, e.g. "" (gear).</summary>
    public string? Glyph
    {
        get => (string?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public Geometry? IconGeometry
    {
        get => (Geometry?)GetValue(IconGeometryProperty);
        set => SetValue(IconGeometryProperty, value);
    }

    /// <summary>Tile color (Apple system colors, e.g. GrayBrush, PinkBrush). The glyph is always white.</summary>
    public Brush? IconBackground
    {
        get => (Brush?)GetValue(IconBackgroundProperty);
        set => SetValue(IconBackgroundProperty, value);
    }
}
