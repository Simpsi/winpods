using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Services;

/// <summary>
/// Reads the BitLocker protection of the Windows drive without administrator rights. <c>manage-bde</c> and WMI
/// <c>Win32_EncryptableVolume</c> both need elevation; the shell's <c>System.Volume.BitLockerProtection</c> property
/// (what File Explorer shows as the drive's lock) does not. Anything it can't tell is <see cref="BitLockerState.Unknown"/>,
/// so the sheet keeps the BitLocker step. The elevated script checks again, properly, before every boot change.
/// </summary>
internal static class BitLockerProbe
{
    private const string ProtectionProperty = "System.Volume.BitLockerProtection";

    /// <summary>Runs the shell query on its own STA thread (Shell.Application is apartment-threaded). Never throws.</summary>
    public static Task<BitLockerState> ReadAsync()
    {
        var completion = new TaskCompletionSource<BitLockerState>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var thread = new Thread(() => completion.TrySetResult(Read())) { IsBackground = true, Name = "WinPods BitLocker probe" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not start the BitLocker probe: {ex.Message}");
            completion.TrySetResult(BitLockerState.Unknown);
        }

        return completion.Task;
    }

    private static BitLockerState Read()
    {
        object? shell = null, folder = null, item = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null)
                return BitLockerState.Unknown;

            shell = Activator.CreateInstance(shellType);
            var drive = Path.GetPathRoot(Environment.SystemDirectory);
            if (shell is null || string.IsNullOrEmpty(drive))
                return BitLockerState.Unknown;

            folder = Invoke(shell, "NameSpace", BindingFlags.InvokeMethod, drive);
            item = folder is null ? null : Invoke(folder, "Self", BindingFlags.GetProperty);
            var value = item is null ? null : Invoke(item, "ExtendedProperty", BindingFlags.InvokeMethod, ProtectionProperty);
            return Map(value);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the BitLocker state of the Windows drive: {ex.Message}");
            return BitLockerState.Unknown;
        }
        finally
        {
            Release(item);
            Release(folder);
            Release(shell);
        }
    }

    /// <summary>
    /// Values as File Explorer uses them: 1 on, 2 off (not encrypted), 3 encrypting, 4 decrypting, 5 suspended,
    /// 6 on and locked, 8 waiting for activation. Decrypting and waiting for activation stay Unknown on purpose:
    /// the step remains, and suspending is harmless.
    /// </summary>
    private static BitLockerState Map(object? value)
    {
        int code;
        try
        {
            code = value is null or DBNull ? -1 : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return BitLockerState.Unknown;
        }

        return code switch
        {
            1 or 3 or 6 => BitLockerState.On,
            5 => BitLockerState.Suspended,
            2 => BitLockerState.NotEncrypted,
            _ => BitLockerState.Unknown,
        };
    }

    private static object? Invoke(object target, string member, BindingFlags flags, params object[] arguments) =>
        target.GetType().InvokeMember(member, flags, binder: null, target, arguments.Length == 0 ? null : arguments,
            System.Globalization.CultureInfo.InvariantCulture);

    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.FinalReleaseComObject(comObject);
    }
}
