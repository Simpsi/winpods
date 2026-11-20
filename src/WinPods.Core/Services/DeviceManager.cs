using WinPods.Core.Aap;
using WinPods.Core.Abstractions;
using WinPods.Core.Ble;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Core.Settings;

namespace WinPods.Core.Services;

/// <summary>Merges classic connection, BLE advertisements, AAP notifications and mic usage into one <see cref="DeviceState"/>.</summary>
/// <remarks>
/// <para>
/// Source events may arrive on any thread. All mutable state is guarded by one lock and every change produces a new
/// immutable <see cref="DeviceState"/>. <see cref="StateChanged"/> is raised outside the lock, in order, and only when the
/// snapshot really changed; a change of <see cref="DeviceState.LastAdvertisement"/> alone is published at most every
/// <see cref="LastSeenResolution"/> so a stream of identical broadcasts does not flood the UI.
/// </para>
/// <para>
/// BLE matching (no AAP): broadcasts seen within <see cref="BleExpiry"/> with RSSI ≥ <see cref="AppSettings.RssiThreshold"/>
/// whose model equals <see cref="ConnectedDevice.ModelHint"/> (when known) or whose model family matches the connected
/// device's name (when the name reveals it); the strongest one wins.
/// AAP data (exact battery, ear detection, listening mode) overrides BLE data while the AAP channel is up.
/// </para>
/// <para>
/// Model priority: <see cref="ConnectedDevice.ModelHint"/> (from the PnP product id), then the model of a matched
/// broadcast, then the device name. Battery fallback: when no broadcast provides the headset level of a single-battery
/// model, Windows' own reading (<see cref="ConnectedDevice.BatteryPercent"/>) is used; buds stay unknown because that
/// single value cannot be attributed to the left or right bud.
/// </para>
/// <para>
/// <see cref="DeviceState.ContainerId"/> is the connected device's <see cref="ConnectedDevice.ContainerId"/> normalized to a
/// lowercase GUID without braces (null while disconnected), so automations can match the device's audio endpoints.
/// </para>
/// <para>
/// AAP session (connect + setup packets), serialized so two connects never overlap. Started when a device connects,
/// when the transport reconnects on its own, and when the transport becomes available (re-read every
/// <see cref="RefreshInterval"/>) while a device is connected and no session is active or starting. A failed connect
/// or setup, or a channel that closes while the device stays connected, is retried after <see cref="RetryDelay"/>
/// (2 s, 4 s, 8 s … capped at 60 s) on the injected <see cref="TimeProvider"/>; the backoff restarts after a successful
/// setup, a disconnect or a device change, and Dispose cancels a pending retry. While the transport is unavailable
/// nothing is retried: its return starts a session right away.
/// </para>
/// <para>
/// Noise control availability, <see cref="DeviceState.NoiseControlUnavailableReason"/> and
/// <see cref="DeviceState.NoiseControlUnavailableKind"/> are always decided together, by the first matching rule of
/// <see cref="GetNoiseControlAvailability_NoLock"/>: DriverNotInstalled &gt; ServiceNotFound &gt; NotSupportedByModel &gt;
/// NotConnected &gt; Connecting &gt; Other. The kind is None exactly when noise control is available.
/// </para>
/// </remarks>
public sealed class DeviceManager : IDeviceManager
{
    /// <summary>BLE broadcasts older than this are ignored and dropped.</summary>
    internal static readonly TimeSpan BleExpiry = TimeSpan.FromSeconds(30);

    /// <summary>How often stale BLE data and transport availability are re-evaluated.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>Minimum interval between publications that only refresh <see cref="DeviceState.LastAdvertisement"/>.</summary>
    internal static readonly TimeSpan LastSeenResolution = TimeSpan.FromSeconds(10);

    /// <summary>Delay before the first retry of a failed AAP connect or a dropped channel; doubles per failure.</summary>
    internal static readonly TimeSpan RetryInitialDelay = TimeSpan.FromSeconds(2);

    /// <summary>Upper bound of the retry backoff.</summary>
    internal static readonly TimeSpan RetryMaxDelay = TimeSpan.FromSeconds(60);

    internal const string DefaultTransportUnavailableReason = "Noise control is not available on this PC.";
    internal const string ConnectingReason = "Connecting to AirPods noise control…";
    internal const string RetryPendingReason = "Still connecting to AirPods noise control…";
    internal const string NotConnectedReason = "Noise control is not connected.";

    private readonly IConnectionMonitor _connection;
    private readonly IAdvertisementSource _advertisements;
    private readonly IAapTransport _aap;
    private readonly IMicrophoneUsageMonitor _microphoneMonitor;
    private readonly ISettingsService _settings;
    private readonly TimeProvider _time;
    private readonly TaskScheduler _background;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _aapSession = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    // ── Guarded by _gate ─────────────────────────────────────────────────────
    private readonly Queue<DeviceState> _pendingEvents = new();
    private readonly Dictionary<ulong, BleEntry> _broadcasts = new();
    private DeviceState _state;
    private bool _dispatching;
    private bool _started;
    private bool _disposed;
    private ITimer? _timer;

    private int _rssiThreshold;
    private NoiseControlMode? _defaultNoiseControl;
    private bool _transportAvailable;
    private string? _transportUnavailableReason;
    private AapUnavailableKind _transportUnavailableKind;
    private MicrophoneUsage _microphone = MicrophoneUsage.Idle;

