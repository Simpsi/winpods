using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using WinPods.App.Theme;
using WinPods.App.ViewModels;

namespace WinPods.App.Views;

/// <summary>
/// The noise control driver sheet. Show it with <see cref="Window.ShowDialog"/> (Done is an <c>IsCancel</c> button,
/// which closes modal windows only). It shares the settings window's <see cref="NoiseControlSetupViewModel"/>, so the
/// page's status rows update as the steps finish. The outcome line announces itself (<c>LiveRegion.Announce</c>).
/// </summary>
public partial class NoiseControlSetupWindow : Window
{
    private readonly NoiseControlSetupViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    /// <param name="showUndo">Opened from the page's Remove / Turn Off button: start on the Undo group.</param>
    public NoiseControlSetupWindow(NoiseControlSetupViewModel viewModel, ThemeManager themeManager, bool showUndo = false)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = viewModel;

        // Taller than small screens otherwise; the content scrolls instead.
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 48);

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Loaded += (_, _) => FocusInitialButton(showUndo);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowEffects.SetDarkMode(this, _themeManager.CurrentTheme == AppTheme.Dark);
        WindowEffects.SetCorners(this, WindowCorner.Round);
    }

    /// <summary>Done by default (nothing runs on Enter); the first Undo button that can run when asked for Undo.</summary>
    private void FocusInitialButton(bool showUndo)
    {
        Button? target = null;
        if (showUndo)
        {
            target = RemoveDriverButton.IsEnabled ? RemoveDriverButton
                : DisableTestModeButton.IsEnabled ? DisableTestModeButton
                : null;
            // Even when neither can run (yet), show the group the user asked for.
            (target ?? RemoveDriverButton).BringIntoView();
        }

        (target ?? DoneButton).Focus();
        target?.BringIntoView();
    }

    private void OnChooseFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = $"Choose the extracted {_viewModel.PackageName} folder",
            Multiselect = false,
        };
        if (_viewModel.PackageFolder is { } current)
            dialog.InitialDirectory = current;

        if (dialog.ShowDialog(this) == true)
            _viewModel.UsePackageFolder(dialog.FolderName);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NoiseControlSetupViewModel.ResultMessage))
            return;

        // A step button hides (Enable Test Mode → status) or turns disabled while and after it runs: keep keyboard
        // focus inside the sheet instead of losing it to nowhere.
        if (IsActive && Keyboard.FocusedElement is not UIElement { IsVisible: true, IsEnabled: true })
            DoneButton.Focus();
    }
}
