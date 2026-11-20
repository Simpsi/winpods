using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace WinPods.App.Controls;

/// <summary>
/// One row of an inset grouped list (iOS Settings): <see cref="Title"/> in Body, an optional <see cref="Description"/>
/// in Footnote underneath, an optional <see cref="Note"/> under that (e.g. a Footnote with a link that belongs to this
/// row), and the row's control (switch, pop-up, slider, button) as <c>Content</c> on the right. Min height 44, padding
/// 16 × 10; place rows in a <c>GroupedList</c> border with <c>GroupedListSeparator</c>s between them. When the row is
/// too narrow for the text next to the control, the control moves under the text (<see cref="RowLayoutPanel"/>).
/// <para>
/// The row itself is not focusable — give the control inside an <c>AutomationProperties.Name</c>. The row wires the
/// rest for screen readers: the control's <c>AutomationProperties.HelpText</c> follows <see cref="Description"/>
/// (unless the control sets its own), and a value shown as a <see cref="StatusIndicator"/> or <see cref="TextBlock"/>
/// is named "Title: value" ("WinPods driver: Installed"), so it never reads as a bare "Installed".
/// </para>
/// </summary>
public class SettingsRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingsRow), new FrameworkPropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsRow), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(
        nameof(Note), typeof(object), typeof(SettingsRow), new FrameworkPropertyMetadata(null));

    // The bindings this row put on its control, so they come off again when the content is replaced.
    private BindingBase? _helpTextBinding;
    private BindingBase? _nameBinding;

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

    // XAML may hand over the control as Content before its own attributes are set; EndInit knows both.
    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        Describe(Content as UIElement);
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (oldContent is UIElement old)
            Undescribe(old);
        if (IsInitialized)
            Describe(newContent as UIElement);
    }

    private void Describe(UIElement? control)
    {
        if (control is null)
            return;

        if (HasNoValue(control, AutomationProperties.HelpTextProperty))
        {
            _helpTextBinding = new Binding(nameof(Description)) { Source = this };
            BindingOperations.SetBinding(control, AutomationProperties.HelpTextProperty, _helpTextBinding);
        }

        var valueProperty = control switch
        {
            StatusIndicator => StatusIndicator.TextProperty,
            TextBlock => TextBlock.TextProperty,
            _ => null,
        };
        if (valueProperty is not null && HasNoValue(control, AutomationProperties.NameProperty))
        {
            var name = new MultiBinding { StringFormat = "{0}: {1}" };
            name.Bindings.Add(new Binding(nameof(Title)) { Source = this });
            name.Bindings.Add(new Binding { Path = new PropertyPath(valueProperty), Source = control });
            _nameBinding = name;
            BindingOperations.SetBinding(control, AutomationProperties.NameProperty, name);
        }
    }

    private void Undescribe(UIElement control)
    {
        if (_helpTextBinding is not null
            && ReferenceEquals(BindingOperations.GetBindingBase(control, AutomationProperties.HelpTextProperty), _helpTextBinding))
            BindingOperations.ClearBinding(control, AutomationProperties.HelpTextProperty);
        if (_nameBinding is not null
            && ReferenceEquals(BindingOperations.GetBindingBase(control, AutomationProperties.NameProperty), _nameBinding))
            BindingOperations.ClearBinding(control, AutomationProperties.NameProperty);
        _helpTextBinding = null;
        _nameBinding = null;
    }

    /// <summary>True when nothing (local value, binding, style) sets <paramref name="property"/> on the control.</summary>
    private static bool HasNoValue(DependencyObject control, DependencyProperty property) =>
        DependencyPropertyHelper.GetValueSource(control, property).BaseValueSource == BaseValueSource.Default;
}
