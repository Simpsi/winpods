using System.Windows;
using System.Windows.Controls;

namespace WinPods.App.Controls;

/// <summary>
/// One row of an inset grouped list (iOS Settings): <see cref="Title"/> in Body, an optional <see cref="Description"/>
/// in Footnote underneath, an optional <see cref="Note"/> under that (e.g. a Footnote with a link that belongs to this
/// row), and the row's control (switch, pop-up, slider, button) as <c>Content</c> on the right. Min height 44, padding
/// 16 × 10; place rows in a <c>GroupedList</c> border with <c>GroupedListSeparator</c>s between them. The row itself is
/// not focusable — give the control inside an <c>AutomationProperties.Name</c>.
/// </summary>
public class SettingsRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingsRow), new FrameworkPropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsRow), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(
        nameof(Note), typeof(object), typeof(SettingsRow), new FrameworkPropertyMetadata(null));

    static SettingsRow()
    {
        FocusableProperty.OverrideMetadata(typeof(SettingsRow), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(SettingsRow), new FrameworkPropertyMetadata(false));
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Secondary explanation under the title; the line is hidden when null or empty.</summary>
    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>Extra content under the description (typically a Footnote <c>TextBlock</c> with a link); hidden when null.</summary>
    public object? Note
    {
        get => GetValue(NoteProperty);
        set => SetValue(NoteProperty, value);
    }
}
