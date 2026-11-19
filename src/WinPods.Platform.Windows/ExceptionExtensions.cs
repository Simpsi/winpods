namespace WinPods.Platform.Windows;

internal static class ExceptionExtensions
{
    /// <summary>Compact one-line description for log messages (type, HRESULT, message).</summary>
    public static string Describe(this Exception ex) => $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}";
}
