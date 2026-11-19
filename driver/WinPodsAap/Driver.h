/*++

Module Name:

    Driver.h

Abstract:

    Internal declarations of the WinPods AAP L2CAP profile driver.

    The driver is the function driver for the devnode BthEnum creates for the AirPods "AAP Server" SDP
    record (BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}). It opens one outgoing L2CAP channel to
    PSM 0x1001 and exposes it to user mode through GUID_DEVINTERFACE_WINPODS_AAP (see Public.h).

    Channel handling follows the client pattern of Microsoft's "bthecho" sample
    (Windows-driver-samples/bluetooth/bthecho): BRBs are submitted with IOCTL_INTERNAL_BTH_SUBMIT_BRB to
    the default I/O target, and user requests are formatted with their BRB and forwarded so that
    cancellation propagates to the Bluetooth stack.

Environment:

    Kernel mode only.

--*/

#pragma once

#include <ntddk.h>
#include <wdf.h>
#include <initguid.h>
#include <ntstrsafe.h>
#include <bthdef.h>
#include <ntintsafe.h>
#include <bthguid.h>
#include <bthioctl.h>
#include <sdpnode.h>
#include <bthddi.h>
#include <bthsdpddi.h>
#include <bthsdpdef.h>

#include "Public.h"

//
// Debug output (view with DebugView or WinDbg; enable with the Debug Print Filter IHVDRIVER mask).
// The first variadic argument is the format string.
//
#define AAP_LOG(Level, ...) \
    DbgPrintEx(DPFLTR_IHVDRIVER_ID, (Level), "WinPodsAap: " __VA_ARGS__)

#define AAP_LOG_ERROR(...)  AAP_LOG(DPFLTR_ERROR_LEVEL, __VA_ARGS__)
#define AAP_LOG_INFO(...)   AAP_LOG(DPFLTR_INFO_LEVEL, __VA_ARGS__)

//
// L2CAP SDUs the Bluetooth stack queues for us while no RECEIVE is pending (MS recommends ~10; the
// AirPods send a burst of notifications right after the handshake).
//
#define AAP_INCOMING_QUEUE_DEPTH        32

//
// Timeout for synchronous requests to BthEnum (device info), in seconds.
//
#define AAP_SYNC_TIMEOUT_SEC            5

typedef struct _AAP_DEVICE_CONTEXT {

    WDFDEVICE                    Device;

    //
    // Default I/O target: the BthEnum PDO. All BRBs go here.
    //
    WDFIOTARGET                  IoTarget;

    //
    // Profile driver DDI (BthAllocateBrb/BthReuseBrb/...), queried in EvtDeviceAdd.
    //
    BTH_PROFILE_DRIVER_INTERFACE BthInterface;
    BOOLEAN                      BthInterfaceReferenced;

    //
    // Manual, non-power-managed queue that parks DISCONNECT requests until the close BRB completes.
    //
    WDFQUEUE                     DisconnectWaitQueue;

    //
    // Preallocated request, BRB and memory for BRB_L2CA_CLOSE_CHANNEL. At most one close is in flight
    // because only the Connected -> Disconnecting transition starts one.
    //
    WDFREQUEST                   CloseRequest;
    BRB                          CloseBrb;
    WDFMEMORY                    CloseBrbMemory;

    //
    // Signaled while State == WinPodsAapChannelDisconnected. Used to wait for channel rundown at
    // PASSIVE_LEVEL (power-down, removal).
    //
    KEVENT                       DisconnectedEvent;

    //
    // ---- Fields below are protected by Lock ----
    //
    WDFSPINLOCK                  Lock;
    BTH_ADDR                     RemoteAddress;      // from IOCTL_INTERNAL_BTHENUM_GET_DEVINFO
    WINPODS_AAP_CHANNEL_STATE    State;
    L2CAP_CHANNEL_HANDLE         ChannelHandle;      // valid while Connected/Disconnecting
    USHORT                       InMtu;
    USHORT                       OutMtu;
    NTSTATUS                     LastStatus;
    WDFFILEOBJECT                OwnerFile;          // handle that issued CONNECT (compared, never dereferenced)
    BOOLEAN                      CloseOnConnect;     // close as soon as the pending open completes

    //
    // Statistics, updated with interlocked operations.
    //
    volatile LONG                PacketsSent;
    volatile LONG                PacketsReceived;

} AAP_DEVICE_CONTEXT, *PAAP_DEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(AAP_DEVICE_CONTEXT, AapGetDeviceContext)

//
// Every framework request delivered to the driver carries a BRB in its context, so CONNECT, SEND and
// RECEIVE never allocate memory on the I/O path.
//
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(BRB, AapGetRequestBrb)

//
// Driver.c
//
DRIVER_INITIALIZE                       DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD               AapEvtDeviceAdd;
EVT_WDF_OBJECT_CONTEXT_CLEANUP          AapEvtDeviceContextCleanup;
EVT_WDF_DEVICE_SELF_MANAGED_IO_INIT     AapEvtDeviceSelfManagedIoInit;
EVT_WDF_DEVICE_SELF_MANAGED_IO_SUSPEND  AapEvtDeviceSelfManagedIoSuspend;
EVT_WDF_DEVICE_SELF_MANAGED_IO_CLEANUP  AapEvtDeviceSelfManagedIoCleanup;
EVT_WDF_FILE_CLEANUP                    AapEvtFileCleanup;

//
// Queue.c
//
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL      AapEvtIoDeviceControl;
EVT_WDF_IO_QUEUE_IO_STOP                AapEvtIoStop;

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AapQueueInitialize(
    _In_ PAAP_DEVICE_CONTEXT Ctx
    );

//
// L2cap.c
//
_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AapChannelInitialize(
    _In_ PAAP_DEVICE_CONTEXT Ctx
    );

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AapBthQueryInterface(
    _In_ PAAP_DEVICE_CONTEXT Ctx
    );

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AapQueryRemoteDeviceInfo(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _Out_ PBTH_DEVICE_INFO Info
    );

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AapChannelOpen(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ WDFREQUEST Request,
    _In_ const WINPODS_AAP_CONNECT_IN* Input
    );

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
AapChannelSend(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ WDFREQUEST Request,
    _In_reads_bytes_(Length) PVOID Buffer,
    _In_ size_t Length
    );

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
AapChannelReceive(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ WDFREQUEST Request,
    _Out_writes_bytes_(WINPODS_AAP_MAX_PACKET_SIZE) PVOID Buffer
    );

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
AapChannelDisconnect(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ WDFREQUEST Request
    );

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
AapChannelGetStatus(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _Out_ PWINPODS_AAP_STATUS Status
    );

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
AapChannelRequestClose(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_opt_ WDFFILEOBJECT OnlyIfOwner,
    _In_ NTSTATUS Reason
    );

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AapChannelShutdown(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ BOOLEAN WaitForPendingOpen
    );
