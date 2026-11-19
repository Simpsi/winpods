using WinPods.Core.Abstractions;

namespace WinPods.Platform.Windows;

// SKELETON — owned by the windows developer. Parameterless public constructors are part of the contract
// (the App composition root depends on them). Replace bodies freely; move each class into its own file when
// implementing it (already done for the BLE watcher, connection monitor, media controller, autostart service,
// audio endpoint service and microphone usage monitor).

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
