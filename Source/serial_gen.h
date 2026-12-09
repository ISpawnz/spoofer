#pragma once

#include <stddef.h>
#include <stdint.h>

//
// Serial number generator.
//
// The same translation unit is compiled both into the kernel driver and into
// the user-mode test binary, so it must not depend on <ntddk.h> or on any
// user-mode standard library header.
//
#ifndef SPOOF_LOG
#  define SPOOF_LOG(...) ((void)0)
#endif

#ifdef __cplusplus
extern "C" {
#endif

//
// Rewrites `serial` in place, keeping the exact length and the character
// classes of every byte: digits stay digits, letters keep their case and
// punctuation is left alone. A serial that is entirely hexadecimal stays
// hexadecimal (letters are limited to A-F). Fixed-format fields such as the
// 20-byte ATA IDENTIFY serial keep their padding.
//
// serial    - buffer to rewrite in place.
// capacity  - number of bytes that may be read and written.
// fixed_len - if non-zero, the serial occupies exactly this many bytes
//             (used for the fixed-width ATA field). If zero, the serial is
//             NUL terminated and its length is measured inside `capacity`.
// boot_seed - entropy that changes on every boot; combined with a hash of the
//             original serial so that every disk gets a different value and
//             the value is stable for the lifetime of the boot.
//
// Returns the number of bytes that were considered part of the serial.
//
size_t spoof_serial(char* serial, size_t capacity, size_t fixed_len, uint64_t boot_seed);

#ifdef __cplusplus
}
#endif
