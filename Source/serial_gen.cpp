#ifdef _KERNEL_MODE
#include <ntddk.h>
#endif

#include "serial_gen.h"
#include "fnv1a.hpp"

namespace {

//
// xorshift64. Small, branch-free and dependency-free, which matters because
// the driver cannot link a user-mode standard library. The state is seeded
// with a non-zero value: xorshift degenerates to zero forever if it ever
// reaches zero.
//
struct XorShift64 {
    uint64_t state;

    explicit XorShift64(uint64_t seed)
        : state(seed != 0 ? seed : 0x9E3779B97F4A7C15ull)
    {
    }

    uint64_t next()
    {
        uint64_t x = state;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        state = x;
        return x;
    }

    //
    // The bias of the modulo reduction is irrelevant here: the output only has
    // to look random, it is not used for anything cryptographic.
    //
    uint32_t below(uint32_t bound)
    {
        return static_cast<uint32_t>((next() >> 32) % bound);
    }
};

inline bool is_digit(char c) { return c >= '0' && c <= '9'; }
inline bool is_upper(char c) { return c >= 'A' && c <= 'Z'; }
inline bool is_lower(char c) { return c >= 'a' && c <= 'z'; }
inline bool is_hex(char c)
{
    return is_digit(c) || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');
}

//
// A serial that is written entirely in hexadecimal is kept in hexadecimal:
// letters are restricted to A-F so the result is still a valid hex string that
// could plausibly have come from the same device family.
//
inline bool is_hex_string(const char* serial, size_t length)
{
    bool saw_alnum = false;
    for (size_t i = 0; i < length; ++i) {
        if (!is_hex(serial[i]))
            return false;
        saw_alnum = true;
    }
    return saw_alnum;
}

//
// Keeps the character class of the original byte: digits stay digits, upper
// case letters stay upper case, lower case letters stay lower case and
// everything else (spaces, dashes, dots, NULs) is preserved untouched. This
// is what keeps a hex serial looking like a hex serial and the fixed-width
// ATA field from gaining or losing padding.
//
inline char substitute(char original, XorShift64& rng, bool hex_only)
{
    if (is_digit(original))
        return static_cast<char>('0' + rng.below(10));

    if (is_upper(original))
        return static_cast<char>('A' + rng.below(hex_only ? 6 : 26));

    if (is_lower(original))
        return static_cast<char>('a' + rng.below(hex_only ? 6 : 26));

    return original;
}

inline size_t bounded_length(const char* serial, size_t capacity, size_t fixed_len)
{
    if (serial == nullptr || capacity == 0)
        return 0;

    if (fixed_len != 0)
        return fixed_len < capacity ? fixed_len : capacity;

    size_t length = 0;
    while (length < capacity && serial[length] != '\0')
        ++length;

    return length;
}

} // namespace

size_t spoof_serial(char* serial, size_t capacity, size_t fixed_len, uint64_t boot_seed)
{
    const size_t length = bounded_length(serial, capacity, fixed_len);
    if (serial == nullptr || length == 0)
        return length;

    //
    // Hashing the original serial gives every disk a distinct value; xoring
    // the boot timestamp makes the value change on every boot while keeping
    // it stable for every process that asks during the same session.
    //
    const uint64_t seed = fnv1a::hash(serial, length) ^ boot_seed;
    XorShift64 rng(seed);
    const bool hex_only = is_hex_string(serial, length);

    size_t changed = 0;
    for (size_t i = 0; i < length; ++i) {
        const char replacement = substitute(serial[i], rng, hex_only);
        if (replacement != serial[i]) {
            serial[i] = replacement;
            ++changed;
        }
    }

    SPOOF_LOG("[spoofer] serial of %u byte(s) rewritten (%u byte(s) changed)\n",
        static_cast<unsigned>(length), static_cast<unsigned>(changed));

    return length;
}
