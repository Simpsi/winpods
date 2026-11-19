using WinPods.Core.Abstractions;
using WinPods.Core.Models;

namespace WinPods.App.Demo;

public enum DemoScenario
{
    /// <summary>AirPods Max, 76 %, worn, Noise Cancellation, mic in use by Microsoft Teams.</summary>
    Connected,

    /// <summary>Same device, but noise control unavailable (no WinPods driver).</summary>
    NoDriver,

    /// <summary>Nothing connected.</summary>
    Disconnected,

    /// <summary>Connected at 12 % (below the default low-battery threshold), to exercise the low-battery alert.</summary>
    LowBattery,
}

/// <summary>
/// Fake <see cref="IDeviceManager"/> for screenshots and UI work without hardware. Start the app with
/// <c>--demo</c>, <c>--demo=nodriver</c>, <c>--demo=disconnected</c> or <c>--demo=lowbattery</c>. Raises noise-control changes on a
/// thread-pool thread, like the real device manager, so the UI marshalling path gets exercised too. Like the real
/// device manager it starts out disconnected (reporting the missing-driver reason in <c>nodriver</c>) and reports the
/// device on <see cref="StartAsync"/>.
/// </summary>
public sealed class DemoDeviceManager : IDeviceManager
{
    private const string NoDriverReason = "Noise control requires the WinPods Bluetooth driver (coming soon).";

    private readonly DeviceState _scenarioState;

    public DemoDeviceManager(DemoScenario scenario)
    {
        State = DeviceState.Disconnected with
        {
            NoiseControlUnavailableReason = scenario == DemoScenario.NoDriver ? NoDriverReason : null,
        };
        _scenarioState = scenario switch
        {
            DemoScenario.Disconnected => DeviceState.Disconnected,
            DemoScenario.LowBattery => ConnectedState with
            {
                Battery = new BatteryStatus { Headset = new BatteryLevel(12, IsCharging: false) },
            },
            DemoScenario.NoDriver => ConnectedState with
            {
                NoiseControl = null,
                NoiseControlAvailable = false,
                NoiseControlUnavailableReason = NoDriverReason,
            },
            _ => ConnectedState,
        };
    }

    public DeviceState State { get; private set; }

    public event EventHandler<DeviceState>? StateChanged;

    private static DeviceState ConnectedState => new()
    {
        IsConnected = true,
        Name = "AirPods Max",
        Model = AirPodsModel.AirPodsMax,
        Battery = new BatteryStatus { Headset = new BatteryLevel(76, IsCharging: false) },
        Wear = WearState.Worn,
        NoiseControl = NoiseControlMode.NoiseCancellation,
        NoiseControlAvailable = true,
        Microphone = new MicrophoneUsage(true, new[] { "Microsoft Teams" }, HeadsetMicrophoneInUse: true),
        LastAdvertisement = DateTimeOffset.Now,
    };

    /// <summary>Parses <c>--demo[=connected|nodriver|disconnected|lowbattery]</c>; null when the flag is absent.</summary>
    public static DemoScenario? ParseScenario(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith("--demo", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = arg.Length > 7 && (arg[6] == '=' || arg[6] == ':') ? arg[7..] : string.Empty;
            return value.ToLowerInvariant() switch
            {
                "nodriver" or "no-driver" or "unavailable" => DemoScenario.NoDriver,
                "disconnected" => DemoScenario.Disconnected,
                "lowbattery" or "low-battery" => DemoScenario.LowBattery,
                _ => DemoScenario.Connected,
            };
        }

        return null;
    }

    /// <summary>Reports the scenario's device. Synchronous, so the state is queued before the demo opens the flyout.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        State = _scenarioState;
        StateChanged?.Invoke(this, State);
        return Task.CompletedTask;
    }

    public async Task<bool> SetNoiseControlAsync(NoiseControlMode mode, CancellationToken ct = default)
    {
        if (!State.IsConnected || !State.NoiseControlAvailable)
            return false;

        await Task.Delay(150, ct).ConfigureAwait(false); // a device round-trip
        State = State with { NoiseControl = mode };
        StateChanged?.Invoke(this, State);
        return true;
    }

    public void Dispose()
    {
    }
}
