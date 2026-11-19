/*++

Module Name:

    L2cap.c

Abstract:

    L2CAP channel to the AirPods AAP service (PSM 0x1001): open, close, send, receive.

    Channel state machine (all transitions under Ctx->Lock):

        Disconnected --CONNECT--> Connecting --open ok--> Connected
             ^                        |                       |
             |                        | open failed /         | DISCONNECT, handle cleanup,
             |                        | cancelled             | remote disconnect, power-down,
             |                        v                       v removal
             +----------------- Disconnected <--close done-- Disconnecting

        A close requested while Connecting sets CloseOnConnect; the open completion then moves straight
        to Disconnecting and closes the channel.

    Lifetime rules:
      - CONNECT, SEND and RECEIVE requests are formatted with the BRB in their request context and sent
        to the BthEnum PDO, so user-mode CancelIoEx and EvtIoStop cancel them inside the stack.
      - The close BRB lives in the device context and uses a preallocated request.
      - ReferenceObject = our WDM device object, so bthport keeps it referenced while the channel exists.
      - The channel is always closed (and waited for) before the device goes away; see
        AapChannelShutdown.

Environment:

    Kernel mode only.

--*/

#include "Driver.h"

EVT_WDF_REQUEST_COMPLETION_ROUTINE AapOpenChannelCompletion;
EVT_WDF_REQUEST_COMPLETION_ROUTINE AapCloseChannelCompletion;
EVT_WDF_REQUEST_COMPLETION_ROUTINE AapSendCompletion;
EVT_WDF_REQUEST_COMPLETION_ROUTINE AapReceiveCompletion;

_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
AapIndicationCallback(
    _In_ PVOID Context,
    _In_ INDICATION_CODE Indication,
    _In_ PINDICATION_PARAMETERS Parameters
    );

//
// ---------------------------------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------------------------------
//

_IRQL_requires_max_(DISPATCH_LEVEL)
_Requires_lock_held_(Ctx->Lock)
static VOID
AapEnterDisconnectedLocked(
    _In_ PAAP_DEVICE_CONTEXT Ctx
    )
{
    Ctx->State = WinPodsAapChannelDisconnected;
    Ctx->ChannelHandle = NULL;
    Ctx->InMtu = 0;
    Ctx->OutMtu = 0;
    Ctx->OwnerFile = NULL;
    Ctx->CloseOnConnect = FALSE;
    KeSetEvent(&Ctx->DisconnectedEvent, IO_NO_INCREMENT, FALSE);
}

/*++

    Formats Request as IOCTL_INTERNAL_BTH_SUBMIT_BRB carrying Brb and sends it to the BthEnum PDO.

    Returns a success status if the request was sent (the completion routine will run), otherwise the
    failure status; the caller then still owns the request and must complete it.

--*/
_IRQL_requires_max_(DISPATCH_LEVEL)
static NTSTATUS
AapSendBrbAsync(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ WDFREQUEST Request,
    _In_ PBRB Brb,
    _In_ size_t BrbSize,
    _In_ PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionRoutine
    )
{
    NTSTATUS status;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDFMEMORY memory;

    //
    // The memory object only describes the BRB in the request context; it is a child of the request and
    // goes away with it.
    //
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Request;

    status = WdfMemoryCreatePreallocated(&attributes, Brb, BrbSize, &memory);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = WdfIoTargetFormatRequestForInternalIoctlOthers(
        Ctx->IoTarget,
        Request,
        IOCTL_INTERNAL_BTH_SUBMIT_BRB,
        memory,
        NULL,   // OtherArg1Offset
        NULL,   // OtherArg2
        NULL,   // OtherArg2Offset
        NULL,   // OtherArg4
        NULL);  // OtherArg4Offset
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WdfRequestSetCompletionRoutine(Request, CompletionRoutine, Ctx);

    if (!WdfRequestSend(Request, Ctx->IoTarget, WDF_NO_SEND_OPTIONS)) {
        status = WdfRequestGetStatus(Request);
        return NT_SUCCESS(status) ? STATUS_UNSUCCESSFUL : status;
    }

    return STATUS_SUCCESS;
}

