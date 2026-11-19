/*++

Module Name:

    Public.h

Abstract:

    Interface shared between the WinPods AAP kernel driver (WinPodsAap.sys) and user mode
    (DriverAapTransport in WinPods.Platform.Windows). See docs/DRIVER.md for the full contract.

    Kernel mode: include after <ntddk.h>.
    User mode:   include after <windows.h> and <winioctl.h>; include <initguid.h> first in exactly one
                 translation unit if you need the GUID definitions.

    Every structure has a fixed, naturally aligned layout so it can be mirrored with
    [StructLayout(LayoutKind.Sequential)] in C#. Sizes are checked with C_ASSERT in the driver.

--*/

#pragma once

//
// Device interface exposed by every WinPods AAP devnode (one per paired AirPods).
// {a049fdf2-309e-496e-a914-5206f78f740c}
//
DEFINE_GUID(GUID_DEVINTERFACE_WINPODS_AAP,
    0xa049fdf2, 0x309e, 0x496e, 0xa9, 0x14, 0x52, 0x06, 0xf7, 0x8f, 0x74, 0x0c);

//
// SDP service class UUID of the AirPods "AAP Server" record. BthEnum enumerates a devnode with the
// compatible id BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a} for it, which our INF matches.
// {74ec2172-0bad-4d01-8f77-997b2be0722a}
//
DEFINE_GUID(WINPODS_AAP_SERVICE_UUID,
    0x74ec2172, 0x0bad, 0x4d01, 0x8f, 0x77, 0x99, 0x7b, 0x2b, 0xe0, 0x72, 0x2a);

//
// L2CAP PSM of the Apple Accessory Protocol channel.
//
#define WINPODS_AAP_PSM                     0x1001

//
// Bumped whenever an IOCTL or structure changes incompatibly. Reported by IOCTL_WINPODS_AAP_GET_STATUS.
//
#define WINPODS_AAP_INTERFACE_VERSION       1

//
// Largest L2CAP SDU the driver hands to user mode. IOCTL_WINPODS_AAP_RECEIVE requires an output buffer
// of at least this size so a packet can never be truncated. Must be >= WINPODS_AAP_RECEIVE_MTU.
// IOCTL_WINPODS_AAP_SEND accepts 1..WINPODS_AAP_MAX_PACKET_SIZE bytes (and at most the negotiated
// outbound MTU).
//
#define WINPODS_AAP_MAX_PACKET_SIZE         2048

//
// Inbound MTU the driver proposes when opening the channel (Android and other AAP implementations use
// 1691; the AirPods only publish some services when the MTU is large enough).
//
#define WINPODS_AAP_RECEIVE_MTU             1691

//
// Custom device type (0x8000-0xFFFF are reserved for vendors).
//
#define WINPODS_AAP_DEVICE_TYPE             0x8A50

//
// CONNECT    in:  WINPODS_AAP_CONNECT_IN        out: none
//            Opens the L2CAP channel to PSM 0x1001. Pended until the channel is open or the open fails.
//            Cancel with CancelIoEx. Only one handle may be open at a time (exclusive device).
// SEND       in:  raw AAP packet (1..MAX bytes)  out: none
//            Completes when the Bluetooth stack accepted the packet.
// RECEIVE    in:  none                           out: buffer >= WINPODS_AAP_MAX_PACKET_SIZE
//            Pended until one L2CAP packet arrives; Information = packet length.
//            Fails with an error status when the channel closes (remote disconnect, link loss, removal).
// DISCONNECT in:  none                           out: none
//            Closes the channel; completes when it is closed. Succeeds if already closed.
// GET_STATUS in:  none                           out: WINPODS_AAP_STATUS
//
#define IOCTL_WINPODS_AAP_CONNECT \
    CTL_CODE(WINPODS_AAP_DEVICE_TYPE, 0x800, METHOD_BUFFERED, FILE_READ_ACCESS | FILE_WRITE_ACCESS)  // 0x8A50E000
#define IOCTL_WINPODS_AAP_SEND \
    CTL_CODE(WINPODS_AAP_DEVICE_TYPE, 0x801, METHOD_BUFFERED, FILE_WRITE_ACCESS)                     // 0x8A50A004
#define IOCTL_WINPODS_AAP_RECEIVE \
    CTL_CODE(WINPODS_AAP_DEVICE_TYPE, 0x802, METHOD_BUFFERED, FILE_READ_ACCESS)                      // 0x8A506008
#define IOCTL_WINPODS_AAP_DISCONNECT \
    CTL_CODE(WINPODS_AAP_DEVICE_TYPE, 0x803, METHOD_BUFFERED, FILE_READ_ACCESS | FILE_WRITE_ACCESS)  // 0x8A50E00C
#define IOCTL_WINPODS_AAP_GET_STATUS \
    CTL_CODE(WINPODS_AAP_DEVICE_TYPE, 0x804, METHOD_BUFFERED, FILE_READ_ACCESS)                      // 0x8A506010

//
// WINPODS_AAP_CONNECT_IN.Flags
//
// Fail with STATUS_DEVICE_NOT_CONNECTED instead of paging the AirPods when Windows has no ACL link to
// them. Without it, the Bluetooth stack creates the link itself, which can pull the AirPods away from
// another host (e.g. a phone). DriverAapTransport should always set it.
//
#define WINPODS_AAP_CONNECT_FLAG_REQUIRE_ACL    0x00000001
#define WINPODS_AAP_CONNECT_VALID_FLAGS         (WINPODS_AAP_CONNECT_FLAG_REQUIRE_ACL)

typedef struct _WINPODS_AAP_CONNECT_IN {
    ULONG     Size;              // must be sizeof(WINPODS_AAP_CONNECT_IN) = 16
    ULONG     Flags;             // WINPODS_AAP_CONNECT_FLAG_*; unknown bits are rejected
    ULONGLONG BluetoothAddress;  // expected remote address (BTH_ADDR); 0 = the device this devnode belongs to
} WINPODS_AAP_CONNECT_IN, *PWINPODS_AAP_CONNECT_IN;

typedef enum _WINPODS_AAP_CHANNEL_STATE {
    WinPodsAapChannelDisconnected  = 0,
    WinPodsAapChannelConnecting    = 1,
    WinPodsAapChannelConnected     = 2,
    WinPodsAapChannelDisconnecting = 3
} WINPODS_AAP_CHANNEL_STATE;

typedef struct _WINPODS_AAP_STATUS {
    ULONG     Size;              // sizeof(WINPODS_AAP_STATUS) = 40
    ULONG     InterfaceVersion;  // WINPODS_AAP_INTERFACE_VERSION
    ULONG     State;             // WINPODS_AAP_CHANNEL_STATE
    LONG      LastStatus;        // NTSTATUS of the last channel event (open, close, remote disconnect)
    ULONGLONG RemoteAddress;     // BTH_ADDR of the AirPods this devnode belongs to (0 = unknown)
    USHORT    Psm;               // WINPODS_AAP_PSM
    USHORT    InMtu;             // negotiated inbound MTU (0 when not connected)
    USHORT    OutMtu;            // negotiated outbound MTU (0 when not connected)
    USHORT    Reserved;
    ULONG     PacketsSent;       // since the channel was opened
    ULONG     PacketsReceived;   // since the channel was opened
} WINPODS_AAP_STATUS, *PWINPODS_AAP_STATUS;
