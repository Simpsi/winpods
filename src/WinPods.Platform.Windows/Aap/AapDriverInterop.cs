using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinPods.Platform.Windows.Interop;

// ──────────────────────────────────────────────────────────────────────────────
// C# mirror of driver/WinPodsAap/Public.h (interface version 1) plus the cfgmgr32/kernel32 calls the bridge needs.
// Keep this file in sync with Public.h: the driver pins the sizes and IOCTL codes with C_ASSERT, this file pins
// them with the explicit layouts below and the checks in AapDriverInterop's static constructor.
// See docs/DRIVER.md §2.2 for the IOCTL behaviour.
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// WINPODS_AAP_CONNECT_IN (16 bytes).
/// <code>
/// Offset Size Type      Field
///  0     4    ULONG     Size              = 16
///  4     4    ULONG     Flags             WINPODS_AAP_CONNECT_FLAG_*
///  8     8    ULONGLONG BluetoothAddress  expected remote BTH_ADDR, 0 = this devnode's device
/// </code>
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct AapConnectIn
{
    [FieldOffset(0)] public uint Size;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public ulong BluetoothAddress;
}

/// <summary>WINPODS_AAP_CHANNEL_STATE.</summary>
internal enum AapChannelState : uint
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Disconnecting = 3,
}

/// <summary>
/// WINPODS_AAP_STATUS (40 bytes).
/// <code>
/// Offset Size Type      Field
///  0     4    ULONG     Size              = 40
///  4     4    ULONG     InterfaceVersion  WINPODS_AAP_INTERFACE_VERSION (1)
///  8     4    ULONG     State             WINPODS_AAP_CHANNEL_STATE
/// 12     4    LONG      LastStatus        NTSTATUS of the last channel event
/// 16     8    ULONGLONG RemoteAddress     BTH_ADDR of this devnode's AirPods (0 = unknown)
/// 24     2    USHORT    Psm               0x1001
/// 26     2    USHORT    InMtu             negotiated, 0 when not connected
/// 28     2    USHORT    OutMtu            negotiated, 0 when not connected
/// 30     2    USHORT    Reserved
/// 32     4    ULONG     PacketsSent       since the channel was opened
/// 36     4    ULONG     PacketsReceived   since the channel was opened
/// </code>
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 40)]
internal struct AapStatus
{
    [FieldOffset(0)] public uint Size;
    [FieldOffset(4)] public uint InterfaceVersion;
    [FieldOffset(8)] public AapChannelState State;
    [FieldOffset(12)] public int LastStatus;
    [FieldOffset(16)] public ulong RemoteAddress;
    [FieldOffset(24)] public ushort Psm;
    [FieldOffset(26)] public ushort InMtu;
    [FieldOffset(28)] public ushort OutMtu;
    [FieldOffset(30)] public ushort Reserved;
    [FieldOffset(32)] public uint PacketsSent;
    [FieldOffset(36)] public uint PacketsReceived;
}

internal static partial class AapDriverInterop
{
    /// <summary>GUID_DEVINTERFACE_WINPODS_AAP.</summary>
    public static readonly Guid InterfaceGuid = new("a049fdf2-309e-496e-a914-5206f78f740c");

    /// <summary>Service key name of the driver (WinPodsAap.inf, AddService).</summary>
    public const string ServiceName = "WinPodsAap";

    public const uint InterfaceVersion = 1;
    public const ushort Psm = 0x1001;

    /// <summary>WINPODS_AAP_MAX_PACKET_SIZE: SEND accepts 1..this, RECEIVE needs an output buffer of at least this.</summary>
    public const int MaxPacketSize = 2048;

    public const uint ConnectFlagRequireAcl = 0x00000001;

    // CTL_CODE(0x8A50, function, METHOD_BUFFERED, access) = (0x8A50 << 16) | (access << 14) | (function << 2) | 0
    public const uint IoctlConnect = 0x8A50E000;    // 0x800, FILE_READ_ACCESS | FILE_WRITE_ACCESS
    public const uint IoctlSend = 0x8A50A004;       // 0x801, FILE_WRITE_ACCESS
    public const uint IoctlReceive = 0x8A506008;    // 0x802, FILE_READ_ACCESS
    public const uint IoctlDisconnect = 0x8A50E00C; // 0x803, FILE_READ_ACCESS | FILE_WRITE_ACCESS
    public const uint IoctlGetStatus = 0x8A506010;  // 0x804, FILE_READ_ACCESS

    // NTSTATUS values reported in AapStatus.LastStatus (docs/DRIVER.md §2.2).
    public const int StatusLocalDisconnect = unchecked((int)0xC000013B);
    public const int StatusRemoteDisconnect = unchecked((int)0xC000013C);

    // Win32 errors.
    public const int ErrorSuccess = 0;
    public const int ErrorFileNotFound = 2;
    public const int ErrorAccessDenied = 5;
    public const int ErrorInvalidHandle = 6;
    public const int ErrorSharingViolation = 32;
    public const int ErrorOperationAborted = 995;
    public const int ErrorIoPending = 997;
    public const int ErrorDeviceNotConnected = 1167;
    public const int ErrorTimeout = 1460;

