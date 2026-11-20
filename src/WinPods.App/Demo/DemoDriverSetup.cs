using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Demo;

/// <summary>
/// <c>--demo</c> driver setup: fake statuses (everything ready, or nothing installed for <c>--demo=nodriver</c>) and
/// actions that only flip those fakes after a short pause. Never reads the system and never launches anything.
/// </summary>
public sealed class DemoDriverSetup : IDriverSetupService
{
    private const string NotInstalledReason = "WinPods Bluetooth driver not installed — see docs/DRIVER.md";

    private bool _installed;
    private bool _testMode;

    public DemoDriverSetup(DemoScenario scenario)
    {
        var ready = !DemoDeviceManager.HasNoDriver(scenario);
        _installed = ready;
        _testMode = ready;
    }

    public bool RestartPending { get; private set; }

    public Task<DriverStatus> GetStatusAsync() => Task.FromResult(new DriverStatus(
        DriverInstalled: _installed,
        TestModeActive: _testMode,
        ServiceFound: _installed && _testMode,
        SecureBootEnabled: false,
        UnavailableReason: _installed && _testMode ? null : NotInstalledReason));

    /// <summary>A fake bundled folder, so the sheet can be explored without picking anything.</summary>
    public string? FindBundledPackage() => @"C:\Program Files\WinPods\driver";

    public string? ResolvePackage(string folder) => folder;

    public async Task<DriverActionResult> RunAsync(DriverAction action, string packageFolder)
    {
        Log.Info($"Demo mode: pretending to run install.ps1 ({action}) from {packageFolder}");
        await Task.Delay(800).ConfigureAwait(false);
        switch (action)
        {
            case DriverAction.EnableTestMode:
                // There is no restart in the demo, so test mode counts as active right away.
                _testMode = true;
                RestartPending = true;
                break;
            case DriverAction.InstallDriver:
                _installed = true;
                break;
            case DriverAction.RemoveDriver:
                _installed = false;
                break;
        }

        return new DriverActionResult(DriverActionOutcome.Succeeded);
    }
}