/*++

    Runs when the close BRB completed (or could not be sent): the channel is gone either way.
    Completes every DISCONNECT request that waited for it.

--*/
_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
AapCloseDone(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ NTSTATUS CloseStatus
    )
{
    WDFREQUEST waiting;

    if (!NT_SUCCESS(CloseStatus)) {
        //
        // Typically STATUS_DEVICE_NOT_CONNECTED when the link is already down. Not an error for us.
        //
        AAP_LOG_INFO("close channel returned 0x%08X\n", CloseStatus);
    }

    WdfSpinLockAcquire(Ctx->Lock);
    AapEnterDisconnectedLocked(Ctx);
    WdfSpinLockRelease(Ctx->Lock);

    //
    // DISCONNECT requests are only parked while State != Disconnected, and they are parked under the
    // lock, so after the state change above no new request can enter the queue for this close.
    //
    while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(Ctx->DisconnectWaitQueue, &waiting))) {
        WdfRequestCompleteWithInformation(waiting, STATUS_SUCCESS, 0);
    }
}

/*++

    Sends BRB_L2CA_CLOSE_CHANNEL with the preallocated close request. The caller must have moved the
    state to Disconnecting (which guarantees the close request is idle).

--*/
_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
AapStartClose(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _In_ BTH_ADDR Address,
    _In_ L2CAP_CHANNEL_HANDLE Handle
    )
{
    NTSTATUS status;
    WDF_REQUEST_REUSE_PARAMS reuseParams;
    struct _BRB_L2CA_CLOSE_CHANNEL* brb = (struct _BRB_L2CA_CLOSE_CHANNEL*)&Ctx->CloseBrb;

    WDF_REQUEST_REUSE_PARAMS_INIT(&reuseParams, WDF_REQUEST_REUSE_NO_FLAGS, STATUS_SUCCESS);
    status = WdfRequestReuse(Ctx->CloseRequest, &reuseParams);

    if (NT_SUCCESS(status)) {
        Ctx->BthInterface.BthReuseBrb((PBRB)brb, BRB_L2CA_CLOSE_CHANNEL);
        brb->BtAddress = Address;
        brb->ChannelHandle = Handle;

        status = WdfIoTargetFormatRequestForInternalIoctlOthers(
            Ctx->IoTarget,
            Ctx->CloseRequest,
            IOCTL_INTERNAL_BTH_SUBMIT_BRB,
            Ctx->CloseBrbMemory,
            NULL, NULL, NULL, NULL, NULL);
    }

    if (NT_SUCCESS(status)) {
        WdfRequestSetCompletionRoutine(Ctx->CloseRequest, AapCloseChannelCompletion, Ctx);

        if (WdfRequestSend(Ctx->CloseRequest, Ctx->IoTarget, WDF_NO_SEND_OPTIONS)) {
            return;
        }

        status = WdfRequestGetStatus(Ctx->CloseRequest);
        if (NT_SUCCESS(status)) {
            status = STATUS_UNSUCCESSFUL;
        }
    }

    //
    // Not sent (e.g. the I/O target is already stopped during removal): the completion routine will not
    // run, so finish here. bthport tears down channels of a removed device itself.
    //
    AapCloseDone(Ctx, status);
}

//
// ---------------------------------------------------------------------------------------------------
// Initialization
// ---------------------------------------------------------------------------------------------------
//

