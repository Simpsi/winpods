using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinPods.App.Theme;
using WinPods.App.ViewModels;

namespace WinPods.App.Views;

/// <summary>Sidebar pages that other surfaces open directly (e.g. the flyout's noise-control "Learn more").</summary>
public enum SettingsPage
{
    NoiseControl,
    About,
}

/// <summary>
/// System Settings style window. Windows 11 chrome comes from <see cref="WindowEffects"/>: immersive dark title bar
/// (kept in sync by <see cref="ThemeManager"/>), rounded corners and a Mica backdrop behind the sidebar; on Windows 10
/// the solid token backgrounds from the XAML stay. Esc closes the window. The owner disposes the view model on
/// <see cref="Window.Closed"/>.
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(2);

    private readonly SettingsViewModel _viewModel;
    private readonly ThemeManager _themeManager;
    private DateTime _lastStatusRefresh = DateTime.MinValue;

    public SettingsWindow(SettingsViewModel viewModel, ThemeManager themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = viewModel;

        viewModel.Setup.SheetRequested += OnSetupSheetRequested;
        Closed += (_, _) => viewModel.Setup.SheetRequested -= OnSetupSheetRequested;
    }

    /// <summary>Shows <paramref name="page"/> and gives its sidebar item keyboard focus.</summary>
    public void SelectPage(SettingsPage page)
    {
        var item = page switch
        {
            SettingsPage.NoiseControl => NoiseControlPage,
            _ => AboutPage,
        };
        Pages.SelectedItem = item;
        // The XAML focuses General on first show, and a focused tab selects itself: point that at the page too.
        FocusManager.SetFocusedElement(this, item);
        if (IsLoaded)
            item.Focus();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);

        // Coming back from an installer or a PowerShell window: re-read the driver facts (cheap, throttled).
        var now = DateTime.UtcNow;
        if (now - _lastStatusRefresh < StatusRefreshInterval)
            return;
        _lastStatusRefresh = now;
        _ = _viewModel.Setup.RefreshAsync();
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

    private void OnSetupSheetRequested(object? sender, SetupSheetRequestedEventArgs e)
    {
        var sheet = new NoiseControlSetupWindow(_viewModel.Setup, _themeManager, e.ShowUndo) { Owner = this };
        sheet.ShowDialog();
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
