using System.Diagnostics;
using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using WinPods.Platform.Windows.Interop;

namespace WinPods.Platform.Windows;

/// <summary>
/// Detects microphone use once per second from two sources:
/// <list type="bullet">
/// <item>The CapabilityAccessManager consent store
/// (<c>HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone</c>): packaged
/// apps are subkeys named by package family name, desktop apps live under <c>NonPackaged</c> with the exe path
/// ('\' → '#') as key name. An app records right now when <c>LastUsedTimeStart</c> is set and
/// <c>LastUsedTimeStop</c> is 0. Desktop entries whose process no longer runs (crashed apps) are ignored.</item>
/// <item>Capture sessions (IAudioSessionManager2) on active Bluetooth capture endpoints — the AirPods hands-free
/// mic — for <see cref="MicrophoneUsage.HeadsetMicrophoneInUse"/>. Their processes name the apps when the consent
/// store reports none.</item>
/// </list>
/// <see cref="UsageChanged"/> fires on a thread-pool thread, only when the usage actually changes. Fails soft.
/// </summary>
public sealed class WindowsMicrophoneUsageMonitor : IMicrophoneUsageMonitor
{
    internal const string ConsentStorePath = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    internal const string NonPackagedKeyName = "NonPackaged";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    // Lock order: _pollGate may take _gate, never the other way round.
    private readonly object _gate = new();
    private readonly object _pollGate = new();
    private readonly AppNameResolver _names = new();
    private readonly LogThrottle _warnings = new(TimeSpan.FromMinutes(1));

    // Guarded by _gate.
    private Timer? _timer;
    private int _generation;
    private bool _running;
    private bool _disposed;

    // Guarded by _pollGate; COM objects are created and used on thread-pool (MTA) threads only.
    private readonly Dictionary<string, bool> _bluetoothCaptureById = new(StringComparer.OrdinalIgnoreCase);
    private IMMDeviceEnumerator? _enumerator;
    private bool _consentStoreMissingLogged;

    private MicrophoneUsage _current = MicrophoneUsage.Idle;

    public event EventHandler<MicrophoneUsage>? UsageChanged;