_Use_decl_annotations_
NTSTATUS
AapChannelInitialize(
    PAAP_DEVICE_CONTEXT Ctx
    )
{
    NTSTATUS status;
    WDF_OBJECT_ATTRIBUTES attributes;

    Ctx->State = WinPodsAapChannelDisconnected;
    Ctx->LastStatus = STATUS_SUCCESS;
    KeInitializeEvent(&Ctx->DisconnectedEvent, NotificationEvent, TRUE);

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Ctx->Device;

    status = WdfSpinLockCreate(&attributes, &Ctx->Lock);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfSpinLockCreate failed 0x%08X\n", status);
        return status;
    }

    status = WdfRequestCreate(&attributes, Ctx->IoTarget, &Ctx->CloseRequest);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfRequestCreate (close) failed 0x%08X\n", status);
        return status;
    }

    status = WdfMemoryCreatePreallocated(
        &attributes,
        &Ctx->CloseBrb,
        sizeof(struct _BRB_L2CA_CLOSE_CHANNEL),
        &Ctx->CloseBrbMemory);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfMemoryCreatePreallocated (close) failed 0x%08X\n", status);
        return status;
    }

    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS
AapBthQueryInterface(
    PAAP_DEVICE_CONTEXT Ctx
    )
{
    NTSTATUS status;

    status = WdfFdoQueryForInterface(
        Ctx->Device,
        &GUID_BTHDDI_PROFILE_DRIVER_INTERFACE,
        (PINTERFACE)&Ctx->BthInterface,
        sizeof(Ctx->BthInterface),
        BTHDDI_PROFILE_DRIVER_INTERFACE_VERSION_FOR_QI,
        NULL);

    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("query BTHDDI profile driver interface failed 0x%08X\n", status);
        return status;
    }

    Ctx->BthInterfaceReferenced = TRUE;
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS
AapQueryRemoteDeviceInfo(
    PAAP_DEVICE_CONTEXT Ctx,
    PBTH_DEVICE_INFO Info
    )
{
    NTSTATUS status;
    WDF_MEMORY_DESCRIPTOR outputDescriptor;
    WDF_REQUEST_SEND_OPTIONS options;

    RtlZeroMemory(Info, sizeof(*Info));
    WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(&outputDescriptor, Info, sizeof(*Info));

    WDF_REQUEST_SEND_OPTIONS_INIT(&options, WDF_REQUEST_SEND_OPTION_TIMEOUT);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&options, WDF_REL_TIMEOUT_IN_SEC(AAP_SYNC_TIMEOUT_SEC));

    status = WdfIoTargetSendInternalIoctlSynchronously(
        Ctx->IoTarget,
        NULL,
        IOCTL_INTERNAL_BTHENUM_GET_DEVINFO,
        NULL,
        &outputDescriptor,
        &options,
        NULL);

    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("IOCTL_INTERNAL_BTHENUM_GET_DEVINFO failed 0x%08X\n", status);
        return status;
    }

    if (Info->address == 0) {
        AAP_LOG_ERROR("BthEnum returned no remote address\n");
        return STATUS_DEVICE_CONFIGURATION_ERROR;
    }

    WdfSpinLockAcquire(Ctx->Lock);
    Ctx->RemoteAddress = Info->address;
    WdfSpinLockRelease(Ctx->Lock);

    return STATUS_SUCCESS;
}

//
// ---------------------------------------------------------------------------------------------------
// CONNECT
// ---------------------------------------------------------------------------------------------------
//

