using WinPods.Core.Abstractions;
using WinPods.Core.Models;

namespace WinPods.Core.Services;

// SKELETON — owned by the core developer. Public constructor signatures are part of the contract
// (the App composition root depends on them). Replace bodies freely; split into separate files when implementing.
// DeviceManager lives in DeviceManager.cs.

/// <summary>Pauses media when the headset is taken off and resumes it when put back on (if we paused it).</summary>
public sealed class WearDetectionAutomation : IDisposable
{
    public WearDetectionAutomation(IDeviceManager deviceManager, IMediaController media, ISettingsService settings)
    {
    }

    public void Start()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>Switches default output to the AirPods on connect and applies the "keep high-quality audio" policy.</summary>
public sealed class AudioAutomation : IDisposable
{
    public AudioAutomation(IDeviceManager deviceManager, IAudioEndpointService audio, ISettingsService settings)
    {
    }

    public void Start()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>Shows a notification once when battery drops below the configured threshold.</summary>
public sealed class LowBatteryNotifier : IDisposable
{
    public LowBatteryNotifier(IDeviceManager deviceManager, INotificationService notifications, ISettingsService settings)
    {
    }

    public void Start()
    {
    }

    public void Dispose()
    {
    }
}
