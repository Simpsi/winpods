using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using WinPods.App.Controls;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.ViewModels;

/// <summary>
/// Noise Control page "Status" group (driver installed / test mode / AAP service) and the "Set Up Noise Control…"
/// sheet, which share one instance. Facts come from <see cref="IDriverSetupService"/>; actions run only from the
/// sheet's explicitly labelled buttons (see <c>NoiseControlSetupViewModel.Sheet.cs</c>). UI thread only.
/// </summary>
public sealed partial class NoiseControlSetupViewModel : ObservableObject, IDisposable
{
    private const string Checking = "Checking…";

    private readonly IDriverSetupService _setup;
    private DriverStatus? _status;
    private int _refreshRequest;
    private bool _isConnected;
    private bool _noiseControlAvailable;
    private string _modelName = "AirPods Max";
    private bool _disposed;

    // ── Status rows ───────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private StatusLevel _driverLevel;

    [ObservableProperty]
    private string _driverText = Checking;

    [ObservableProperty]
    private StatusLevel _testModeLevel;

    [ObservableProperty]
    private string _testModeText = Checking;

    [ObservableProperty]
    private StatusLevel _serviceLevel;

    [ObservableProperty]
    private string _serviceText = Checking;

    /// <summary>What the three facts mean together, and the next step.</summary>
    [ObservableProperty]
    private string _summary = "Checking the WinPods driver…";

    /// <summary>All three facts are good: "Set Up Noise Control…" steps back to a gray button.</summary>
    [ObservableProperty]
    private bool _isReady;

    public NoiseControlSetupViewModel(IDriverSetupService setup)
    {
        _setup = setup;
        PackageName = $"WinPodsAap-{(RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "ARM64" : "x64")}-testsigned";
        PackageFolder = SafeFindBundledPackage();
        UpdateDerived();
    }

    /// <summary>Name of the release download for this PC, e.g. <c>WinPodsAap-x64-testsigned</c>.</summary>
    public string PackageName { get; }

    public void Dispose() => _disposed = true;

    /// <summary>Called by the settings view model on device state changes; only the summary depends on them.</summary>
    public void UpdateDevice(bool isConnected, bool noiseControlAvailable, string modelName)
    {
        var availabilityChanged = noiseControlAvailable != _noiseControlAvailable;
        _isConnected = isConnected;
        _noiseControlAvailable = noiseControlAvailable;
        _modelName = modelName;
        UpdateDerived();

        // The transport just changed its mind about the driver: re-read the facts too.
        if (availabilityChanged)
            _ = RefreshAsync();
    }

    /// <summary>Re-reads the facts (window activated, page opened, after an action). Never throws.</summary>
    public async Task RefreshAsync()
    {
        var request = ++_refreshRequest;
        DriverStatus status;
        try
        {
            status = await _setup.GetStatusAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Reading the driver status failed", ex);
            return;
        }

        if (_disposed || request != _refreshRequest)
            return; // closed meanwhile, or a newer refresh owns the rows

        _status = status;
        UpdateDerived();
    }

    /// <summary>Recomputes every derived property from the facts, the package folder and the busy state.</summary>
    private void UpdateDerived()
    {
        var known = _status is not null;
        var installed = _status?.DriverInstalled == true;
        var testMode = _status?.TestModeActive == true;
        var service = _status?.ServiceFound == true;
        var restart = !testMode && _setup.RestartPending;

        DriverLevel = installed ? StatusLevel.Positive : StatusLevel.Neutral;
        DriverText = !known ? Checking : installed ? "Installed" : "Not installed";
        TestModeLevel = testMode ? StatusLevel.Positive : restart ? StatusLevel.Warning : StatusLevel.Neutral;
        TestModeText = !known ? Checking : testMode ? "On" : restart ? "Restart required" : "Off";
        ServiceLevel = service ? StatusLevel.Positive : StatusLevel.Neutral;
        ServiceText = !known ? Checking : service ? "Found" : "Not found";
        IsReady = installed && testMode && service;

        Summary = !known ? "Checking the WinPods driver…"
            : IsReady && _isConnected && _noiseControlAvailable
                ? "Noise control is ready. Switch modes from the WinPods panel in the notification area."
            : IsReady && !_isConnected ? $"The driver is ready. Connect your {_modelName} to use noise control."
            : IsReady ? $"The driver is ready. WinPods is connecting to the noise control of your {_modelName}."
            : restart ? "Restart Windows to finish turning on test mode, then install the driver."
            : !installed && !testMode
                ? "Noise control needs the WinPods Bluetooth driver. It is test-signed, so Windows has to run in test mode."
            : !installed ? "Test mode is on. Install the WinPods driver to switch noise control from Windows."
            : !testMode ? "The driver is installed, but Windows only loads it in test mode."
            : $"Connect your {_modelName} once, so Windows finds their noise-control service.";

        UpdateSheet(installed, testMode, restart);
    }

    private string? SafeFindBundledPackage()
    {
        try
        {
            return _setup.FindBundledPackage();
        }
        catch (Exception ex)
        {
            Log.Warn($"Looking for a bundled driver package failed: {ex.Message}");
            return null;
        }
    }
}