_Use_decl_annotations_
VOID
AapChannelOpen(
    PAAP_DEVICE_CONTEXT Ctx,
    WDFREQUEST Request,
    const WINPODS_AAP_CONNECT_IN* Input
    )
{
    NTSTATUS status;
    BTH_ADDR address;
    BTH_DEVICE_INFO info;
    BOOLEAN needInfo;
    WDFFILEOBJECT file = WdfRequestGetFileObject(Request);
    struct _BRB_L2CA_OPEN_CHANNEL* brb;

    //
    // Refresh the device info when asked to verify the ACL link, or when start-up could not read the
    // remote address.
    //
    WdfSpinLockAcquire(Ctx->Lock);
    needInfo = (Ctx->RemoteAddress == 0);
    WdfSpinLockRelease(Ctx->Lock);

    if (needInfo || (Input->Flags & WINPODS_AAP_CONNECT_FLAG_REQUIRE_ACL) != 0) {
        status = AapQueryRemoteDeviceInfo(Ctx, &info);
        if (!NT_SUCCESS(status)) {
            status = STATUS_DEVICE_NOT_READY;
            goto Complete;
        }

        if ((Input->Flags & WINPODS_AAP_CONNECT_FLAG_REQUIRE_ACL) != 0 && (info.flags & BDIF_CONNECTED) == 0) {
            //
            // Opening the channel would page the AirPods and could pull them away from another host.
            //
            status = STATUS_DEVICE_NOT_CONNECTED;
            goto Complete;
        }
    }

    WdfSpinLockAcquire(Ctx->Lock);

    address = Ctx->RemoteAddress;

    if (Input->BluetoothAddress != 0 && Input->BluetoothAddress != address) {
        //
        // The caller opened the devnode of a different paired AirPods.
        //
        WdfSpinLockRelease(Ctx->Lock);
        status = STATUS_INVALID_PARAMETER;
        goto Complete;
    }

    if (Ctx->State == WinPodsAapChannelConnected && Ctx->OwnerFile == file) {
        WdfSpinLockRelease(Ctx->Lock);
        status = STATUS_SUCCESS;
        goto Complete;
    }

    if (Ctx->State != WinPodsAapChannelDisconnected) {
        WdfSpinLockRelease(Ctx->Lock);
        status = STATUS_INVALID_DEVICE_STATE;
        goto Complete;
    }

    Ctx->State = WinPodsAapChannelConnecting;
    Ctx->OwnerFile = file;
    Ctx->CloseOnConnect = FALSE;
    KeClearEvent(&Ctx->DisconnectedEvent);

    WdfSpinLockRelease(Ctx->Lock);

    InterlockedExchange(&Ctx->PacketsSent, 0);
    InterlockedExchange(&Ctx->PacketsReceived, 0);

    brb = (struct _BRB_L2CA_OPEN_CHANNEL*)AapGetRequestBrb(Request);
    Ctx->BthInterface.BthReuseBrb((PBRB)brb, BRB_L2CA_OPEN_CHANNEL);

    brb->BtAddress = address;
    brb->Psm = WINPODS_AAP_PSM;
    brb->ChannelFlags = CF_ROLE_EITHER;

    //
    // Basic mode (no ERTM). Other AAP implementations report that the AirPods run AAP in Basic mode.
    // ConfigOut: range we accept for the outbound half (our packets are tiny).
    // ConfigIn:  MTU we propose for the inbound half.
    //
    brb->ConfigOut.Flags = CFG_MTU;
    brb->ConfigOut.Mtu.Max = L2CAP_DEFAULT_MTU;
    brb->ConfigOut.Mtu.Min = L2CAP_MIN_MTU;
    brb->ConfigOut.Mtu.Preferred = L2CAP_DEFAULT_MTU;

    brb->ConfigIn.Flags = CFG_MTU;
    brb->ConfigIn.Mtu.Max = WINPODS_AAP_RECEIVE_MTU;
    brb->ConfigIn.Mtu.Min = L2CAP_MIN_MTU;
    brb->ConfigIn.Mtu.Preferred = WINPODS_AAP_RECEIVE_MTU;

    brb->CallbackFlags = CALLBACK_DISCONNECT;
    brb->Callback = AapIndicationCallback;
    brb->CallbackContext = Ctx;
    brb->ReferenceObject = (PVOID)WdfDeviceWdmGetDeviceObject(Ctx->Device);
    brb->IncomingQueueDepth = AAP_INCOMING_QUEUE_DEPTH;

    status = AapSendBrbAsync(Ctx, Request, (PBRB)brb, sizeof(*brb), AapOpenChannelCompletion);
    if (NT_SUCCESS(status)) {
        return;
    }

    AAP_LOG_ERROR("sending open channel BRB failed 0x%08X\n", status);

    WdfSpinLockAcquire(Ctx->Lock);
    Ctx->LastStatus = status;
    AapEnterDisconnectedLocked(Ctx);
    WdfSpinLockRelease(Ctx->Lock);

Complete:
    WdfRequestCompleteWithInformation(Request, status, 0);
}

