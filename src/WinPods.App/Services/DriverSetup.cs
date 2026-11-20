namespace WinPods.App.Services;

/// <summary>BitLocker protection of the Windows drive, as far as an unelevated app can tell.</summary>
public enum BitLockerState
{
    /// <summary>Couldn't tell (no shell property, or a state like "decrypting"): the sheet keeps the BitLocker step.</summary>
    Unknown,

    /// <summary>The Windows drive isn't encrypted: changing Secure Boot can't trigger a recovery-key prompt.</summary>
    NotEncrypted,

    /// <summary>Encrypted and protected: a firmware or boot change would ask for the recovery key at the next start.</summary>
    On,

    /// <summary>Encrypted, protection suspended: Windows resumes it by itself after the counted restarts.</summary>
    Suspended,
}

/// <summary>Facts behind the Noise Control page's status rows and the setup sheet.</summary>
/// <param name="DriverInstalled">The WinPodsAap package is in the driver store (or its service exists).</param>
/// <param name="TestModeActive">The current boot has TESTSIGNING on, so Windows loads the test-signed driver.</param>
/// <param name="ServiceFound">The transport reports available: the driver serves the AirPods' AAP service.</param>
/// <param name="SecureBootEnabled">Secure Boot is on, so test mode cannot be turned on.</param>
/// <param name="BitLocker">BitLocker protection of the Windows drive.</param>
/// <param name="UnavailableReason">The transport's own explanation while <paramref name="ServiceFound"/> is false.</param>
public sealed record DriverStatus(
    bool DriverInstalled,
    bool TestModeActive,
    bool ServiceFound,
    bool SecureBootEnabled,
    BitLockerState BitLocker,
    string? UnavailableReason);

/// <summary>What <c>driver/WinPodsAap/install.ps1</c> is asked to do. The switches live in <see cref="InstallScript"/>.</summary>
public enum DriverAction
{
    /// <summary>Suspend BitLocker for the next two restarts, before the user changes Secure Boot in the firmware.</summary>
    SuspendBitLocker,

    /// <summary>Turn test mode on (nothing else); a restart applies it.</summary>
    EnableTestMode,

    /// <summary>Trust the package's test certificate (replacing older WinPods ones) and install the driver.</summary>
    InstallDriver,

    /// <summary>Remove every WinPodsAap package and every WinPods test certificate. Test mode stays as it is.</summary>
    RemoveDriver,

    /// <summary>Turn test mode off; a restart applies it.</summary>
    DisableTestMode,
}

public enum DriverActionOutcome
{
    Succeeded,

    /// <summary>The script ran and reported an error (non-zero exit code).</summary>
    Failed,

    /// <summary>The script couldn't be started: none found, an outdated one, or PowerShell didn't start.</summary>
    NotStarted,

    /// <summary>The user said No to the administrator (UAC) prompt; nothing ran.</summary>
    Cancelled,
}

/// <param name="Outcome">How it went.</param>
/// <param name="ExitCode">install.ps1's exit code (<see cref="InstallExitCode"/>); 0 unless it ran.</param>
/// <param name="Message">
/// The script's one-line result (<c>WINPODS_RESULT</c>) or, for <see cref="DriverActionOutcome.NotStarted"/>, why it
/// didn't start. Null when unknown (e.g. no log).
/// </param>
/// <param name="LogPath">The run's transcript, when it exists. Always null in demo mode.</param>
public sealed record DriverActionResult(
    DriverActionOutcome Outcome,
    int ExitCode = 0,
    string? Message = null,
    string? LogPath = null);

/// <summary>
/// Reads the WinPods driver's status and runs its <c>install.ps1</c> as administrator. The UI calls
/// <see cref="RunAsync"/> only from a button whose label says what happens; nothing here runs on its own.
/// </summary>
public interface IDriverSetupService
{
    /// <summary>
    /// A test mode change made in this session that waits for a restart: true turns it on, false turns it off, null
    /// none. Windows only reports the current boot's options to unelevated apps, so this can't be read back.
    /// </summary>
    bool? PendingTestMode { get; }

    /// <summary>
    /// A compatible copy of install.ps1 ships with WinPods, so every action except Install works without the
    /// downloaded package (the user may have deleted it long ago).
    /// </summary>
    bool HasBuiltInScript { get; }

    /// <summary>Reads the current facts off the UI thread. Never throws.</summary>
    Task<DriverStatus> GetStatusAsync();

    /// <summary>A driver package shipped in a <c>driver</c> folder next to WinPods.exe, or null.</summary>
    string? FindBundledPackage();

    /// <summary>
    /// The package folder for a folder the user picked: the folder itself or one of its subfolders (the extracted
    /// zip may be nested), when it holds <c>WinPodsAap.inf</c>, <c>.sys</c> and <c>.cat</c>. Null otherwise.
    /// </summary>
    string? ResolvePackage(string folder);

    /// <summary>
    /// Runs install.ps1 elevated for <paramref name="action"/> and waits for it. <paramref name="packageFolder"/> is
    /// required for Install and optional otherwise. Never throws.
    /// </summary>
    Task<DriverActionResult> RunAsync(DriverAction action, string? packageFolder);
}
