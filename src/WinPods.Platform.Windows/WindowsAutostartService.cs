using Microsoft.Win32;
using WinPods.Core.Abstractions;
using WinPods.Core.Diagnostics;

namespace WinPods.Platform.Windows;

/// <summary>
/// Per-user autostart via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>, value <c>WinPods</c> =
/// <c>"&lt;exe path&gt;" --autostart</c>. Also honours the Task Manager "Startup apps" switch (StartupApproved key).
/// </summary>
public sealed class WindowsAutostartService : IAutostartService
{
    /// <summary>Command-line argument passed when Windows launches WinPods at sign-in.</summary>
    public const string AutostartArgument = "--autostart";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "WinPods";

    /// <summary>
    /// True when the Run entry exists, points at the running executable and is not disabled in Task Manager.
    /// A stale entry (e.g. after moving the app) reads as disabled; enabling again rewrites it.
    /// </summary>
    public bool IsEnabled
    {
        get
        {
            try
            {
                using var run = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                if (run?.GetValue(ValueName) is not string command || string.IsNullOrWhiteSpace(command)) return false;

                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath) && !command.Contains(exePath, StringComparison.OrdinalIgnoreCase))
                    return false;

                return !IsDisabledInTaskManager();
            }
            catch (Exception ex)
            {
                Log.Warn($"Autostart: could not read the Run key: {ex.Describe()}");
                return false;
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath))
                {
                    Log.Warn("Autostart: the executable path is unknown; cannot enable autostart");
                    return;
                }

                using (var run = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true))
                {
                    if (run is null)
                    {
                        Log.Warn("Autostart: could not open the Run key for writing");
                        return;
                    }
                    run.SetValue(ValueName, $"\"{exePath}\" {AutostartArgument}", RegistryValueKind.String);
                }

                // An explicit opt-in overrides an earlier "Disabled" in Task Manager.
                ClearTaskManagerOverride();
                Log.Info($"Autostart enabled for '{exePath}'");
            }
            else
            {
                using (var run = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
                {
                    run?.DeleteValue(ValueName, throwOnMissingValue: false);
                }

                ClearTaskManagerOverride();
                Log.Info("Autostart disabled");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Autostart: could not {(enabled ? "enable" : "disable")} autostart: {ex.Describe()}");
        }
    }

    /// <summary>Task Manager stores a binary value whose first byte is odd (e.g. 0x03) when the entry is disabled.</summary>
    private static bool IsDisabledInTaskManager()
    {
        using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKeyPath, writable: false);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } data && (data[0] & 0x01) != 0;
    }

    private static void ClearTaskManagerOverride()
    {
        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKeyPath, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Autostart: could not reset the Task Manager startup state: {ex.Describe()}");
        }
    }
}
