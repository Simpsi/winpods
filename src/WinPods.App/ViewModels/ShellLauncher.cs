using System.Diagnostics;
using WinPods.Core.Diagnostics;

namespace WinPods.App.ViewModels;

/// <summary>Opens URLs, <c>ms-settings:</c> pages and folders with the Windows shell. Failures are logged, never thrown.</summary>
internal static class ShellLauncher
{
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {target}", ex);
        }
    }
}