    private ConnectedDevice? _device;
    private int _generation;
    private AirPodsModel _identifiedModel;
    private AapLink _aapLink;
    private ITimer? _retryTimer;   // armed while _aapLink == RetryPending
    private int _retryId;          // identifies the armed retry; bumped whenever it is cancelled
    private int _retryFailures;    // consecutive failed attempts for the current device
    private int _channelEpoch;     // bumped on every ConnectionChanged(false)
    private bool _noiseControlSent; // a listening mode was sent successfully to the current device
    private IReadOnlyList<AapBatteryComponent>? _aapBattery;
    private AapEarDetectionNotification? _aapEar;
    private NoiseControlMode? _aapNoiseControl;
    // ─────────────────────────────────────────────────────────────────────────

    public DeviceManager(
        IConnectionMonitor connectionMonitor,
        IAdvertisementSource advertisementSource,
        IAapTransport aapTransport,
        IMicrophoneUsageMonitor microphoneMonitor,
        ISettingsService settings)
        : this(connectionMonitor, advertisementSource, aapTransport, microphoneMonitor, settings, TimeProvider.System)
    {
    }

    /// <param name="backgroundScheduler">
    /// Runs work that must leave a source's callback thread; null means <see cref="TaskScheduler.Default"/> (the thread
    /// pool). Tests pass a scheduler they drain explicitly.
    /// </param>
    internal DeviceManager(
        IConnectionMonitor connectionMonitor,
        IAdvertisementSource advertisementSource,
        IAapTransport aapTransport,
        IMicrophoneUsageMonitor microphoneMonitor,
        ISettingsService settings,
        TimeProvider timeProvider,
        TaskScheduler? backgroundScheduler = null)
    {
        ArgumentNullException.ThrowIfNull(connectionMonitor);
        ArgumentNullException.ThrowIfNull(advertisementSource);
        ArgumentNullException.ThrowIfNull(aapTransport);
        ArgumentNullException.ThrowIfNull(microphoneMonitor);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _connection = connectionMonitor;
        _advertisements = advertisementSource;
        _aap = aapTransport;
        _microphoneMonitor = microphoneMonitor;
        _settings = settings;
        _time = timeProvider;
        _background = backgroundScheduler ?? TaskScheduler.Default;

        ApplySettings_NoLock(settings.Current);
        ApplyTransport_NoLock(ReadTransport());
        _state = ComputeState_NoLock(_time.GetUtcNow());
    }

    public DeviceState State
    {
        get { lock (_gate) return _state; }
    }

    public event EventHandler<DeviceState>? StateChanged;

