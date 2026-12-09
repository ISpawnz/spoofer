//
// spoofer.sys
//
// Rewrites, in place, the disk serial numbers that the Windows storage stack
// reports to user mode. The driver is a transparent man-in-the-middle on the
// IRP_MJ_DEVICE_CONTROL dispatch of \Driver\Disk: it installs a completion
// routine on the I/O request, forwards the request untouched and edits the
// buffer on the way back up, after the device has filled it in.
//
// Covered read paths:
//   * IOCTL_STORAGE_QUERY_PROPERTY / StorageDeviceProperty
//       (what WMI Win32_DiskDrive, CIM and most anti-cheats use)
//   * SMART_RCV_DRIVE_DATA (legacy ATA IDENTIFY DEVICE block)
//   * IOCTL_ATA_PASS_THROUGH with an IDENTIFY DEVICE command
//
// The driver does not fail, hide or delay anything: every request still
// reaches the real device and every caller still gets a well-formed answer.
//

#include <ntddk.h>
#include <ntddstor.h>
#include <ntddscsi.h>
#include <ntdddisk.h>

#include "defs.h"
#include "serial_gen.h"

#define SPOOF_POOL_TAG  'SwhP'
#define SPOOF_MAGIC     0x53504F4FUL    // 'SPOO'

namespace {

//
// Everything a completion routine needs to know about the request it was
// attached to. The I/O manager gives the routine a single context pointer, so
// the previous completion routine and its context travel with it.
//
struct COMPLETION_CONTEXT {
    ULONG                  magic;
    ULONG                  ioctl;
    PVOID                  system_buffer;
    ULONG                  buffer_length;
    PIO_COMPLETION_ROUTINE previous_routine;
    PVOID                  previous_context;
};

PDRIVER_DISPATCH g_OriginalDeviceControl = nullptr;
PDRIVER_OBJECT   g_DiskDriver = nullptr;
ULONG64          g_BootSeed = 0;
volatile LONG    g_Active = 0;

//
// STORAGE_DEVICE_DESCRIPTOR: the serial lives at SerialNumberOffset inside the
// same buffer, as a NUL terminated string.
//
void SpoofDeviceDescriptor(_In_ PVOID buffer, _In_ ULONG length)
{
    const ULONG kHeaderSize = FIELD_OFFSET(STORAGE_DEVICE_DESCRIPTOR, RawDeviceProperties);

    if (buffer == nullptr || length < kHeaderSize)
        return;

    const auto descriptor = static_cast<PSTORAGE_DEVICE_DESCRIPTOR>(buffer);

    //
    // Never trust the offsets: a malformed descriptor must not make the
    // driver read or write outside of the buffer that the I/O manager owns.
    //
    if (descriptor->Size < kHeaderSize)
        return;
    if (descriptor->SerialNumberOffset == 0)
        return;
    if (descriptor->SerialNumberOffset < kHeaderSize)
        return;
    if (descriptor->SerialNumberOffset >= descriptor->Size)
        return;
    if (descriptor->SerialNumberOffset >= length)
        return;

    ULONG available = length - descriptor->SerialNumberOffset;
    const ULONG declared = descriptor->Size - descriptor->SerialNumberOffset;
    if (declared < available)
        available = declared;

    auto* serial = static_cast<char*>(buffer) + descriptor->SerialNumberOffset;
    spoof_serial(serial, available, 0, g_BootSeed);

    SPOOF_TRACE_LOG("[spoofer] query property: %u byte buffer\n", available);
}

//
// SENDCMDOUTPARAMS: bBuffer holds the raw 512-byte IDENTIFY DEVICE block.
//
void SpoofSmartData(_In_ PVOID buffer, _In_ ULONG length)
{
    const size_t kHeaderSize = FIELD_OFFSET(SENDCMDOUTPARAMS, bBuffer);

    if (buffer == nullptr || length < kHeaderSize + ATA_IDENTIFY_SIZE)
        return;

    const auto params = static_cast<PSENDCMDOUTPARAMS>(buffer);

    if (params->DriverStatus.bDriverError != SMART_NO_ERROR)
        return;

    if (params->cBufferSize < ATA_IDENTIFY_SIZE)
        return;

    auto* identify = reinterpret_cast<char*>(params->bBuffer);
    spoof_serial(identify + ATA_IDENTIFY_SERIAL_OFFSET,
        ATA_IDENTIFY_SERIAL_LENGTH, ATA_IDENTIFY_SERIAL_LENGTH, g_BootSeed);

    SPOOF_TRACE_LOG("[spoofer] smart: %u byte identify block\n", ATA_IDENTIFY_SIZE);
}

//
// IOCTL_ATA_PASS_THROUGH (METHOD_BUFFERED): the identify block sits inside the
// system buffer, at DataBufferOffset bytes from the start of the request.
//
void SpoofAtaIdentify(_In_ PVOID buffer, _In_ ULONG length)
{
    if (buffer == nullptr || length < sizeof(ATA_PASS_THROUGH_EX))
        return;

    const auto request = static_cast<PATA_PASS_THROUGH_EX>(buffer);

    if (request->Length < sizeof(ATA_PASS_THROUGH_EX))
        return;
    if ((request->AtaFlags & ATA_FLAGS_DATA_IN) == 0)
        return;
    if ((request->AtaFlags & ATA_FLAGS_DATA_OUT) != 0)
        return;
    if ((request->AtaFlags & ATA_FLAGS_48BIT_COMMAND) != 0)
        return;
    if (request->CurrentTaskFile[6] != ATA_IDENTIFY_COMMAND)
        return;
    if (request->DataTransferLength < ATA_IDENTIFY_SIZE)
        return;

    const ULONG_PTR offset = request->DataBufferOffset;
    if (offset < sizeof(ATA_PASS_THROUGH_EX))
        return;
    if (offset > length)
        return;
    if (offset + ATA_IDENTIFY_SIZE > length)
        return;

    auto* identify = static_cast<char*>(buffer) + offset;
    spoof_serial(identify + ATA_IDENTIFY_SERIAL_OFFSET,
        ATA_IDENTIFY_SERIAL_LENGTH, ATA_IDENTIFY_SERIAL_LENGTH, g_BootSeed);

    SPOOF_TRACE_LOG("[spoofer] ata pass-through: %u byte identify block\n", ATA_IDENTIFY_SIZE);
}

NTSTATUS CompleteRequest(_In_ PDEVICE_OBJECT device_object, _In_ PIRP irp, _In_ PVOID context)
{
    auto* request = static_cast<COMPLETION_CONTEXT*>(context);
    if (request == nullptr)
        return irp->IoStatus.Status;

    //
    // Guard against being invoked a second time for the same request (which
    // would happen only if a lower driver copied this stack location).
    //
    if (request->magic != SPOOF_MAGIC)
        return irp->IoStatus.Status;

    request->magic = 0;

    const PIO_COMPLETION_ROUTINE previous_routine = request->previous_routine;
    const PVOID previous_context = request->previous_context;

    if (NT_SUCCESS(irp->IoStatus.Status) && request->system_buffer != nullptr) {
        ULONG length = request->buffer_length;

        //
        // For the descriptor the I/O manager reports the exact number of bytes
        // that the device returned. The other two structures carry their own
        // size fields, so the full system buffer is used for them.
        //
        if (request->ioctl == IOCTL_STORAGE_QUERY_PROPERTY) {
            const ULONG returned = static_cast<ULONG>(irp->IoStatus.Information);
            if (returned >= sizeof(STORAGE_DEVICE_DESCRIPTOR) && returned < length)
                length = returned;
        }

        switch (request->ioctl) {
        case IOCTL_STORAGE_QUERY_PROPERTY:
            SpoofDeviceDescriptor(request->system_buffer, length);
            break;
        case SMART_RCV_DRIVE_DATA:
            SpoofSmartData(request->system_buffer, length);
            break;
        case IOCTL_ATA_PASS_THROUGH:
            SpoofAtaIdentify(request->system_buffer, length);
            break;
        default:
            break;
        }
    }

    ExFreePoolWithTag(request, SPOOF_POOL_TAG);

    //
    // Chain to the completion routine that was already installed, and return
    // the request status so that the layer above sees the same result it
    // would have seen without this driver.
    //
    if (previous_routine != nullptr && irp->StackCount > 1)
        return previous_routine(device_object, irp, previous_context);

    return irp->IoStatus.Status;
}

void InstallCompletion(_In_ PIRP irp, _In_ PIO_STACK_LOCATION stack, _In_ ULONG ioctl)
{
    auto* request = static_cast<COMPLETION_CONTEXT*>(
        ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(COMPLETION_CONTEXT), SPOOF_POOL_TAG));
    if (request == nullptr) {
        SPOOF_TRACE_LOG("[spoofer] out of memory, request left untouched\n");
        return;
    }

