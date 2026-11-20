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

    /// <summary>Like <see cref="NoDriver"/>, but Secure Boot and BitLocker are on: the setup sheet's firmware path.</summary>
    SecureBoot,

    /// <summary>Like <see cref="NoDriver"/>, but no driver package or script ships with WinPods: the user picks a folder.</summary>
    NoPackage,
}

/// <summary>
/// Fake <see cref="IDeviceManager"/> for screenshots and UI work without hardware. Start the app with
/// <c>--demo</c>, <c>--demo=nodriver</c>, <c>--demo=secureboot</c>, <c>--demo=nopackage</c>, <c>--demo=disconnected</c>
/// or <c>--demo=lowbattery</c>. Raises noise-control changes on a thread-pool thread, like the real device manager, so
/// the UI marshalling path gets exercised too. Like the real device manager it starts out disconnected (reporting the
/// missing driver in the driver scenarios) and reports the device on <see cref="StartAsync"/>.
/// </summary>
public sealed class DemoDeviceManager : IDeviceManager
{
    private const string NoDriverReason = "WinPods Bluetooth driver not installed.";

    private readonly DeviceState _scenarioState;

    public DemoDeviceManager(DemoScenario scenario)
    {
        var noDriver = HasNoDriver(scenario);
        State = DeviceState.Disconnected with
        {
            NoiseControlUnavailableReason = noDriver ? NoDriverReason : null,
            NoiseControlUnavailableKind = noDriver
                ? NoiseControlUnavailableKind.DriverNotInstalled
                : NoiseControlUnavailableKind.NotConnected,
        };
        _scenarioState = scenario switch
        {
            DemoScenario.Disconnected => State,
            DemoScenario.LowBattery => ConnectedState with
            {
                Battery = new BatteryStatus { Headset = new BatteryLevel(12, IsCharging: false) },
            },
            _ when noDriver => ConnectedState with
            {
                NoiseControl = null,
                NoiseControlAvailable = false,
                NoiseControlUnavailableReason = NoDriverReason,
                NoiseControlUnavailableKind = NoiseControlUnavailableKind.DriverNotInstalled,
            },
            _ => ConnectedState,
        };
    }

    /// <summary>The scenarios in which this PC has no WinPods driver (also used by the demo driver setup).</summary>
    public static bool HasNoDriver(DemoScenario scenario) =>
        scenario is DemoScenario.NoDriver or DemoScenario.SecureBoot or DemoScenario.NoPackage;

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

    /// <summary>
    /// Parses <c>--demo[=connected|nodriver|secureboot|nopackage|disconnected|lowbattery]</c>; null when the flag is absent.
    /// </summary>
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
                "secureboot" or "secure-boot" => DemoScenario.SecureBoot,
                "nopackage" or "no-package" => DemoScenario.NoPackage,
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
