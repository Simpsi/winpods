namespace WinPods.App.Services;

/// <summary>Facts behind the Noise Control page's status rows and the setup sheet.</summary>
/// <param name="DriverInstalled">The WinPodsAap package is in the driver store (or its service exists).</param>
/// <param name="TestModeActive">The current boot has TESTSIGNING on, so Windows loads the test-signed driver.</param>
/// <param name="ServiceFound">The transport reports available: the driver serves the AirPods' AAP service.</param>
/// <param name="SecureBootEnabled">Secure Boot is on, so test mode cannot be turned on.</param>
/// <param name="UnavailableReason">The transport's own explanation while <paramref name="ServiceFound"/> is false.</param>
public sealed record DriverStatus(
    bool DriverInstalled,
    bool TestModeActive,
    bool ServiceFound,
    bool SecureBootEnabled,
    string? UnavailableReason);

/// <summary>What <c>driver/WinPodsAap/install.ps1</c> is asked to do.</summary>
public enum DriverAction
{
    /// <summary><c>install.ps1 -EnableTestSigning</c>: <c>bcdedit /set testsigning on</c>; a restart applies it.</summary>
    EnableTestMode,

    /// <summary><c>install.ps1 -PackageDir &lt;folder&gt;</c>: trust the test certificate, <c>pnputil /add-driver</c>.</summary>
    InstallDriver,

    /// <summary><c>install.ps1 -Uninstall</c>: remove the package and the test certificate.</summary>
    RemoveDriver,
}

public enum DriverActionOutcome
{
    Succeeded,

    /// <summary>The script ran and reported an error (non-zero exit code), or PowerShell could not start.</summary>
    Failed,

    /// <summary>The user said No to the administrator (UAC) prompt; nothing ran.</summary>
    Cancelled,
}

public sealed record DriverActionResult(DriverActionOutcome Outcome, int ExitCode = 0, string? Error = null);

/// <summary>
/// Reads the WinPods driver's status and runs its <c>install.ps1</c> as administrator. The UI calls
/// <see cref="RunAsync"/> only from a button whose label says what happens; nothing here runs on its own.
/// </summary>
public interface IDriverSetupService
{
    /// <summary>True after Enable Test Mode succeeded in this session: Windows applies it at the next restart.</summary>
    bool RestartPending { get; }

    /// <summary>Reads the current facts off the UI thread. Never throws.</summary>
    Task<DriverStatus> GetStatusAsync();

    /// <summary>A driver package shipped in a <c>driver</c> folder next to WinPods.exe, or null.</summary>
    string? FindBundledPackage();

    /// <summary>
    /// The package folder for a folder the user picked: the folder itself or one of its subfolders (the extracted
    /// zip may be nested), when it holds <c>install.ps1</c>, <c>WinPodsAap.inf</c>, <c>.sys</c> and <c>.cat</c>.
    /// Null otherwise.
    /// </summary>
    string? ResolvePackage(string folder);

    /// <summary>Runs <c>install.ps1</c> from <paramref name="packageFolder"/> elevated and waits for it. Never throws.</summary>
    Task<DriverActionResult> RunAsync(DriverAction action, string packageFolder);
}
