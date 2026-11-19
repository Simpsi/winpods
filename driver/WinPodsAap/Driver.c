/*++

Module Name:

    Driver.c

Abstract:

    DriverEntry, device creation and PnP/power/file callbacks of the WinPods AAP driver.

Environment:

    Kernel mode only.

--*/

#include "Driver.h"

#ifdef ALLOC_PRAGMA
#pragma alloc_text (INIT, DriverEntry)
#pragma alloc_text (PAGE, AapEvtDeviceAdd)
#endif

_Use_decl_annotations_
NTSTATUS
DriverEntry(
    PDRIVER_OBJECT DriverObject,
    PUNICODE_STRING RegistryPath
    )
{
    NTSTATUS status;
    WDF_DRIVER_CONFIG config;

    WDF_DRIVER_CONFIG_INIT(&config, AapEvtDeviceAdd);

    status = WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfDriverCreate failed 0x%08X\n", status);
    }

    return status;
}

_Use_decl_annotations_
NTSTATUS
AapEvtDeviceAdd(
    WDFDRIVER Driver,
    PWDFDEVICE_INIT DeviceInit
    )
{
    NTSTATUS status;
    WDFDEVICE device;
    PAAP_DEVICE_CONTEXT ctx;
    WDF_PNPPOWER_EVENT_CALLBACKS pnpPowerCallbacks;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_OBJECT_ATTRIBUTES requestAttributes;
    WDF_OBJECT_ATTRIBUTES deviceAttributes;

    UNREFERENCED_PARAMETER(Driver);
    PAGED_CODE();

    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnpPowerCallbacks);
    pnpPowerCallbacks.EvtDeviceSelfManagedIoInit = AapEvtDeviceSelfManagedIoInit;
    pnpPowerCallbacks.EvtDeviceSelfManagedIoSuspend = AapEvtDeviceSelfManagedIoSuspend;
    pnpPowerCallbacks.EvtDeviceSelfManagedIoCleanup = AapEvtDeviceSelfManagedIoCleanup;
    WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &pnpPowerCallbacks);

    //
    // Closing the handle that opened the channel closes the channel.
    //
    WDF_FILEOBJECT_CONFIG_INIT(&fileConfig, WDF_NO_EVENT_CALLBACK, WDF_NO_EVENT_CALLBACK, AapEvtFileCleanup);
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileConfig, WDF_NO_OBJECT_ATTRIBUTES);

    //
    // One client (the WinPods tray app) at a time. Access is restricted further by the device security
    // descriptor set in the INF. Buffered I/O: all IOCTLs are METHOD_BUFFERED and the Bluetooth stack
    // reads/writes the non-paged system buffer directly.
    //
    WdfDeviceInitSetExclusive(DeviceInit, TRUE);
    WdfDeviceInitSetIoType(DeviceInit, WdfDeviceIoBuffered);
    WdfDeviceInitSetCharacteristics(DeviceInit, FILE_DEVICE_SECURE_OPEN, TRUE);

    //
    // Every request delivered to the driver gets a BRB as context (see AapGetRequestBrb).
    //
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&requestAttributes, BRB);
    WdfDeviceInitSetRequestAttributes(DeviceInit, &requestAttributes);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&deviceAttributes, AAP_DEVICE_CONTEXT);
    deviceAttributes.EvtCleanupCallback = AapEvtDeviceContextCleanup;

    status = WdfDeviceCreate(&DeviceInit, &deviceAttributes, &device);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfDeviceCreate failed 0x%08X\n", status);
        return status;
    }

    ctx = AapGetDeviceContext(device);
    ctx->Device = device;
    ctx->IoTarget = WdfDeviceGetIoTarget(device);

    //
    // On failure below the framework deletes the device and all child objects.
    //
    status = AapChannelInitialize(ctx);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = AapBthQueryInterface(ctx);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = AapQueueInitialize(ctx);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    //
    // Enabled automatically when the device starts and disabled on removal, which is what user mode
    // watches (CM_Register_Notification) to learn that the AirPods' AAP devnode came or went.
    //
    status = WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_WINPODS_AAP, NULL);
    if (!NT_SUCCESS(status)) {
        AAP_LOG_ERROR("WdfDeviceCreateDeviceInterface failed 0x%08X\n", status);
        return status;
    }

    return STATUS_SUCCESS;
}

_Use_decl_annotations_
VOID
AapEvtDeviceContextCleanup(
    WDFOBJECT Object
    )
{
    PAAP_DEVICE_CONTEXT ctx = AapGetDeviceContext((WDFDEVICE)Object);

    if (ctx->BthInterfaceReferenced && ctx->BthInterface.Interface.InterfaceDereference != NULL) {
        ctx->BthInterface.Interface.InterfaceDereference(ctx->BthInterface.Interface.Context);
        ctx->BthInterfaceReferenced = FALSE;
    }
}

_Use_decl_annotations_
NTSTATUS
AapEvtDeviceSelfManagedIoInit(
    WDFDEVICE Device
    )
{
    NTSTATUS status;
    BTH_DEVICE_INFO info;
    PAAP_DEVICE_CONTEXT ctx = AapGetDeviceContext(Device);

    //
    // The remote address is known from pairing even when the AirPods are out of range, so this does not
    // need the device to be present. Do not fail start if it cannot be read: GET_STATUS then reports
    // RemoteAddress = 0 and CONNECT retries the query.
    //
    status = AapQueryRemoteDeviceInfo(ctx, &info);

    WdfSpinLockAcquire(ctx->Lock);
    ctx->LastStatus = status;
    WdfSpinLockRelease(ctx->Lock);

    if (NT_SUCCESS(status)) {
        AAP_LOG_INFO("started for %012I64X (flags 0x%08X)\n", info.address, info.flags);
    }

    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS
AapEvtDeviceSelfManagedIoSuspend(
    WDFDEVICE Device
    )
{
    //
    // Leaving D0 (system sleep, disable, removal): the radio may power down, so no channel survives a
    // power transition. Close it and wait for the close BRB. A pending CONNECT is not waited for here;
    // EvtIoStop cancels it right after this callback and the open completion closes the channel if the
    // open still succeeded. User mode reconnects after resume.
    //
    AapChannelShutdown(AapGetDeviceContext(Device), FALSE);
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
VOID
AapEvtDeviceSelfManagedIoCleanup(
    WDFDEVICE Device
    )
{
    //
    // Orderly or surprise removal. Make sure no channel, and therefore no indication callback carrying
    // our context, outlives the device. On surprise removal bthport has already torn the channel down
    // and the close BRB fails immediately.
    //
    AapChannelShutdown(AapGetDeviceContext(Device), TRUE);
}

_Use_decl_annotations_
VOID
AapEvtFileCleanup(
    WDFFILEOBJECT FileObject
    )
{
    PAAP_DEVICE_CONTEXT ctx = AapGetDeviceContext(WdfFileObjectGetDevice(FileObject));

    //
    // The handle that owns the channel is going away (app exit or crash). Close the channel, or close it
    // as soon as a pending open completes. Do not wait here.
    //
    AapChannelRequestClose(ctx, FileObject, STATUS_LOCAL_DISCONNECT);
}
