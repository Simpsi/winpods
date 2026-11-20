using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using WinPods.App.Native;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Services;

/// <summary>Where the noise-control shortcut stands, for the Noise Control settings page.</summary>
public enum HotkeyStatus
{
    /// <summary>The user turned the shortcut off (Backspace in the recorder).</summary>
    Off,

    /// <summary>Registered: pressing it anywhere raises <see cref="INoiseControlHotkey.Pressed"/>.</summary>
    Active,

    /// <summary>Released while the settings page records a new shortcut.</summary>
    Paused,

    /// <summary>Another app registered the same combination first.</summary>
    InUse,

    /// <summary>Windows refused it for another reason (e.g. a combination it reserves).</summary>
    Failed,
}

/// <summary>
/// The global shortcut that cycles noise control (#16). App-side; lives as long as the app. UI thread only: the
/// events are raised on it.
/// </summary>
public interface INoiseControlHotkey
{
    /// <summary>The chosen shortcut, or null when the user turned it off.</summary>
    HotkeyGesture? Gesture { get; }

    HotkeyStatus Status { get; }

    /// <summary>Releases the shortcut while true (the recorder needs the keys); registers it again when false.</summary>
    bool IsPaused { get; set; }

    /// <summary>The shortcut was pressed (auto-repeat is ignored).</summary>
    event EventHandler? Pressed;

    /// <summary><see cref="Gesture"/> or <see cref="Status"/> may have changed.</summary>
    event EventHandler? StatusChanged;

    /// <summary>Saves <paramref name="gesture"/> (null = off) and registers it. A taken combination is saved too.</summary>
    void SetGesture(HotkeyGesture? gesture);

    /// <summary>Tries again after <see cref="HotkeyStatus.InUse"/> or <see cref="HotkeyStatus.Failed"/> (the other app may be gone).</summary>
    void Retry();
}

/// <summary>
/// <see cref="INoiseControlHotkey"/> with <c>RegisterHotKey</c> on a hidden message-only window (an
/// <see cref="HwndSource"/> parented to HWND_MESSAGE), so WM_HOTKEY arrives on the UI thread without any visible
/// window. The choice is stored in <see cref="AppUiSettings.NoiseControlHotkey"/>. Create on the UI thread.
/// </summary>
public sealed class GlobalHotkey : INoiseControlHotkey, IDisposable
{
    private const int HotkeyId = 0x5750; // "WP"

    private readonly AppUiSettingsStore _store;
    private readonly HwndSource _window;
    private bool _registered;
    private bool _paused;
    private bool _disposed;

    public GlobalHotkey(AppUiSettingsStore store)
    {
        _store = store;
        Gesture = ReadGesture(store.Load());
        _window = new HwndSource(0, 0, 0, 0, 0, "WinPods.Hotkeys", NativeMethods.HWND_MESSAGE);
        _window.AddHook(WndProc);
        Register();
    }

    public HotkeyGesture? Gesture { get; private set; }

    public HotkeyStatus Status { get; private set; } = HotkeyStatus.Off;

    public bool IsPaused
    {
        get => _paused;
        set
        {
            if (_paused == value || _disposed)
                return;
            _paused = value;
            Register();
        }
    }

    public event EventHandler? Pressed;

    public event EventHandler? StatusChanged;

    public void SetGesture(HotkeyGesture? gesture)
    {
        if (_disposed)
            return;

        Gesture = gesture is { IsValid: true } ? gesture : null;
        var settings = _store.Load();
        settings.NoiseControlHotkey = Gesture?.ToString() ?? string.Empty;
        _store.Save(settings);
        Log.Info($"Noise control shortcut set to {Gesture?.ToString() ?? "off"}");
        Register();
    }

    public void Retry()
    {
        if (!_disposed && Status is HotkeyStatus.InUse or HotkeyStatus.Failed)
            Register();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Unregister();
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    /// <summary>Missing or unreadable → the default; empty → off.</summary>
    private static HotkeyGesture? ReadGesture(AppUiSettings settings)
    {
        var text = settings.NoiseControlHotkey;
        if (text is null)
            return HotkeyGesture.DefaultNoiseControl;
        if (text.Trim().Length == 0)
            return null;
        if (HotkeyGesture.TryParse(text, out var gesture))
            return gesture;

        Log.Warn($"Ignoring unreadable noise control shortcut '{text}', using {HotkeyGesture.DefaultNoiseControl}");
        return HotkeyGesture.DefaultNoiseControl;
    }

    private void Register()
    {
        Unregister();

        if (Gesture is not { } gesture)
        {
            SetStatus(HotkeyStatus.Off);
            return;
        }

        if (_paused)
        {
            SetStatus(HotkeyStatus.Paused);
            return;
        }

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(gesture.Key);
        var modifiers = ToNative(gesture.Modifiers) | NativeMethods.MOD_NOREPEAT;
        if (NativeMethods.RegisterHotKey(_window.Handle, HotkeyId, modifiers, virtualKey))
        {
            _registered = true;
            SetStatus(HotkeyStatus.Active);
            return;
        }

        var error = Marshal.GetLastWin32Error();
        var inUse = error == NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED;
        Log.Warn($"Couldn't register the noise control shortcut {gesture}: {(inUse ? "used by another app" : $"error {error}")}");
        SetStatus(inUse ? HotkeyStatus.InUse : HotkeyStatus.Failed);
    }

    private void Unregister()
    {
        if (!_registered)
            return;
        _registered = false;
        NativeMethods.UnregisterHotKey(_window.Handle, HotkeyId);
    }

    private void SetStatus(HotkeyStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private static uint ToNative(ModifierKeys modifiers)
    {
        uint native = 0;
        if (modifiers.HasFlag(ModifierKeys.Alt))
            native |= NativeMethods.MOD_ALT;
        if (modifiers.HasFlag(ModifierKeys.Control))
            native |= NativeMethods.MOD_CONTROL;
        if (modifiers.HasFlag(ModifierKeys.Shift))
            native |= NativeMethods.MOD_SHIFT;
        if (modifiers.HasFlag(ModifierKeys.Windows))
            native |= NativeMethods.MOD_WIN;
        return native;
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == NativeMethods.WM_HOTKEY && wParam.ToInt64() == HotkeyId)
        {
            handled = true;
            try
            {
                Pressed?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                // Never let an exception escape into the window procedure.
                Log.Error("Noise control shortcut handler failed", ex);
            }
        }
        return IntPtr.Zero;
    }
}
