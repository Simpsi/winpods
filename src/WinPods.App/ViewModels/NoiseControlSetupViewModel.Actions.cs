using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Controls;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.ViewModels;

// Running the elevated steps and reporting their outcome next to Done: the script's own result line (WINPODS_RESULT),
// put in the sheet's words, plus "Open Log" for the transcript. The result line is a live region, so screen readers
// announce "waiting…" and the outcome without focus moving.
public sealed partial class NoiseControlSetupViewModel
{
    private const string GuideUri = "https://github.com/Simpsi/winpods/blob/main/docs/DRIVER.md#5-install-test-signing-development-machines-only";
    private const string ReleasesUri = "https://github.com/Simpsi/winpods/releases";
    private const string RecoveryKeyUri = "https://aka.ms/myrecoverykey";

    /// <summary>The transport re-probes the driver every 10 s, so look again a little later after an action.</summary>
    private static readonly TimeSpan TransportProbeDelay = TimeSpan.FromSeconds(11);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string _resultMessage = string.Empty;

    [ObservableProperty]
    private StatusLevel _resultLevel;

    /// <summary>Transcript of the last script run, for "Open Log".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultLog))]
    [NotifyCanExecuteChangedFor(nameof(OpenLogCommand))]
    private string? _resultLogPath;

    public bool HasResult => !string.IsNullOrEmpty(ResultMessage);

    public bool HasResultLog => ResultLogPath is not null;

    [RelayCommand]
    private void OpenGuide() => ShellLauncher.Open(GuideUri);

    [RelayCommand]
    private void OpenReleases() => ShellLauncher.Open(ReleasesUri);

    [RelayCommand]
    private void OpenRecoveryKey() => ShellLauncher.Open(RecoveryKeyUri);

    [RelayCommand(CanExecute = nameof(HasResultLog))]
    private void OpenLog()
    {
        if (ResultLogPath is { } path)
            ShellLauncher.Open(path);
    }

    [RelayCommand(CanExecute = nameof(CanSuspendBitLocker))]
    private Task SuspendBitLockerAsync() => RunAsync(DriverAction.SuspendBitLocker);

    [RelayCommand(CanExecute = nameof(CanEnableTestMode))]
    private Task EnableTestModeAsync() => RunAsync(DriverAction.EnableTestMode);

    [RelayCommand(CanExecute = nameof(CanInstallDriver))]
    private Task InstallDriverAsync() => RunAsync(DriverAction.InstallDriver);

    [RelayCommand(CanExecute = nameof(CanRemoveDriver))]
    private Task RemoveDriverAsync() => RunAsync(DriverAction.RemoveDriver);

    [RelayCommand(CanExecute = nameof(CanDisableTestMode))]
    private Task DisableTestModeAsync() => RunAsync(DriverAction.DisableTestMode);

    private bool CanSuspendBitLocker() =>
        !IsBusy && HasScript && _status is not null && EffectiveBitLocker != BitLockerState.NotEncrypted;

    private bool CanEnableTestMode() =>
        !IsBusy && HasScript && _status is { TestModeActive: false, SecureBootEnabled: false } && _setup.PendingTestMode != true;

    private bool CanInstallDriver() =>
        !IsBusy && HasPackage && _status is { TestModeActive: true } && _setup.PendingTestMode != false;

    private bool CanRemoveDriver() => !IsBusy && HasScript && _status is { DriverInstalled: true };

    private bool CanDisableTestMode() =>
        !IsBusy && HasScript && _status is { } status
        && (status.TestModeActive ? _setup.PendingTestMode != false : _setup.PendingTestMode == true);

    private async Task RunAsync(DriverAction action)
    {
        IsBusy = true;
        ShowResult(StatusLevel.Neutral, "Waiting for the administrator PowerShell window to finish…", logPath: null);
        DriverActionResult result;
        try
        {
            result = await _setup.RunAsync(action, PackageFolder);
        }
        catch (Exception ex)
        {
            Log.Error($"Driver setup action {action} failed", ex);
            result = new DriverActionResult(DriverActionOutcome.NotStarted, Message: ex.Message);
        }
        finally
        {
            if (!_disposed)
                IsBusy = false;
        }

        if (_disposed)
            return;

        if (result.Outcome == DriverActionOutcome.Succeeded)
        {
            // The test mode actions suspend BitLocker too when it protects the drive.
            if (action is DriverAction.SuspendBitLocker or DriverAction.EnableTestMode or DriverAction.DisableTestMode)
                _bitLockerSuspended = true;
            _undoing = action is DriverAction.RemoveDriver or DriverAction.DisableTestMode;
        }

        await RefreshAsync();
        ShowOutcome(action, result);
        if (result.Outcome == DriverActionOutcome.Succeeded && action is DriverAction.InstallDriver or DriverAction.RemoveDriver)
            _ = RefreshLaterAsync();
    }

