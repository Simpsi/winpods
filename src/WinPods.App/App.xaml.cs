using System.IO;
using System.Windows;
using System.Windows.Threading;
using WinPods.App.Demo;
using WinPods.App.Resources;
using WinPods.App.Services;
using WinPods.App.Theme;
using WinPods.App.Tray;
using WinPods.App.ViewModels;
using WinPods.App.Views;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Services;
using WinPods.Core.Settings;
using WinPods.Platform.Windows;

namespace WinPods.App;

/// <summary>Composition root. The UI developer owns this file; keep service wiring here.</summary>
public partial class App : Application
{
    private static Mutex? _singleInstance;
    private readonly List<IDisposable> _disposables = new();
    private ThemeManager? _themeManager;
    private FlyoutViewModel? _flyoutViewModel;
    private FlyoutWindow? _flyout;
    private TrayIcon? _trayIcon;
    private TrayNotificationService? _notifications;
    private SettingsWindow? _settingsWindow;
    private IAutostartService _autostart = null!;
    private IAudioEndpointService _audio = null!;
    private IDiagnosticsExporter _diagnosticsExporter = null!;
    private IDriverSetupService _driverSetup = null!;
    private AppUiSettingsStore _uiSettings = null!;
    private GlobalHotkey? _hotkey;
    private NoiseControlShortcut? _noiseControlShortcut;

