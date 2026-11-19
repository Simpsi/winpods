using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Services;

/// <summary>
/// Minimal App-side driver checks (Platform has no public helpers for them): the driver store / service key, the
/// boot options and the Secure Boot state from the registry, and <see cref="IAapTransport.IsAvailable"/> for the AAP
/// service. Runs <c>install.ps1</c> through ShellExecute "runas" with Windows PowerShell, so Windows shows its UAC
/// prompt every time.
/// </summary>
public sealed class WindowsDriverSetup : IDriverSetupService
{
    private const string InstallScript = "install.ps1";
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\WinPodsAap";
    private const string ControlKey = @"SYSTEM\CurrentControlSet\Control";
    private const string SecureBootKey = @"SYSTEM\CurrentControlSet\Control\SecureBoot\State";
    private const int ErrorCancelled = 1223; // the user declined the UAC prompt

    private static readonly string[] PackageFiles = { InstallScript, "WinPodsAap.inf", "WinPodsAap.sys", "WinPodsAap.cat" };

    private readonly IAapTransport _transport;

    public WindowsDriverSetup(IAapTransport transport) => _transport = transport;

    public bool RestartPending { get; private set; }

    public Task<DriverStatus> GetStatusAsync() => Task.Run(() =>
    {
        var serviceFound = false;
        string? reason = null;
        try
        {
            serviceFound = _transport.IsAvailable;
            reason = serviceFound ? null : _transport.UnavailableReason;
        }
        catch (Exception ex)
        {
            Log.Warn($"Reading the AAP transport state failed: {ex.Message}");
        }

        return new DriverStatus(IsDriverInstalled(), IsTestModeActive(), serviceFound, IsSecureBootEnabled(), reason);
    });

    public string? FindBundledPackage()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "driver");
        return Directory.Exists(bundled) ? ResolvePackage(bundled) : null;
    }

    public string? ResolvePackage(string folder)
    {
        try
        {
            if (IsPackage(folder))
                return Path.GetFullPath(folder);
            return Directory.EnumerateDirectories(folder).FirstOrDefault(IsPackage) is { } nested
                ? Path.GetFullPath(nested)
                : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not inspect the driver folder '{folder}': {ex.Message}");
            return null;
        }
    }

    public async Task<DriverActionResult> RunAsync(DriverAction action, string packageFolder)
    {
        // -EnableTestSigning installs the driver as well when test mode is already on; never do that by surprise.
        if (action == DriverAction.EnableTestMode && IsTestModeActive())
            return new DriverActionResult(DriverActionOutcome.Succeeded);

        // No trailing backslash inside the quotes ("C:\pkg\" would escape the closing quote); a drive root keeps
        // its separator and gets a "." instead.
        var folder = Path.TrimEndingDirectorySeparator(packageFolder);
        if (Path.EndsInDirectorySeparator(folder))
            folder += ".";
        var script = Path.Combine(folder, InstallScript);
        if (!File.Exists(script))
            return new DriverActionResult(DriverActionOutcome.Failed, Error: $"{InstallScript} was not found in {folder}.");

        var switches = action switch
        {
            DriverAction.EnableTestMode => " -EnableTestSigning",
            DriverAction.RemoveDriver => " -Uninstall",
            _ => string.Empty,
        };
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -PackageDir \"{folder}\"{switches}",
            WorkingDirectory = folder,
            UseShellExecute = true,
            Verb = "runas",
        };

        Log.Info($"Driver setup: running {InstallScript}{switches} from {folder} as administrator");
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return new DriverActionResult(DriverActionOutcome.Failed, Error: "PowerShell did not start.");

            await process.WaitForExitAsync().ConfigureAwait(false);
            var exitCode = process.ExitCode;
            Log.Info($"Driver setup: {InstallScript}{switches} exited with {exitCode}");
            if (exitCode != 0)
                return new DriverActionResult(DriverActionOutcome.Failed, exitCode);

            if (action == DriverAction.EnableTestMode)
                RestartPending = true;
            return new DriverActionResult(DriverActionOutcome.Succeeded);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            Log.Info("Driver setup: the administrator prompt was declined");
            return new DriverActionResult(DriverActionOutcome.Cancelled);
        }
        catch (Exception ex)
        {
            Log.Error($"Driver setup: running {InstallScript} failed", ex);
            return new DriverActionResult(DriverActionOutcome.Failed, Error: ex.Message);
        }
    }

    private static bool IsPackage(string folder) =>
        PackageFiles.All(file => File.Exists(Path.Combine(folder, file)));

    /// <summary>
    /// The driver store is the truth for "installed" (it also covers a package staged before the AirPods' devnode
    /// exists, and a service key left behind after removal). The service key is the fallback when the store
    /// cannot be listed.
    /// </summary>
    private static bool IsDriverInstalled()
    {
        try
        {
            var repository = Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository");
            if (Directory.Exists(repository))
                return Directory.EnumerateDirectories(repository, "winpodsaap.inf_*").Any();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not list the driver store: {ex.Message}");
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceKey, writable: false);
            return key is not null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the WinPodsAap service key: {ex.Message}");
            return false;
        }
    }

    /// <summary>SystemStartOptions holds the options of the current boot (not localized, unlike bcdedit's output).</summary>
    private static bool IsTestModeActive()
    {
        try
        {
            using var control = Registry.LocalMachine.OpenSubKey(ControlKey, writable: false);
            return control?.GetValue("SystemStartOptions") is string options && options
                .Split(new[] { ' ', '\t', '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(option => option.Equals("TESTSIGNING", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read SystemStartOptions: {ex.Message}");
            return false;
        }
    }

    private static bool IsSecureBootEnabled()
    {
        try
        {
            using var state = Registry.LocalMachine.OpenSubKey(SecureBootKey, writable: false);
            return state?.GetValue("UEFISecureBootEnabled") is int value && value != 0;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the Secure Boot state: {ex.Message}");
            return false;
        }
    }
}
