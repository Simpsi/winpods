using WinPods.App.Resources;
using WinPods.App.Services;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;

namespace WinPods.App.ViewModels;

/// <summary>The noise-control HUD (implemented by <c>Views.NoiseControlHud</c>). UI thread only.</summary>
public interface INoiseControlHud
{
    /// <param name="glyph">The mode whose glyph is shown; null shows the Noise Cancellation glyph (noise control in general).</param>
    /// <param name="message">One short line, no trailing period ("Transparency", "Couldn't switch to Transparency").</param>
    /// <param name="isProblem">Nothing changed (unavailable, rejected): the glyph is dimmed and the text says why.</param>
    void ShowMessage(NoiseControlMode? glyph, string message, bool isProblem);
}

/// <summary>Which listening modes a model offers, in the order the shortcut cycles through them, and their names.</summary>
public static class NoiseControlCycle
{
    private static readonly NoiseControlMode[] UnknownModelModes =
        { NoiseControlMode.Off, NoiseControlMode.NoiseCancellation, NoiseControlMode.Transparency };

    /// <summary>
    /// Off first, then Noise Cancellation, Transparency and Adaptive as the model supports them (AirPods Max: Off →
    /// Noise Cancellation → Transparency). Unknown models get the three common modes; the device manager decides
    /// whether noise control works at all. Empty for models without noise control.
    /// </summary>
    public static IReadOnlyList<NoiseControlMode> SupportedModes(AirPodsModel model)
    {
        if (model == AirPodsModel.Unknown)
            return UnknownModelModes;

        var capabilities = AirPodsModelInfo.GetCapabilities(model);
        if (!capabilities.SupportsNoiseCancellation && !capabilities.SupportsTransparency)
            return Array.Empty<NoiseControlMode>();

        var modes = new List<NoiseControlMode> { NoiseControlMode.Off };
        if (capabilities.SupportsNoiseCancellation)
            modes.Add(NoiseControlMode.NoiseCancellation);
        if (capabilities.SupportsTransparency)
            modes.Add(NoiseControlMode.Transparency);
        if (capabilities.SupportsAdaptive)
            modes.Add(NoiseControlMode.Adaptive);
        return modes;
    }

    /// <summary>The mode after <paramref name="current"/>, wrapping around; the one after Off when the current mode is unknown.</summary>
    public static NoiseControlMode Next(IReadOnlyList<NoiseControlMode> modes, NoiseControlMode? current)
    {
        var index = -1;
        for (var i = 0; i < modes.Count; i++)
        {
            if (modes[i] == current)
                index = i;
        }

        return index < 0 ? modes[Math.Min(1, modes.Count - 1)] : modes[(index + 1) % modes.Count];
    }

    /// <summary>
    /// The HUD's name for a mode. "Off" alone would not say what is off, so it is "Noise Control Off". German names
    /// carry soft hyphens, so they break inside the 200 px HUD instead of at an arbitrary letter.
    /// </summary>
    public static string DisplayName(NoiseControlMode mode) => mode switch
    {
        NoiseControlMode.Off => L.Get("Hud_Mode_Off"),
        NoiseControlMode.NoiseCancellation => L.Get("Hud_Mode_NoiseCancellation"),
        NoiseControlMode.Transparency => L.Get("Hud_Mode_Transparency"),
        NoiseControlMode.Adaptive => L.Get("Hud_Mode_Adaptive"),
        _ => L.Get("NoiseControl_Title"),
    };

    /// <summary>"Off, Noise Cancellation and Transparency": the modes for the settings page's description.</summary>
    public static string ListText(IReadOnlyList<NoiseControlMode> modes)
    {
        var names = modes.Select(DeviceText.ModeName).ToList();
        return names.Count <= 1
            ? string.Concat(names)
            : L.Format("Common_ListAnd", string.Join(", ", names.Take(names.Count - 1)), names[^1]);
    }
}

