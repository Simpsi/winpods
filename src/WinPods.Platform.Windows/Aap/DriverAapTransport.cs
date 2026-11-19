using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Platform.Windows.Interop;

namespace WinPods.Platform.Windows;

/// <summary>
/// AAP over L2CAP PSM 0x1001 through the WinPods kernel driver (driver/WinPodsAap, docs/DRIVER.md).
/// <para>
/// Availability = at least one present instance of the driver's device interface. It is probed in the constructor
/// and re-checked every 10 s, so installing the driver or pairing AirPods is picked up without a restart.
/// </para>
/// <para>
/// Events are raised on thread-pool threads or on the dedicated reader thread and never throw back into the
/// transport; handlers must not block on <see cref="ConnectAsync"/>/<see cref="DisconnectAsync"/> synchronously.
/// </para>
/// </summary>
public sealed partial class DriverAapTransport : IAapTransport
{
    internal const string NotInstalledReason = "WinPods Bluetooth driver not installed — see docs/DRIVER.md";
    internal const string ServiceNotFoundReason = "Driver installed, but the AirPods AAP service was not found";

    private static readonly TimeSpan AvailabilityInterval = TimeSpan.FromSeconds(10);

    private readonly Timer _availabilityTimer;
    private readonly LogThrottle _probeWarnings = new(TimeSpan.FromMinutes(10));
    private volatile bool _available;
    private volatile string? _unavailableReason = NotInstalledReason;
    private bool _probed;
    private int _probing;

    public DriverAapTransport()
    {
        RefreshAvailability();
        _availabilityTimer = new Timer(_ => RefreshAvailability(), null, AvailabilityInterval, AvailabilityInterval);
    }

    /// <summary>True when the driver exposes at least one AAP interface instance (or a channel is open).</summary>
    public bool IsAvailable => _available || IsConnected;

    public string? UnavailableReason => IsAvailable ? null : _unavailableReason;

    public event EventHandler<byte[]>? PacketReceived;
    public event EventHandler<bool>? ConnectionChanged;

    // ── Availability ─────────────────────────────────────────────────────────

    private void RefreshAvailability()
    {
        // Timer callbacks can overlap if a probe ever stalls; skip instead of piling up.
        if (Interlocked.Exchange(ref _probing, 1) == 1)
            return;
        try
        {
            var available = ProbeInterfaces(out var reason);
            var changed = !_probed || available != _available || reason != _unavailableReason;
            _unavailableReason = reason;
            _available = available;
            _probed = true;
            if (changed)
                Log.Info(available ? "AAP driver interface found" : $"AAP transport unavailable: {reason}");
        }
        catch (Exception ex)
        {
            _probeWarnings.Warn($"AAP driver probe failed: {ex.Describe()}");
        }
        finally
        {
            Volatile.Write(ref _probing, 0);
        }
    }

    /// <returns>True if an interface instance exists; otherwise false and the reason shown to the user.</returns>
    private bool ProbeInterfaces(out string? reason)
    {
        var cr = AapDriverInterop.GetInterfacePaths(out var paths);
        if (cr != 0)
            _probeWarnings.Warn($"CM_Get_Device_Interface_List failed: CONFIGRET 0x{cr:X2}");
        if (paths.Count > 0)
        {
            reason = null;
            return true;
        }
        reason = IsDriverInstalled() ? ServiceNotFoundReason : NotInstalledReason;
        return false;
    }

    /// <summary>The driver package is installed when its service key exists (created by the INF's AddService).</summary>
    private bool IsDriverInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{AapDriverInterop.ServiceName}");
            return key is not null;
        }
        catch (Exception ex)
        {
            _probeWarnings.Warn($"Could not read the {AapDriverInterop.ServiceName} service key: {ex.Describe()}");
            return false;
        }
    }

    // The channel (ConnectAsync, SendAsync, DisconnectAsync, DisposeAsync, reader thread) lives in
    // DriverAapTransport.Channel.cs.

    private void RaiseConnectionChanged(bool connected)
    {
        try
        {
            ConnectionChanged?.Invoke(this, connected);
        }
        catch (Exception ex)
        {
            Log.Error("AAP ConnectionChanged handler failed", ex);
        }
    }

    private void RaisePacketReceived(byte[] packet)
    {
        try
        {
            PacketReceived?.Invoke(this, packet);
        }
        catch (Exception ex)
        {
            Log.Error("AAP PacketReceived handler failed", ex);
        }
    }

    private static string FormatAddress(ulong address) =>
        address == 0 ? "(any)" : string.Join(':', Enumerable.Range(0, 6).Select(i => ((byte)(address >> (8 * (5 - i)))).ToString("X2")));
}