_Use_decl_annotations_
VOID
AapOpenChannelCompletion(
    WDFREQUEST Request,
    WDFIOTARGET Target,
    PWDF_REQUEST_COMPLETION_PARAMS Params,
    WDFCONTEXT Context
    )
{
    PAAP_DEVICE_CONTEXT ctx = (PAAP_DEVICE_CONTEXT)Context;
    struct _BRB_L2CA_OPEN_CHANNEL* brb = (struct _BRB_L2CA_OPEN_CHANNEL*)AapGetRequestBrb(Request);
    NTSTATUS status = Params->IoStatus.Status;
    BOOLEAN closeNow = FALSE;
    BTH_ADDR address = 0;
    L2CAP_CHANNEL_HANDLE handle = NULL;

    UNREFERENCED_PARAMETER(Target);

    WdfSpinLockAcquire(ctx->Lock);

    ctx->LastStatus = status;

    if (NT_SUCCESS(status)) {
        ctx->ChannelHandle = brb->ChannelHandle;
        ctx->InMtu = brb->InResults.Params.Mtu;
        ctx->OutMtu = brb->OutResults.Params.Mtu;

        if (ctx->CloseOnConnect) {
            //
            // The owning handle went away, the device is shutting down, or the remote already
            // disconnected while the open was in flight.
            //
            ctx->State = WinPodsAapChannelDisconnecting;
            ctx->CloseOnConnect = FALSE;
            address = ctx->RemoteAddress;
            handle = ctx->ChannelHandle;
            closeNow = TRUE;
            status = STATUS_CANCELLED;
        }
        else {
            ctx->State = WinPodsAapChannelConnected;
        }
    }
    else {
        AapEnterDisconnectedLocked(ctx);
    }

    WdfSpinLockRelease(ctx->Lock);

    if (closeNow) {
        AapStartClose(ctx, address, handle);
    }

    AAP_LOG_INFO("open channel completed 0x%08X\n", Params->IoStatus.Status);

    //
    // Always complete with explicit Information = 0: CONNECT has no output, and a stale value from the
    // lower driver must never make the I/O manager copy bytes back to user mode.
    //
    WdfRequestCompleteWithInformation(Request, status, 0);
}

//
// ---------------------------------------------------------------------------------------------------
// SEND / RECEIVE
// ---------------------------------------------------------------------------------------------------
//

_IRQL_requires_max_(DISPATCH_LEVEL)
static NTSTATUS
AapGetOpenChannel(
    _In_ PAAP_DEVICE_CONTEXT Ctx,
    _Out_ BTH_ADDR* Address,
    _Out_ L2CAP_CHANNEL_HANDLE* Handle,
    _Out_ USHORT* OutMtu
    )
{
    NTSTATUS status = STATUS_SUCCESS;

    WdfSpinLockAcquire(Ctx->Lock);

    if (Ctx->State == WinPodsAapChannelConnected) {
        *Address = Ctx->RemoteAddress;
        *Handle = Ctx->ChannelHandle;
        *OutMtu = Ctx->OutMtu;
    }
    else {
        *Address = 0;
        *Handle = NULL;
        *OutMtu = 0;
        status = STATUS_DEVICE_NOT_CONNECTED;
    }

    WdfSpinLockRelease(Ctx->Lock);

    //
    // The channel can still close after we drop the lock. bthport validates the handle and fails the
    // transfer, which user mode sees as a failed SEND/RECEIVE.
    //
    return status;
}