    static AapDriverInterop()
    {
        // Same checks as the driver's C_ASSERTs; a mismatch is a programming error, so fail loudly in debug builds.
        System.Diagnostics.Debug.Assert(Unsafe.SizeOf<AapConnectIn>() == 16, "WINPODS_AAP_CONNECT_IN must be 16 bytes");
        System.Diagnostics.Debug.Assert(Unsafe.SizeOf<AapStatus>() == 40, "WINPODS_AAP_STATUS must be 40 bytes");
        System.Diagnostics.Debug.Assert(IoctlConnect == CtlCode(0x800, 3), "IOCTL_WINPODS_AAP_CONNECT");
        System.Diagnostics.Debug.Assert(IoctlSend == CtlCode(0x801, 2), "IOCTL_WINPODS_AAP_SEND");
        System.Diagnostics.Debug.Assert(IoctlReceive == CtlCode(0x802, 1), "IOCTL_WINPODS_AAP_RECEIVE");
        System.Diagnostics.Debug.Assert(IoctlDisconnect == CtlCode(0x803, 3), "IOCTL_WINPODS_AAP_DISCONNECT");
        System.Diagnostics.Debug.Assert(IoctlGetStatus == CtlCode(0x804, 1), "IOCTL_WINPODS_AAP_GET_STATUS");
    }

    private static uint CtlCode(uint function, uint access) => (0x8A50u << 16) | (access << 14) | (function << 2);
}

internal static partial class AapDriverInterop
{
    /// <summary>How long a cancelled request may take to complete before its buffers are abandoned to the kernel.</summary>
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(2);

    private const uint CrSuccess = 0x00;
    private const uint CrBufferSmall = 0x1A;
    private const uint CmGetDeviceInterfaceListPresent = 0x0;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorInvalidData = 13;

    /// <summary>Symbolic links of all present and enabled WinPods AAP interface instances (one per paired AirPods).</summary>
    /// <returns>The CONFIGRET code; 0 on success.</returns>
    public static unsafe uint GetInterfacePaths(out List<string> paths)
    {
        paths = new List<string>();
        var guid = InterfaceGuid;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint length = 0;
            var cr = CM_Get_Device_Interface_List_Size(&length, &guid, null, CmGetDeviceInterfaceListPresent);
            if (cr != CrSuccess)
                return cr;
            if (length <= 1)
                return CrSuccess; // Empty multi-sz: just the terminating NUL.

            var buffer = new char[length];
            fixed (char* p = buffer)
                cr = CM_Get_Device_Interface_List(&guid, null, p, length, CmGetDeviceInterfaceListPresent);
            if (cr == CrBufferSmall)
                continue; // An interface arrived between the two calls.
            if (cr != CrSuccess)
                return cr;

            paths.AddRange(new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries));
            return CrSuccess;
        }
        return CrBufferSmall;
    }

    /// <summary>Opens an interface instance for overlapped I/O. The device is exclusive: one handle at a time.</summary>
    public static SafeFileHandle? Open(string path, out int error)
    {
        var handle = CreateFile(path, GenericRead | GenericWrite, 0, 0, OpenExisting, FileFlagOverlapped, 0);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return null;
        }
        error = ErrorSuccess;
        return handle;
    }

    public static int GetStatus(SafeFileHandle handle, out AapStatus status)
    {
        status = default;
        Span<byte> buffer = stackalloc byte[Unsafe.SizeOf<AapStatus>()];
        var error = Ioctl(handle, IoctlGetStatus, ReadOnlySpan<byte>.Empty, buffer, out var bytes, StatusTimeout);
        if (error != ErrorSuccess)
            return error;
        if (bytes < buffer.Length)
            return ErrorInvalidData;
        status = MemoryMarshal.Read<AapStatus>(buffer);
        return status.Size >= buffer.Length ? ErrorSuccess : ErrorInvalidData;
    }

    /// <summary>IOCTL_WINPODS_AAP_CONNECT with <see cref="ConnectFlagRequireAcl"/> (never page the AirPods).</summary>
    public static int Connect(SafeFileHandle handle, ulong address, TimeSpan timeout, CancellationToken ct)
    {
        var request = new AapConnectIn
        {
            Size = (uint)Unsafe.SizeOf<AapConnectIn>(),
            Flags = ConnectFlagRequireAcl,
            BluetoothAddress = address,
        };
        Span<byte> input = stackalloc byte[Unsafe.SizeOf<AapConnectIn>()];
        MemoryMarshal.Write(input, in request);
        return Ioctl(handle, IoctlConnect, input, Span<byte>.Empty, out _, timeout, ct);
    }

    /// <summary>Cancels every pending request on <paramref name="handle"/> (all threads). Safe on a closed handle.</summary>
    public static void CancelAll(SafeFileHandle handle)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            CancelIoEx(handle.DangerousGetHandle(), 0);
        }
        catch (ObjectDisposedException)
        {
            // Already closed: closing cancelled everything.
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    public static string DescribeError(int error) =>
        $"{new System.ComponentModel.Win32Exception(error).Message} (Win32 error {error})";

    public static string DescribeNtStatus(int status) => status switch
    {
        0 => "STATUS_SUCCESS",
        StatusLocalDisconnect => "STATUS_LOCAL_DISCONNECT",
        StatusRemoteDisconnect => "STATUS_REMOTE_DISCONNECT (the AirPods closed the channel)",
        _ => $"NTSTATUS 0x{status:X8}",
    };
}

