using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Controls;
using WinPods.App.Services;
using WinPods.Core.Models;

namespace WinPods.App.ViewModels;

/// <summary>
/// Noise Control page, "Keyboard shortcut" group: the shortcut recorder bound to <see cref="INoiseControlHotkey"/>.
/// Releases the hotkey while the recorder listens (so the current combination can be pressed again), shows why a
/// shortcut doesn't work ("… is already used by another app") under the row, and offers the default back.
/// UI thread only (the hotkey raises its events there). Dispose with the settings window.
/// </summary>
public sealed partial class ShortcutSettingsViewModel : ObservableObject, IDisposable
{
    private const string RecordingHint = "Press Enter, then the new shortcut. Esc cancels, Backspace turns the shortcut off.";

    private readonly INoiseControlHotkey _hotkey;
    private IReadOnlyList<NoiseControlMode> _modes = NoiseControlCycle.SupportedModes(AirPodsModel.AirPodsMax);
    private bool _syncing;
    private bool _disposed;

    /// <summary>Two-way with the recorder: a recorded shortcut is saved and registered at once.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestoreDefault), nameof(HasNote))]
    private HotkeyGesture? _gesture;

    /// <summary>From the recorder (one way to here): the hotkey is released meanwhile.</summary>
    [ObservableProperty]
    private bool _isRecording;

    /// <summary>
    /// Why the shortcut doesn't work (taken by another app, refused by Windows); empty otherwise. Only lasting states:
    /// a line that came and went with every recording would make the row, and the recorder in it, jump.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus), nameof(HasNote))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private StatusLevel _statusLevel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecorderHelpText))]
    private string _description = string.Empty;

    public ShortcutSettingsViewModel(INoiseControlHotkey hotkey)
    {
        _hotkey = hotkey;
        _hotkey.Retry(); // the app that held the combination may be gone by now
        Sync();
        UpdateDescription();
        _hotkey.StatusChanged += OnHotkeyStatusChanged;
    }

    public bool HasStatus => StatusText.Length > 0;

    /// <summary>Anything to show under the row's description (status line or "Use Ctrl + Alt + N").</summary>
    public bool HasNote => HasStatus || CanRestoreDefault;

    public bool CanRestoreDefault => Gesture != HotkeyGesture.DefaultNoiseControl;

    public string RestoreDefaultText { get; } = $"Use {HotkeyGesture.DefaultNoiseControl.DisplayText}";

    /// <summary>The recorder's HelpText: what the shortcut does, then how to record (the footer says it on screen).</summary>
    public string RecorderHelpText => $"{Description} {RecordingHint}";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _hotkey.StatusChanged -= OnHotkeyStatusChanged;
        _hotkey.IsPaused = false; // the window closed while recording
    }

    /// <summary>The description names the modes this model cycles through.</summary>
    public void UpdateModel(AirPodsModel model)
    {
        var modes = NoiseControlCycle.SupportedModes(model);
        _modes = modes.Count > 0 ? modes : NoiseControlCycle.SupportedModes(AirPodsModel.AirPodsMax);
        UpdateDescription();
    }

    [RelayCommand]
    private void RestoreDefault() => _hotkey.SetGesture(HotkeyGesture.DefaultNoiseControl);

    partial void OnGestureChanged(HotkeyGesture? value)
    {
        if (!_syncing && !_disposed)
            _hotkey.SetGesture(value);
    }

    partial void OnIsRecordingChanged(bool value)
    {
        if (_disposed)
            return;
        _hotkey.IsPaused = value;
        UpdateStatus();
    }

    private void OnHotkeyStatusChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
            Sync();
    }

    private void Sync()
    {
        _syncing = true;
        try
        {
            Gesture = _hotkey.Gesture;
        }
        finally
        {
            _syncing = false;
        }

        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var name = _hotkey.Gesture?.DisplayText ?? "This shortcut";
        if (IsRecording)
            return; // paused on purpose; the result shows once a shortcut is recorded or recording ends

        StatusLevel = StatusLevel.Warning;
        StatusText = _hotkey.Status switch
        {
            HotkeyStatus.InUse => $"{name} is already used by another app. Choose another shortcut.",
            HotkeyStatus.Failed => $"Windows didn't accept {name}. Choose another shortcut.",
            _ => string.Empty,
        };
    }

    private void UpdateDescription() =>
        Description = $"Switches between {NoiseControlCycle.ListText(_modes)} from any app.";
}
