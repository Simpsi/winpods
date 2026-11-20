using System.Windows.Markup;

namespace WinPods.App.Resources;

/// <summary>
/// <c>{l:Loc Key}</c>: a UI string from <see cref="L"/> in XAML, with
/// <c>xmlns:l="clr-namespace:WinPods.App.Resources"</c>. The language is fixed for the life of the process (a change
/// takes effect after a restart), so the value is resolved once, when the element is created.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => L.Get(Key);
}
