using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Controls;
using WinPods.App.Resources;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.ViewModels;

// Running the elevated steps and reporting their outcome next to Done: the script's own result line (WINPODS_RESULT),
// put in the sheet's words, plus "Open Log" for the transcript. The result line is a live region, so screen readers
// announce "waiting…" and the outcome without focus moving. install.ps1 writes English: in English its message is part
// of the outcome; in other languages the outcome is the sheet's own (localized) text and the script's message is shown
// as it is under a localized heading (ResultDetails).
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

    /// <summary>install.ps1's own (English) message when the UI language isn't English; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultDetails))]
    private string _resultDetails = string.Empty;

    public bool HasResult => !string.IsNullOrEmpty(ResultMessage);

    public bool HasResultDetails => !string.IsNullOrEmpty(ResultDetails);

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
        ShowResult(StatusLevel.Neutral, L.Get("Setup_Waiting"), logPath: null);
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
        // The script's message is English: inline in English, under its own heading in other languages.
        var inline = L.IsEnglish ? scriptText : string.Empty;
        var details = L.IsEnglish ? null : scriptText;
        switch (result.Outcome)
        {
            case DriverActionOutcome.Cancelled:
                ShowResult(StatusLevel.Neutral, L.Get("Setup_Declined"), logPath: null);
                break;
            case DriverActionOutcome.NotStarted:
                // Not the script's text: WinPods' own reason (localized) or the system's error message.
                ShowResult(StatusLevel.Warning,
                    $"{FailureLead(action)} {result.Message ?? L.Get("Setup_PowerShellDidntStart")}", logPath: null);
                break;
            case DriverActionOutcome.Failed:
                ShowResult(StatusLevel.Warning, FailureMessage(action, result, scriptText, inline), result.LogPath, details);
                break;
            default:
                var message = SuccessMessage(action, inline);
                if (InstallScript.KeptLegacyCertificates(result.Message))
                    message += " " + L.Get("Setup_Done_LegacyCerts");
                ShowResult(StatusLevel.Positive, message, result.LogPath, details);
                break;
        }
    }

    /// <summary>"Couldn't install the driver." for each action.</summary>
    private static string FailureLead(DriverAction action) => action switch
    {
        DriverAction.SuspendBitLocker => L.Get("Setup_Fail_SuspendBitLocker"),
        DriverAction.EnableTestMode => L.Get("Setup_Fail_EnableTestMode"),
        DriverAction.InstallDriver => L.Get("Setup_Fail_InstallDriver"),
        DriverAction.RemoveDriver => L.Get("Setup_Fail_RemoveDriver"),
        _ => L.Get("Setup_Fail_DisableTestMode"),
    };

    /// <summary>
    /// "Couldn't …." + the explanation + what to do in this sheet. "Open Log" has the rest. <paramref name="inline"/>
    /// is the script's message when it belongs in the sentence (English), else empty; without it the sheet explains.
    /// </summary>
    private string FailureMessage(DriverAction action, DriverActionResult result, string scriptText, string inline)
    {
        var code = (InstallExitCode)result.ExitCode;
        var detail = inline.Length > 0 ? inline
            : scriptText.Length > 0 ? string.Empty // shown under its heading
            : code == InstallExitCode.Unexpected && result.LogPath is null
                // PowerShell couldn't bind the parameters (an older script) or the script never ran elevated.
                ? L.Get("Setup_Fail_OldScript")
            : L.Format("Setup_Fail_ExitCode", result.ExitCode);
        var next = code switch
        {
            InstallExitCode.PackageIncomplete => L.Format("Setup_Next_PackageIncomplete", PackageName),
            InstallExitCode.CertificateInvalid => L.Format("Setup_Next_CertificateInvalid", PackageName),
            InstallExitCode.TestModeOff => L.Get("Setup_Install_TestModeFirst"),
            InstallExitCode.SecureBootOn => L.Get("Setup_Next_SecureBootOn"),
            InstallExitCode.BitLockerOn => L.Get("Setup_Next_BitLockerOn"),
            InstallExitCode.BitLockerUnknown or InstallExitCode.BitLockerSuspendFailed
                when !scriptText.Contains("Control Panel", StringComparison.OrdinalIgnoreCase)
                => L.Get("Setup_Next_BitLockerManual"),
            _ => string.Empty,
        };
        return string.Join(" ", new[] { FailureLead(action), detail, next }.Where(part => part.Length > 0));
    }

    /// <param name="inline">The script's message when it is the outcome (English), else empty: the sheet's own text.</param>
    private string SuccessMessage(DriverAction action, string inline)
    {
        var text = inline.Length > 0 ? inline : action switch
        {
            DriverAction.SuspendBitLocker => L.Get("Setup_Done_SuspendBitLocker"),
            DriverAction.EnableTestMode => L.Get("Setup_Done_EnableTestMode"),
            DriverAction.InstallDriver => _status is { ServiceFound: false }
                ? L.Format("Setup_Done_InstallWaiting", _modelName)
                : L.Get("Setup_Done_Install"),
            DriverAction.RemoveDriver => L.Get("Setup_Done_Remove"),
            _ => L.Get("Setup_Done_DisableTestMode"),
        };

        if (action == DriverAction.RemoveDriver && _status is { TestModeActive: true } && _setup.PendingTestMode != false)
            text += " " + L.Get("Setup_Done_TestModeStillOn");
        return text;
    }

    /// <summary>
    /// Clears first, so the same message twice (e.g. declining UAC again) is announced again, and the indicator is
    /// laid out before <c>LiveRegion.Announce</c> raises its event. <paramref name="details"/>: install.ps1's English
    /// message, shown under a heading when the UI language isn't English.
    /// </summary>
    private void ShowResult(StatusLevel level, string message, string? logPath, string? details = null)
    {
        ResultMessage = string.Empty;
        ResultDetails = details ?? string.Empty;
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
