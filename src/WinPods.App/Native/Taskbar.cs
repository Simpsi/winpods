using System.Runtime.InteropServices;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Native;

/// <summary>Screen edge the taskbar is docked to.</summary>
internal enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right,
}

/// <param name="Bounds">The taskbar rectangle in physical pixels (as docked, also while an auto-hide taskbar is hidden).</param>
/// <param name="Edge">The screen edge it is docked to.</param>
/// <param name="AutoHide">"Automatically hide the taskbar" is on: the work area does not exclude the taskbar.</param>
internal readonly record struct TaskbarInfo(System.Drawing.Rectangle Bounds, TaskbarEdge Edge, bool AutoHide);

/// <summary>
/// The primary taskbar (the one with the notification area) from <c>SHAppBarMessage</c>. Unlike comparing a screen's
/// work area with its bounds, this also knows the edge of an auto-hide taskbar, whose work area is the whole screen.
/// </summary>
internal static class Taskbar
{
    /// <summary>The primary taskbar, or null when it cannot be read (e.g. Explorer is restarting).</summary>
    public static TaskbarInfo? Query()
    {
        try
        {
            var position = NewData();
            if (NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETTASKBARPOS, ref position) == UIntPtr.Zero)
                return null;

            var rc = position.rc;
            var bounds = System.Drawing.Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
            if (bounds.Width <= 0 || bounds.Height <= 0)
                return null;

            var edge = position.uEdge switch
            {
                NativeMethods.ABE_LEFT => TaskbarEdge.Left,
                NativeMethods.ABE_TOP => TaskbarEdge.Top,
                NativeMethods.ABE_RIGHT => TaskbarEdge.Right,
                _ => TaskbarEdge.Bottom,
            };

            var state = NewData();
            var autoHide = (NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref state).ToUInt64()
                            & NativeMethods.ABS_AUTOHIDE) != 0;

            return new TaskbarInfo(bounds, edge, autoHide);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warn($"Reading the taskbar position failed: {ex.Message}");
            return null;
        }
    }

    private static NativeMethods.APPBARDATA NewData() => new()
    {
        cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>(),
        hWnd = NativeMethods.FindWindow(NativeMethods.TaskbarClassName, null),
    };
}
