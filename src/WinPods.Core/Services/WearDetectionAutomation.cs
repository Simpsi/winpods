using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Services;

/// <summary>Pauses media when the headset is taken off and resumes it when put back on (if we paused it).</summary>
/// <remarks>
/// <para>
/// Only debounced transitions between <see cref="WearState.Worn"/> and <see cref="WearState.NotWorn"/> while connected
/// count: the first known wear state after connecting is the baseline, <see cref="WearState.Unknown"/> and
/// <see cref="WearState.InCase"/> are ignored, and a new state must persist for <see cref="Debounce"/> (a quick
/// adjustment of the headband does not pause playback).
/// </para>
/// <para>
/// Worn → NotWorn pauses if something is playing and <see cref="AppSettings.AutoPauseOnRemoval"/> is on, and
/// remembers that we paused. NotWorn → Worn resumes only if we paused and
/// <see cref="AppSettings.AutoResumeOnWear"/> is on. Disconnecting forgets everything. State is guarded by one
/// lock; media commands run outside it, one at a time.
/// </para>
/// <para>
/// A transition committed while a media command is in flight waits for it (a resume must see the pause that is still
/// running) and replaces an older waiting transition: only the latest state matters. The waiting command starts on the
/// thread that completes the one in flight, as part of that completion, instead of being queued to the thread pool.
/// </para>
/// </remarks>
public sealed class WearDetectionAutomation : IDisposable
{
    /// <summary>How long a new wear state must persist before it counts as a transition.</summary>
    internal static readonly TimeSpan Debounce = TimeSpan.FromSeconds(1);

    private readonly IDeviceManager _deviceManager;
    private readonly IMediaController _media;
    private readonly ISettingsService _settings;
    private readonly TimeProvider _time;

    private readonly object _gate = new();

    // ── Guarded by _gate ─────────────────────────────────────────────────────
    private ITimer? _timer;
    private bool _started;
    private bool _disposed;
    private bool _connected;
    private int _session;               // incremented on every disconnect
    private WearState? _stable;         // last debounced Worn/NotWorn of this connection
    private WearState? _candidate;      // pending transition target
    private DateTimeOffset _candidateSince;
    private bool _pausedByUs;
    private WearState? _command;        // committed transition whose media command has not started yet
    private bool _commandsRunning;      // RunCommandsAsync is active; it picks up _command
    // ─────────────────────────────────────────────────────────────────────────

    public WearDetectionAutomation(IDeviceManager deviceManager, IMediaController media, ISettingsService settings)
        : this(deviceManager, media, settings, TimeProvider.System)
    {
    }

    internal WearDetectionAutomation(IDeviceManager deviceManager, IMediaController media, ISettingsService settings, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(deviceManager);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _deviceManager = deviceManager;
        _media = media;
        _settings = settings;
        _time = timeProvider;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return;
            _started = true;
        }

        var timer = _time.CreateTimer(_ => OnDebounceElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        lock (_gate)
        {
            if (_disposed)
            {
                timer.Dispose();
                return;
            }
            _timer = timer;
        }

        _deviceManager.StateChanged += OnStateChanged;
        OnStateChanged(this, _deviceManager.State);
    }

    public void Dispose()
    {
        ITimer? timer;
        bool started;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _candidate = null;
            _command = null;
            timer = _timer;
            _timer = null;
            started = _started;
        }

        timer?.Dispose();
        if (started)
            _deviceManager.StateChanged -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, DeviceState state)
    {
        if (state is null)
            return;

        lock (_gate)
        {
            if (_disposed || _timer is null)
                return;

            if (!state.IsConnected)
            {
                if (_connected)
                {
                    _connected = false;
                    _session++;
                    _stable = null;
                    _pausedByUs = false;
                    _command = null; // A transition of the old connection that is still waiting is dropped.
                    CancelCandidate_NoLock();
                }
                return;
            }

            _connected = true;
            var wear = state.Wear;
            if (wear is not (WearState.Worn or WearState.NotWorn))
                return; // Unknown / InCase flaps neither start nor cancel a transition.

            if (_stable is null)
            {
                _stable = wear; // Baseline after connecting: no action.
                return;
            }

            if (wear == _stable)
            {
                CancelCandidate_NoLock(); // Flapped back within the debounce interval.
                return;
            }

            if (_candidate == wear)
                return; // Already pending; keep the original start time.

            _candidate = wear;
            _candidateSince = _time.GetUtcNow();
            _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceElapsed()
    {
        WearState target;
        bool startCommands;
        lock (_gate)
        {
            if (_disposed || _timer is null || _candidate is not { } candidate)
                return;

            var remaining = _candidateSince + Debounce - _time.GetUtcNow();
            if (remaining > TimeSpan.Zero)
            {
                _timer.Change(remaining, Timeout.InfiniteTimeSpan); // Stale callback of a restarted debounce.
                return;
            }

            _stable = candidate;
            _candidate = null;
            target = candidate;
            _command = candidate; // Replaces a transition that is still waiting for the command in flight.
            startCommands = !_commandsRunning;
            _commandsRunning = true;
        }

        Log.Info(target == WearState.NotWorn ? "Wear detection: headset taken off" : "Wear detection: headset put on");
        if (startCommands)
            _ = RunCommandsAsync();
    }

    /// <summary>
    /// Runs the media command of <see cref="_command"/> until none is waiting. Only one instance runs at a time
    /// (<see cref="_commandsRunning"/>); it runs synchronously up to the first incomplete media call and then continues
    /// on the thread that completes it.
    /// </summary>
    private async Task RunCommandsAsync()
    {
        while (TryTakeCommand(out var target, out var session))
        {
            try
            {
                var settings = _settings.Current;
                if (target == WearState.NotWorn)
                    await PauseAsync(settings.AutoPauseOnRemoval, session).ConfigureAwait(false);
                else
                    await ResumeAsync(settings.AutoResumeOnWear).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Wear detection media command failed", ex);
            }
        }
    }

    private bool TryTakeCommand(out WearState target, out int session)
    {
        lock (_gate)
        {
            session = _session;
            if (_disposed || _command is not { } command)
            {
                target = default;
                _command = null;
                _commandsRunning = false;
                return false;
            }

            target = command;
            _command = null;
            return true;
        }
    }

    private async Task PauseAsync(bool enabled, int session)
    {
        if (!enabled || !await _media.IsPlayingAsync().ConfigureAwait(false))
            return;

        if (!await _media.PauseAsync().ConfigureAwait(false))
        {
            Log.Warn("Wear detection: pausing playback failed");
            return;
        }

        lock (_gate)
        {
            // Remembered even if the headset was put back on meanwhile: that transition waits for us and resumes.
            // Not after a disconnect: that forgets everything, including this pause.
            if (!_disposed && session == _session)
                _pausedByUs = true;
        }
        Log.Info("Wear detection: paused playback");
    }

    private async Task ResumeAsync(bool enabled)
    {
        bool pausedByUs;
        lock (_gate)
        {
            pausedByUs = _pausedByUs;
            _pausedByUs = false;
        }

        if (!pausedByUs || !enabled)
            return;

        if (await _media.PlayAsync().ConfigureAwait(false))
            Log.Info("Wear detection: resumed playback");
        else
            Log.Warn("Wear detection: resuming playback failed");
    }

    private void CancelCandidate_NoLock()
    {
        if (_candidate is null)
            return;
        _candidate = null;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}
