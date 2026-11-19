using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using Microsoft.Win32;
using WinPods.App.Theme;
using WinPods.App.ViewModels;

namespace WinPods.App.Views;

/// <summary>
/// The "Set Up Noise Control" sheet. Show it with <see cref="Window.ShowDialog"/> (Done is an <c>IsCancel</c>
/// button, which closes modal windows only). It shares the settings window's <see cref="NoiseControlSetupViewModel"/>,
/// so the page's status rows update as the steps finish.
/// </summary>
public partial class NoiseControlSetupWindow : Window
{
    private readonly NoiseControlSetupViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    public NoiseControlSetupWindow(NoiseControlSetupViewModel viewModel, ThemeManager themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = viewModel;

        // Taller than small screens otherwise; the content scrolls instead.
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 48);

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Loaded += (_, _) => DoneButton.Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowEffects.SetDarkMode(this, _themeManager.CurrentTheme == AppTheme.Dark);
        WindowEffects.SetCorners(this, WindowCorner.Round);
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

        // Screen readers announce the outcome (busy, done, declined, failed) without moving focus.
        var peer = UIElementAutomationPeer.FromElement(ResultText) ?? UIElementAutomationPeer.CreatePeerForElement(ResultText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

        // "Enable Test Mode" hides itself when it succeeds: keep keyboard focus inside the sheet.
        if (IsActive && Keyboard.FocusedElement is not UIElement { IsVisible: true })
            DoneButton.Focus();
    }
}
