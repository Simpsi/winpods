using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Services;

/// <summary>
/// Minimal App-side driver checks (Platform has no public helpers for them): the driver store / service key, the
/// boot options and the Secure Boot state from the registry, BitLocker from the shell (<see cref="BitLockerProbe"/>),
/// and <see cref="IAapTransport.IsAvailable"/> for the AAP service. Runs install.ps1 through ShellExecute "runas" with
/// Windows PowerShell, so Windows shows its UAC prompt every time, and reads the outcome from the transcript it asks
/// the script to write (<see cref="InstallScript"/>).
/// </summary>
public sealed class WindowsDriverSetup : IDriverSetupService
{
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\WinPodsAap";
    private const string ControlKey = @"SYSTEM\CurrentControlSet\Control";
    private const string SecureBootKey = @"SYSTEM\CurrentControlSet\Control\SecureBoot\State";
    private const int ErrorCancelled = 1223; // the user declined the UAC prompt

    private const string OutdatedScript =
        "The setup script in this driver package is from an older WinPods version. Download the current driver package from the WinPods releases.";

    private static readonly string[] PackageFiles = { "WinPodsAap.inf", "WinPodsAap.sys", "WinPodsAap.cat" };

    private readonly IAapTransport _transport;
    private readonly string? _builtInScript;

    public WindowsDriverSetup(IAapTransport transport)
    {
        _transport = transport;
        _builtInScript = FindBuiltInScript();
    }

    public bool? PendingTestMode { get; private set; }

    public bool HasBuiltInScript => _builtInScript is not null;

    public async Task<DriverStatus> GetStatusAsync()
    {
        var bitLocker = BitLockerProbe.ReadAsync();
        var facts = await Task.Run(() =>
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

            return (Installed: IsDriverInstalled(), TestMode: IsTestModeActive(), serviceFound, SecureBoot: IsSecureBootEnabled(), reason);
        }).ConfigureAwait(false);

        return new DriverStatus(facts.Installed, facts.TestMode, facts.serviceFound, facts.SecureBoot,
            await bitLocker.ConfigureAwait(false), facts.reason);
    }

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

    public async Task<DriverActionResult> RunAsync(DriverAction action, string? packageFolder)
    {
        if (InstallScript.NeedsPackage(action) && packageFolder is null)
            return new DriverActionResult(DriverActionOutcome.NotStarted, Message: "Choose the driver package first.");

        var script = FindScript(packageFolder, out var problem);
        if (script is null)
            return new DriverActionResult(DriverActionOutcome.NotStarted, Message: problem);

        var logPath = NewLogPath();
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = InstallScript.BuildArguments(script, action, packageFolder, logPath),
            WorkingDirectory = Path.GetDirectoryName(script) ?? Environment.SystemDirectory,
            UseShellExecute = true,
            Verb = "runas",
        };

        var commandLine = InstallScript.CommandLine(action);
        Log.Info($"Driver setup: running {commandLine} ({script}) as administrator, log {logPath}");
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return new DriverActionResult(DriverActionOutcome.NotStarted, Message: "Windows PowerShell didn't start.");

            await process.WaitForExitAsync().ConfigureAwait(false);
            var exitCode = process.ExitCode;
            var result = InstallScript.ReadResult(logPath);
            var log = File.Exists(logPath) ? logPath : null;
            Log.Info($"Driver setup: {commandLine} exited with {exitCode}: {result?.Message ?? "(no result line)"}");

            if (exitCode != (int)InstallExitCode.Success)
                return new DriverActionResult(DriverActionOutcome.Failed, exitCode, result?.Message, log);

            UpdatePendingTestMode(action);
            return new DriverActionResult(DriverActionOutcome.Succeeded, exitCode, result?.Message, log);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            Log.Info("Driver setup: the administrator prompt was declined");
            return new DriverActionResult(DriverActionOutcome.Cancelled);
        }
        catch (Exception ex)
        {
            Log.Error($"Driver setup: running {commandLine} failed", ex);
            return new DriverActionResult(DriverActionOutcome.NotStarted, Message: ex.Message);
        }
    }

    /// <summary>The current boot is what the registry shows; a successful bcdedit change applies at the next one.</summary>
    private void UpdatePendingTestMode(DriverAction action)
    {
        var active = IsTestModeActive();
        PendingTestMode = action switch
        {
            DriverAction.EnableTestMode => active ? null : true,
            DriverAction.DisableTestMode => active ? false : null,
            _ => PendingTestMode,
        };
    }

    /// <summary>
    /// The app's own copy first: it matches <see cref="InstallScript"/> exactly and needs no package. Otherwise the
    /// package's script, if it speaks the same interface.
    /// </summary>
    private string? FindScript(string? packageFolder, out string? problem)
    {
        problem = null;
        if (_builtInScript is not null && File.Exists(_builtInScript))
            return _builtInScript;

        if (packageFolder is null)
        {
            problem = "Choose the driver package first; the setup script comes with it.";
            return null;
        }

        var script = Path.Combine(packageFolder, InstallScript.FileName);
        if (!File.Exists(script))
        {
            problem = $"{InstallScript.FileName} wasn't found in {packageFolder}. Download the driver package again.";
            return null;
        }

        if (!InstallScript.IsCompatible(script))
        {
            problem = OutdatedScript;
            return null;
        }

        return script;
    }

    private static string? FindBuiltInScript()
    {
        var path = Path.Combine(AppContext.BaseDirectory, InstallScript.BuiltInFolder, InstallScript.FileName);
        if (!File.Exists(path))
            return null;
        if (InstallScript.IsCompatible(path))
            return path;

        Log.Warn($"Ignoring {path}: it doesn't speak the setup interface WinPods expects.");
        return null;
    }

    /// <summary>
    /// <c>%ProgramData%\WinPods\install-&lt;timestamp&gt;.log</c>, the script's default folder. Readable by users, writable
    /// by the elevated script, which refuses to write through links.
    /// </summary>
    private static string NewLogPath()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinPods");
        return Path.Combine(folder, $"install-{DateTime.Now:yyyyMMdd-HHmmss}.log");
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
