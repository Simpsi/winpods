using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Controls;
using WinPods.App.Services;

namespace WinPods.App.ViewModels;

// The "Set Up Noise Control…" sheet: driver package folder, the three steps and the outcome of the last action.
// Every step button names what it does; a disabled step always says why in its hint.
public sealed partial class NoiseControlSetupViewModel
{
    private const string GuideUri = "https://github.com/Simpsi/winpods/blob/main/docs/DRIVER.md";
    private const string ReleasesUri = "https://github.com/Simpsi/winpods/releases";

    /// <summary>The transport re-probes the driver every 10 s, so look again a little later after an action.</summary>
    private static readonly TimeSpan TransportProbeDelay = TimeSpan.FromSeconds(11);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPackage), nameof(PackageText))]
    private string? _packageFolder;

    /// <summary>An elevated install.ps1 is running; every action waits for it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty]
    private StatusLevel _secureBootLevel;

    [ObservableProperty]
    private string _secureBootText = Checking;

    /// <summary>Step 1 shows its status instead of the button once test mode is on (or waits for the restart).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEnableTestModeButton))]
    private bool _isTestModeStepDone;

    [ObservableProperty]
    private string _enableTestModeHint = string.Empty;

    [ObservableProperty]
    private string _installDriverHint = string.Empty;

    [ObservableProperty]
    private string _removeDriverHint = string.Empty;

    /// <summary>The next step gets the one filled (primary) button of the sheet.</summary>
    [ObservableProperty]
    private bool _isTestModeNext;

    [ObservableProperty]
    private bool _isInstallNext;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string _resultMessage = string.Empty;

    [ObservableProperty]
    private StatusLevel _resultLevel;

    public bool HasPackage => !string.IsNullOrEmpty(PackageFolder);

    public bool IsIdle => !IsBusy;

    public bool ShowEnableTestModeButton => !IsTestModeStepDone;

    public string PackageText => PackageFolder ?? "Not chosen yet";

    public bool HasResult => !string.IsNullOrEmpty(ResultMessage);

    /// <summary>Raised by "Set Up Noise Control…"; the settings window shows the sheet.</summary>
    public event EventHandler? SheetRequested;

    /// <summary>
    /// Uses the folder the user picked (or the package inside it). Returns false, with an explanation in
    /// <see cref="ResultMessage"/>, when it holds no driver package.
    /// </summary>
    public bool UsePackageFolder(string folder)
    {
        var package = _setup.ResolvePackage(folder);
        if (package is null)
        {
            ShowResult(StatusLevel.Warning,
                $"That folder doesn't contain the driver package (install.ps1, WinPodsAap.inf, .sys and .cat). Choose the extracted {PackageName} folder.");
            return false;
        }

        PackageFolder = package;
        ShowResult(StatusLevel.Neutral, string.Empty);
        return true;
    }

    partial void OnPackageFolderChanged(string? value) => UpdateDerived();

    partial void OnIsBusyChanged(bool value) => UpdateDerived();

    [RelayCommand]
    private void OpenSheet()
    {
        _ = RefreshAsync();
        SheetRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenGuide() => ShellLauncher.Open(GuideUri);

    [RelayCommand]
    private void OpenReleases() => ShellLauncher.Open(ReleasesUri);

    [RelayCommand(CanExecute = nameof(CanEnableTestMode))]
    private Task EnableTestModeAsync() => RunAsync(DriverAction.EnableTestMode);

    [RelayCommand(CanExecute = nameof(CanInstallDriver))]
    private Task InstallDriverAsync() => RunAsync(DriverAction.InstallDriver);

    [RelayCommand(CanExecute = nameof(CanRemoveDriver))]
    private Task RemoveDriverAsync() => RunAsync(DriverAction.RemoveDriver);

    private bool CanEnableTestMode() =>
        !IsBusy && HasPackage && _status is { TestModeActive: false, SecureBootEnabled: false } && !_setup.RestartPending;

    private bool CanInstallDriver() => !IsBusy && HasPackage && _status is { TestModeActive: true };

    private bool CanRemoveDriver() => !IsBusy && HasPackage && _status is { DriverInstalled: true };

    private async Task RunAsync(DriverAction action)
    {
        if (PackageFolder is not { } folder)
            return;

        IsBusy = true;
        ShowResult(StatusLevel.Neutral, "Waiting for the administrator PowerShell window to finish…");
        DriverActionResult result;
        try
        {
            result = await _setup.RunAsync(action, folder);
        }
        finally
        {
            if (!_disposed)
                IsBusy = false;
        }

        if (_disposed)
            return;

        await RefreshAsync();
        ShowOutcome(action, result);
        if (action != DriverAction.EnableTestMode && result.Outcome == DriverActionOutcome.Succeeded)
            _ = RefreshLaterAsync();
    }

    private void ShowOutcome(DriverAction action, DriverActionResult result)
    {
        switch (result.Outcome)
        {
            case DriverActionOutcome.Cancelled:
                ShowResult(StatusLevel.Neutral, "You declined the administrator prompt, so nothing was changed.");
                break;
            case DriverActionOutcome.Failed when result.Error is not null:
                ShowResult(StatusLevel.Warning, $"Couldn't run install.ps1: {result.Error}");
                break;
            case DriverActionOutcome.Failed:
                ShowResult(StatusLevel.Warning,
                    $"install.ps1 stopped with an error (exit code {result.ExitCode}). To see its message, run it from an administrator PowerShell; the guide shows how.");
                break;
            default:
                ShowResult(StatusLevel.Positive, action switch
                {
                    DriverAction.EnableTestMode => "Test mode is turned on. Restart Windows, then come back to install the driver.",
                    DriverAction.InstallDriver when _status is { ServiceFound: false } =>
                        $"The driver is installed. Noise control turns on once Windows finds your {_modelName}; connect them if they aren't.",
                    DriverAction.InstallDriver => "The driver is installed.",
                    _ => "The driver is removed. Test mode is still on; the guide explains how to turn it off.",
                });
                break;
        }
    }

    private void ShowResult(StatusLevel level, string message)
    {
        ResultLevel = level;
        ResultMessage = message;
    }

    private async Task RefreshLaterAsync()
    {
        await Task.Delay(TransportProbeDelay);
        if (!_disposed)
            await RefreshAsync();
    }

    /// <summary>Hints, step states and command availability; called from <see cref="UpdateDerived"/>.</summary>
    private void UpdateSheet(bool installed, bool testMode, bool restart)
    {
        var secureBoot = _status?.SecureBootEnabled == true;
        SecureBootLevel = _status is null ? StatusLevel.Neutral : secureBoot ? StatusLevel.Warning : StatusLevel.Positive;
        SecureBootText = _status is null ? Checking : secureBoot ? "On" : "Off";

        IsTestModeStepDone = testMode || restart;
        IsTestModeNext = _status is not null && !testMode && !restart;
        IsInstallNext = testMode && !installed;

        EnableTestModeHint = testMode ? "Test mode is on."
            : restart ? "Restart Windows to finish. The watermark appears after the restart."
            : secureBoot ? "Secure Boot is on. Turn it off in your PC's firmware settings first."
            : !HasPackage ? "Choose the driver package first; the setup script comes with it."
            : "Runs install.ps1 -EnableTestSigning as administrator. Restart Windows afterwards.";

        InstallDriverHint = restart ? "Restart Windows first to finish turning on test mode."
            : !testMode ? "Turn on test mode first."
            : !HasPackage ? "Choose the driver package first."
            : installed ? "Installed. Install again to update the driver."
            : "Runs install.ps1 as administrator. It trusts the driver's test certificate and installs the driver.";

        RemoveDriverHint = !installed ? "The driver isn't installed."
            : !HasPackage ? "Choose the driver package first; the removal script comes with it."
            : "Runs install.ps1 -Uninstall as administrator. Test mode stays on.";

        EnableTestModeCommand.NotifyCanExecuteChanged();
        InstallDriverCommand.NotifyCanExecuteChanged();
        RemoveDriverCommand.NotifyCanExecuteChanged();
    }
}
