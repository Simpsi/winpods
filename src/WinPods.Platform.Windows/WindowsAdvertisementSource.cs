using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Radios;
using Windows.Storage.Streams;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.Platform.Windows;

/// <summary>
/// Passive <see cref="BluetoothLEAdvertisementWatcher"/> that forwards Apple (company id 0x004C) manufacturer data.
/// Fails soft: when the adapter is missing, the radio is off or the watcher aborts, it logs and restarts with
/// exponential backoff (2 s … 60 s), and restarts immediately when the Bluetooth radio is switched back on.
/// </summary>
public sealed class WindowsAdvertisementSource : IAdvertisementSource
{
    private const ushort AppleCompanyId = 0x004C;

    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ErrorLogInterval = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private WatcherSession? _session;
    private Timer? _restartTimer;
    private int _restartGeneration;
    private TimeSpan _backoff = InitialBackoff;
    private Radio? _radio;
    private RadioState _lastRadioState = RadioState.Unknown;
    private bool _radioLookupStarted;
    private bool _running;
    private bool _disposed;
    private long _lastErrorLogTicks;

    public event EventHandler<AppleAdvertisement>? AdvertisementReceived;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _running) return;
            _running = true;
            _backoff = InitialBackoff;
            StartSessionLocked();

            if (!_radioLookupStarted)
            {
                _radioLookupStarted = true;
                _ = AttachRadioAsync();
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            CancelRestartLocked();
            CloseSessionLocked();
        }
        Log.Info("BLE advertisement watcher stopped");
    }

    public void Dispose()
    {
        Radio? radio;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            CancelRestartLocked();
            CloseSessionLocked();
            radio = _radio;
            _radio = null;
        }

        if (radio is not null)
        {
            try
            {
                radio.StateChanged -= OnRadioStateChanged;
            }
            catch (Exception ex)
            {
                Log.Warn($"BLE: could not unsubscribe from radio state changes: {ex.Describe()}");
            }
        }

        AdvertisementReceived = null;
    }

    // ── watcher lifecycle ───────────────────────────────────────────────────────

    private void StartSessionLocked()
    {
        CloseSessionLocked();
        try
        {
            var session = new WatcherSession(this);
            _session = session;
            session.Watcher.Start();
            Log.Info("BLE advertisement watcher started (passive scan)");
        }
        catch (Exception ex)
        {
            Log.Warn($"BLE advertisement watcher could not start: {ex.Describe()}");
            CloseSessionLocked();
            ScheduleRestartLocked();
        }
    }

    private void CloseSessionLocked()
    {
        var session = _session;
        _session = null;
        session?.Close();
    }

    private void ScheduleRestartLocked()
    {
        if (!_running || _disposed) return;
        CancelRestartLocked();

        var delay = _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBackoff.Ticks));
        var generation = _restartGeneration;
        _restartTimer = new Timer(_ => RestartFromTimer(generation), null, delay, Timeout.InfiniteTimeSpan);
        Log.Info($"BLE advertisement watcher restart scheduled in {delay.TotalSeconds:0} s");
    }

    private void CancelRestartLocked()
    {
        _restartGeneration++;
        _restartTimer?.Dispose();
        _restartTimer = null;
    }

    private void RestartFromTimer(int generation)
    {
        lock (_gate)
        {
            if (generation != _restartGeneration || !_running || _disposed) return;
            CancelRestartLocked();
            StartSessionLocked();
        }
    }

    // ── watcher events (thread pool) ────────────────────────────────────────────

    private void HandleReceived(WatcherSession session, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (!ReferenceEquals(Volatile.Read(ref _session), session)) return;

        if (!session.HasReceived)
        {
            // The radio demonstrably works again: reset the backoff for the next failure.
            session.HasReceived = true;
            lock (_gate) _backoff = InitialBackoff;
        }

        var handler = AdvertisementReceived;
        if (handler is null) return;

        try
        {
            foreach (var section in args.Advertisement.ManufacturerData)
            {
                if (section.CompanyId != AppleCompanyId) continue;

                var payload = ReadAll(section.Data);
                if (payload.Length == 0) continue;

                var advertisement = new AppleAdvertisement(
                    args.BluetoothAddress,
                    args.RawSignalStrengthInDBm,
                    payload,
                    args.Timestamp);

                try
                {
                    handler(this, advertisement);
                }
                catch (Exception ex)
                {
                    WarnThrottled($"BLE: AdvertisementReceived handler failed: {ex.Describe()}");
                }
            }
        }
        catch (Exception ex)
        {
            WarnThrottled($"BLE: could not read advertisement: {ex.Describe()}");
        }
    }

    private void HandleStopped(WatcherSession session, BluetoothError error)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(session, _session) || !_running || _disposed) return;
            Log.Warn($"BLE advertisement watcher stopped unexpectedly (error: {error})");
            CloseSessionLocked();
            ScheduleRestartLocked();
        }
    }

    // ── radio ───────────────────────────────────────────────────────────────────

    private async Task AttachRadioAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask().ConfigureAwait(false);
            if (adapter is null)
            {
                Log.Warn("BLE: no Bluetooth adapter found; advertisements unavailable (the watcher keeps retrying)");
                return;
            }

            if (!adapter.IsLowEnergySupported)
                Log.Warn("BLE: the default Bluetooth adapter does not support Bluetooth LE; battery/wear broadcasts unavailable");

            var radio = await adapter.GetRadioAsync().AsTask().ConfigureAwait(false);
            if (radio is null) return;

            RadioState state;
            lock (_gate)
            {
                if (_disposed) return;
                _radio = radio;
                state = radio.State;
                _lastRadioState = state;
                radio.StateChanged += OnRadioStateChanged;
            }
            Log.Info($"BLE: Bluetooth radio is {state}");
        }
        catch (Exception ex)
        {
            Log.Warn($"BLE: could not query the Bluetooth adapter/radio: {ex.Describe()}");
        }
    }

    private void OnRadioStateChanged(Radio sender, object args)
    {
        try
        {
            var state = sender.State;
            lock (_gate)
            {
                if (_disposed || state == _lastRadioState) return;
                var wasOn = _lastRadioState == RadioState.On;
                _lastRadioState = state;
                Log.Info($"BLE: Bluetooth radio is now {state}");

                if (state != RadioState.On || wasOn || !_running) return;

                // Radio came back: restart right away instead of waiting for the backoff timer.
                CancelRestartLocked();
                _backoff = InitialBackoff;
                StartSessionLocked();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"BLE: radio state handling failed: {ex.Describe()}");
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private static byte[] ReadAll(IBuffer? buffer)
    {
        if (buffer is null || buffer.Length == 0) return Array.Empty<byte>();
        var bytes = new byte[buffer.Length];
        using var reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private void WarnThrottled(string message)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastErrorLogTicks);
        if (now - last < ErrorLogInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastErrorLogTicks, now, last) != last) return;
        Log.Warn(message);
    }

    /// <summary>One watcher instance plus its event subscriptions; a fresh session is created for every (re)start.</summary>
    private sealed class WatcherSession
    {
        private readonly WindowsAdvertisementSource _owner;

        public WatcherSession(WindowsAdvertisementSource owner)
        {
            _owner = owner;
            Watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
            Watcher.Received += OnReceived;
            Watcher.Stopped += OnStopped;
        }

        public BluetoothLEAdvertisementWatcher Watcher { get; }

        public bool HasReceived { get; set; }

        public void Close()
        {
            try
            {
                Watcher.Received -= OnReceived;
                Watcher.Stopped -= OnStopped;
                if (Watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                    Watcher.Stop();
            }
            catch (Exception ex)
            {
                Log.Warn($"BLE: error while stopping the advertisement watcher: {ex.Describe()}");
            }
        }

        private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
            => _owner.HandleReceived(this, args);

        private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
            => _owner.HandleStopped(this, args.Error);
    }
}