    public MicrophoneUsage Current => Volatile.Read(ref _current);

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _running) return;
            _running = true;
            var generation = ++_generation;
            _timer = new Timer(_ => Tick(generation), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        Log.Info($"Microphone usage monitor started (polling every {PollInterval.TotalSeconds:0} s)");
    }

    /// <summary>Stops polling and reports <see cref="MicrophoneUsage.Idle"/> (raising <see cref="UsageChanged"/> if that is a change).</summary>
    public void Stop()
    {
        if (!StopTimer()) return;

        lock (_pollGate)
        {
            ReleaseAudioObjects();
            Publish(MicrophoneUsage.Idle);
        }
        Log.Info("Microphone usage monitor stopped");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        StopTimer();
        lock (_pollGate) ReleaseAudioObjects();
        UsageChanged = null;
    }

    // ── polling ────────────────────────────────────────────────────────────────

    private bool StopTimer()
    {
        Timer? timer;
        lock (_gate)
        {
            if (!_running) return false;
            _running = false;
            _generation++;
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
        return true;
    }

    private bool IsCurrent(int generation)
    {
        lock (_gate) return _running && !_disposed && generation == _generation;
    }

    /// <summary>One-shot timer callback; re-arms itself so polls never overlap.</summary>
    private void Tick(int generation)
    {
        try
        {
            lock (_pollGate)
            {
                if (!IsCurrent(generation)) return;
                var usage = Poll();
                if (!IsCurrent(generation)) return;
                Publish(usage);
            }
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Microphone: usage poll failed: {ex.Describe()}");
        }
        finally
        {
            lock (_gate)
            {
                if (_running && !_disposed && generation == _generation)
                    _timer?.Change(PollInterval, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private MicrophoneUsage Poll()
    {
        var consentApps = ReadConsentStore();
        var sessionProcessIds = new List<int>();
        var headsetInUse = QueryHeadsetMicrophone(sessionProcessIds);

        if (consentApps.Count == 0 && !headsetInUse) return MicrophoneUsage.Idle;

        var applications = consentApps.Count > 0 ? consentApps : NamesForProcesses(sessionProcessIds);
        return new MicrophoneUsage(true, applications, headsetInUse);
    }

    private void Publish(MicrophoneUsage next)
    {
        var previous = Volatile.Read(ref _current);
        if (AreEqual(previous, next)) return;
        Volatile.Write(ref _current, next);

        if (next.InUse)
        {
            var apps = next.Applications.Count > 0 ? string.Join(", ", next.Applications) : "an unknown app";
            var headset = next.HeadsetMicrophoneInUse ? " (Bluetooth headset microphone active)" : string.Empty;
            Log.Info($"Microphone: in use by {apps}{headset}");
        }
        else
        {
            Log.Info("Microphone: no longer in use");
        }

        try
        {
            UsageChanged?.Invoke(this, next);
        }
        catch (Exception ex)
        {
            Log.Error("UsageChanged handler failed", ex);
        }
    }

    private static bool AreEqual(MicrophoneUsage a, MicrophoneUsage b) =>
        a.InUse == b.InUse
        && a.HeadsetMicrophoneInUse == b.HeadsetMicrophoneInUse
        && a.Applications.SequenceEqual(b.Applications, StringComparer.Ordinal);

    // ── consent store ──────────────────────────────────────────────────────────

    /// <summary>Friendly names of the apps recording right now, most recently started first.</summary>
    private IReadOnlyList<string> ReadConsentStore()
    {
        var active = new List<(string Name, long Started)>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(ConsentStorePath, writable: false);
            if (root is null)
            {
                if (!_consentStoreMissingLogged)
                {
                    _consentStoreMissingLogged = true;
                    Log.Info("Microphone: consent store not found; per-app usage unavailable");
                }
                return Array.Empty<string>();
            }

            foreach (var keyName in root.GetSubKeyNames())
            {
                if (keyName.Equals(NonPackagedKeyName, StringComparison.OrdinalIgnoreCase)) continue;
                if (TryGetActiveStart(root, keyName, out var started))
                    active.Add((_names.ForPackage(keyName), started));
            }

            using var nonPackaged = root.OpenSubKey(NonPackagedKeyName, writable: false);
            if (nonPackaged is not null)
            {
                foreach (var keyName in nonPackaged.GetSubKeyNames())
                {
                    if (!TryGetActiveStart(nonPackaged, keyName, out var started)) continue;
                    var path = keyName.Replace('#', '\\');
                    if (!IsProcessRunning(path)) continue; // Stale entry left behind by an app that crashed mid-recording.
                    active.Add((_names.ForExecutable(path), started));
                }
            }
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Microphone: could not read the consent store: {ex.Describe()}");
        }

        return active
            .OrderByDescending(entry => entry.Started)
            .Select(entry => entry.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>True when the app's entry says "started, not stopped" (LastUsedTimeStart &gt; 0, LastUsedTimeStop == 0).</summary>
    internal static bool TryGetActiveStart(RegistryKey parent, string keyName, out long started)
    {
        started = 0;
        try
        {
            using var key = parent.OpenSubKey(keyName, writable: false);
            if (key is null) return false;

            var start = ReadQword(key, "LastUsedTimeStart");
            var stop = ReadQword(key, "LastUsedTimeStop");
            if (start is not > 0 || stop is not 0) return false;

            started = start.GetValueOrDefault();
            return true;
        }
        catch (Exception)
        {
            return false; // Key vanished or is not readable; skip it.
        }
    }

    internal static long? ReadQword(RegistryKey key, string name) => key.GetValue(name) switch
    {
        long value => value,
        int value => value,
        _ => null,
    };

    internal static bool IsProcessRunning(string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(name)) return true; // Cannot tell; trust the consent store.

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(name);
        }
        catch (Exception)
        {
            return true;
        }

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    // ── capture sessions on the Bluetooth (hands-free) mic ─────────────────────

    private bool QueryHeadsetMicrophone(List<int> processIds)
    {
        try
        {
            _enumerator ??= CoreAudioDevices.CreateEnumerator();
            return HasActiveBluetoothCaptureSession(_enumerator, processIds);
        }
        catch (Exception ex)
        {
            _warnings.Warn($"Microphone: could not inspect capture sessions: {ex.Describe()}");
            ReleaseAudioObjects(); // Recreated on the next poll (e.g. after the audio service restarted).
            processIds.Clear();
            return false;
        }
    }

    private bool HasActiveBluetoothCaptureSession(IMMDeviceEnumerator enumerator, List<int> processIds)
    {
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator.EnumAudioEndpoints(EDataFlow.Capture, DeviceStates.Active, out collection);
            collection.GetCount(out var count);

            var active = false;
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    collection.Item(i, out device);
                    var id = CoreAudioDevices.GetId(device);
                    if (IsBluetoothCapture(device, id) && HasActiveSession(device, processIds)) active = true;
                }
                finally
                {
                    CoreAudioDevices.Release(device);
                }
            }
            return active;
        }
        finally
        {
            CoreAudioDevices.Release(collection);
        }
    }

    private bool IsBluetoothCapture(IMMDevice device, string id)
    {
        if (_bluetoothCaptureById.TryGetValue(id, out var cached)) return cached;

        var properties = CoreAudioDevices.ReadProperties(device);
        if (properties is null) return false; // Not cached: try again on the next poll.

        var isBluetooth = CoreAudioDevices.Classify(id, properties, AudioFlow.Capture).IsBluetooth;
        _bluetoothCaptureById[id] = isBluetooth;
        return isBluetooth;
    }

    internal static bool HasActiveSession(IMMDevice device, List<int> processIds)
    {
        object? managerObject = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            var iid = typeof(IAudioSessionManager2).GUID;
            var hr = device.Activate(ref iid, CoreAudioConstants.ClsCtxAll, IntPtr.Zero, out managerObject);
            if (hr < 0 || managerObject is not IAudioSessionManager2 manager) return false;

            manager.GetSessionEnumerator(out sessions);
            sessions.GetCount(out var count);

            var active = false;
            for (var i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    control.GetState(out var state);
                    if (state != AudioSessionState.Active) continue;

                    active = true;
                    // Cast = QueryInterface on the same RCW: released once via `control`.
                    if (control is IAudioSessionControl2 control2 && control2.GetProcessId(out var processId) == 0 && processId != 0)
                        processIds.Add((int)processId);
                }
                finally
                {
                    CoreAudioDevices.Release(control);
                }
            }
            return active;
        }
        finally
        {
            CoreAudioDevices.Release(sessions);
            CoreAudioDevices.Release(managerObject);
        }
    }

    private IReadOnlyList<string> NamesForProcesses(List<int> processIds)
    {
        var ownProcessId = Environment.ProcessId;
        var names = new List<string>();
        foreach (var processId in processIds.Distinct())
        {
            if (processId == ownProcessId) continue;
            var path = AppNameResolver.TryGetProcessPath(processId);
            if (path is not null) names.Add(_names.ForExecutable(path));
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Releases the cached enumerator (in the MTA). Call under _pollGate.</summary>
    private void ReleaseAudioObjects()
    {
        var enumerator = _enumerator;
        _enumerator = null;
        _bluetoothCaptureById.Clear();
        if (enumerator is null) return;

        try
        {
            ComApartment.Run(() => CoreAudioDevices.Release(enumerator));
        }
        catch (Exception ex)
        {
            Log.Warn($"Microphone: error while releasing Core Audio: {ex.Describe()}");
        }
    }
}
