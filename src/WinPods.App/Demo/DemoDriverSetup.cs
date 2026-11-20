using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Demo;

/// <summary>
/// <c>--demo</c> driver setup: fake statuses and actions that only flip those fakes after a short pause, with result
/// messages like the real script's. Never reads the system, never launches anything, never writes a log.
/// <list type="bullet">
/// <item><c>--demo</c>: everything ready.</item>
/// <item><c>--demo=nodriver</c>: nothing installed, Secure Boot off, BitLocker on, a driver folder ships with WinPods.</item>
/// <item><c>--demo=secureboot</c>: like nodriver, but Secure Boot is on (the next step happens in the firmware).</item>
/// <item><c>--demo=nopackage</c>: like nodriver, but no driver folder or script ships with WinPods and BitLocker is off.</item>
/// </list>
/// </summary>
public sealed class DemoDriverSetup : IDriverSetupService
{
    private const string NotInstalledReason = "WinPods Bluetooth driver not installed.";

    private readonly DemoScenario _scenario;
    private bool _installed;
    private bool _testMode;
    private BitLockerState _bitLocker;

    public DemoDriverSetup(DemoScenario scenario)
    {
        _scenario = scenario;
        var ready = !DemoDeviceManager.HasNoDriver(scenario);
        _installed = ready;
        _testMode = ready;
        _bitLocker = scenario switch
        {
            DemoScenario.NoPackage => BitLockerState.NotEncrypted,
            _ when ready => BitLockerState.Suspended,
            _ => BitLockerState.On,
        };
    }

    // There is no restart in the demo: test mode changes apply right away.
    public bool? PendingTestMode => null;

    public bool HasBuiltInScript => _scenario != DemoScenario.NoPackage;

    public Task<DriverStatus> GetStatusAsync() => Task.FromResult(new DriverStatus(
        DriverInstalled: _installed,
        TestModeActive: _testMode,
        ServiceFound: _installed && _testMode,
        SecureBootEnabled: _scenario == DemoScenario.SecureBoot,
        BitLocker: _bitLocker,
        UnavailableReason: _installed && _testMode ? null : NotInstalledReason));

    /// <summary>A fake bundled folder, so the sheet can be explored without picking anything.</summary>
    public string? FindBundledPackage() =>
        _scenario == DemoScenario.NoPackage ? null : @"C:\Program Files\WinPods\driver";

    public string? ResolvePackage(string folder) => folder;

    public async Task<DriverActionResult> RunAsync(DriverAction action, string? packageFolder)
    {
        Log.Info($"Demo mode: pretending to run {InstallScript.CommandLine(action)} (package: {packageFolder ?? "none"})");
        await Task.Delay(800).ConfigureAwait(false);

        string message;
        switch (action)
        {
            case DriverAction.SuspendBitLocker:
                message = _bitLocker == BitLockerState.NotEncrypted
                    ? "BitLocker does not protect C:. Nothing to suspend."
                    : "BitLocker on C: is suspended for the next 2 restarts. You can now change Secure Boot in the firmware settings; BitLocker resumes by itself afterwards.";
                if (_bitLocker != BitLockerState.NotEncrypted)
                    _bitLocker = BitLockerState.Suspended;
                break;
            case DriverAction.EnableTestMode:
                if (_scenario == DemoScenario.SecureBoot)
                    return new DriverActionResult(DriverActionOutcome.Failed, (int)InstallExitCode.SecureBootOn,
                        "Secure Boot is on, so test mode cannot be turned on. If BitLocker protects this PC, suspend it first (install.ps1 -SuspendBitLocker), then turn off Secure Boot in the firmware settings (UEFI setup) and run this step again.");
                _testMode = true;
                message = "Test mode is turned on. Restart Windows, then install the driver.";
                if (_bitLocker != BitLockerState.NotEncrypted)
                {
                    _bitLocker = BitLockerState.Suspended;
                    message += " BitLocker is suspended for the next 2 restarts and resumes by itself.";
                }

                break;
            case DriverAction.InstallDriver:
                _installed = true;
                message = "The WinPods driver is installed.";
                break;
            case DriverAction.RemoveDriver:
                _installed = false;
                message = "Removed 1 driver package(s) and 1 WinPods test certificate(s)."
                    + (_testMode ? " Test mode is still on; turn it off with install.ps1 -DisableTestSigning." : string.Empty);
                break;
            default:
                _testMode = false;
                message = "Test mode is turned off. Restart Windows, then turn Secure Boot back on in the firmware settings.";
                break;
        }

        return new DriverActionResult(DriverActionOutcome.Succeeded, (int)InstallExitCode.Success, message);
    }
}
