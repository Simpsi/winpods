using CommunityToolkit.Mvvm.ComponentModel;
using WinPods.App.Controls;
using WinPods.App.Resources;
using WinPods.App.Services;

namespace WinPods.App.ViewModels;

// The setup sheet's state: the driver package, six numbered steps (package, BitLocker, Secure Boot, test mode, restart,
// install) and the Undo group. Exactly one step button is filled, and only when it can run; a disabled step always
// says why in its hint.
public sealed partial class NoiseControlSetupViewModel
{
    private enum SetupStep
    {
        None,
        Package,
        SuspendBitLocker,
        EnableTestMode,
        InstallDriver,
    }

    /// <summary>BitLocker was suspended by a script run in this session (the shell may not be able to tell).</summary>
    private bool _bitLockerSuspended;

    /// <summary>
    /// The user is undoing (removed the driver, turned test mode off, or opened the sheet from the page's Undo row):
    /// no step is filled, so the sheet never pushes a reinstall. A setup step that succeeds ends it.
    /// </summary>
    private bool _undoing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPackage), nameof(ShowReleasesLink), nameof(PackageText), nameof(PackageToolTip))]
    private string? _packageFolder;

    /// <summary>An elevated install.ps1 is running; every action waits for it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    // ── The one filled button ─────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _isChooseFolderNext;

    [ObservableProperty]
    private bool _isSuspendBitLockerNext;

    [ObservableProperty]
    private bool _isTestModeNext;

    [ObservableProperty]
    private bool _isInstallNext;

    // ── Step 2: BitLocker ─────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private StatusLevel _bitLockerLevel;

    [ObservableProperty]
    private string _bitLockerText = Checking;

    [ObservableProperty]
    private string _bitLockerHint = Checking;

    /// <summary>Protection is on (or can't be read): the step offers "Suspend BitLocker" instead of a status.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBitLockerStatus))]
    private bool _showSuspendBitLockerButton = true;

    // ── Step 3: Secure Boot ───────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private StatusLevel _secureBootLevel;

    [ObservableProperty]
    private string _secureBootText = Checking;

    // ── Step 4: test mode ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Test mode is on (or turned on and waiting for the restart): the step shows a status, not the button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEnableTestModeButton))]
    private bool _isTestModeStepDone;

    [ObservableProperty]
    private StatusLevel _testModeStepLevel;

    [ObservableProperty]
    private string _testModeStepText = string.Empty;

    [ObservableProperty]
    private string _enableTestModeHint = Checking;

    // ── Step 5: restart ───────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private StatusLevel _restartLevel;

    [ObservableProperty]
    private string _restartText = Checking;

    [ObservableProperty]
    private string _restartHint = string.Empty;

    // ── Step 6 and Undo ───────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private string _installDriverHint = Checking;

    [ObservableProperty]
    private string _removeDriverHint = Checking;

    [ObservableProperty]
    private string _disableTestModeHint = Checking;

    public bool HasPackage => !string.IsNullOrEmpty(PackageFolder);

    /// <summary>Step 1's "Open the WinPods releases" link, directly under the row that needs it.</summary>
    public bool ShowReleasesLink => !HasPackage;

    public bool IsIdle => !IsBusy;

    public bool ShowBitLockerStatus => !ShowSuspendBitLockerButton;

    public bool ShowEnableTestModeButton => !IsTestModeStepDone;

    public string PackageText =>
        PackageFolder is null ? L.Format("Setup_Package_Download", PackageName)
        : string.Equals(PackageFolder, _bundledPackage, StringComparison.OrdinalIgnoreCase) ? L.Get("Setup_Package_Included")
        : PackageFolder;

    /// <summary>The full path, for the "Included with WinPods" case and long paths.</summary>
    public string? PackageToolTip => PackageFolder;

    // What each elevated button runs, for its tooltip (people who want to check before they say Yes to UAC).
    public string SuspendBitLockerCommandLine => InstallScript.CommandLine(DriverAction.SuspendBitLocker);

    public string EnableTestModeCommandLine => InstallScript.CommandLine(DriverAction.EnableTestMode);

    public string InstallDriverCommandLine => InstallScript.CommandLine(DriverAction.InstallDriver);

    public string RemoveDriverCommandLine => InstallScript.CommandLine(DriverAction.RemoveDriver);

    public string DisableTestModeCommandLine => InstallScript.CommandLine(DriverAction.DisableTestMode);

    /// <summary>A script to run: the copy that ships with WinPods, or the chosen package's.</summary>
    private bool HasScript => _setup.HasBuiltInScript || HasPackage;

    private BitLockerState EffectiveBitLocker => _status?.BitLocker switch
    {
        null => BitLockerState.Unknown,
        // The shell couldn't tell, but a script run suspended it. A shell that says "On" again is believed.
        BitLockerState.Unknown when _bitLockerSuspended => BitLockerState.Suspended,
        { } state => state,
    };

    /// <summary>
    /// Uses the folder the user picked (or the package inside it). Returns false, with an explanation in the result
    /// line, when it holds no driver package.
    /// </summary>
    public bool UsePackageFolder(string folder)
    {
        var package = _setup.ResolvePackage(folder);
        if (package is null)
        {
            ShowResult(StatusLevel.Warning, L.Format("Setup_Package_Invalid", PackageName), logPath: null);
            return false;
        }

        PackageFolder = package;
        ShowResult(StatusLevel.Neutral, string.Empty, logPath: null);
        return true;
    }

    partial void OnPackageFolderChanged(string? value) => UpdateDerived();

    partial void OnIsBusyChanged(bool value) => UpdateDerived();

    /// <summary>Step states, hints, the next step and command availability; called from <see cref="UpdateDerived"/>.</summary>
    private void UpdateSheet(bool installed, bool testMode, bool turningOn, bool turningOff)
    {
        var known = _status is not null;
        var secureBoot = _status?.SecureBootEnabled == true;
        var bitLocker = EffectiveBitLocker;
        var noScript = !HasScript ? L.Get("Setup_NoScript") : null;

        UpdateBitLockerStep(known, bitLocker, noScript);

        SecureBootLevel = !known ? StatusLevel.Neutral : secureBoot ? StatusLevel.Warning : StatusLevel.Positive;
        SecureBootText = !known ? Checking : secureBoot ? L.Get("Setup_On") : L.Get("Setup_Off");

        IsTestModeStepDone = testMode || turningOn;
        TestModeStepLevel = turningOff ? StatusLevel.Warning : StatusLevel.Positive;
        TestModeStepText = turningOff ? L.Get("Setup_OffAfterRestart") : turningOn ? L.Get("Setup_TurnedOn") : L.Get("Setup_On");
        EnableTestModeHint = !known ? Checking
            : turningOff ? L.Get("Setup_TestMode_TurnsOff")
            : testMode ? L.Get("Setup_TestMode_IsOn")
            : turningOn ? L.Get("Setup_TestMode_TurnedOn")
            : secureBoot ? L.Get("Setup_TestMode_SecureBootFirst")
            : noScript ?? L.Get("Setup_TestMode_Runs");

        RestartLevel = turningOn || turningOff ? StatusLevel.Warning : testMode ? StatusLevel.Positive : StatusLevel.Neutral;
        RestartText = !known ? Checking
            : turningOn || turningOff ? L.Get("Setup_Restart_Waiting")
            : testMode ? L.Get("Setup_Done")
            : L.Get("Setup_Restart_AfterStep4");
        RestartHint = turningOn ? L.Get("Setup_Restart_HintTurningOn")
            : turningOff ? L.Get("Setup_Restart_HintTurningOff")
            : testMode ? L.Get("Setup_Restart_HintTestMode")
            : L.Get("Setup_Restart_HintDefault");

        InstallDriverHint = !known ? Checking
            : turningOff ? L.Get("Setup_Install_TurningOff")
            : turningOn ? L.Get("Setup_Install_RestartFirst")
            : !testMode ? L.Get("Setup_Install_TestModeFirst")
            : !HasPackage ? L.Get("Setup_Install_PackageFirst")
            : installed ? L.Get("Setup_Install_Installed")
            : L.Get("Setup_Install_Runs") + (_setup.HasBuiltInScript ? string.Empty : " " + L.Get("Setup_Install_KeepFolder"));

        RemoveDriverHint = !known ? Checking
            : !installed ? L.Get("Setup_Remove_NotInstalled")
            : noScript ?? L.Get("Setup_Remove_Runs");

        DisableTestModeHint = !known ? Checking
            : turningOff ? L.Get("Setup_TestMode_TurnsOff")
            : !testMode && !turningOn ? L.Get("Setup_DisableTestMode_IsOff")
            : noScript
              ?? L.Get("Setup_DisableTestMode_Runs")
              + (installed ? " " + L.Get("Setup_DisableTestMode_Installed") : string.Empty);

        var next = NextStep(known, installed, testMode, turningOn, turningOff, secureBoot, bitLocker);
        IsChooseFolderNext = next == SetupStep.Package && !IsBusy;
        IsSuspendBitLockerNext = next == SetupStep.SuspendBitLocker && CanSuspendBitLocker();
        IsTestModeNext = next == SetupStep.EnableTestMode && CanEnableTestMode();
        IsInstallNext = next == SetupStep.InstallDriver && CanInstallDriver();

        SuspendBitLockerCommand.NotifyCanExecuteChanged();
        EnableTestModeCommand.NotifyCanExecuteChanged();
        InstallDriverCommand.NotifyCanExecuteChanged();
        RemoveDriverCommand.NotifyCanExecuteChanged();
        DisableTestModeCommand.NotifyCanExecuteChanged();
    }

    private void UpdateBitLockerStep(bool known, BitLockerState bitLocker, string? noScript)
    {
        // The shell couldn't tell, but the script ran: suspended, or nothing to suspend. Either way the step is done.
        var doneUnseen = _status?.BitLocker == BitLockerState.Unknown && bitLocker == BitLockerState.Suspended;
        ShowSuspendBitLockerButton = bitLocker is BitLockerState.On or BitLockerState.Unknown;
        BitLockerLevel = bitLocker switch
        {
            BitLockerState.On => StatusLevel.Warning,
            BitLockerState.Suspended or BitLockerState.NotEncrypted => StatusLevel.Positive,
            _ => StatusLevel.Neutral,
        };
        BitLockerText = !known ? Checking : doneUnseen ? L.Get("Setup_Done") : bitLocker switch
        {
            BitLockerState.On => L.Get("Setup_On"),
            BitLockerState.Suspended => L.Get("Setup_BitLocker_Suspended"),
            BitLockerState.NotEncrypted => L.Get("Setup_BitLocker_NotEncrypted"),
            _ => L.Get("Setup_Unknown"),
        };
        BitLockerHint = !known ? Checking
            : doneUnseen ? L.Get("Setup_BitLocker_DoneHint")
            : bitLocker switch
        {
            BitLockerState.NotEncrypted => L.Get("Setup_BitLocker_NotEncryptedHint"),
            BitLockerState.Suspended => L.Get("Setup_BitLocker_SuspendedHint"),
            BitLockerState.On => L.Get("Setup_BitLocker_OnHint") + (noScript is null ? string.Empty : " " + noScript),
            _ => L.Get("Setup_BitLocker_UnknownHint") + (noScript is null ? string.Empty : " " + noScript),
        };
    }

    /// <summary>
    /// The step whose button is filled. Order: package → BitLocker (only while Secure Boot is still on, before the
    /// firmware change) → test mode → restart → install. Secure Boot and the restart happen outside WinPods, so while
    /// they are next no button is filled and their orange status leads.
    /// </summary>
    private SetupStep NextStep(bool known, bool installed, bool testMode, bool turningOn, bool turningOff,
        bool secureBoot, BitLockerState bitLocker)
    {
        if (!known || _undoing || turningOff || (installed && testMode))
            return SetupStep.None;
        if (!HasPackage && (!installed || !HasScript))
            return SetupStep.Package;
        if (testMode)
            return SetupStep.InstallDriver;
        if (turningOn)
            return SetupStep.None; // restart
        if (secureBoot)
            return bitLocker is BitLockerState.On or BitLockerState.Unknown ? SetupStep.SuspendBitLocker : SetupStep.None;
        return SetupStep.EnableTestMode;
    }
}