    private void ShowOutcome(DriverAction action, DriverActionResult result)
    {
        var scriptText = InstallScript.ForDisplay(result.Message);
        switch (result.Outcome)
        {
            case DriverActionOutcome.Cancelled:
                ShowResult(StatusLevel.Neutral, "You declined the administrator prompt, so nothing was changed.", logPath: null);
                break;
            case DriverActionOutcome.NotStarted:
                ShowResult(StatusLevel.Warning,
                    $"Couldn't {ActionPhrase(action)}. {result.Message ?? "Windows PowerShell didn't start."}", logPath: null);
                break;
            case DriverActionOutcome.Failed:
                ShowResult(StatusLevel.Warning, FailureMessage(action, result, scriptText), result.LogPath);
                break;
            default:
                var message = SuccessMessage(action, scriptText);
                if (InstallScript.KeptLegacyCertificates(result.Message))
                    message += " Test certificates of older WinPods releases are still trusted; Open Log lists them.";
                ShowResult(StatusLevel.Positive, message, result.LogPath);
                break;
        }
    }

    private static string ActionPhrase(DriverAction action) => action switch
    {
        DriverAction.SuspendBitLocker => "suspend BitLocker",
        DriverAction.EnableTestMode => "turn on test mode",
        DriverAction.InstallDriver => "install the driver",
        DriverAction.RemoveDriver => "remove the driver",
        _ => "turn off test mode",
    };

    /// <summary>"Couldn't …." + the script's explanation + what to do in this sheet. "Open Log" has the rest.</summary>
    private string FailureMessage(DriverAction action, DriverActionResult result, string scriptText)
    {
        var code = (InstallExitCode)result.ExitCode;
        var detail = scriptText.Length > 0 ? scriptText
            : code == InstallExitCode.Unexpected && result.LogPath is null
                // PowerShell couldn't bind the parameters (an older script) or the script never ran elevated.
                ? "The setup script stopped before it started. The driver package may be from an older WinPods version."
            : $"The setup script stopped with exit code {result.ExitCode}.";
        var next = code switch
        {
            InstallExitCode.PackageIncomplete => $" Choose the extracted {PackageName} folder.",
            InstallExitCode.CertificateInvalid => $" Download {PackageName}.zip again.",
            InstallExitCode.TestModeOff => " Turn on test mode and restart Windows first.",
            InstallExitCode.SecureBootOn => " Suspend BitLocker, turn off Secure Boot in your PC's firmware settings, then try again.",
            InstallExitCode.BitLockerOn => " Suspend BitLocker (step 2), then try again.",
            InstallExitCode.BitLockerUnknown or InstallExitCode.BitLockerSuspendFailed
                when !detail.Contains("Control Panel", StringComparison.OrdinalIgnoreCase)
                => " If your drive is encrypted, suspend BitLocker in Control Panel > BitLocker Drive Encryption, then try again.",
            _ => string.Empty,
        };
        return $"Couldn't {ActionPhrase(action)}. {detail}{next}";
    }

    private string SuccessMessage(DriverAction action, string scriptText)
    {
        var text = scriptText.Length > 0 ? scriptText : action switch
        {
            DriverAction.SuspendBitLocker =>
                "BitLocker is suspended for the next two restarts. You can change Secure Boot in your firmware settings now.",
            DriverAction.EnableTestMode => "Test mode is turned on. Restart Windows, then come back to install the driver.",
            DriverAction.InstallDriver => _status is { ServiceFound: false }
                ? $"The driver is installed. Noise control turns on once Windows finds your {_modelName}; connect them if they aren't."
                : "The driver is installed.",
            DriverAction.RemoveDriver => "The driver and its test certificates are removed.",
            _ => "Test mode turns off when you restart Windows. Then turn Secure Boot back on in your firmware settings.",
        };

        if (action == DriverAction.RemoveDriver && _status is { TestModeActive: true } && _setup.PendingTestMode != false)
            text += " Test mode is still on: turn it off below if you don't plan to reinstall.";
        return text;
    }

    /// <summary>
    /// Clears first, so the same message twice (e.g. declining UAC again) is announced again, and the indicator is
    /// laid out before <c>LiveRegion.Announce</c> raises its event.
    /// </summary>
    private void ShowResult(StatusLevel level, string message, string? logPath)
    {
        ResultMessage = string.Empty;
        ResultLogPath = logPath;
        ResultLevel = level;
        ResultMessage = message;
    }

    private async Task RefreshLaterAsync()
    {
        await Task.Delay(TransportProbeDelay);
        if (!_disposed)
            await RefreshAsync();
    }
}