_Use_decl_annotations_
VOID
AapChannelSend(
    PAAP_DEVICE_CONTEXT Ctx,
    WDFREQUEST Request,
    PVOID Buffer,
    size_t Length
    )
{
    NTSTATUS status;
    BTH_ADDR address;
    L2CAP_CHANNEL_HANDLE handle;
    USHORT outMtu;
    struct _BRB_L2CA_ACL_TRANSFER* brb;

    status = AapGetOpenChannel(Ctx, &address, &handle, &outMtu);
    if (!NT_SUCCESS(status)) {
        goto Complete;
    }

    //
    // Length is already limited to 1..WINPODS_AAP_MAX_PACKET_SIZE by the IOCTL dispatcher.
    //
    if (outMtu != 0 && Length > outMtu) {
        status = STATUS_INVALID_BUFFER_SIZE;
        goto Complete;
    }

    brb = (struct _BRB_L2CA_ACL_TRANSFER*)AapGetRequestBrb(Request);
    Ctx->BthInterface.BthReuseBrb((PBRB)brb, BRB_L2CA_ACL_TRANSFER);

    brb->BtAddress = address;
    brb->ChannelHandle = handle;
    brb->TransferFlags = ACL_TRANSFER_DIRECTION_OUT;
    brb->BufferMDL = NULL;
    brb->Buffer = Buffer;               // METHOD_BUFFERED system buffer: non-paged
    brb->BufferSize = (ULONG)Length;

    status = AapSendBrbAsync(Ctx, Request, (PBRB)brb, sizeof(*brb), AapSendCompletion);
    if (NT_SUCCESS(status)) {
        return;
    }

Complete:
    WdfRequestCompleteWithInformation(Request, status, 0);
}

_Use_decl_annotations_
VOID
AapSendCompletion(
    WDFREQUEST Request,
    WDFIOTARGET Target,
    PWDF_REQUEST_COMPLETION_PARAMS Params,
    WDFCONTEXT Context
    )
{
    PAAP_DEVICE_CONTEXT ctx = (PAAP_DEVICE_CONTEXT)Context;
    NTSTATUS status = Params->IoStatus.Status;

    UNREFERENCED_PARAMETER(Target);

    if (NT_SUCCESS(status)) {
        InterlockedIncrement(&ctx->PacketsSent);
    }

    //
    // SEND has no output: Information must stay 0 (METHOD_BUFFERED copies Information bytes back).
    //
    WdfRequestCompleteWithInformation(Request, status, 0);
}

_Use_decl_annotations_
VOID
AapChannelReceive(
    PAAP_DEVICE_CONTEXT Ctx,
    WDFREQUEST Request,
    PVOID Buffer
    )
{
    NTSTATUS status;
    BTH_ADDR address;
    L2CAP_CHANNEL_HANDLE handle;
    USHORT outMtu;
    struct _BRB_L2CA_ACL_TRANSFER* brb;

    status = AapGetOpenChannel(Ctx, &address, &handle, &outMtu);
    if (!NT_SUCCESS(status)) {
        goto Complete;
    }

    brb = (struct _BRB_L2CA_ACL_TRANSFER*)AapGetRequestBrb(Request);
    Ctx->BthInterface.BthReuseBrb((PBRB)brb, BRB_L2CA_ACL_TRANSFER);

    brb->BtAddress = address;
    brb->ChannelHandle = handle;
    brb->TransferFlags = ACL_TRANSFER_DIRECTION_IN | ACL_SHORT_TRANSFER_OK;
    brb->BufferMDL = NULL;
    brb->Buffer = Buffer;               // >= WINPODS_AAP_MAX_PACKET_SIZE bytes, checked by the dispatcher
    brb->BufferSize = WINPODS_AAP_MAX_PACKET_SIZE;

    //
    // Pends in the Bluetooth stack until one L2CAP SDU arrives, the channel closes, or the request is
    // cancelled (CancelIoEx from user mode, EvtIoStop on power-down/removal).
    //
    status = AapSendBrbAsync(Ctx, Request, (PBRB)brb, sizeof(*brb), AapReceiveCompletion);
    if (NT_SUCCESS(status)) {
        return;
    }

Complete:
    WdfRequestCompleteWithInformation(Request, status, 0);
}

