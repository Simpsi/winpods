using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Management.Deployment;
using WinPods.Core.Diagnostics;

namespace WinPods.Platform.Windows;

/// <summary>
/// Turns consent-store entries and process ids into names users recognise: the executable's FileDescription
/// (e.g. "Zoom Meetings") or the package's display name (e.g. "Sound Recorder"). Results are cached per path/package.
/// </summary>
internal sealed class AppNameResolver
{
    private readonly ConcurrentDictionary<string, string> _executables = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _packages = new(StringComparer.OrdinalIgnoreCase);
    private PackageManager? _packageManager;

    /// <summary>FileDescription → ProductName → file name without extension.</summary>
    public string ForExecutable(string path) => _executables.GetOrAdd(path, ResolveExecutable);

    /// <summary>Installed package display name, or a prettified family name ("Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe" → "Windows Sound Recorder").</summary>
    public string ForPackage(string packageFamilyName) => _packages.GetOrAdd(packageFamilyName, ResolvePackage);

    /// <summary>Full image path of a running process, or null (exited, or not accessible).</summary>
    public static string? TryGetProcessPath(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            var handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, processId);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var buffer = new char[1024];
                var size = buffer.Length;
                return NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0
                    ? new string(buffer, 0, size)
                    : null;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string PrettifyPackageFamilyName(string packageFamilyName)
    {
        var name = packageFamilyName;
        var underscore = name.LastIndexOf('_');
        if (underscore > 0) name = name[..underscore];
        var dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1) name = name[(dot + 1)..];

        // "WindowsSoundRecorder" → "Windows Sound Recorder", "MSTeams" → "MS Teams".
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '_' or '-' or ' ')
            {
                AppendSpace(builder);
                continue;
            }

            if (i > 0 && char.IsUpper(c))
            {
                var previous = name[i - 1];
                var nextIsLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                if (char.IsLower(previous) || (char.IsUpper(previous) && nextIsLower)) AppendSpace(builder);
            }
            builder.Append(c);
        }

        var result = builder.ToString().Trim();
        return result.Length > 0 ? result : packageFamilyName;
    }

    private static string ResolveExecutable(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var description = info.FileDescription?.Trim();
                if (!string.IsNullOrEmpty(description)) return description;
                var product = info.ProductName?.Trim();
                if (!string.IsNullOrEmpty(product)) return product;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Microphone: could not read version info of '{path}': {ex.Describe()}");
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(fileName) ? path : fileName;
    }

    private string ResolvePackage(string packageFamilyName)
        => TryGetPackageDisplayName(packageFamilyName) ?? PrettifyPackageFamilyName(packageFamilyName);

    private string? TryGetPackageDisplayName(string packageFamilyName)
    {
        try
        {
            _packageManager ??= new PackageManager();
            foreach (var package in _packageManager.FindPackagesForUser(string.Empty, packageFamilyName))
            {
                var displayName = package.DisplayName;
                if (!string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                    return displayName.Trim();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Microphone: could not look up package '{packageFamilyName}': {ex.Describe()}");
        }
        return null;
    }

    private static void AppendSpace(StringBuilder builder)
    {
        if (builder.Length > 0 && builder[builder.Length - 1] != ' ') builder.Append(' ');
    }

    private static class NativeMethods
    {
        public const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageName(IntPtr process, uint flags, [Out] char[] buffer, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}
