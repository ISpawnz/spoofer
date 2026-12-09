#pragma once

#include <ntddk.h>

//
// ATA IDENTIFY DEVICE block.
//
// The block is 512 bytes and is addressed as 256 little-endian words. ATA
// strings are stored as byte pairs in reverse order inside each word, so the
// byte offsets below are the raw ones found in the buffer that the storage
// stack returns; the driver never needs to un-swap them because it rewrites
// the field in place.
//
#define ATA_IDENTIFY_SIZE               512
#define ATA_IDENTIFY_SERIAL_OFFSET      20  // words 10..19
#define ATA_IDENTIFY_SERIAL_LENGTH      20
#define ATA_IDENTIFY_FIRMWARE_OFFSET    46  // words 23..26
#define ATA_IDENTIFY_MODEL_OFFSET       54  // words 27..46
#define ATA_IDENTIFY_COMMAND            0xEC

#if defined(SPOOF_TRACE) && (SPOOF_TRACE != 0)
#  define SPOOF_TRACE_LOG(...) DbgPrint(__VA_ARGS__)
#else
#  define SPOOF_TRACE_LOG(...) ((void)0)
#endif

EXTERN_C_START

//
// ObReferenceObjectByName and IoDriverObjectType are exported by ntoskrnl.exe
// but are not declared by the public WDM headers.
//
NTKERNELAPI
NTSTATUS
NTAPI
ObReferenceObjectByName(
    IN PUNICODE_STRING ObjectName,
    IN ULONG Attributes,
    IN PACCESS_STATE PassedAccessState OPTIONAL,
    IN ACCESS_MASK DesiredAccess OPTIONAL,
    IN POBJECT_TYPE ObjectType,
    IN KPROCESSOR_MODE AccessMode,
    IN OUT PVOID ParseContext OPTIONAL,
    OUT PVOID* Object
    );

extern NTSYSAPI POBJECT_TYPE* IoDriverObjectType;

EXTERN_C_END
