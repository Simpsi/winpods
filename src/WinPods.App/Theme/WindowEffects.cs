using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using WinPods.App.Native;

namespace WinPods.App.Theme;

/// <summary>DWMWA_SYSTEMBACKDROP_TYPE values.</summary>
public enum SystemBackdrop
{
    Auto = 0,
    None = 1,
    Mica = 2,
    Acrylic = 3,
    MicaAlt = 4,
}

/// <summary>DWMWA_WINDOW_CORNER_PREFERENCE values.</summary>
public enum WindowCorner
{
    Default = 0,
    DoNotRound = 1,
    Round = 2,
    RoundSmall = 3,
}

/// <summary>
/// Native Windows 11 chrome for framed windows: dark title bar, rounded corners and Mica/Acrylic backdrops.
/// Every call is a safe no-op (returning false) on builds that lack the feature, so callers keep their solid
/// token background as the Windows 10 fallback. Call after <c>SourceInitialized</c> (the HWND must exist).
/// Layered windows (<c>AllowsTransparency=True</c>, e.g. the tray flyout) cannot host a DWM backdrop.
/// </summary>
public static class WindowEffects
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    /// <summary>Windows 11 (rounded corners, immersive dark mode attribute 20).</summary>
    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Windows 11 22H2+ (DWMWA_SYSTEMBACKDROP_TYPE).</summary>
    public static bool SupportsSystemBackdrop => Environment.OSVersion.Version.Build >= 22621;

    public static bool SetDarkMode(Window window, bool dark) =>
        TrySetAttribute(window, DWMWA_USE_IMMERSIVE_DARK_MODE, dark ? 1 : 0);

    public static bool SetCorners(Window window, WindowCorner corner) =>
        IsWindows11 && TrySetAttribute(window, DWMWA_WINDOW_CORNER_PREFERENCE, (int)corner);

    /// <summary>Rounded corners for a non-WPF window, e.g. the tray menu's dropdown.</summary>
    public static bool SetCorners(IntPtr hwnd, WindowCorner corner) =>
        IsWindows11 && TrySetAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, (int)corner);

    /// <summary>Color of the 1 px border Windows 11 draws around rounded windows.</summary>
    public static bool SetBorderColor(IntPtr hwnd, Color color) =>
        IsWindows11 && TrySetAttribute(hwnd, DWMWA_BORDER_COLOR, color.R | (color.G << 8) | (color.B << 16)); // COLORREF

    /// <summary>
    /// Applies Mica/Acrylic behind the whole window. On success the caller should make its root background
    /// transparent (or a translucent tint); on failure it keeps its solid background. Never applied in High Contrast,
    /// where every surface must be the user's Window color.
    /// </summary>
    public static bool TrySetBackdrop(Window window, SystemBackdrop backdrop)
    {
        if (!SupportsSystemBackdrop || window.AllowsTransparency || SystemParameters.HighContrast)
            return false;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || HwndSource.FromHwnd(hwnd) is not { CompositionTarget: { } target })
            return false;

        try
        {
            target.BackgroundColor = Colors.Transparent;
            var margins = new NativeMethods.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins);
            var value = (int)backdrop;
            return NativeMethods.DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref value, sizeof(int)) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TrySetAttribute(Window window, int attribute, int value) =>
        TrySetAttribute(new WindowInteropHelper(window).Handle, attribute, value);

    private static bool TrySetAttribute(IntPtr hwnd, int attribute, int value)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        try
        {
            return NativeMethods.DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }
}