_Use_decl_annotations_
VOID
AapReceiveCompletion(
    WDFREQUEST Request,
    WDFIOTARGET Target,
    PWDF_REQUEST_COMPLETION_PARAMS Params,
    WDFCONTEXT Context
    )
{
    PAAP_DEVICE_CONTEXT ctx = (PAAP_DEVICE_CONTEXT)Context;
    struct _BRB_L2CA_ACL_TRANSFER* brb = (struct _BRB_L2CA_ACL_TRANSFER*)AapGetRequestBrb(Request);
    NTSTATUS status = Params->IoStatus.Status;
    size_t information = 0;

    UNREFERENCED_PARAMETER(Target);

    if (NT_SUCCESS(status)) {
        //
        // BufferSize now holds the number of bytes received. Never report more than the buffer we passed
        // down: Information is what the I/O manager copies to the user buffer.
        //
        if (brb->BufferSize <= WINPODS_AAP_MAX_PACKET_SIZE) {
            information = brb->BufferSize;
            InterlockedIncrement(&ctx->PacketsReceived);
        }
        else {
            AAP_LOG_ERROR("receive reported %lu bytes, buffer is %lu\n",
                brb->BufferSize, (ULONG)WINPODS_AAP_MAX_PACKET_SIZE);
            status = STATUS_DEVICE_PROTOCOL_ERROR;
        }
    }

    WdfRequestCompleteWithInformation(Request, status, information);
}

//
// ---------------------------------------------------------------------------------------------------
// DISCONNECT / close paths
// ---------------------------------------------------------------------------------------------------
//

_Use_decl_annotations_
VOID
AapChannelDisconnect(
    PAAP_DEVICE_CONTEXT Ctx,
    WDFREQUEST Request
    )
{
    NTSTATUS status = STATUS_SUCCESS;
    BOOLEAN startClose = FALSE;
    BOOLEAN parked = FALSE;
    BTH_ADDR address = 0;
    L2CAP_CHANNEL_HANDLE handle = NULL;

    WdfSpinLockAcquire(Ctx->Lock);

    switch (Ctx->State) {

    case WinPodsAapChannelDisconnected:
        status = STATUS_SUCCESS;
        break;

    case WinPodsAapChannelConnecting:
        //
        // Cancel the pending CONNECT (CancelIoEx) instead.
        //
        status = STATUS_INVALID_DEVICE_STATE;
        break;

    case WinPodsAapChannelConnected:
        Ctx->State = WinPodsAapChannelDisconnecting;
        Ctx->LastStatus = STATUS_LOCAL_DISCONNECT;
        address = Ctx->RemoteAddress;
        handle = Ctx->ChannelHandle;
        startClose = TRUE;
        status = WdfRequestForwardToIoQueue(Request, Ctx->DisconnectWaitQueue);
        parked = NT_SUCCESS(status);
        break;

    case WinPodsAapChannelDisconnecting:
        status = WdfRequestForwardToIoQueue(Request, Ctx->DisconnectWaitQueue);
        parked = NT_SUCCESS(status);
        break;

    default:
        status = STATUS_INTERNAL_ERROR;
        break;
    }

    WdfSpinLockRelease(Ctx->Lock);

    if (startClose) {
        AapStartClose(Ctx, address, handle);
    }

    if (!parked) {
        WdfRequestCompleteWithInformation(Request, status, 0);
    }
}

_Use_decl_annotations_
VOID
AapCloseChannelCompletion(
    WDFREQUEST Request,
    WDFIOTARGET Target,
    PWDF_REQUEST_COMPLETION_PARAMS Params,
    WDFCONTEXT Context
    )
{
    UNREFERENCED_PARAMETER(Request);
    UNREFERENCED_PARAMETER(Target);

    AapCloseDone((PAAP_DEVICE_CONTEXT)Context, Params->IoStatus.Status);
}

