/*++

Module Name:

    Queue.c

Abstract:

    I/O queues and IOCTL dispatch for the WinPods AAP driver. Every buffer length is validated here
    before anything reaches the Bluetooth stack.

Environment:

    Kernel mode only.

--*/

#include "Driver.h"

//
// The numeric codes are part of the user-mode contract (docs/DRIVER.md, DriverAapTransport).
//
C_ASSERT((ULONG)IOCTL_WINPODS_AAP_CONNECT    == 0x8A50E000UL);
C_ASSERT((ULONG)IOCTL_WINPODS_AAP_SEND       == 0x8A50A004UL);
C_ASSERT((ULONG)IOCTL_WINPODS_AAP_RECEIVE    == 0x8A506008UL);
C_ASSERT((ULONG)IOCTL_WINPODS_AAP_DISCONNECT == 0x8A50E00CUL);
C_ASSERT((ULONG)IOCTL_WINPODS_AAP_GET_STATUS == 0x8A506010UL);
C_ASSERT(sizeof(WINPODS_AAP_CONNECT_IN) == 16);
C_ASSERT(sizeof(WINPODS_AAP_STATUS) == 40);
C_ASSERT(WINPODS_AAP_MAX_PACKET_SIZE >= WINPODS_AAP_RECEIVE_MTU);

_Use_decl_annotations_
NTSTATUS
AapQueueInitialize(
    PAAP_DEVICE_CONTEXT Ctx
    )
{
    NTSTATUS status;
    WDF_IO_QUEUE_CONFIG queueConfig;
    WDF_OBJECT_ATTRIBUTES queueAttributes;
    WDFQUEUE queue;

    //
    // Default queue: parallel, power-managed. Callbacks run at PASSIVE_LEVEL because CONNECT may query
    // BthEnum synchronously. Read/write are not supported (no handlers -> STATUS_INVALID_DEVICE_REQUEST).
    //
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchParallel);
    queueConfig.EvtIoDeviceControl = AapEvtIoDeviceControl;
    queueConfig.EvtIoStop = AapEvtIoStop;

    WDF_OBJECT_ATTRIBUTES_INIT(&queueAttributes);
    queueAttributes.ExecutionLevel = WdfExecutionLevelPassive;

    status = WdfIoQueueCreate(Ctx->Device, &queueConfig, &queueAttributes, &queue);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfIoQueueCreate (default) failed 0x%08X\n", status);
        return status;
    }

    //
    // Manual queue for DISCONNECT requests waiting for the close BRB. Not power-managed, so the close
    // completion can always drain it.
    //
    WDF_IO_QUEUE_CONFIG_INIT(&queueConfig, WdfIoQueueDispatchManual);
    queueConfig.PowerManaged = WdfFalse;

    status = WdfIoQueueCreate(Ctx->Device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, &Ctx->DisconnectWaitQueue);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfIoQueueCreate (disconnect) failed 0x%08X\n", status);
        return status;
    }

    return STATUS_SUCCESS;
}

_Use_decl_annotations_
VOID
AapEvtIoDeviceControl(
    WDFQUEUE Queue,
    WDFREQUEST Request,
    size_t OutputBufferLength,
    size_t InputBufferLength,
    ULONG IoControlCode
    )
{
    PAAP_DEVICE_CONTEXT ctx = AapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    NTSTATUS status;
    PVOID buffer = NULL;
    size_t length = 0;

    switch (IoControlCode) {

    case IOCTL_WINPODS_AAP_CONNECT:
    {
        WINPODS_AAP_CONNECT_IN input;

        if (InputBufferLength != sizeof(WINPODS_AAP_CONNECT_IN)) {
            status = STATUS_INFO_LENGTH_MISMATCH;
            break;
        }

        status = WdfRequestRetrieveInputBuffer(Request, sizeof(WINPODS_AAP_CONNECT_IN), &buffer, &length);
        if (!NT_SUCCESS(status)) {
            break;
        }

        //
        // Validate a private copy; the system buffer is shared with the (unused) output.
        //
        RtlCopyMemory(&input, buffer, sizeof(input));

        if (input.Size != sizeof(WINPODS_AAP_CONNECT_IN) ||
            (input.Flags & ~((ULONG)WINPODS_AAP_CONNECT_VALID_FLAGS)) != 0) {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        AapChannelOpen(ctx, Request, &input);   // completes or forwards the request
        return;
    }

    case IOCTL_WINPODS_AAP_SEND:

        if (InputBufferLength == 0 || InputBufferLength > WINPODS_AAP_MAX_PACKET_SIZE) {
            status = STATUS_INVALID_BUFFER_SIZE;
            break;
        }

        status = WdfRequestRetrieveInputBuffer(Request, InputBufferLength, &buffer, &length);
        if (!NT_SUCCESS(status)) {
            break;
        }

        if (length != InputBufferLength) {
            status = STATUS_INVALID_BUFFER_SIZE;
            break;
        }

        AapChannelSend(ctx, Request, buffer, length);   // completes or forwards the request
        return;

    case IOCTL_WINPODS_AAP_RECEIVE:

        //
        // Require room for the largest packet so an SDU can never be truncated.
        //
        if (OutputBufferLength < WINPODS_AAP_MAX_PACKET_SIZE) {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        status = WdfRequestRetrieveOutputBuffer(Request, WINPODS_AAP_MAX_PACKET_SIZE, &buffer, &length);
        if (!NT_SUCCESS(status)) {
            break;
        }

        AapChannelReceive(ctx, Request, buffer);   // completes or forwards the request
        return;

    case IOCTL_WINPODS_AAP_DISCONNECT:

        AapChannelDisconnect(ctx, Request);   // completes or parks the request
        return;

    case IOCTL_WINPODS_AAP_GET_STATUS:

        status = WdfRequestRetrieveOutputBuffer(Request, sizeof(WINPODS_AAP_STATUS), &buffer, &length);
        if (!NT_SUCCESS(status)) {
            break;
        }

        AapChannelGetStatus(ctx, (PWINPODS_AAP_STATUS)buffer);
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, sizeof(WINPODS_AAP_STATUS));
        return;

    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    WdfRequestCompleteWithInformation(Request, status, 0);
}

_Use_decl_annotations_
VOID
AapEvtIoStop(
    WDFQUEUE Queue,
    WDFREQUEST Request,
    ULONG ActionFlags
    )
{
    UNREFERENCED_PARAMETER(Queue);
    UNREFERENCED_PARAMETER(ActionFlags);

    //
    // The only requests this driver keeps are CONNECT, SEND and RECEIVE that were sent to the Bluetooth
    // stack (STATUS completes inline, DISCONNECT waits in the non-power-managed manual queue). Cancel
    // them so power-down and removal never wait for the AirPods; the completion routines then complete
    // them with STATUS_CANCELLED. Without this, surprise removal could hang on a pending RECEIVE.
    //
    (void)WdfRequestCancelSentRequest(Request);
}