internal static partial class AapDriverInterop
{
    /// <summary>
    /// Issues one METHOD_BUFFERED IOCTL on an overlapped handle and blocks the calling thread until it completes.
    /// <para>
    /// Buffers and the OVERLAPPED live in native memory, because the I/O manager writes the output and the status
    /// block at completion time. On timeout or cancellation the request is cancelled with CancelIoEx and awaited;
    /// if the driver does not complete it within <see cref="CancelGrace"/>, the native memory is deliberately
    /// leaked instead of freed under the kernel's feet. The handle is ref-counted for the whole call, so a
    /// concurrent <see cref="SafeHandle.Dispose()"/> only closes it once this request has finished.
    /// </para>
    /// </summary>
    /// <returns>0 on success, otherwise a Win32 error (<see cref="ErrorTimeout"/> on timeout,
    /// <see cref="ErrorOperationAborted"/> when cancelled, <see cref="ErrorInvalidHandle"/> when the handle is closed).</returns>
    public static unsafe int Ioctl(SafeFileHandle handle, uint code, ReadOnlySpan<byte> input, Span<byte> output,
        out int bytesReturned, TimeSpan timeout, CancellationToken ct = default)
    {
        bytesReturned = 0;
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
        }
        catch (ObjectDisposedException)
        {
            return ErrorInvalidHandle;
        }
        if (!added)
            return ErrorInvalidHandle;

        var release = true; // false = the kernel may still own the native buffers.
        NativeOverlapped* overlapped = null;
        byte* inBuffer = null;
        byte* outBuffer = null;
        var done = new ManualResetEvent(false);
        try
        {
            overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            if (!input.IsEmpty)
            {
                inBuffer = (byte*)NativeMemory.Alloc((nuint)input.Length);
                input.CopyTo(new Span<byte>(inBuffer, input.Length));
            }
            if (!output.IsEmpty)
                outBuffer = (byte*)NativeMemory.AllocZeroed((nuint)output.Length);
            overlapped->EventHandle = done.SafeWaitHandle.DangerousGetHandle();

            var raw = handle.DangerousGetHandle();
            if (!DeviceIoControl(raw, code, inBuffer, (uint)input.Length, outBuffer, (uint)output.Length, null, overlapped))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != ErrorIoPending)
                    return error; // Failed before it was queued: nothing pending.
            }

            if (!WaitForCompletion(done, raw, (nint)overlapped, timeout, ct, out var timedOut))
            {
                release = false;
                return ErrorTimeout;
            }

            if (!GetOverlappedResult(raw, overlapped, out var transferred, false))
            {
                var error = Marshal.GetLastPInvokeError();
                return timedOut && error == ErrorOperationAborted ? ErrorTimeout : error;
            }

            // METHOD_BUFFERED never reports more than the output length; clamp anyway.
            var count = (int)Math.Min(transferred, (uint)output.Length);
            if (count > 0)
                new ReadOnlySpan<byte>(outBuffer, count).CopyTo(output);
            bytesReturned = count;
            return ErrorSuccess;
        }
        finally
        {
            if (release)
            {
                NativeMemory.Free(overlapped);
                NativeMemory.Free(inBuffer);
                NativeMemory.Free(outBuffer);
            }
            // Safe even while a request is pending: the kernel holds its own reference to the event object.
            done.Dispose();
            handle.DangerousRelease();
        }
    }

    /// <returns>True once the request has completed; false if it is still pending after cancel + grace period.</returns>
    private static bool WaitForCompletion(ManualResetEvent done, nint handle, nint overlapped, TimeSpan timeout,
        CancellationToken ct, out bool timedOut)
    {
        timedOut = false;
        // Disposing the registration waits for a running callback, so CancelIoEx never sees a freed OVERLAPPED.
        using (ct.Register(() => CancelIoEx(handle, overlapped)))
        {
            if (done.WaitOne(timeout))
                return true;
            timedOut = true;
            CancelIoEx(handle, overlapped);
        }
        return done.WaitOne(CancelGrace);
    }

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", ExactSpelling = true)]
    private static extern unsafe uint CM_Get_Device_Interface_List_Size(uint* length, Guid* interfaceClassGuid,
        char* deviceId, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", ExactSpelling = true)]
    private static extern unsafe uint CM_Get_Device_Interface_List(Guid* interfaceClassGuid, char* deviceId,
        char* buffer, uint bufferLength, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool DeviceIoControl(nint device, uint ioControlCode, void* inBuffer, uint inBufferSize,
        void* outBuffer, uint outBufferSize, uint* bytesReturned, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetOverlappedResult(nint file, NativeOverlapped* overlapped,
        out uint bytesTransferred, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(nint file, nint overlapped);
}
