using WinPods.Core.Abstractions;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Tests.Fakes;

internal sealed class FakeConnectionMonitor : IConnectionMonitor
{
    public event EventHandler<ConnectedDevice?>? ConnectedDeviceChanged;

    public ConnectedDevice? Current { get; set; }
    public bool Started { get; private set; }
    public int Subscribers => ConnectedDeviceChanged?.GetInvocationList().Length ?? 0;

    public void Start() => Started = true;

    public void Connect(ConnectedDevice device)
    {
        Current = device;
        ConnectedDeviceChanged?.Invoke(this, device);
    }

    public void Disconnect()
    {
        Current = null;
        ConnectedDeviceChanged?.Invoke(this, null);
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeAdvertisementSource : IAdvertisementSource
{
    public event EventHandler<AppleAdvertisement>? AdvertisementReceived;

    public bool Started { get; private set; }
    public bool Stopped { get; private set; }
    public int Subscribers => AdvertisementReceived?.GetInvocationList().Length ?? 0;

    public void Start() => Started = true;
    public void Stop() => Stopped = true;

    public void Raise(AppleAdvertisement advertisement) => AdvertisementReceived?.Invoke(this, advertisement);

    public void Dispose()
    {
    }
}

internal sealed class FakeAapTransport : IAapTransport
{
    private readonly object _gate = new();
    private readonly List<byte[]> _sent = new();
    private readonly List<ulong> _connectCalls = new();
    private AapUnavailableKind? _unavailableKind;

    public bool IsAvailable { get; set; } = true;
    public string? UnavailableReason { get; set; }

    /// <summary>
    /// What the transport reports as <see cref="IAapTransport.UnavailableKind"/>. Until set, behaves like the interface's
    /// default implementation (an older transport): None while available, otherwise Other.
    /// </summary>
    public AapUnavailableKind UnavailableKind
    {
        get => _unavailableKind ?? (IsAvailable ? AapUnavailableKind.None : AapUnavailableKind.Other);
        set => _unavailableKind = value;
    }

    public bool IsConnected { get; private set; }

    /// <summary>Result of the next <see cref="ConnectAsync"/> calls.</summary>
    public bool ConnectResult { get; set; } = true;

    /// <summary>When set, <see cref="ConnectAsync"/> completes only when the gate is opened, with its result.</summary>
    public TestGate<bool>? ConnectGate { get; set; }

    public int DisconnectCalls { get; private set; }

    /// <summary>Decides how each sent packet completes, see <see cref="SendAsync"/>.</summary>
    public Func<byte[], Task?>? SendHook { get; set; }

    public event EventHandler<byte[]>? PacketReceived;
    public event EventHandler<bool>? ConnectionChanged;

    public IReadOnlyList<byte[]> Sent
    {
        get
        {
            lock (_gate)
                return _sent.ToList();
        }
    }

    public IReadOnlyList<ulong> ConnectCalls
    {
        get
        {
            lock (_gate)
                return _connectCalls.ToList();
        }
    }

    public void ClearSent()
    {
        lock (_gate)
            _sent.Clear();
    }

    public Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default)
    {
        lock (_gate)
            _connectCalls.Add(bluetoothAddress);

        if (ConnectGate is { } gate)
            return gate.Task.ContinueWith(t => CompleteConnect(t.Result), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return Task.FromResult(CompleteConnect(ConnectResult));
    }

    /// <summary>
    /// Like the driver bridge: fails with <see cref="InvalidOperationException"/> when no channel is open. Otherwise the
    /// packet is recorded in <see cref="Sent"/> and the send completes with the task <see cref="SendHook"/> returns for
    /// it (a gate's task holds it, a faulted task makes it fail), or immediately when the hook is null or returns null.
    /// </summary>
    public Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (!IsConnected)
            return Task.FromException(new InvalidOperationException("The AAP channel is not connected."));

        var bytes = packet.ToArray();
        lock (_gate)
            _sent.Add(bytes);
        return SendHook?.Invoke(bytes) ?? Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        DisconnectCalls++;
        if (IsConnected)
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(this, false);
        }
        return Task.CompletedTask;
    }

    /// <summary>Simulates a packet from the device.</summary>
    public void Receive(byte[] packet) => PacketReceived?.Invoke(this, packet);

    /// <summary>Simulates the channel dropping without us asking.</summary>
    public void Drop()
    {
        IsConnected = false;
        ConnectionChanged?.Invoke(this, false);
    }

    /// <summary>Simulates the transport reconnecting on its own.</summary>
    public void Reconnect()
    {
        IsConnected = true;
        ConnectionChanged?.Invoke(this, true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private bool CompleteConnect(bool result)
    {
        IsConnected = result;
        if (result)
            ConnectionChanged?.Invoke(this, true);
        return result;
    }
}

internal sealed class FakeMicrophoneMonitor : IMicrophoneUsageMonitor
{
    public event EventHandler<MicrophoneUsage>? UsageChanged;

    public MicrophoneUsage Current { get; private set; } = MicrophoneUsage.Idle;
    public bool Started { get; private set; }
    public bool Stopped { get; private set; }

    public void Start() => Started = true;
    public void Stop() => Stopped = true;

    public void Raise(MicrophoneUsage usage)
    {
        Current = usage;
        UsageChanged?.Invoke(this, usage);
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeSettingsService : ISettingsService
{
    private AppSettings _current = new();

    public AppSettings Current => _current.Clone();

    public event EventHandler<AppSettings>? Changed;

    public void Update(Action<AppSettings> mutate)
    {
        var next = _current.Clone();
        mutate(next);
        _current = next;
        Changed?.Invoke(this, next.Clone());
    }
}