    request->magic = SPOOF_MAGIC;
    request->ioctl = ioctl;
    request->system_buffer = irp->AssociatedIrp.SystemBuffer;

    //
    // METHOD_BUFFERED allocates a system buffer large enough for whichever of
    // the two buffers is bigger; IOCTL_ATA_PASS_THROUGH puts the identify block
    // in the input buffer, so both sizes matter.
    //
    const ULONG inputLength = stack->Parameters.DeviceIoControl.InputBufferLength;
    const ULONG outputLength = stack->Parameters.DeviceIoControl.OutputBufferLength;
    request->buffer_length = inputLength > outputLength ? inputLength : outputLength;

    request->previous_routine = stack->CompletionRoutine;
    request->previous_context = stack->Context;

    stack->Context = request;
    stack->CompletionRoutine = CompleteRequest;
    //
    // Also run when the request fails or is cancelled, otherwise the context
    // would leak. CompleteRequest only touches the buffer on success.
    //
    stack->Control |= SL_INVOKE_ON_SUCCESS | SL_INVOKE_ON_ERROR | SL_INVOKE_ON_CANCEL;
}

NTSTATUS HookedDeviceControl(_In_ PDEVICE_OBJECT device_object, _In_ PIRP irp)
{
    if (g_OriginalDeviceControl == nullptr)
        return STATUS_INVALID_DEVICE_REQUEST;

    const auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack != nullptr && g_Active != 0) {
        const ULONG ioctl = stack->Parameters.DeviceIoControl.IoControlCode;

        bool intercept = false;
        switch (ioctl) {
        case IOCTL_STORAGE_QUERY_PROPERTY: {
            const auto query = static_cast<const STORAGE_PROPERTY_QUERY*>(irp->AssociatedIrp.SystemBuffer);
            intercept = query != nullptr
                && stack->Parameters.DeviceIoControl.InputBufferLength >= sizeof(STORAGE_PROPERTY_QUERY)
                && query->PropertyId == StorageDeviceProperty;
            break;
        }
        case SMART_RCV_DRIVE_DATA:
        case IOCTL_ATA_PASS_THROUGH:
            intercept = true;
            break;
        default:
            break;
        }

        if (intercept
            && (stack->Parameters.DeviceIoControl.OutputBufferLength != 0
                || stack->Parameters.DeviceIoControl.InputBufferLength != 0))
            InstallCompletion(irp, stack, ioctl);
    }

    return g_OriginalDeviceControl(device_object, irp);
}