/// <summary>
/// Turns presses of the global noise-control shortcut (#16) into mode changes and HUD messages. Each press moves to
/// the next mode the model supports and shows it right away; a press while a change is still on its way continues
/// from that pending mode, so quick presses step through the cycle. When noise control can't be used, the HUD says
/// why instead of failing silently; when the device rejects the change, it says "Couldn't switch to …".
/// Consumes <see cref="IDeviceManager"/> only through its state and <see cref="IDeviceManager.SetNoiseControlAsync"/>.
/// UI thread only (the hotkey raises <see cref="INoiseControlHotkey.Pressed"/> there).
/// </summary>
public sealed class NoiseControlShortcut : IDisposable
{
    private readonly IDeviceManager _deviceManager;
    private readonly INoiseControlHotkey _hotkey;
    private readonly INoiseControlHud _hud;
    private NoiseControlMode? _pendingMode;
    private int _request;
    private bool _disposed;

    public NoiseControlShortcut(IDeviceManager deviceManager, INoiseControlHotkey hotkey, INoiseControlHud hud)
    {
        _deviceManager = deviceManager;
        _hotkey = hotkey;
        _hud = hud;
        _hotkey.Pressed += OnPressed;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _hotkey.Pressed -= OnPressed;
    }

    private async void OnPressed(object? sender, EventArgs e)
    {
        try
        {
            await CycleAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Noise control shortcut failed", ex);
        }
    }

    private async Task CycleAsync()
    {
        var state = _deviceManager.State;
        var modes = NoiseControlCycle.SupportedModes(state.Model);
        if (UnavailableMessage(state, modes) is { } problem)
        {
            _hud.ShowMessage(null, problem, isProblem: true);
            return;
        }

        var next = NoiseControlCycle.Next(modes, _pendingMode ?? state.NoiseControl);
        var request = ++_request;
        _pendingMode = next;
        _hud.ShowMessage(next, NoiseControlCycle.DisplayName(next), isProblem: false);

        bool ok;
        try
        {
            ok = await _deviceManager.SetNoiseControlAsync(next);
        }
        catch (Exception ex)
        {
            Log.Error($"Setting noise control to {next} from the shortcut failed", ex);
            ok = false;
        }

        if (_disposed || request != _request)
            return; // a newer press owns the HUD now

        _pendingMode = null;
        if (ok)
            return;

        Log.Warn($"Device rejected noise control mode {next} (shortcut)");
        var now = _deviceManager.State;
        if (UnavailableMessage(now, NoiseControlCycle.SupportedModes(now.Model)) is { } reason)
            _hud.ShowMessage(null, reason, isProblem: true); // e.g. disconnected meanwhile: that is the real story
        else
            _hud.ShowMessage(next, FailureMessage(next), isProblem: true);
    }

    private static string FailureMessage(NoiseControlMode mode) => mode switch
    {
        NoiseControlMode.Off => L.Get("Hud_Error_Off"),
        NoiseControlMode.NoiseCancellation => L.Get("Hud_Error_NoiseCancellation"),
        NoiseControlMode.Transparency => L.Get("Hud_Error_Transparency"),
        NoiseControlMode.Adaptive => L.Get("Hud_Error_Adaptive"),
        _ => L.Get("Hud_Unavailable"),
    };

    /// <summary>Why the shortcut can't change anything now, in the user's words; null when it can.</summary>
    private static string? UnavailableMessage(DeviceState state, IReadOnlyList<NoiseControlMode> modes)
    {
        var model = DeviceText.ModelName(state);
        if (!state.IsConnected)
            return L.Format("Hud_NotConnected", model);
        if (modes.Count == 0)
            return L.Format("Hud_NoNoiseControl", model);
        if (state.NoiseControlAvailable)
            return null;

        return state.NoiseControlUnavailableKind switch
        {
            NoiseControlUnavailableKind.DriverNotInstalled => L.Get("Hud_DriverMissing"),
            NoiseControlUnavailableKind.ServiceNotFound => L.Get("Hud_ServiceMissing"),
            NoiseControlUnavailableKind.NotSupportedByModel => L.Format("Hud_NoNoiseControl", model),
            NoiseControlUnavailableKind.NotConnected => L.Format("Hud_NotConnected", model),
            NoiseControlUnavailableKind.Connecting => L.Get("Hud_Connecting"),
            // Core's reason is English: DeviceText shows known ones in the UI language, unknown ones generically.
            var kind => DeviceText.NoiseControlReason(kind, state.NoiseControlUnavailableReason).TrimEnd('.'),
        };
    }
}
