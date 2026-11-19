using System.IO;
using System.Windows;
using System.Windows.Threading;
using WinPods.App.Demo;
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

    public ISettingsService Settings { get; private set; } = null!;
    public IDeviceManager DeviceManager { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --demo[=nodriver|disconnected]: fake connected AirPods Max for screenshots and UI work, no hardware access.
        var demo = DemoDeviceManager.ParseScenario(e.Args);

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
            // Throw-away settings file, so toggling things in the demo never touches the real configuration.
            Settings = new JsonSettingsService(Path.Combine(Path.GetTempPath(), "WinPods", "demo-settings.json"));
            DeviceManager = new DemoDeviceManager(scenario);
            _disposables.Add(DeviceManager);
        }
        else
        {
            Settings = new JsonSettingsService();

            var connection = new WindowsConnectionMonitor();
            var advertisements = new WindowsAdvertisementSource();
            var aap = new DriverAapTransport();
            var microphone = new WindowsMicrophoneUsageMonitor();
            var audio = new WindowsAudioEndpointService();
            var media = new WindowsMediaController();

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

        try
        {
            await DeviceManager.StartAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Device manager failed to start", ex);
        }

        // UI developer (#13): LowBatteryNotifier with a NotifyIcon-backed INotificationService.

        if (demo is not null)
            _flyout?.ShowFlyout();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (DeviceManager is not null)
            DeviceManager.StateChanged -= OnDeviceStateChanged;

        // UI first (removes the tray icon right away), then services.
        DisposeQuietly(_trayIcon);
        DisposeQuietly(_flyoutViewModel);
        DisposeQuietly(_themeManager);
        foreach (var d in _disposables)
            DisposeQuietly(d);

        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Theme, flyout and tray icon, all bound to the device manager and settings service.</summary>
    private void CreateShell()
    {
        _themeManager = new ThemeManager(this, Settings);

        var flyoutViewModel = new FlyoutViewModel(DeviceManager, Settings, Dispatcher);
        flyoutViewModel.SettingsRequested += (_, _) => ShowSettings();
        _flyoutViewModel = flyoutViewModel;

        var flyout = new FlyoutWindow(flyoutViewModel);
        _flyout = flyout;

        var trayIcon = new TrayIcon();
        trayIcon.Clicked += (_, _) => flyout.Toggle();
        trayIcon.SettingsRequested += (_, _) => ShowSettings();
        trayIcon.QuitRequested += (_, _) => Quit();
        trayIcon.Update(DeviceManager.State);
        _trayIcon = trayIcon;

        // The taskbar can switch light/dark independently of apps: re-render the glyph on any theme change.
        _themeManager.ThemeChanged += (_, _) => trayIcon.RefreshIcon();
        DeviceManager.StateChanged += OnDeviceStateChanged;
    }

    private void OnDeviceStateChanged(object? sender, DeviceState state) =>
        Dispatcher.InvokeAsync(() => _trayIcon?.Update(state));

    private void ShowSettings()
    {
        _flyout?.HideFlyout();
        // The System Settings-style window lands with #12; until then the entry points are wired but inert.
        Log.Info("Settings window requested (not implemented yet, see issue #12)");
    }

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
