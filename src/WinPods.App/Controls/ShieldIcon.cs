using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Controls;

/// <summary>
/// The Windows UAC shield (shell stock icon), shown before the label of every button that asks for administrator
/// permission (Windows convention). Use it through the <c>ElevatedButtonContent</c> template in Theme/Controls.xaml.
/// Created once, frozen; null if the shell can't provide it (the label still says what happens).
/// </summary>
public static class ShieldIcon
{
    private static readonly Lazy<ImageSource?> Shield = new(Create);

    public static ImageSource? Image => Shield.Value;

    private static ImageSource? Create()
    {
        try
        {
            using var icon = System.Drawing.SystemIcons.GetStockIcon(
                System.Drawing.StockIconId.Shield, System.Drawing.StockIconOptions.SmallIcon);
            var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not load the UAC shield icon: {ex.Message}");
            return null;
        }
    }
}
