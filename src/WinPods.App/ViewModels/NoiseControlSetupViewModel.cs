using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Controls;
using WinPods.App.Resources;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;

namespace WinPods.App.ViewModels;

/// <summary>Asks the settings window to show the setup sheet; <see cref="ShowUndo"/> puts focus on its Undo group.</summary>
public sealed class SetupSheetRequestedEventArgs : EventArgs
{
    public SetupSheetRequestedEventArgs(bool showUndo) => ShowUndo = showUndo;

    public bool ShowUndo { get; }
}

/// <summary>
/// Noise Control page "Status" group (driver installed / test mode / AAP service), its gray entry button and "Undo"
/// row, and the setup sheet, which share one instance. Facts come from <see cref="IDriverSetupService"/>; actions run
/// only from the sheet's explicitly labelled buttons (<c>.Sheet.cs</c> for the steps, <c>.Actions.cs</c> for running
/// them and their outcome). UI thread only.
/// </summary>
public sealed partial class NoiseControlSetupViewModel : ObservableObject, IDisposable
{
    private static readonly string Checking = L.Get("Setup_Checking");

    private readonly IDriverSetupService _setup;
    private readonly string? _bundledPackage;
    private DriverStatus? _status;
    private int _refreshRequest;
    private bool _isConnected;
    private bool _noiseControlAvailable;
    private NoiseControlUnavailableKind _unavailableKind;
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

    /// <summary>"Experimental: " (shown bold) in front of the summary while nothing is set up.</summary>
    [ObservableProperty]
    private string _summaryPrefix = string.Empty;

    /// <summary>What the three facts mean together, and the next step.</summary>
    [ObservableProperty]
    private string _summary = L.Get("Setup_Summary_Checking");

    /// <summary>The page's gray entry button: "Set Up…" before anything is changed, "Manage Driver…" afterwards.</summary>
    [ObservableProperty]
    private string _setupButtonText = L.Get("Setup_SetUp");

    /// <summary>The sheet's title, matching the button that opened it.</summary>
    [ObservableProperty]
    private string _sheetTitle = L.Get("Setup_SheetTitle_SetUp");

    // ── Page "Undo" row: the way back is one click from the page, not hidden behind "Set Up" ──────────────────

    [ObservableProperty]
    private bool _showPageUndo;

    [ObservableProperty]
    private string _pageUndoTitle = string.Empty;

    [ObservableProperty]
    private string _pageUndoDescription = string.Empty;

    [ObservableProperty]
    private string _pageUndoButtonText = string.Empty;

    public NoiseControlSetupViewModel(IDriverSetupService setup)
    {
        _setup = setup;
        PackageName = $"WinPodsAap-{(RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "ARM64" : "x64")}-testsigned";
        _bundledPackage = SafeFindBundledPackage();
        PackageFolder = _bundledPackage;
        UpdateDerived();
    }

    /// <summary>Name of the release download for this PC, e.g. <c>WinPodsAap-x64-testsigned</c>.</summary>
    public string PackageName { get; }

    /// <summary>Raised by "Set Up…" / "Manage Driver…" and the page's Undo button; the settings window shows the sheet.</summary>
    public event EventHandler<SetupSheetRequestedEventArgs>? SheetRequested;

    public void Dispose() => _disposed = true;