NTSTATUS ApplyHook()
{
    UNICODE_STRING name;
    RtlInitUnicodeString(&name, L"\\Driver\\Disk");

    PDRIVER_OBJECT disk_driver = nullptr;
    const NTSTATUS status = ObReferenceObjectByName(&name, OBJ_CASE_INSENSITIVE, nullptr, 0,
        *IoDriverObjectType, KernelMode, nullptr, reinterpret_cast<PVOID*>(&disk_driver));

    if (!NT_SUCCESS(status)) {
        SPOOF_TRACE_LOG("[spoofer] \\Driver\\Disk not found: 0x%08X\n", status);
        return status;
    }

    if (g_DiskDriver != nullptr) {
        // Already hooked; drop the extra reference.
        ObDereferenceObject(disk_driver);
        return STATUS_SUCCESS;
    }

    auto* slot = reinterpret_cast<PVOID volatile*>(&disk_driver->MajorFunction[IRP_MJ_DEVICE_CONTROL]);
    const auto previous = InterlockedExchangePointer(slot, reinterpret_cast<PVOID>(HookedDeviceControl));

    g_OriginalDeviceControl = reinterpret_cast<PDRIVER_DISPATCH>(previous);
    g_DiskDriver = disk_driver;   // keep the reference: the patch must stay valid
    InterlockedExchange(&g_Active, 1);

    SPOOF_TRACE_LOG("[spoofer] hooked \\Driver\\Disk (original 0x%I64X)\n", reinterpret_cast<ULONG64>(previous));
    return STATUS_SUCCESS;
}

} // namespace

extern "C"
void DriverUnload(_In_ PDRIVER_OBJECT driver_object)
{
    UNREFERENCED_PARAMETER(driver_object);

    InterlockedExchange(&g_Active, 0);

    if (g_DiskDriver != nullptr) {
        auto* slot = reinterpret_cast<PVOID volatile*>(&g_DiskDriver->MajorFunction[IRP_MJ_DEVICE_CONTROL]);
        InterlockedExchangePointer(slot, reinterpret_cast<PVOID>(g_OriginalDeviceControl));
        ObDereferenceObject(g_DiskDriver);
        g_DiskDriver = nullptr;
    }

    //
    // g_OriginalDeviceControl is deliberately not cleared: a request that is
    // already inside HookedDeviceControl still needs to reach disk.sys.
    //
    SPOOF_TRACE_LOG("[spoofer] unloaded, dispatch table restored\n");
}

extern "C"
NTSTATUS DriverEntry(_In_ PDRIVER_OBJECT driver_object, _In_ PUNICODE_STRING registry_path)
{
    UNREFERENCED_PARAMETER(registry_path);

    LARGE_INTEGER now;
    KeQuerySystemTimePrecise(&now);
    g_BootSeed = static_cast<ULONG64>(now.QuadPart) ^ 0x9E3779B97F4A7C15ull;

    driver_object->DriverUnload = DriverUnload;

    const NTSTATUS status = ApplyHook();
    if (!NT_SUCCESS(status))
        return status;

    SPOOF_TRACE_LOG("[spoofer] loaded, boot seed %I64X\n", g_BootSeed);
    return STATUS_SUCCESS;
}
