using Microsoft.Win32.SafeHandles;
using WinPods.Core.Diagnostics;
using WinPods.Platform.Windows.Interop;

namespace WinPods.Platform.Windows;

public sealed partial class DriverAapTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReaderJoinTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClosingWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();

    /// <summary>Serializes connect, disconnect and dispose. Never taken by the reader thread.</summary>
    private readonly SemaphoreSlim _operation = new(1, 1);

    private Channel? _channel;   // the open channel, guarded by _gate
    private Channel? _closing;   // a channel the reader is tearing down after a driver-side close, guarded by _gate
    private bool _disposed;      // guarded by _gate

    public bool IsConnected
    {
        get
        {
            lock (_gate)
                return _channel is not null;
        }
    }

    /// <summary>
    /// Opens the AAP channel to <paramref name="bluetoothAddress"/> (0 = any AirPods with the driver) with
    /// REQUIRE_ACL, so Windows never pages AirPods that are not already connected. Returns false on any failure.
    /// </summary>
    public async Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Channel? existing;
            lock (_gate)
            {
                if (_disposed)
                    return false;
                existing = _channel;
            }

            if (existing is not null)
            {
                if (bluetoothAddress == 0 || existing.Address == bluetoothAddress)
                    return true;
                Log.Info($"AAP: switching from {FormatAddress(existing.Address)} to {FormatAddress(bluetoothAddress)}");
                await CloseCurrentAsync().ConfigureAwait(false);
            }

            await WaitForClosingAsync().ConfigureAwait(false);

            var channel = await Task.Run(() => OpenChannel(bluetoothAddress, ct), CancellationToken.None).ConfigureAwait(false);
            if (channel is null)
            {
                ct.ThrowIfCancellationRequested();
                return false;
            }

            bool disposed;
            lock (_gate)
            {
                disposed = _disposed;
                if (!disposed)
                    _channel = channel;
            }
            if (disposed)
            {
                // DisposeAsync ran while the channel was opening: close it again without reporting it.
                channel.TryBeginClose();
                await Task.Run(() => channel.Shutdown(sendDisconnect: true)).ConfigureAwait(false);
                return false;
            }

            // Raise before the reader starts, so a driver-side close can never be reported ahead of the open.
            RaiseConnectionChanged(true);
            channel.StartReader();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error("AAP connect failed", ex);
            return false;
        }
        finally
        {
            _operation.Release();
        }
    }

    /// <summary>Sends one raw AAP packet. Throws when the channel is not open or the driver rejects the packet.</summary>
    public async Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (packet.Length is < 1 or > AapDriverInterop.MaxPacketSize)
            throw new ArgumentOutOfRangeException(nameof(packet), packet.Length,
                $"AAP packets must be 1..{AapDriverInterop.MaxPacketSize} bytes.");
        ct.ThrowIfCancellationRequested();

        Channel? channel;
        lock (_gate)
            channel = _channel;
        if (channel is null)
            throw new InvalidOperationException("The AAP channel is not connected.");

        var handle = channel.Handle;
        var error = await Task.Run(
            () => AapDriverInterop.Ioctl(handle, AapDriverInterop.IoctlSend, packet.Span, Span<byte>.Empty, out _, SendTimeout, ct),
            CancellationToken.None).ConfigureAwait(false);

        if (error == AapDriverInterop.ErrorSuccess)
            return;
        if (error == AapDriverInterop.ErrorOperationAborted && ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);
        throw new IOException($"AAP send failed: {AapDriverInterop.DescribeError(error)}", HResultFromWin32(error));
    }

    /// <summary>Closes the channel (cancel I/O, DISCONNECT, close handle, stop the reader). Never throws.</summary>
    public async Task DisconnectAsync()
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseCurrentAsync().ConfigureAwait(false);
            await WaitForClosingAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"AAP disconnect failed: {ex.Describe()}");
        }
        finally
        {
            _operation.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _availabilityTimer.Dispose();
        await DisconnectAsync().ConfigureAwait(false);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    /// <summary>Closes the current channel, if any, and raises ConnectionChanged(false). Caller holds _operation.</summary>
    private async Task CloseCurrentAsync()
    {
        Channel? channel;
        lock (_gate)
        {
            channel = _channel;
            _channel = null;
        }
        if (channel is null || !channel.TryBeginClose())
            return; // Nothing open, or the reader already owns the teardown (WaitForClosingAsync covers it).

        await Task.Run(() => channel.Shutdown(sendDisconnect: true)).ConfigureAwait(false);
        Log.Info($"AAP channel to {FormatAddress(channel.Address)} closed");
        RaiseConnectionChanged(false);
    }

    /// <summary>
    /// Waits until a channel the driver closed under the reader has released its handle. The device is exclusive,
    /// so opening it again before that would fail with a sharing violation.
    /// </summary>
    private async Task WaitForClosingAsync()
    {
        Channel? closing;
        lock (_gate)
            closing = _closing;
        if (closing is null)
            return;
        try
        {
            await closing.Closed.WaitAsync(ClosingWaitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.Warn("AAP: the previous channel is still closing");
        }
    }

    /// <summary>Runs on a pool thread: picks the interface instance for the address, opens it and sends CONNECT.</summary>
    private Channel? OpenChannel(ulong address, CancellationToken ct)
    {
        var cr = AapDriverInterop.GetInterfacePaths(out var paths);
        if (paths.Count == 0)
        {
            Log.Warn(cr == 0
                ? "AAP connect: no WinPods AAP interface (driver not installed, or the AirPods do not publish the AAP service)"
                : $"AAP connect: CM_Get_Device_Interface_List failed: CONFIGRET 0x{cr:X2}");
            return null;
        }

        SafeFileHandle? chosen = null;
        var chosenPath = "";
        ulong chosenRemote = 0;
        foreach (var path in paths)
        {
            if (ct.IsCancellationRequested)
                break;

            var handle = AapDriverInterop.Open(path, out var openError);
            if (handle is null)
            {
                var busy = openError is AapDriverInterop.ErrorAccessDenied or AapDriverInterop.ErrorSharingViolation
                    ? " (the device is exclusive: is another WinPods instance or tool using it?)"
                    : "";
                Log.Warn($"AAP: cannot open {path}: {AapDriverInterop.DescribeError(openError)}{busy}");
                continue;
            }

            var statusError = AapDriverInterop.GetStatus(handle, out var status);
            if (statusError != AapDriverInterop.ErrorSuccess || status.InterfaceVersion != AapDriverInterop.InterfaceVersion)
            {
                Log.Warn(statusError != AapDriverInterop.ErrorSuccess
                    ? $"AAP: GET_STATUS failed on {path}: {AapDriverInterop.DescribeError(statusError)}"
                    : $"AAP: driver interface version {status.InterfaceVersion}, expected {AapDriverInterop.InterfaceVersion}; update WinPods or the driver");
                handle.Dispose();
                continue;
            }

            // Exact address match wins; a devnode that does not know its address yet (0) is a fallback.
            var exact = address != 0 && status.RemoteAddress == address;
            var fallback = chosen is null && (address == 0 || status.RemoteAddress == 0);
            if (exact || fallback)
            {
                chosen?.Dispose();
                chosen = handle;
                chosenPath = path;
                chosenRemote = status.RemoteAddress;
                if (exact)
                    break;
            }
            else
            {
                handle.Dispose();
            }
        }

        if (chosen is null)
        {
            if (!ct.IsCancellationRequested)
                Log.Warn($"AAP connect: no driver interface belongs to {FormatAddress(address)}");
            return null;
        }
        if (ct.IsCancellationRequested)
        {
            chosen.Dispose();
            return null;
        }

        var error = AapDriverInterop.Connect(chosen, address, ConnectTimeout, ct);
        if (error != AapDriverInterop.ErrorSuccess)
        {
            if (error == AapDriverInterop.ErrorOperationAborted && ct.IsCancellationRequested)
                Log.Info("AAP connect cancelled");
            else
                Log.Warn($"AAP connect to {FormatAddress(address)} failed: {DescribeConnectError(chosen, error)}");
            chosen.Dispose(); // Closing the handle also closes a half-open channel in the driver.
            return null;
        }

        if (AapDriverInterop.GetStatus(chosen, out var open) == AapDriverInterop.ErrorSuccess)
            Log.Info($"AAP channel open to {FormatAddress(open.RemoteAddress)} (in MTU {open.InMtu}, out MTU {open.OutMtu})");
        return new Channel(this, chosen, address != 0 ? address : chosenRemote, chosenPath);
    }

    private static string DescribeConnectError(SafeFileHandle handle, int error)
    {
        var text = error switch
        {
            AapDriverInterop.ErrorDeviceNotConnected =>
                "the AirPods are not connected to Windows (REQUIRE_ACL: the driver does not page them)",
            AapDriverInterop.ErrorTimeout => $"no answer within {ConnectTimeout.TotalSeconds:0} s",
            _ => AapDriverInterop.DescribeError(error),
        };
        return AapDriverInterop.GetStatus(handle, out var status) == AapDriverInterop.ErrorSuccess && status.LastStatus != 0
            ? $"{text}; driver: {AapDriverInterop.DescribeNtStatus(status.LastStatus)}"
            : text;
    }

    /// <summary>Reader thread: RECEIVE failed, so the driver closed the channel (remote disconnect, link loss, removal).</summary>
    private void OnChannelLost(Channel channel, string reason)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_channel, channel))
                _channel = null;
            if (!channel.TryBeginClose())
                return; // DisconnectAsync owns the teardown and the event.
            _closing = channel;
        }

        Log.Info($"AAP channel to {FormatAddress(channel.Address)} closed: {reason}");
        channel.Shutdown(sendDisconnect: true); // DISCONNECT succeeds if already closed; covers a power-down cancel.
        lock (_gate)
        {
            if (ReferenceEquals(_closing, channel))
                _closing = null;
        }
        RaiseConnectionChanged(false);
    }

    private static int HResultFromWin32(int error) => error <= 0 ? error : unchecked((int)0x80070000 | (error & 0xFFFF));

    /// <summary>One exclusive driver handle with an open channel, plus the thread that reads from it.</summary>
    private sealed class Channel
    {
        /// <summary>A successful RECEIVE always carries data; a run of empty ones means something is wrong.</summary>
        private const int MaxEmptyPacketsInARow = 64;

        private readonly DriverAapTransport _owner;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile Thread? _reader;
        private volatile bool _stopping;
        private int _closeStarted;

        public Channel(DriverAapTransport owner, SafeFileHandle handle, ulong address, string path)
        {
            _owner = owner;
            Handle = handle;
            Address = address;
            Path = path;
        }

        public SafeFileHandle Handle { get; }
        public ulong Address { get; }
        public string Path { get; }

        /// <summary>Completes once <see cref="Shutdown"/> has released the handle.</summary>
        public Task Closed => _closed.Task;

        public void StartReader()
        {
            var thread = new Thread(ReadLoop) { IsBackground = true, Name = "WinPods AAP reader" };
            thread.Start();
            _reader = thread;
        }

        /// <summary>Stops the reader; true only for the one caller that must run <see cref="Shutdown"/>.</summary>
        public bool TryBeginClose()
        {
            _stopping = true;
            return Interlocked.Exchange(ref _closeStarted, 1) == 0;
        }

        /// <summary>CancelIoEx, DISCONNECT, stop the reader (bounded wait), close the handle. Never throws.</summary>
        public void Shutdown(bool sendDisconnect)
        {
            try
            {
                _stopping = true;
                AapDriverInterop.CancelAll(Handle);
                if (sendDisconnect)
                {
                    var error = AapDriverInterop.Ioctl(Handle, AapDriverInterop.IoctlDisconnect, ReadOnlySpan<byte>.Empty,
                        Span<byte>.Empty, out _, DisconnectTimeout);
                    if (error is not (AapDriverInterop.ErrorSuccess or AapDriverInterop.ErrorInvalidHandle))
                        Log.Warn($"AAP DISCONNECT failed: {AapDriverInterop.DescribeError(error)}");
                }
                JoinReader();
            }
            catch (Exception ex)
            {
                Log.Warn($"AAP channel shutdown failed: {ex.Describe()}");
            }
            finally
            {
                // A RECEIVE still pending holds a reference, so the real CloseHandle happens when it completes.
                Handle.Dispose();
                _closed.TrySetResult();
            }
        }

        private void JoinReader()
        {
            var reader = _reader;
            if (reader is null || reader == Thread.CurrentThread)
                return;

            var deadline = Environment.TickCount64 + (long)ReaderJoinTimeout.TotalMilliseconds;
            // CancelIoEx only cancels requests that were already issued: repeat it, so a RECEIVE the reader issued
            // just after the first cancel is cancelled too.
            while (!reader.Join(50))
            {
                if (Environment.TickCount64 >= deadline)
                {
                    Log.Warn($"AAP reader thread did not stop within {ReaderJoinTimeout.TotalSeconds:0} s; abandoning it");
                    return;
                }
                AapDriverInterop.CancelAll(Handle);
            }
        }

        private void ReadLoop()
        {
            // An exception escaping a thread would terminate the process: everything stays inside this try.
            try
            {
                var buffer = new byte[AapDriverInterop.MaxPacketSize];
                var error = AapDriverInterop.ErrorSuccess;
                var empty = 0;
                while (!_stopping)
                {
                    error = AapDriverInterop.Ioctl(Handle, AapDriverInterop.IoctlReceive, ReadOnlySpan<byte>.Empty, buffer,
                        out var count, Timeout.InfiniteTimeSpan);
                    if (_stopping || error != AapDriverInterop.ErrorSuccess)
                        break;
                    if (count == 0)
                    {
                        if (++empty < MaxEmptyPacketsInARow)
                            continue;
                        error = -1;
                        break;
                    }
                    empty = 0;
                    _owner.RaisePacketReceived(buffer.AsSpan(0, count).ToArray());
                }

                if (!_stopping)
                    _owner.OnChannelLost(this, DescribeLoss(error));
            }
            catch (Exception ex)
            {
                Log.Error("AAP reader thread failed", ex);
                try
                {
                    if (!_stopping)
                        _owner.OnChannelLost(this, "reader failure");
                }
                catch (Exception inner)
                {
                    Log.Error("AAP reader cleanup failed", inner);
                }
            }
        }

        private string DescribeLoss(int error)
        {
            var text = error switch
            {
                -1 => "the driver returned empty packets repeatedly",
                AapDriverInterop.ErrorOperationAborted => "RECEIVE cancelled (sleep, device removal or driver stop)",
                _ => $"RECEIVE failed: {AapDriverInterop.DescribeError(error)}",
            };
            return AapDriverInterop.GetStatus(Handle, out var status) == AapDriverInterop.ErrorSuccess
                ? $"{text}; driver: {AapDriverInterop.DescribeNtStatus(status.LastStatus)}"
                : text;
        }
    }
}
