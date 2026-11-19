using WinPods.Core.Abstractions;
using WinPods.Core.Models;

namespace WinPods.Core.Tests.Fakes;

internal sealed class FakeDeviceManager : IDeviceManager
{
    public DeviceState State { get; private set; } = DeviceState.Disconnected;

    public event EventHandler<DeviceState>? StateChanged;

    public int Subscribers => StateChanged?.GetInvocationList().Length ?? 0;

    public void Publish(DeviceState state)
    {
        State = state;
        StateChanged?.Invoke(this, state);
    }

    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<bool> SetNoiseControlAsync(NoiseControlMode mode, CancellationToken ct = default) => Task.FromResult(false);

    public void Dispose()
    {
    }
}

/// <summary>In-memory endpoint list. Like Windows, raises <see cref="EndpointsChanged"/> when defaults or states change.</summary>
internal sealed class FakeAudioEndpointService : IAudioEndpointService
{
    private readonly object _gate = new();
    private readonly List<AudioEndpoint> _endpoints = new();
    private readonly Dictionary<(AudioFlow, AudioRole), string> _defaults = new();
    private readonly List<(string Id, AudioRole Role)> _setDefaultCalls = new();
    private readonly List<(string Id, bool Enabled)> _setEnabledCalls = new();

    public event EventHandler? EndpointsChanged;

    public int Subscribers => EndpointsChanged?.GetInvocationList().Length ?? 0;

    /// <summary>When false, <see cref="TrySetEnabled"/> fails (e.g. missing permissions).</summary>
    public bool CanSetEnabled { get; set; } = true;

    public IReadOnlyList<(string Id, AudioRole Role)> SetDefaultCalls
    {
        get
        {
            lock (_gate)
                return _setDefaultCalls.ToList();
        }
    }

    public IReadOnlyList<(string Id, bool Enabled)> SetEnabledCalls
    {
        get
        {
            lock (_gate)
                return _setEnabledCalls.ToList();
        }
    }

    public void Add(params AudioEndpoint[] endpoints) => Add(raise: true, endpoints);

    public void Add(bool raise, params AudioEndpoint[] endpoints)
    {
        lock (_gate)
            _endpoints.AddRange(endpoints);
        if (raise)
            Raise();
    }

    public void Remove(string id)
    {
        lock (_gate)
            _endpoints.RemoveAll(e => e.Id == id);
        Raise();
    }

    /// <summary>Sets a default without recording a call (the state Windows starts with).</summary>
    public void SetInitialDefault(AudioFlow flow, AudioRole role, string id)
    {
        lock (_gate)
            _defaults[(flow, role)] = id;
    }

    public string? DefaultId(AudioFlow flow, AudioRole role)
    {
        lock (_gate)
            return _defaults.GetValueOrDefault((flow, role));
    }

    public AudioEndpoint Get(string id)
    {
        lock (_gate)
            return _endpoints.Single(e => e.Id == id);
    }

    public void ClearCalls()
    {
        lock (_gate)
        {
            _setDefaultCalls.Clear();
            _setEnabledCalls.Clear();
        }
    }

    public void Raise() => EndpointsChanged?.Invoke(this, EventArgs.Empty);

    public IReadOnlyList<AudioEndpoint> GetEndpoints(AudioFlow flow)
    {
        lock (_gate)
            return _endpoints.Where(e => e.Flow == flow).ToList();
    }

    public AudioEndpoint? GetDefault(AudioFlow flow, AudioRole role)
    {
        lock (_gate)
            return _defaults.TryGetValue((flow, role), out var id) ? _endpoints.FirstOrDefault(e => e.Id == id) : null;
    }

    public bool TrySetDefault(string endpointId, AudioRole role)
    {
        bool changed;
        lock (_gate)
        {
            _setDefaultCalls.Add((endpointId, role));
            var endpoint = _endpoints.FirstOrDefault(e => e.Id == endpointId);
            if (endpoint is null || !endpoint.IsEnabled)
                return false;
            changed = _defaults.GetValueOrDefault((endpoint.Flow, role)) != endpointId;
            _defaults[(endpoint.Flow, role)] = endpointId;
        }
        if (changed)
            Raise();
        return true;
    }

    public bool TrySetEnabled(string endpointId, bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            _setEnabledCalls.Add((endpointId, enabled));
            var index = _endpoints.FindIndex(e => e.Id == endpointId);
            if (index < 0 || !CanSetEnabled)
                return false;
            var endpoint = _endpoints[index];
            changed = endpoint.IsEnabled != enabled;
            _endpoints[index] = endpoint with { IsEnabled = enabled };
            if (!enabled)
            {
                foreach (var key in _defaults.Where(d => d.Value == endpointId).Select(d => d.Key).ToList())
                    _defaults.Remove(key);
            }
        }
        if (changed)
            Raise();
        return true;
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeMediaController : IMediaController
{
    private int _isPlayingCalls;
    private int _pauseCalls;
    private int _playCalls;

    public bool IsPlaying { get; set; }

    /// <summary>When false, <see cref="PauseAsync"/> fails like an app that ignores the command.</summary>
    public bool AcceptsPause { get; set; } = true;

    /// <summary>When set, <see cref="IsPlayingAsync"/> fails with this exception (a broken media session).</summary>
    public Exception? IsPlayingFailure { get; set; }

    /// <summary>When set, <see cref="PauseAsync"/> completes only when the gate is opened (and then checks the state).</summary>
    public TestGate? PauseGate { get; set; }

    /// <summary>When set, <see cref="PlayAsync"/> completes only when the gate is opened.</summary>
    public TestGate? PlayGate { get; set; }

    public int IsPlayingCalls => Volatile.Read(ref _isPlayingCalls);
    public int PauseCalls => Volatile.Read(ref _pauseCalls);
    public int PlayCalls => Volatile.Read(ref _playCalls);

    public Task<bool> IsPlayingAsync()
    {
        Interlocked.Increment(ref _isPlayingCalls);
        return IsPlayingFailure is { } failure ? Task.FromException<bool>(failure) : Task.FromResult(IsPlaying);
    }

    public async Task<bool> PauseAsync()
    {
        Interlocked.Increment(ref _pauseCalls);
        if (PauseGate is { } gate)
            await gate.Task.ConfigureAwait(false);
        if (!AcceptsPause || !IsPlaying)
            return false;
        IsPlaying = false;
        return true;
    }

    public async Task<bool> PlayAsync()
    {
        Interlocked.Increment(ref _playCalls);
        if (PlayGate is { } gate)
            await gate.Task.ConfigureAwait(false);
        IsPlaying = true;
        return true;
    }
}

internal sealed class FakeNotificationService : INotificationService
{
    private readonly object _gate = new();
    private readonly List<(string Title, string Message)> _shown = new();

    public IReadOnlyList<(string Title, string Message)> Shown
    {
        get
        {
            lock (_gate)
                return _shown.ToList();
        }
    }

    public void Show(string title, string message)
    {
        lock (_gate)
            _shown.Add((title, message));
    }
}