_Use_decl_annotations_
VOID
AapChannelRequestClose(
    PAAP_DEVICE_CONTEXT Ctx,
    WDFFILEOBJECT OnlyIfOwner,
    NTSTATUS Reason
    )
{
    BOOLEAN startClose = FALSE;
    BTH_ADDR address = 0;
    L2CAP_CHANNEL_HANDLE handle = NULL;

    WdfSpinLockAcquire(Ctx->Lock);

    if (OnlyIfOwner == NULL || Ctx->OwnerFile == OnlyIfOwner) {

        if (Ctx->State == WinPodsAapChannelConnected) {
            Ctx->State = WinPodsAapChannelDisconnecting;
            Ctx->LastStatus = Reason;
            address = Ctx->RemoteAddress;
            handle = Ctx->ChannelHandle;
            startClose = TRUE;
        }
        else if (Ctx->State == WinPodsAapChannelConnecting) {
            Ctx->CloseOnConnect = TRUE;
        }
    }

    WdfSpinLockRelease(Ctx->Lock);

    if (startClose) {
        AapStartClose(Ctx, address, handle);
    }
}

_Use_decl_annotations_
VOID
AapChannelShutdown(
    PAAP_DEVICE_CONTEXT Ctx,
    BOOLEAN WaitForPendingOpen
    )
{
    BOOLEAN wait;

    AapChannelRequestClose(Ctx, NULL, STATUS_LOCAL_DISCONNECT);

    WdfSpinLockAcquire(Ctx->Lock);
    wait = (Ctx->State == WinPodsAapChannelDisconnecting) ||
           (WaitForPendingOpen && Ctx->State == WinPodsAapChannelConnecting);
    WdfSpinLockRelease(Ctx->Lock);

    if (wait) {
        //
        // Bounded by the Bluetooth stack: a close BRB completes quickly (immediately if the link is
        // down), and a pending open is cancelled by EvtIoStop or times out in the stack.
        //
        (void)KeWaitForSingleObject(&Ctx->DisconnectedEvent, Executive, KernelMode, FALSE, NULL);
    }
}

//
// ---------------------------------------------------------------------------------------------------
// Status and indications
// ---------------------------------------------------------------------------------------------------
//

_Use_decl_annotations_
VOID
AapChannelGetStatus(
    PAAP_DEVICE_CONTEXT Ctx,
    PWINPODS_AAP_STATUS Status
    )
{
    RtlZeroMemory(Status, sizeof(*Status));

    Status->Size = sizeof(*Status);
    Status->InterfaceVersion = WINPODS_AAP_INTERFACE_VERSION;
    Status->Psm = WINPODS_AAP_PSM;

    WdfSpinLockAcquire(Ctx->Lock);
    Status->State = (ULONG)Ctx->State;
    Status->LastStatus = Ctx->LastStatus;
    Status->RemoteAddress = Ctx->RemoteAddress;
    Status->InMtu = Ctx->InMtu;
    Status->OutMtu = Ctx->OutMtu;
    WdfSpinLockRelease(Ctx->Lock);

    Status->PacketsSent = (ULONG)InterlockedCompareExchange(&Ctx->PacketsSent, 0, 0);
    Status->PacketsReceived = (ULONG)InterlockedCompareExchange(&Ctx->PacketsReceived, 0, 0);
}

_Use_decl_annotations_
static VOID
AapIndicationCallback(
    PVOID Context,
    INDICATION_CODE Indication,
    PINDICATION_PARAMETERS Parameters
    )
{
    PAAP_DEVICE_CONTEXT ctx = (PAAP_DEVICE_CONTEXT)Context;

    UNREFERENCED_PARAMETER(Parameters);

    if (ctx == NULL) {
        return;
    }

    switch (Indication) {

    case IndicationRemoteDisconnect:
        //
        // The AirPods closed the channel (sleep, switched to another host, link loss). Release our end
        // of it; pending RECEIVEs are failed by the stack, which tells user mode the channel is gone.
        //
        AAP_LOG_INFO("remote disconnect\n");
        AapChannelRequestClose(ctx, NULL, STATUS_REMOTE_DISCONNECT);
        break;

    default:
        //
        // Reference counting is not needed: the channel never outlives the device (see
        // AapChannelShutdown). Incoming connections are not expected on a client channel.
        //
        break;
    }
}