    /// <summary>Called by the settings view model on device state changes; the summary depends on them.</summary>
    public void UpdateDevice(bool isConnected, bool noiseControlAvailable, NoiseControlUnavailableKind kind, string modelName)
    {
        var setupKind = IsSetupKind(kind);
        var refresh = noiseControlAvailable != _noiseControlAvailable || setupKind != IsSetupKind(_unavailableKind);
        _isConnected = isConnected;
        _noiseControlAvailable = noiseControlAvailable;
        _unavailableKind = noiseControlAvailable ? NoiseControlUnavailableKind.None : kind;
        _modelName = modelName;
        UpdateDerived();

        // The transport just changed its mind about the driver: re-read the facts too.
        if (refresh)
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

    [RelayCommand]
    private void OpenSheet()
    {
        // "Set Up…" with nothing changed on this PC is a fresh start; "Manage Driver…" keeps an undo in progress.
        if (_undoing && _status is { DriverInstalled: false, TestModeActive: false } && _setup.PendingTestMode is null)
        {
            _undoing = false;
            UpdateDerived();
        }

        _ = RefreshAsync();
        SheetRequested?.Invoke(this, new SetupSheetRequestedEventArgs(showUndo: false));
    }

    [RelayCommand]
    private void OpenUndo()
    {
        _undoing = true;
        UpdateDerived();
        _ = RefreshAsync();
        SheetRequested?.Invoke(this, new SetupSheetRequestedEventArgs(showUndo: true));
    }

    private static bool IsSetupKind(NoiseControlUnavailableKind kind) =>
        kind is NoiseControlUnavailableKind.DriverNotInstalled or NoiseControlUnavailableKind.ServiceNotFound;

    /// <summary>Recomputes every derived property from the facts, the package folder and the busy state.</summary>
    private void UpdateDerived()
    {
        var known = _status is not null;
        var installed = _status?.DriverInstalled == true;
        var testMode = _status?.TestModeActive == true;
        var service = _status?.ServiceFound == true;
        var pending = _setup.PendingTestMode;
        var turningOn = !testMode && pending == true;
        var turningOff = testMode && pending == false;
        var notSetUp = known && !installed && !testMode && !turningOn;

        DriverLevel = installed ? StatusLevel.Positive : StatusLevel.Neutral;
        DriverText = !known ? Checking : installed ? L.Get("Setup_Installed") : L.Get("Setup_NotInstalled");

        // Test mode is only "good" while the driver needs it; on its own it just lowers the PC's protection.
        TestModeLevel = !known ? StatusLevel.Neutral
            : turningOff || turningOn || (testMode && !installed) ? StatusLevel.Warning
            : testMode ? StatusLevel.Positive
            : StatusLevel.Neutral;
        TestModeText = !known ? Checking
            : turningOff ? L.Get("Setup_OffAfterRestart")
            : turningOn ? L.Get("Setup_OnAfterRestart")
            : testMode && !installed ? L.Get("Setup_OnNotNeeded")
            : testMode ? L.Get("Setup_On")
            : L.Get("Setup_Off");

        ServiceLevel = service ? StatusLevel.Positive : installed && testMode ? StatusLevel.Warning : StatusLevel.Neutral;
        ServiceText = !known ? Checking : service ? L.Get("Setup_Found") : L.Get("Setup_NotFound");

        SummaryPrefix = notSetUp ? L.Get("Setup_ExperimentalPrefix") + " " : string.Empty;
        Summary = !known ? L.Get("Setup_Summary_Checking")
            : turningOff && installed ? L.Get("Setup_Summary_TurningOffInstalled")
            : turningOff ? L.Get("Setup_Summary_TurningOff")
            : installed && testMode && service ? ReadySummary()
            : turningOn ? L.Get("Setup_Summary_TurningOn")
            : notSetUp ? L.Get("Setup_Summary_NotSetUp")
            : !installed ? L.Get("Setup_Summary_TestModeLeft")
            : !testMode ? L.Get("Setup_Summary_NeedsTestMode")
            : L.Format("Setup_Summary_ConnectOnce", _modelName);

        var changed = installed || testMode || turningOn;
        SetupButtonText = changed ? L.Get("Setup_ManageDriver") : L.Get("Setup_SetUp");
        SheetTitle = changed ? L.Get("Setup_SheetTitle_Manage") : L.Get("Setup_SheetTitle_SetUp");

        var canTurnOff = (testMode && !turningOff) || turningOn;
        ShowPageUndo = known && (installed || canTurnOff);
        PageUndoTitle = installed ? L.Get("Setup_RemoveTitle") : L.Get("Setup_TurnOffTitle");
        PageUndoDescription = installed ? L.Get("Setup_PageUndo_RemoveDescription") : L.Get("Setup_PageUndo_TurnOffDescription");
        PageUndoButtonText = installed ? L.Get("Setup_PageUndo_RemoveButton") : L.Get("Setup_PageUndo_TurnOffButton");

        UpdateSheet(installed, testMode, turningOn, turningOff);
    }

    private string ReadySummary() =>
        _isConnected && _noiseControlAvailable ? L.Get("Setup_Ready")
        : _unavailableKind == NoiseControlUnavailableKind.NotSupportedByModel ? L.Format("Setup_Ready_NotSupported", _modelName)
        : !_isConnected ? L.Format("Setup_Ready_Connect", _modelName)
        : L.Format("Setup_Ready_Connecting", _modelName);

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
