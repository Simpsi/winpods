using WinPods.Core.Abstractions;
using WinPods.Core.Models;

namespace WinPods.Platform.Windows;

// SKELETON — owned by the windows developer. Parameterless public constructors are part of the contract
// (the App composition root depends on them). Replace bodies freely; split into separate files when implementing.

/// <summary>BluetoothLEAdvertisementWatcher filtered to Apple manufacturer data (0x004C).</summary>
public sealed class WindowsAdvertisementSource : IAdvertisementSource
{
    public event EventHandler<AppleAdvertisement>? AdvertisementReceived;
    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
}

/// <summary>Watches paired Bluetooth Classic devices and reports connected AirPods.</summary>
public sealed class WindowsConnectionMonitor : IConnectionMonitor
{
    public event EventHandler<ConnectedDevice?>? ConnectedDeviceChanged;
    public ConnectedDevice? Current => null;
    public void Start() { }
    public void Dispose() { }
}

/// <summary>Core Audio (MMDevice API + IPolicyConfig) endpoint enumeration and default-device switching.</summary>
public sealed class WindowsAudioEndpointService : IAudioEndpointService
{
    public event EventHandler? EndpointsChanged;
    public IReadOnlyList<AudioEndpoint> GetEndpoints(AudioFlow flow) => Array.Empty<AudioEndpoint>();
    public AudioEndpoint? GetDefault(AudioFlow flow, AudioRole role) => null;
    public bool TrySetDefault(string endpointId, AudioRole role) => false;
    public bool TrySetEnabled(string endpointId, bool enabled) => false;
    public void Dispose() { }
}

/// <summary>Detects which apps use the microphone (CapabilityAccessManager consent store + capture sessions).</summary>
public sealed class WindowsMicrophoneUsageMonitor : IMicrophoneUsageMonitor
{
    public event EventHandler<MicrophoneUsage>? UsageChanged;
    public MicrophoneUsage Current => MicrophoneUsage.Idle;
    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
}

/// <summary>Play/pause via GlobalSystemMediaTransportControlsSessionManager.</summary>
public sealed class WindowsMediaController : IMediaController
{
    public Task<bool> IsPlayingAsync() => Task.FromResult(false);
    public Task<bool> PauseAsync() => Task.FromResult(false);
    public Task<bool> PlayAsync() => Task.FromResult(false);
}

/// <summary>HKCU\Software\Microsoft\Windows\CurrentVersion\Run entry.</summary>
public sealed class WindowsAutostartService : IAutostartService
{
    public bool IsEnabled => false;
    public void SetEnabled(bool enabled) { }
}

/// <summary>AAP over L2CAP via the WinPods kernel driver. Reports unavailable until the driver is installed.</summary>
public sealed class DriverAapTransport : IAapTransport
{
    public bool IsAvailable => false;
    public string? UnavailableReason => "Noise control requires the WinPods Bluetooth driver (coming soon).";
    public bool IsConnected => false;
    public event EventHandler<byte[]>? PacketReceived;
    public event EventHandler<bool>? ConnectionChanged;
    public Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default) => Task.FromResult(false);
    public Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default) => Task.CompletedTask;
    public Task DisconnectAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
