using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinPods.App.Theme;
using WinPods.App.ViewModels;

namespace WinPods.App.Views;

/// <summary>
/// System Settings style window. Windows 11 chrome comes from <see cref="WindowEffects"/>: immersive dark title bar
/// (kept in sync by <see cref="ThemeManager"/>), rounded corners and a Mica backdrop behind the sidebar; on Windows 10
/// the solid token backgrounds from the XAML stay. Esc closes the window. The owner disposes the view model on
/// <see cref="Window.Closed"/>.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly ThemeManager _themeManager;

    public SettingsWindow(SettingsViewModel viewModel, ThemeManager themeManager)
    {
        InitializeComponent();
        _themeManager = themeManager;
        DataContext = viewModel;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        WindowEffects.SetDarkMode(this, _themeManager.CurrentTheme == AppTheme.Dark);
        WindowEffects.SetCorners(this, WindowCorner.Round);
        if (WindowEffects.TrySetBackdrop(this, SystemBackdrop.Mica))
            UseBackdropBackgrounds();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // Controls that use Esc themselves (an open pop-up menu) mark it handled first.
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    /// <summary>
    /// Mica shows through the sidebar (like the macOS sidebar material); the content pane keeps a translucent tint so
    /// the grouped cards still sit on a calm, readable surface.
    /// </summary>
    private void UseBackdropBackgrounds()
    {
        Background = Brushes.Transparent;
        Pages.SetResourceReference(Control.BackgroundProperty, "MicaContentTintBrush");

        Pages.ApplyTemplate();
        if (Pages.Template?.FindName("SidebarPane", Pages) is Border sidebar)
            sidebar.Background = Brushes.Transparent;
    }
}