    public Task StartAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return Task.CompletedTask;
            _started = true;
        }

        _settings.Changed += OnSettingsChanged;
        _connection.ConnectedDeviceChanged += OnConnectedDeviceChanged;
        _advertisements.AdvertisementReceived += OnAdvertisementReceived;
        _microphoneMonitor.UsageChanged += OnMicrophoneUsageChanged;
        _aap.PacketReceived += OnAapPacketReceived;
        _aap.ConnectionChanged += OnAapConnectionChanged;

        TryRun(_connection.Start, "start the connection monitor");
        TryRun(_advertisements.Start, "start the advertisement watcher");
        TryRun(_microphoneMonitor.Start, "start the microphone monitor");

        // Settings or mic usage may have changed between construction and subscription.
        OnSettingsChanged(this, _settings.Current);
        OnMicrophoneUsageChanged(this, TryGet(() => _microphoneMonitor.Current, MicrophoneUsage.Idle, "read microphone usage"));

        var timer = _time.CreateTimer(_ => OnRefreshTimer(), null, RefreshInterval, RefreshInterval);
        lock (_gate)
        {
            if (_disposed)
                timer.Dispose();
            else
                _timer = timer;
        }

        HandleConnectedDevice(TryGet<ConnectedDevice?>(() => _connection.Current, null, "read the connected device"));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends the listening mode over the established AAP session. Returns false, leaving
    /// <see cref="DeviceState.NoiseControl"/> unchanged, when no session is ready (no device or transport, connecting,
    /// retry pending), the model does not support <paramref name="mode"/>, or the transport's send throws.
    /// </summary>
    public async Task<bool> SetNoiseControlAsync(NoiseControlMode mode, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(mode))
            return false;

        int generation;
        lock (_gate)
        {
            if (!CanSetNoiseControl_NoLock(mode))
                return false;
            generation = _generation;
        }

        await _aapSession.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (generation != _generation || !CanSetNoiseControl_NoLock(mode))
                    return false;
            }
            return await SendNoiseControlAsync(mode, generation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to set noise control to {mode}", ex);
            return false;
        }
        finally
        {
            _aapSession.Release();
        }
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
            _pendingEvents.Clear();
            timer = _timer;
            _timer = null;
            started = _started;
            ResetRetry_NoLock();
        }

        timer?.Dispose();
        try
        {
            _lifetime.Cancel();
        }
        catch (AggregateException ex)
        {
            Log.Warn($"Cancellation callback failed: {ex.Message}");
        }

        if (!started)
            return;

        _settings.Changed -= OnSettingsChanged;
        _connection.ConnectedDeviceChanged -= OnConnectedDeviceChanged;
        _advertisements.AdvertisementReceived -= OnAdvertisementReceived;
        _microphoneMonitor.UsageChanged -= OnMicrophoneUsageChanged;
        _aap.PacketReceived -= OnAapPacketReceived;
        _aap.ConnectionChanged -= OnAapConnectionChanged;

        TryRun(_advertisements.Stop, "stop the advertisement watcher");
        TryRun(_microphoneMonitor.Stop, "stop the microphone monitor");
        _ = DisconnectAapAsync();
    }

    // ── Source event handlers ────────────────────────────────────────────────

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            ApplySettings_NoLock(settings);
            Recompute_NoLock();
        }
        DispatchPending();
    }

    private void OnConnectedDeviceChanged(object? sender, ConnectedDevice? device) => HandleConnectedDevice(device);

    private void HandleConnectedDevice(ConnectedDevice? device)
    {
        var transport = ReadTransport();
        ConnectedDevice? previous;
        ConnectedDevice? lateSession = null;
        int generation;
        bool deviceChanged;
        lock (_gate)
        {
            if (_disposed)
                return;

            previous = _device;
            deviceChanged = !IsSameDevice(previous, device);
            _device = device; // Same device: only the name may have changed.
            if (deviceChanged)
            {
                generation = ++_generation;
                _identifiedModel = AirPodsModel.Unknown;
                ResetAapData_NoLock();
                ResetRetry_NoLock();
                _noiseControlSent = false;
                ApplyTransport_NoLock(transport);
                _aapLink = device is not null && _transportAvailable ? AapLink.Connecting : AapLink.None;
            }
            else
            {
                generation = _generation;
                lateSession = UpdateTransport_NoLock(transport);
            }
            Recompute_NoLock();
        }
        DispatchPending();

        if (deviceChanged)
        {
            Log.Info(device is null ? "AirPods disconnected" : $"AirPods connected: {device.Name}");
            _ = RunAapSessionAsync(device, previous, generation);
        }
        else if (lateSession is not null)
        {
            StartLateSession(lateSession, generation);
        }
    }

    private void OnAdvertisementReceived(object? sender, AppleAdvertisement advertisement)
    {
        if (advertisement?.ManufacturerData is null
            || !ProximityPairingParser.TryParse(advertisement.ManufacturerData, out var message))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;
            _broadcasts[advertisement.Address] = new BleEntry(message, advertisement.Rssi, _time.GetUtcNow());
            Recompute_NoLock();
        }
        DispatchPending();
    }

    private void OnMicrophoneUsageChanged(object? sender, MicrophoneUsage usage)
    {
        usage ??= MicrophoneUsage.Idle;
        lock (_gate)
        {
            if (_disposed || IsSameUsage(_microphone, usage))
                return;
            _microphone = usage;
            Recompute_NoLock();
        }
        DispatchPending();
    }

    private void OnAapPacketReceived(object? sender, byte[] packet)
    {
        if (packet is null || !AapParser.TryParse(packet, out var notification))
            return;

        if (notification is AapMetadataNotification metadata)
        {
            Log.Info($"AAP metadata: {string.Join(" | ", metadata.Strings)}");
            return;
        }

        lock (_gate)
        {
            if (_disposed || _device is null)
                return;

            switch (notification)
            {
                case AapBatteryNotification battery:
                    _aapBattery = battery.Components;
                    break;
                case AapEarDetectionNotification ear:
                    _aapEar = ear;
                    break;
                case AapNoiseControlNotification noiseControl:
                    _aapNoiseControl = noiseControl.Mode;
                    break;
                default:
                    return;
            }
            Recompute_NoLock();
        }
        DispatchPending();
    }

    private void OnAapConnectionChanged(object? sender, bool connected)
    {
        var transport = ReadTransport();
        ConnectedDevice? device = null;
        string? dropped = null;
        TimeSpan? retryDelay = null;
        int generation;
        lock (_gate)
        {
            if (_disposed)
                return;

            ApplyTransport_NoLock(transport);
            if (!connected)
            {
                // A session that is still setting up compares the epoch before it reports Ready.
                _channelEpoch++;
                ResetAapData_NoLock();
                if (_aapLink == AapLink.Ready)
                {
                    // The channel of an established session closed while the device stays connected. Our own
                    // DisconnectAsync on a device change never gets here: the link already belongs to the new device.
                    dropped = _device?.Name;
                    retryDelay = ScheduleRetry_NoLock();
                }
            }
            else if (_device is not null && _aapLink is AapLink.None or AapLink.RetryPending)
            {
                // The transport (re)connected on its own: run the setup sequence again.
                CancelRetry_NoLock();
                _aapLink = AapLink.Connecting;
                device = _device;
            }
            generation = _generation;
            Recompute_NoLock();
        }
        DispatchPending();

        if (dropped is not null)
            Log.Warn($"AAP channel to {dropped} closed{DescribeRetry(retryDelay)}");

        // Off the transport's callback thread: the session calls back into the transport. Task.Run on _background.
        if (device is not null)
        {
            _ = Task.Factory.StartNew(
                () => RunAapSessionAsync(device, previous: null, generation),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                _background).Unwrap();
        }
    }

    private void OnRefreshTimer()
    {
        try
        {
            var transport = ReadTransport();
            ConnectedDevice? lateSession;
            int generation;
            lock (_gate)
            {
                if (_disposed)
                    return;
                lateSession = UpdateTransport_NoLock(transport);
                generation = _generation;
                Recompute_NoLock();
            }
            DispatchPending();

            if (lateSession is not null)
                StartLateSession(lateSession, generation);
        }
        catch (Exception ex)
        {
            Log.Error("Device state refresh failed", ex);
        }
    }

    // ── AAP session ──────────────────────────────────────────────────────────

    /// <summary>
    /// Serialized by <see cref="_aapSession"/>, so two connects never overlap: closes the channel of
    /// <paramref name="previous"/>, then connects to <paramref name="device"/> (unless the transport is already
    /// connected), sends the setup packets and applies <see cref="AppSettings.DefaultNoiseControlOnConnect"/>.
    /// A failed connect or setup arms the next retry (<see cref="ScheduleRetry_NoLock"/>).
    /// </summary>
    private async Task RunAapSessionAsync(ConnectedDevice? device, ConnectedDevice? previous, int generation)
    {
        var ct = _lifetime.Token;
        var entered = false;
        try
        {
            await _aapSession.WaitAsync(ct).ConfigureAwait(false);
            entered = true;

            if (previous is not null && _aap.IsConnected)
                await _aap.DisconnectAsync().ConfigureAwait(false);

            if (device is null || !TryClaimSession(generation, ReadTransport(), out var epoch))
                return;

            if (!_aap.IsConnected && !await _aap.ConnectAsync(device.BluetoothAddress, ct).ConfigureAwait(false))
            {
                FailAttempt(generation, $"AAP connection to {device.Name} failed");
                return;
            }

            foreach (var packet in AapPackets.SetupSequence())
                await _aap.SendAsync(packet, ct).ConfigureAwait(false);

            NoiseControlMode? defaultMode = null;
            TimeSpan? retryDelay = null;
            bool lost;
            lock (_gate)
            {
                if (_disposed || generation != _generation)
                    return;

                // The channel closed while the setup packets were in flight: the transport may still have accepted them.
                lost = epoch != _channelEpoch;
                if (lost)
                {
                    retryDelay = ScheduleRetry_NoLock();
                }
                else
                {
                    _aapLink = AapLink.Ready;
                    _retryFailures = 0;
                    // Once per device connection: a session re-established after a dropped channel keeps the mode
                    // that was set in the meantime.
                    if (!_noiseControlSent && _defaultNoiseControl is { } mode && IsModeSupported(CurrentModel_NoLock(), mode))
                        defaultMode = mode;
                }
                Recompute_NoLock();
            }
            DispatchPending();

            if (lost)
            {
                Log.Warn($"AAP channel to {device.Name} closed during setup{DescribeRetry(retryDelay)}");
                return;
            }
            Log.Info($"AAP ready for {device.Name}");

            if (defaultMode is { } initialMode)
                await ApplyDefaultNoiseControlAsync(initialMode, generation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disposed while connecting.
        }
        catch (Exception ex)
        {
            FailAttempt(generation, "AAP session setup failed", ex);
        }
        finally
        {
            if (entered)
                _aapSession.Release();
        }
    }

    /// <summary>
    /// Sends <see cref="AppSettings.DefaultNoiseControlOnConnect"/> right after a successful setup. A failure is logged
    /// and leaves the session up (the channel itself reports a close); the next session of this connection tries again.
    /// The caller holds <see cref="_aapSession"/>.
    /// </summary>
    private async Task ApplyDefaultNoiseControlAsync(NoiseControlMode mode, int generation, CancellationToken ct)
    {
        try
        {
            if (await SendNoiseControlAsync(mode, generation, ct).ConfigureAwait(false))
                Log.Info($"Default noise control applied: {mode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to apply the default noise control ({mode}): {ex.Message}");
        }
    }

    /// <summary>
    /// Sends the listening mode packet. The caller holds <see cref="_aapSession"/>. The state changes only after
    /// <see cref="IAapTransport.SendAsync"/> succeeded, so a send that throws leaves the previous mode in place.
    /// </summary>
    private async Task<bool> SendNoiseControlAsync(NoiseControlMode mode, int generation, CancellationToken ct)
    {
        await _aap.SendAsync(AapPackets.SetNoiseControl(mode), ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed || generation != _generation)
                return false;
            // The device echoes the command as a notification, which confirms or corrects this value.
            _aapNoiseControl = mode;
            _noiseControlSent = true;
            Recompute_NoLock();
        }
        DispatchPending();
        return true;
    }

    private async Task DisconnectAapAsync()
    {
        try
        {
            if (_aap.IsConnected)
                await _aap.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"AAP disconnect failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts a session for the connected device after the transport became available while no session was active or
    /// starting (<see cref="UpdateTransport_NoLock"/> already set the link to <see cref="AapLink.Connecting"/>).
    /// </summary>
    private void StartLateSession(ConnectedDevice device, int generation)
    {
        Log.Info($"AAP transport available: starting a session for {device.Name}");
        _ = RunAapSessionAsync(device, previous: null, generation);
    }

    /// <summary>
    /// Called by a session that holds <see cref="_aapSession"/>, right before it connects. Applies a fresh transport
    /// reading and marks the link <see cref="AapLink.Connecting"/>, which makes a <c>ConnectionChanged(true)</c> raised by
    /// <see cref="IAapTransport.ConnectAsync"/> a no-op. Returns false when the device changed, the transport is
    /// unavailable, or an earlier session already set this device up or armed a retry for it.
    /// </summary>
    /// <param name="epoch">The channel epoch the session compares before it reports <see cref="AapLink.Ready"/>.</param>
    private bool TryClaimSession(int generation, TransportInfo transport, out int epoch)
    {
        bool claimed;
        lock (_gate)
        {
            epoch = _channelEpoch;
            if (_disposed || generation != _generation)
                return false;

            ApplyTransport_NoLock(transport);
            if (!_transportAvailable)
            {
                if (_aapLink is AapLink.Connecting or AapLink.RetryPending)
                {
                    CancelRetry_NoLock();
                    _aapLink = AapLink.None; // The next refresh that sees the transport available starts a session.
                }
                claimed = false;
            }
            else if (_aapLink is AapLink.Ready or AapLink.RetryPending)
            {
                claimed = false;
            }
            else
            {
                _aapLink = AapLink.Connecting;
                claimed = true;
            }
            Recompute_NoLock();
        }
        DispatchPending();
        return claimed;
    }

    /// <summary>A connect or setup attempt for <paramref name="generation"/> failed: arm the next retry.</summary>
    private void FailAttempt(int generation, string what, Exception? error = null)
    {
        TimeSpan? retryDelay = null;
        var current = false;
        lock (_gate)
        {
            if (!_disposed && generation == _generation)
            {
                current = true;
                retryDelay = ScheduleRetry_NoLock();
                Recompute_NoLock();
            }
        }
        DispatchPending();

        var message = current ? what + DescribeRetry(retryDelay) : what;
        if (error is null)
            Log.Warn(message);
        else
            Log.Error(message, error);
    }

    /// <summary>
    /// After a failed attempt or a dropped channel of the current device: marks the link
    /// <see cref="AapLink.RetryPending"/> and arms a one-shot timer with the next backoff delay (<see cref="RetryDelay"/>),
    /// which is returned. Without a device or an available transport no retry is armed and the link becomes
    /// <see cref="AapLink.None"/>; the refresh that sees the transport available again starts a session.
    /// </summary>
    private TimeSpan? ScheduleRetry_NoLock()
    {
        CancelRetry_NoLock();
        if (_disposed || _device is null || !_transportAvailable)
        {
            _aapLink = AapLink.None;
            return null;
        }

        _retryFailures++;
        var delay = RetryDelay(_retryFailures);
        var id = _retryId;
        _aapLink = AapLink.RetryPending;
        _retryTimer = _time.CreateTimer(_ => OnRetryTimer(id), null, delay, Timeout.InfiniteTimeSpan);
        return delay;
    }

    /// <summary>Disarms the pending retry, if any; a callback that already started sees a stale id and does nothing.</summary>
    private void CancelRetry_NoLock()
    {
        _retryId++;
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    /// <summary>Disarms the pending retry and restarts the backoff (device change, disconnect, dispose).</summary>
    private void ResetRetry_NoLock()
    {
        CancelRetry_NoLock();
        _retryFailures = 0;
    }

    private void OnRetryTimer(int id)
    {
        try
        {
            var transport = ReadTransport();
            ConnectedDevice? device = null;
            int generation;
            lock (_gate)
            {
                // A current id implies _aapLink == RetryPending: every transition away from it cancels the retry.
                if (_disposed || id != _retryId)
                    return;

                CancelRetry_NoLock();
                ApplyTransport_NoLock(transport);
                if (_device is not null && _transportAvailable)
                {
                    _aapLink = AapLink.Connecting;
                    device = _device;
                }
                else
                {
                    _aapLink = AapLink.None;
                }
                generation = _generation;
                Recompute_NoLock();
            }
            DispatchPending();

            if (device is not null)
            {
                Log.Info($"AAP: retrying the connection to {device.Name}");
                _ = RunAapSessionAsync(device, previous: null, generation);
            }
        }
        catch (Exception ex)
        {
            Log.Error("AAP retry failed", ex);
        }
    }

    /// <summary>Delay before retry number <paramref name="failures"/> (1-based): 2 s, 4 s, 8 s … capped at 60 s.</summary>
    internal static TimeSpan RetryDelay(int failures)
    {
        var delay = RetryInitialDelay;
        for (var i = 1; i < failures && delay < RetryMaxDelay; i++)
            delay += delay;
        return delay < RetryMaxDelay ? delay : RetryMaxDelay;
    }

    private static string DescribeRetry(TimeSpan? delay) =>
        delay is { } d ? $"; retrying in {d.TotalSeconds:0} s" : string.Empty;

    // ── State computation (all *_NoLock methods require _gate) ───────────────

    private bool CanSetNoiseControl_NoLock(NoiseControlMode mode) =>
        !_disposed && _device is not null && _aapLink == AapLink.Ready && IsModeSupported(CurrentModel_NoLock(), mode);

    private AirPodsModel CurrentModel_NoLock()
    {
        var hint = ModelHint(_device);
        if (hint != AirPodsModel.Unknown)
            return hint;
        return _identifiedModel != AirPodsModel.Unknown ? _identifiedModel : ModelFromName(_device?.Name);
    }

    private void ApplySettings_NoLock(AppSettings settings)
    {
        _rssiThreshold = settings.RssiThreshold;
        _defaultNoiseControl = settings.DefaultNoiseControlOnConnect;
    }

    private void ApplyTransport_NoLock(TransportInfo transport)
    {
        _transportAvailable = transport.Available;
        _transportUnavailableReason = transport.UnavailableReason;
        _transportUnavailableKind = transport.UnavailableKind;
    }

    /// <summary>
    /// Applies a fresh transport reading for the current device. When the transport is available, a device is connected
    /// and no session is active or starting (the driver appeared while the AirPods were already connected), marks the
    /// link <see cref="AapLink.Connecting"/> and returns the device: the caller starts the session outside the lock.
    /// </summary>
    private ConnectedDevice? UpdateTransport_NoLock(TransportInfo transport)
    {
        ApplyTransport_NoLock(transport);
        if (!_transportAvailable)
        {
            if (_aapLink == AapLink.RetryPending)
            {
                // Retrying is pointless without the driver; its return starts a fresh session (see below).
                CancelRetry_NoLock();
                _aapLink = AapLink.None;
            }
            return null;
        }

        if (_device is null || _aapLink != AapLink.None)
            return null;

        _aapLink = AapLink.Connecting;
        return _device;
    }

    private void ResetAapData_NoLock()
    {
        _aapBattery = null;
        _aapEar = null;
        _aapNoiseControl = null;
    }

    private void Recompute_NoLock()
    {
        var next = ComputeState_NoLock(_time.GetUtcNow());
        if (IsEquivalent(_state, next))
            return;
        _state = next;
        _pendingEvents.Enqueue(next);
    }

    private DeviceState ComputeState_NoLock(DateTimeOffset now)
    {
        PruneBroadcasts_NoLock(now);

        if (_device is null)
        {
            var disconnected = GetNoiseControlAvailability_NoLock(AirPodsModel.Unknown, capabilities: null);
            return new DeviceState
            {
                Microphone = _microphone,
                NoiseControlUnavailableReason = disconnected.Reason,
                NoiseControlUnavailableKind = disconnected.Kind,
            };
        }

        var broadcast = SelectBroadcast_NoLock(now);
        if (broadcast is not null && broadcast.Message.Model != AirPodsModel.Unknown)
            _identifiedModel = broadcast.Message.Model; // Kept for this connection after the broadcast expires.

        var model = CurrentModel_NoLock();
        var capabilities = AirPodsModelInfo.GetCapabilities(model);

        var battery = broadcast?.Message.Battery ?? BatteryStatus.Unknown;
        if (capabilities.HasSingleBattery && !battery.Headset.IsKnown && WindowsBatteryPercent(_device) is { } windowsPercent)
            battery = battery with { Headset = new BatteryLevel(windowsPercent, false) };
        if (_aapBattery is { } components)
            battery = MergeAapBattery(battery, components, capabilities.HasSingleBattery);

        var wear = broadcast?.Message.Wear ?? WearState.Unknown;
        if (_aapEar is { } ear && MapEarDetection(ear, capabilities.HasSingleBattery) is var aapWear && aapWear != WearState.Unknown)
            wear = aapWear;

        var noiseControl = GetNoiseControlAvailability_NoLock(model, capabilities);

        return new DeviceState
        {
            IsConnected = true,
            Name = _device.Name,
            Model = model,
            Battery = battery,
            Wear = wear,
            NoiseControl = _aapNoiseControl,
            NoiseControlAvailable = noiseControl.Available,
            NoiseControlUnavailableReason = noiseControl.Reason,
            NoiseControlUnavailableKind = noiseControl.Kind,
            Microphone = _microphone,
            LastAdvertisement = broadcast?.SeenAt,
            ContainerId = ContainerIds.Normalize(_device.ContainerId),
        };
    }

    /// <summary>
    /// Whether noise control can be used and, if not, the reason text and its kind, decided together so they never
    /// disagree. The first matching rule wins:
    /// <list type="number">
    /// <item>Transport unavailable with kind DriverNotInstalled or ServiceNotFound: that kind with the transport's text,
    /// also while no device is connected (the UI offers setup before the AirPods connect).</item>
    /// <item>The connected model is known and has no noise control: NotSupportedByModel.</item>
    /// <item>No device connected: NotConnected. The text stays the transport's while it is unavailable, null otherwise.</item>
    /// <item>Session starting or retry pending: Connecting.</item>
    /// <item>Transport unavailable for any other reason (including an undefined or None kind): Other with its text.
    /// Without a transport there is no session either, but the transport is the cause.</item>
    /// <item>No session: NotConnected.</item>
    /// <item>Session ready: available, kind None.</item>
    /// </list>
    /// </summary>
    /// <param name="capabilities">Capabilities of <paramref name="model"/>; null while no device is connected.</param>
    private NoiseControlAvailability GetNoiseControlAvailability_NoLock(AirPodsModel model, ModelCapabilities? capabilities)
    {
        if (!_transportAvailable)
        {
            var transportKind = TransportKind_NoLock();
            if (transportKind != NoiseControlUnavailableKind.Other) // DriverNotInstalled or ServiceNotFound
                return NoiseControlAvailability.Unavailable(transportKind, TransportReason_NoLock());
        }

        if (capabilities is not null && model != AirPodsModel.Unknown
            && !capabilities.SupportsNoiseCancellation && !capabilities.SupportsTransparency)
        {
            return NoiseControlAvailability.Unavailable(
                NoiseControlUnavailableKind.NotSupportedByModel, $"{capabilities.DisplayName} does not support noise control.");
        }

        if (_device is null)
        {
            return NoiseControlAvailability.Unavailable(
                NoiseControlUnavailableKind.NotConnected, _transportAvailable ? null : TransportReason_NoLock());
        }

        if (_aapLink == AapLink.Connecting)
            return NoiseControlAvailability.Unavailable(NoiseControlUnavailableKind.Connecting, ConnectingReason);
        if (_aapLink == AapLink.RetryPending)
            return NoiseControlAvailability.Unavailable(NoiseControlUnavailableKind.Connecting, RetryPendingReason);

        if (!_transportAvailable)
            return NoiseControlAvailability.Unavailable(NoiseControlUnavailableKind.Other, TransportReason_NoLock());

        return _aapLink == AapLink.Ready
            ? NoiseControlAvailability.Ready
            : NoiseControlAvailability.Unavailable(NoiseControlUnavailableKind.NotConnected, NotConnectedReason);
    }

    private string TransportReason_NoLock() =>
        string.IsNullOrWhiteSpace(_transportUnavailableReason) ? DefaultTransportUnavailableReason : _transportUnavailableReason;

    /// <summary>The unavailable transport's kind; None (a transport that contradicts itself) and undefined values are Other.</summary>
    private NoiseControlUnavailableKind TransportKind_NoLock() => _transportUnavailableKind switch
    {
        AapUnavailableKind.DriverNotInstalled => NoiseControlUnavailableKind.DriverNotInstalled,
        AapUnavailableKind.ServiceNotFound => NoiseControlUnavailableKind.ServiceNotFound,
        _ => NoiseControlUnavailableKind.Other,
    };

    private BleEntry? SelectBroadcast_NoLock(DateTimeOffset now)
    {
        // The PnP model hint is exact, so it filters by model; the name only reveals the family.
        var hint = ModelHint(_device);
        var family = hint == AirPodsModel.Unknown ? FamilyFromName(_device?.Name) : ModelFamily.Unknown;
        BleEntry? best = null;
        foreach (var entry in _broadcasts.Values)
        {
            if (now - entry.SeenAt > BleExpiry || entry.Rssi < _rssiThreshold)
                continue;
            if (hint != AirPodsModel.Unknown && entry.Message.Model != hint)
                continue;
            if (family != ModelFamily.Unknown && FamilyOf(entry.Message.Model) != family)
                continue;
            if (best is null || entry.Rssi > best.Rssi)
                best = entry;
        }
        return best;
    }

    private void PruneBroadcasts_NoLock(DateTimeOffset now)
    {
        List<ulong>? expired = null;
        foreach (var (address, entry) in _broadcasts)
        {
            if (now - entry.SeenAt > BleExpiry)
                (expired ??= new List<ulong>()).Add(address);
        }
        if (expired is null)
            return;
        foreach (var address in expired)
            _broadcasts.Remove(address);
    }

    // ── Event dispatch ───────────────────────────────────────────────────────

    /// <summary>
    /// Raises queued snapshots in order, outside the lock. If another thread (or an outer frame of this thread, when a
    /// handler causes a change) is already dispatching, it picks up the queued snapshots.
    /// </summary>
    private void DispatchPending()
    {
        lock (_gate)
        {
            if (_dispatching)
                return;
            _dispatching = true;
        }

        while (true)
        {
            DeviceState next;
            lock (_gate)
            {
                if (_disposed || _pendingEvents.Count == 0)
                {
                    _pendingEvents.Clear();
                    _dispatching = false;
                    return;
                }
                next = _pendingEvents.Dequeue();
            }

            try
            {
                StateChanged?.Invoke(this, next);
            }
            catch (Exception ex)
            {
                Log.Error("StateChanged handler failed", ex);
            }
        }
    }

    // ── Pure helpers ─────────────────────────────────────────────────────────

    private static bool IsEquivalent(DeviceState current, DeviceState next)
    {
        if (current == next)
            return true;
        if (current.LastAdvertisement is not { } currentSeen || next.LastAdvertisement is not { } nextSeen)
            return false;
        if ((nextSeen - currentSeen).Duration() >= LastSeenResolution)
            return false;
        return (current with { LastAdvertisement = nextSeen }) == next;
    }

    private static BatteryStatus MergeAapBattery(BatteryStatus battery, IReadOnlyList<AapBatteryComponent> components, bool singleBattery)
    {
        foreach (var component in components)
        {
            if (component.Status == AapChargingStatus.Disconnected || component.Percent is < 0 or > 100)
                continue;

            var level = new BatteryLevel(component.Percent, component.Status == AapChargingStatus.Charging);
            battery = component.Type switch
            {
                AapBatteryComponentType.Single => battery with { Headset = level },
                AapBatteryComponentType.Right when singleBattery => battery with { Headset = level },
                AapBatteryComponentType.Right => battery with { Right = level },
                AapBatteryComponentType.Left => battery with { Left = level },
                AapBatteryComponentType.Case => battery with { Case = level },
                _ => battery,
            };
        }
        return battery;
    }

    private static WearState MapEarDetection(AapEarDetectionNotification ear, bool singleBattery)
    {
        if (singleBattery)
        {
            return ear.Primary switch
            {
                AapEarState.InEar => WearState.Worn,
                AapEarState.OutOfEar => WearState.NotWorn,
                AapEarState.InCase => WearState.InCase,
                _ => WearState.Unknown,
            };
        }

        if (ear.Primary == AapEarState.InEar || ear.Secondary == AapEarState.InEar)
            return WearState.Worn;
        if (ear.Primary == AapEarState.InCase && ear.Secondary == AapEarState.InCase)
            return WearState.InCase;
        if (Enum.IsDefined(ear.Primary) && Enum.IsDefined(ear.Secondary))
            return WearState.NotWorn;
        return WearState.Unknown;
    }

    private static bool IsModeSupported(AirPodsModel model, NoiseControlMode mode)
    {
        if (model == AirPodsModel.Unknown)
            return true; // Not identified yet: let the device decide.

        var capabilities = AirPodsModelInfo.GetCapabilities(model);
        return mode switch
        {
            NoiseControlMode.Off => capabilities.SupportsNoiseCancellation || capabilities.SupportsTransparency,
            NoiseControlMode.NoiseCancellation => capabilities.SupportsNoiseCancellation,
            NoiseControlMode.Transparency => capabilities.SupportsTransparency,
            NoiseControlMode.Adaptive => capabilities.SupportsAdaptive,
            _ => false,
        };
    }

    private static bool IsSameDevice(ConnectedDevice? a, ConnectedDevice? b) =>
        a is null
            ? b is null
            : b is not null && a.DeviceId == b.DeviceId && a.BluetoothAddress == b.BluetoothAddress;

    private static bool IsSameUsage(MicrophoneUsage a, MicrophoneUsage b) =>
        ReferenceEquals(a, b)
        || (a.InUse == b.InUse
            && a.HeadsetMicrophoneInUse == b.HeadsetMicrophoneInUse
            && (a.Applications ?? Array.Empty<string>()).SequenceEqual(b.Applications ?? Array.Empty<string>()));

    private static AirPodsModel ModelHint(ConnectedDevice? device) =>
        device is not null && Enum.IsDefined(device.ModelHint) ? device.ModelHint : AirPodsModel.Unknown;

    private static int? WindowsBatteryPercent(ConnectedDevice? device) =>
        device?.BatteryPercent is int percent and >= 0 and <= 100 ? percent : null;

    /// <summary>Only "AirPods Max" is unambiguous enough to derive a model from the device name.</summary>
    private static AirPodsModel ModelFromName(string? name) =>
        FamilyFromName(name) == ModelFamily.Max ? AirPodsModel.AirPodsMax : AirPodsModel.Unknown;

    private static ModelFamily FamilyFromName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return ModelFamily.Unknown;
        if (name.Contains("AirPods Max", StringComparison.OrdinalIgnoreCase))
            return ModelFamily.Max;
        if (name.Contains("AirPods Pro", StringComparison.OrdinalIgnoreCase))
            return ModelFamily.Pro;
        return ModelFamily.Unknown; // A plain "AirPods" name may be a renamed device of any family.
    }

    private static ModelFamily FamilyOf(AirPodsModel model) => model switch
    {
        AirPodsModel.AirPodsMax or AirPodsModel.AirPodsMaxUsbC => ModelFamily.Max,
        AirPodsModel.AirPodsPro or AirPodsModel.AirPodsPro2 or AirPodsModel.AirPodsPro2UsbC or AirPodsModel.AirPodsPro3 => ModelFamily.Pro,
        AirPodsModel.Unknown => ModelFamily.Unknown,
        _ => ModelFamily.Regular,
    };

    /// <summary>Reads availability and, only while unavailable, the reason and its kind. A transport that throws is unavailable (Other).</summary>
    private TransportInfo ReadTransport()
    {
        try
        {
            return _aap.IsAvailable
                ? new TransportInfo(true, null, AapUnavailableKind.None)
                : new TransportInfo(false, _aap.UnavailableReason, _aap.UnavailableKind);
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to query the AAP transport: {ex.Message}");
            return new TransportInfo(false, null, AapUnavailableKind.Other);
        }
    }

    private static void TryRun(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to {what}", ex);
        }
    }

    private static T TryGet<T>(Func<T> getter, T fallback, string what)
    {
        try
        {
            return getter();
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to {what}", ex);
            return fallback;
        }
    }

    private sealed record BleEntry(ProximityPairingMessage Message, short Rssi, DateTimeOffset SeenAt);

    private readonly record struct TransportInfo(bool Available, string? UnavailableReason, AapUnavailableKind UnavailableKind);

    /// <summary>Result of <see cref="GetNoiseControlAvailability_NoLock"/>: Kind is None exactly when Available.</summary>
    private readonly record struct NoiseControlAvailability(bool Available, string? Reason, NoiseControlUnavailableKind Kind)
    {
        public static NoiseControlAvailability Ready => new(true, null, NoiseControlUnavailableKind.None);

        public static NoiseControlAvailability Unavailable(NoiseControlUnavailableKind kind, string? reason) =>
            new(false, reason, kind);
    }

    private enum AapLink
    {
        /// <summary>No session: no device, no transport, or nothing started yet.</summary>
        None,

        /// <summary>A session is connecting or sending the setup packets.</summary>
        Connecting,

        /// <summary>The channel is open and set up; noise control can be used.</summary>
        Ready,

        /// <summary>The last attempt failed or the channel dropped; <see cref="_retryTimer"/> starts the next one.</summary>
        RetryPending,
    }

    private enum ModelFamily
    {
        Unknown,
        Regular,
        Pro,
        Max,
    }
}
