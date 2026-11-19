using System.Runtime.InteropServices;
using Windows.Media.Control;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.Platform.Windows;

/// <summary>
/// Play/pause via <see cref="GlobalSystemMediaTransportControlsSessionManager"/> (GSMTC).
/// <see cref="PauseAsync"/> pauses whichever session is playing (current session first) and remembers it, so
/// <see cref="PlayAsync"/> resumes the same app. When no media session exists at all (or GSMTC is unavailable), both
/// fall back to a synthesized VK_MEDIA_PLAY_PAUSE key press — note that this key toggles.
/// </summary>
public sealed class WindowsMediaController : IMediaController
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private string? _pausedAppId;

    public async Task<bool> IsPlayingAsync()
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            return manager is not null && FindPlayingSession(manager) is not null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Media: could not query the playback state: {ex.Describe()}");
            return false;
        }
    }

    public async Task<bool> PauseAsync()
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            if (manager is null || !HasSessions(manager)) return SendPlayPauseKey("pause");

            var session = FindPlayingSession(manager);
            if (session is null) return false; // Nothing is playing, nothing to pause.

            var appId = GetAppId(session);
            var paused = await session.TryPauseAsync().AsTask().ConfigureAwait(false);
            if (!paused && CanToggle(session))
                paused = await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);

            if (paused)
            {
                Volatile.Write(ref _pausedAppId, appId);
                Log.Info($"Media: paused '{appId}'");
            }
            else
            {
                Log.Warn($"Media: '{appId}' did not accept pause");
            }
            return paused;
        }
        catch (Exception ex)
        {
            Log.Warn($"Media: pause failed: {ex.Describe()}");
            return false;
        }
    }

    public async Task<bool> PlayAsync()
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            if (manager is null || !HasSessions(manager)) return SendPlayPauseKey("play");

            var session = FindSessionToResume(manager);
            if (session is null) return false;
            if (IsPlaying(session)) return true;

            var appId = GetAppId(session);
            var played = await session.TryPlayAsync().AsTask().ConfigureAwait(false);
            if (!played && CanToggle(session))
                played = await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);

            if (played)
            {
                Volatile.Write(ref _pausedAppId, null);
                Log.Info($"Media: resumed '{appId}'");
            }
            else
            {
                Log.Warn($"Media: '{appId}' did not accept play");
            }
            return played;
        }
        catch (Exception ex)
        {
            Log.Warn($"Media: play failed: {ex.Describe()}");
            return false;
        }
    }

    private async Task<GlobalSystemMediaTransportControlsSessionManager?> GetManagerAsync()
    {
        var manager = Volatile.Read(ref _manager);
        if (manager is not null) return manager;

        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
            Volatile.Write(ref _manager, manager);
            return manager;
        }
        catch (Exception ex)
        {
            Log.Warn($"Media: media session manager unavailable: {ex.Describe()}");
            return null;
        }
    }

    private static bool HasSessions(GlobalSystemMediaTransportControlsSessionManager manager)
        => manager.GetSessions().Count > 0;

    private static GlobalSystemMediaTransportControlsSession? FindPlayingSession(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var current = manager.GetCurrentSession();
        if (current is not null && IsPlaying(current)) return current;

        foreach (var session in manager.GetSessions())
        {
            if (IsPlaying(session)) return session;
        }
        return null;
    }

    private GlobalSystemMediaTransportControlsSession? FindSessionToResume(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var sessions = manager.GetSessions();
        var pausedAppId = Volatile.Read(ref _pausedAppId);
        if (pausedAppId is not null)
        {
            foreach (var session in sessions)
            {
                if (string.Equals(GetAppId(session), pausedAppId, StringComparison.OrdinalIgnoreCase)) return session;
            }
        }
        return manager.GetCurrentSession() ?? (sessions.Count > 0 ? sessions[0] : null);
    }

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch
        {
            return false; // The session may have closed in the meantime.
        }
    }

    private static bool CanToggle(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo()?.Controls?.IsPlayPauseToggleEnabled == true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetAppId(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.SourceAppUserModelId ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool SendPlayPauseKey(string action)
    {
        try
        {
            if (NativeMethods.SendMediaPlayPause())
            {
                Log.Info($"Media: no media session; sent the play/pause key to {action}");
                return true;
            }
            Log.Warn($"Media: SendInput failed (Win32 error {Marshal.GetLastWin32Error()})");
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn($"Media: could not send the play/pause key: {ex.Describe()}");
            return false;
        }
    }

    private static class NativeMethods
    {
        private const uint InputKeyboard = 1;
        private const uint KeyEventFExtendedKey = 0x0001;
        private const uint KeyEventFKeyUp = 0x0002;
        private const ushort VkMediaPlayPause = 0xB3;

        public static bool SendMediaPlayPause()
        {
            var inputs = new[]
            {
                KeyboardInput(VkMediaPlayPause, KeyEventFExtendedKey),
                KeyboardInput(VkMediaPlayPause, KeyEventFExtendedKey | KeyEventFKeyUp),
            };
            return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == (uint)inputs.Length;
        }

        private static INPUT KeyboardInput(ushort virtualKey, uint flags) => new()
        {
            type = InputKeyboard,
            u = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = virtualKey, wScan = 0, dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero },
            },
        };

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

#pragma warning disable CS0649 // Union members other than KEYBDINPUT exist only to give INPUT its native size.
        // Layout mirrors winuser.h: on x64 the union is 8-byte aligned, so sizeof(INPUT) == 40 (28 on x86).
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }
#pragma warning restore CS0649
    }
}
