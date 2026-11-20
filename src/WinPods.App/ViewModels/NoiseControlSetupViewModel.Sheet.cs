using CommunityToolkit.Mvvm.ComponentModel;
using WinPods.App.Controls;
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
        PackageFolder is null ? $"Download {PackageName}.zip from the WinPods releases, extract it, then choose the folder."
        : string.Equals(PackageFolder, _bundledPackage, StringComparison.OrdinalIgnoreCase) ? "Included with WinPods."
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
            ShowResult(StatusLevel.Warning,
                $"That folder doesn't contain the driver package (WinPodsAap.inf, .sys and .cat). Choose the extracted {PackageName} folder.",
                logPath: null);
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
        var noScript = !HasScript ? "Choose the driver package first; the setup script comes with it." : null;

        UpdateBitLockerStep(known, bitLocker, noScript);

        SecureBootLevel = !known ? StatusLevel.Neutral : secureBoot ? StatusLevel.Warning : StatusLevel.Positive;
        SecureBootText = !known ? Checking : secureBoot ? "On" : "Off";

        IsTestModeStepDone = testMode || turningOn;
        TestModeStepLevel = turningOff ? StatusLevel.Warning : StatusLevel.Positive;
        TestModeStepText = turningOff ? "Off after restart" : turningOn ? "Turned on" : "On";
        EnableTestModeHint = !known ? Checking
            : turningOff ? "Test mode turns off when you restart Windows."
            : testMode ? "Test mode is on. Windows shows “Test Mode” on the desktop while it is."
            : turningOn ? "Turned on. It takes effect when you restart Windows."
            : secureBoot ? "Turn off Secure Boot first (step 3)."
            : noScript
              ?? "Runs the setup script as administrator to turn on test mode. If BitLocker protects your drive, it's suspended for the next two restarts first.";

        RestartLevel = turningOn || turningOff ? StatusLevel.Warning : testMode ? StatusLevel.Positive : StatusLevel.Neutral;
        RestartText = !known ? Checking : turningOn || turningOff ? "Waiting for restart" : testMode ? "Done" : "After step 4";
        RestartHint = turningOn ? "Restart Windows to finish turning on test mode, then come back here to install the driver."
            : turningOff ? "Restart Windows to finish turning off test mode."
            : testMode ? "Windows is running in test mode."
            : "Windows applies test mode when it restarts.";

        InstallDriverHint = !known ? Checking
            : turningOff ? "Test mode turns off at the next restart, so Windows wouldn't load the driver."
            : turningOn ? "Restart Windows first to finish turning on test mode."
            : !testMode ? "Turn on test mode and restart Windows first."
            : !HasPackage ? "Choose the driver package first (step 1)."
            : installed ? "Installed. Install again to update the driver; older WinPods test certificates are replaced."
            : "Runs the setup script as administrator. It adds the driver's test certificate to Windows' trusted root certificates and installs the driver. Remove Driver takes both out again."
              + (_setup.HasBuiltInScript ? string.Empty : " Keep this folder: Remove Driver needs it.");

        RemoveDriverHint = !known ? Checking
            : !installed ? "The driver isn't installed."
            : noScript ?? "Runs the setup script as administrator. Removes the driver and every WinPods test certificate from the trusted root certificates.";

        DisableTestModeHint = !known ? Checking
            : turningOff ? "Test mode turns off when you restart Windows."
            : !testMode && !turningOn ? "Test mode is off."
            : noScript
              ?? "Runs the setup script as administrator; it suspends BitLocker first if needed. Takes effect after you restart Windows."
              + (installed ? " Noise control stops working. Remove the driver first to clean up completely." : string.Empty);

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
        BitLockerText = !known ? Checking : doneUnseen ? "Done" : bitLocker switch
        {
            BitLockerState.On => "On",
            BitLockerState.Suspended => "Suspended",
            BitLockerState.NotEncrypted => "Not encrypted",
            _ => "Unknown",
        };
        BitLockerHint = !known ? Checking
            : doneUnseen ? "Done. If BitLocker protects your drive, it's suspended for the next two restarts and resumes by itself."
            : bitLocker switch
        {
            BitLockerState.NotEncrypted => "Your Windows drive isn't encrypted, so there's nothing to suspend.",
            BitLockerState.Suspended =>
                "BitLocker is suspended and resumes by itself after the next restarts. Suspend it again if you change firmware settings another day.",
            BitLockerState.On => "BitLocker protects your Windows drive. Turning Secure Boot off or on would make Windows ask for the 48-digit recovery key at the next start. Suspend it for the next two restarts first; it resumes by itself."
                + (noScript is null ? string.Empty : " " + noScript),
            _ => "If your drive is encrypted (BitLocker or Device encryption), turning Secure Boot off or on can make Windows ask for your recovery key at the next start. Suspend protection first; it resumes by itself after two restarts."
                + (noScript is null ? string.Empty : " " + noScript),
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
