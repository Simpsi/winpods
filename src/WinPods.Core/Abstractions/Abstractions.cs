using WinPods.Core.Models;

namespace WinPods.Core.Abstractions;

// ──────────────────────────────────────────────────────────────────────────────
// CONTRACT between Core, Platform.Windows and App.
// Changing anything in this file requires a dispatcher-approved issue (label: contract).
// Events may be raised on any thread; consumers (UI) must marshal to their own thread.
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>Raw Apple (company id 0x004C) BLE manufacturer data.</summary>
/// <param name="ManufacturerData">Payload AFTER the 2-byte company id, e.g. starting with 0x07 for proximity pairing.</param>
public sealed record AppleAdvertisement(ulong Address, short Rssi, byte[] ManufacturerData, DateTimeOffset Timestamp);

public interface IAdvertisementSource : IDisposable
{
    event EventHandler<AppleAdvertisement>? AdvertisementReceived;
    void Start();
    void Stop();
}

/// <summary>A paired AirPods device currently connected over Bluetooth Classic.</summary>
/// <param name="BatteryPercent">Windows' own HFP battery reading (PnP property {104EA319-…} 2), used as a fallback when no BLE broadcast is received.</param>
/// <param name="ModelHint">Model derived from PnP hardware/product id when available, so renamed devices are matched reliably.</param>
/// <param name="ContainerId">PnP container id (DEVPKEY_Device_ContainerId). Shared with the device's audio endpoints — prefer it over name matching.</param>
public sealed record ConnectedDevice(
    string DeviceId,
    string Name,
    ulong BluetoothAddress,
    int? BatteryPercent = null,
    AirPodsModel ModelHint = AirPodsModel.Unknown,
    string? ContainerId = null);

public interface IConnectionMonitor : IDisposable
{
    /// <summary>Raised with the connected AirPods, or null when they disconnect.</summary>
    event EventHandler<ConnectedDevice?>? ConnectedDeviceChanged;
    ConnectedDevice? Current { get; }
    void Start();
}

/// <summary>
/// Raw Apple Accessory Protocol (AAP) channel — L2CAP PSM 0x1001 on the classic connection.
/// Windows has no user-mode L2CAP API, so the Windows implementation talks to the WinPods kernel driver.
/// </summary>
/// <summary>Why an <see cref="IAapTransport"/> is unavailable, for UI decisions (text stays in UnavailableReason).</summary>
public enum AapUnavailableKind
{
    None = 0,
    DriverNotInstalled,
    ServiceNotFound,
    Other,
}

public interface IAapTransport : IAsyncDisposable
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    /// <summary>Machine-readable counterpart of <see cref="UnavailableReason"/>. Default keeps older implementations compiling.</summary>
    AapUnavailableKind UnavailableKind => IsAvailable ? AapUnavailableKind.None : AapUnavailableKind.Other;
    bool IsConnected { get; }
    event EventHandler<byte[]>? PacketReceived;
    event EventHandler<bool>? ConnectionChanged;
    Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default);
    Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default);
    Task DisconnectAsync();
}

public enum AudioFlow { Render, Capture }

public enum AudioRole { Console, Multimedia, Communications }

/// <param name="IsHandsFree">True for the Bluetooth Hands-Free (HFP) endpoint, which degrades audio to mono/low quality when active.</param>
/// <param name="ContainerId">PnP container id of the physical device; equals <see cref="ConnectedDevice.ContainerId"/> for the AirPods' endpoints.</param>
public sealed record AudioEndpoint(
    string Id,
    string FriendlyName,
    AudioFlow Flow,
    bool IsBluetooth,
    bool IsHandsFree,
    bool IsEnabled,
    string? ContainerId = null);

public interface IAudioEndpointService : IDisposable
{
    event EventHandler? EndpointsChanged;
    /// <summary>
    /// Render: active endpoints only. Capture: active AND disabled endpoints (so a hidden hands-free mic can be
    /// re-enabled) — filter on <see cref="AudioEndpoint.IsEnabled"/> when offering choices to the user.
    /// </summary>
    IReadOnlyList<AudioEndpoint> GetEndpoints(AudioFlow flow);
    AudioEndpoint? GetDefault(AudioFlow flow, AudioRole role);
    bool TrySetDefault(string endpointId, AudioRole role);

    /// <summary>Enable/disable an endpoint (used to hide the AirPods hands-free mic so audio stays in high quality).</summary>
    bool TrySetEnabled(string endpointId, bool enabled);
}

public interface IMicrophoneUsageMonitor : IDisposable
{
    event EventHandler<MicrophoneUsage>? UsageChanged;
    MicrophoneUsage Current { get; }
    void Start();
    void Stop();
}

public interface IMediaController
{
    Task<bool> IsPlayingAsync();
    Task<bool> PauseAsync();
    Task<bool> PlayAsync();
}

public interface INotificationService
{
    void Show(string title, string message);
}

public interface IAutostartService
{
    bool IsEnabled { get; }
    void SetEnabled(bool enabled);
}

public interface IDeviceManager : IDisposable
{
    DeviceState State { get; }
    event EventHandler<DeviceState>? StateChanged;
    Task StartAsync(CancellationToken ct = default);
    Task<bool> SetNoiseControlAsync(NoiseControlMode mode, CancellationToken ct = default);
}

public interface ISettingsService
{
    Settings.AppSettings Current { get; }
    event EventHandler<Settings.AppSettings>? Changed;
    void Update(Action<Settings.AppSettings> mutate);
}