    public ISettingsService Settings { get; private set; } = null!;
    public IDeviceManager DeviceManager { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var diagnose = HasArgument(e.Args, "--diagnose");

        // --demo[=nodriver|secureboot|nopackage|disconnected|lowbattery]: fake AirPods Max for screenshots and UI work, no hardware access.
        var demo = diagnose ? null : DemoDeviceManager.ParseScenario(e.Args);

        // App-only preferences (noise-control shortcut, language). Demo mode uses a throw-away copy in the temp folder,
        // so it never changes the real ones. The language is applied before any window or string exists, once per run:
        // General → Language takes effect after a restart.
        _uiSettings = new AppUiSettingsStore(demo is null
            ? AppUiSettingsStore.DefaultPath
            : Path.Combine(Path.GetTempPath(), "WinPods", "demo-app-ui.json"));
        L.Initialize(_uiSettings.Load().Language);

        // --diagnose [--no-redact]: save a diagnostics report without any other UI and exit. Runs before the
        // single-instance check, so it works next to a running WinPods (the diagnostics use their own Platform instances).
        if (diagnose)
        {
            await RunDiagnoseAsync(redact: !HasArgument(e.Args, "--no-redact"));
            return;
        }

        _singleInstance = new Mutex(initiallyOwned: true, demo is null ? "WinPods.SingleInstance" : "WinPods.Demo.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            Shutdown();
            return;
        }

        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPods");
        Directory.CreateDirectory(dataDir);
        Log.FilePath = Path.Combine(dataDir, "winpods.log");
        Log.Info("WinPods starting");

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        if (demo is { } scenario)
        {
            Log.Info($"Demo mode: {scenario}");
            // Throw-away settings file and in-memory platform fakes, so the demo never touches the real configuration,
            // the Run key or audio devices.
            Settings = new JsonSettingsService(Path.Combine(Path.GetTempPath(), "WinPods", "demo-settings.json"));
            DeviceManager = new DemoDeviceManager(scenario);
            _autostart = new DemoAutostartService();
            _diagnosticsExporter = new DemoDiagnosticsExporter();
            _driverSetup = new DemoDriverSetup(scenario);
            var demoAudio = new DemoAudioEndpointService();
            _audio = demoAudio;
            _disposables.AddRange(new IDisposable[] { DeviceManager, demoAudio });
        }
        else
        {
            var settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinPods", "settings.json");
            var isFirstRun = !File.Exists(settingsPath);
            Settings = new JsonSettingsService(settingsPath);

            var connection = new WindowsConnectionMonitor();
            var advertisements = new WindowsAdvertisementSource();
            var aap = new DriverAapTransport();
            var microphone = new WindowsMicrophoneUsageMonitor();
            var audio = new WindowsAudioEndpointService();
            var media = new WindowsMediaController();
            _audio = audio;
            _autostart = new WindowsAutostartService();
            _diagnosticsExporter = new DiagnosticsExporter();
            _driverSetup = new WindowsDriverSetup(aap);

            if (isFirstRun)
                ApplyFirstRunAutostart();

            var deviceManager = new DeviceManager(connection, advertisements, aap, microphone, Settings);
            DeviceManager = deviceManager;

            var wear = new WearDetectionAutomation(deviceManager, media, Settings);
            var audioAutomation = new AudioAutomation(deviceManager, audio, Settings);

            _disposables.AddRange(new IDisposable[] { wear, audioAutomation, deviceManager, connection, advertisements, microphone, audio });

            wear.Start();
            audioAutomation.Start();
        }

        // Shell first, so the tray icon shows up immediately even if device discovery takes a while.
        CreateShell();
        StartLowBatteryNotifier();
        StartNoiseControlShortcut();

        try
        {
            await DeviceManager.StartAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Device manager failed to start", ex);
        }

        // Not a tray click: the cursor can be on any monitor, so open next to the notification area. Queued, so state
        // changes raised during start-up (marshalled by the view model) are applied before the flyout is measured.
        if (demo is not null)
            _ = Dispatcher.InvokeAsync(() => _flyout?.ShowFlyout(anchorToTray: true));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (DeviceManager is not null)
            DeviceManager.StateChanged -= OnDeviceStateChanged;
        if (_uiSettings is not null)
            _uiSettings.Saved -= OnUiSettingsSaved;

        // Windows (and with them the settings view model) are closed by now. UI first (removes the tray icon right
        // away), then services.
        DisposeQuietly(_trayIcon);
        DisposeQuietly(_noiseControlShortcut);
        DisposeQuietly(_hotkey);
        DisposeQuietly(_flyoutViewModel);
        DisposeQuietly(_themeManager);
        foreach (var d in _disposables)
            DisposeQuietly(d);

        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Theme, flyout, tray icon and notifications, all bound to the device manager and settings service.</summary>
    private void CreateShell()
    {
        _themeManager = new ThemeManager(this, Settings);

        var flyoutViewModel = new FlyoutViewModel(DeviceManager, Settings, Dispatcher);
        flyoutViewModel.SettingsRequested += (_, _) => ShowSettings();
        flyoutViewModel.NoiseControlSettingsRequested += (_, _) => ShowSettings(SettingsPage.NoiseControl);
        _flyoutViewModel = flyoutViewModel;

        var flyout = new FlyoutWindow(flyoutViewModel);
        _flyout = flyout;

        var trayIcon = new TrayIcon { ShowBattery = _uiSettings.Load().ShowBatteryInTrayIcon };
        trayIcon.Clicked += (_, _) => flyout.Toggle();
        // Menu item or Enter/Space on the icon: let the menu finish closing first, then open on the tray's monitor.
        trayIcon.OpenRequested += (_, _) => Dispatcher.InvokeAsync(() => flyout.ShowFlyout(anchorToTray: true));
        // Notifications appear next to the notification area (and can be opened from the keyboard with Win+N).
        trayIcon.NotificationClicked += (_, _) => flyout.ShowFlyout(anchorToTray: true);
        trayIcon.SettingsRequested += (_, _) => ShowSettings();
        trayIcon.QuitRequested += (_, _) => Quit();
        trayIcon.Update(DeviceManager.State);
        _trayIcon = trayIcon;
        _notifications = new TrayNotificationService(trayIcon, Dispatcher);

        // The taskbar can switch light/dark independently of apps: re-render the glyph on any theme change. The menu
        // follows the app theme, like the flyout it opens.
        _themeManager.ThemeChanged += (_, _) =>
        {
            trayIcon.RefreshIcon();
            trayIcon.RefreshMenuTheme();
        };
        DeviceManager.StateChanged += OnDeviceStateChanged;
        // General → "Show battery in tray icon" applies right away.
        _uiSettings.Saved += OnUiSettingsSaved;
    }

    /// <summary>Low-battery alerts (#13) through the tray icon's notifications. Started before the device manager.</summary>
    private void StartLowBatteryNotifier()
    {
        if (_notifications is null)
            return;

        var lowBattery = new LowBatteryNotifier(DeviceManager, _notifications, Settings);
        // First in the list: it must stop listening before the device manager it subscribes to is disposed.
        _disposables.Insert(0, lowBattery);
        try
        {
            lowBattery.Start();
        }
        catch (Exception ex)
        {
            Log.Error("Low battery notifier failed to start", ex);
        }
    }

    /// <summary>
    /// The global noise-control shortcut (#16, default Ctrl+Alt+N) and its HUD. The choice lives in app-ui.json; demo
    /// mode uses a throw-away copy in the temp folder, so it never changes the real shortcut, and cycles the demo
    /// device. If the real WinPods holds the combination, the demo's Noise Control page says it is in use.
    /// </summary>
    private void StartNoiseControlShortcut()
    {
        try
        {
            var hotkey = new GlobalHotkey(_uiSettings);
            _hotkey = hotkey;
            _noiseControlShortcut = new NoiseControlShortcut(DeviceManager, hotkey, new NoiseControlHud());
        }
        catch (Exception ex)
        {
            Log.Error("Noise control shortcut failed to start", ex);
        }
    }

    /// <summary>
    /// First run only (settings.json did not exist): honour the <see cref="AppSettings.LaunchAtStartup"/> default by
    /// registering the Run entry, then write settings.json with the outcome, so later runs never touch autostart again
    /// and the user's choice (Settings, Task Manager) wins from then on. Never called in demo mode.
    /// </summary>
    private void ApplyFirstRunAutostart()
    {
        var wanted = Settings.Current.LaunchAtStartup;
        if (wanted)
            _autostart.SetEnabled(true);

        var enabled = _autostart.IsEnabled;
        Settings.Update(s => s.LaunchAtStartup = enabled);
        Log.Info($"First run: launch at startup {(enabled ? "enabled" : "not enabled")}");
    }

    private void OnDeviceStateChanged(object? sender, DeviceState state) =>
        Dispatcher.InvokeAsync(() => _trayIcon?.Update(state));

    private void OnUiSettingsSaved(object? sender, AppUiSettings settings)
    {
        var showBattery = settings.ShowBatteryInTrayIcon;
        Dispatcher.InvokeAsync(() =>
        {
            if (_trayIcon is { } trayIcon)
                trayIcon.ShowBattery = showBattery;
        });
    }

    /// <summary>
    /// Opens the settings window, or brings the open one to the front (there is only ever one). With a
    /// <paramref name="page"/> it switches to that page; otherwise an open window keeps its page.
    /// </summary>
    private void ShowSettings(SettingsPage? page = null)
    {
        _flyout?.HideFlyout();

        if (_settingsWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            if (page is { } requested)
                open.SelectPage(requested);
            open.Activate();
            return;
        }

        if (_themeManager is null || _notifications is null)
            return;

        var viewModel = new SettingsViewModel(DeviceManager, Settings, _autostart, _audio, _notifications, _diagnosticsExporter,
            _driverSetup, _hotkey, _uiSettings, Dispatcher);
        var window = new SettingsWindow(viewModel, _themeManager);
        window.Closed += (_, _) =>
        {
            viewModel.Dispose();
            if (ReferenceEquals(_settingsWindow, window))
                _settingsWindow = null;
        };
        _settingsWindow = window;
        if (page is { } initial)
            window.SelectPage(initial);

        window.Show();
        window.Activate();
    }

    /// <summary>
    /// <c>WinPods.exe --diagnose [--no-redact]</c>: collects the report (about 15 s, no window meanwhile), hides
    /// Bluetooth addresses and paired device names like the About page does by default (<see cref="DiagnosticsRedactor"/>;
    /// <c>--no-redact</c> saves the full report), saves it, copies the path to the clipboard and reports it in a message
    /// box that says which kind was saved, then exits (code 1 on failure). If redaction fails nothing is saved, never
    /// the full text. Logs to the debugger only: the running instance owns winpods.log.
    /// </summary>
    private async Task RunDiagnoseAsync(bool redact)
    {
        string? path = null;
        Exception? failure = null;
        try
        {
            var exporter = new DiagnosticsExporter();
            var report = await exporter.CollectAsync(CancellationToken.None);
            if (redact)
                report = await Task.Run(() => DiagnosticsRedactor.Redact(report));
            path = await exporter.SaveAsync(report);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (path is not null)
        {
            var copied = DiagnosticsExporter.TryCopyToClipboard(path);
            var kind = redact ? L.Get("Diagnose_Redacted") : L.Get("Diagnose_Full");
            var message = L.Format("Diagnose_Saved", path) + "\n\n" + kind + "\n\n"
                          + (copied ? L.Get("Diagnose_Copied") + " " : string.Empty)
                          + L.Get("Diagnose_ShowInExplorer");
            var answer = MessageBox.Show(message, L.Get("Diagnose_Title"), MessageBoxButton.YesNo, MessageBoxImage.Information,
                MessageBoxResult.Yes);
            if (answer == MessageBoxResult.Yes)
                DiagnosticsExporter.RevealInExplorer(path);
        }
        else
        {
            MessageBox.Show($"{L.Get("Diagnose_Failed")}\n\n{failure?.Message}", L.Get("Diagnose_Title"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }

        Shutdown(path is null ? 1 : 0);
    }

    private static bool HasArgument(IEnumerable<string> args, string name) =>
        args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private void Quit()
    {
        if (_flyout is not null)
            _flyout.AllowClose = true;
        Shutdown();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // A tray app should log and keep running rather than silently vanish from the notification area.
        Log.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
    }

    private static void DisposeQuietly(IDisposable? disposable)
    {
        if (disposable is null)
            return;
        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Dispose failed", ex);
        }
    }
}
