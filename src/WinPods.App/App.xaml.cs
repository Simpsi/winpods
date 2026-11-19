using System.IO;
using System.Windows;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Services;
using WinPods.Core.Settings;
using WinPods.Platform.Windows;

namespace WinPods.App;

/// <summary>Composition root. The UI developer owns this file; keep service wiring here.</summary>
public partial class App : Application
{
    private static Mutex? _singleInstance;
    private readonly List<IDisposable> _disposables = new();

    public ISettingsService Settings { get; private set; } = null!;
    public IDeviceManager DeviceManager { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(initiallyOwned: true, "WinPods.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            Shutdown();
            return;
        }

        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPods");
        Directory.CreateDirectory(dataDir);
        Log.FilePath = Path.Combine(dataDir, "winpods.log");
        Log.Info("WinPods starting");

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
        await deviceManager.StartAsync();

        // UI developer: create tray icon + flyout here, and a LowBatteryNotifier with a NotifyIcon-backed INotificationService.
    }

    protected override void OnExit(ExitEventArgs e)
    {
        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch (Exception ex) { Log.Error("Dispose failed", ex); }
        }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
