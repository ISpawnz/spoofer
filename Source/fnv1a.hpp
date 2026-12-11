#pragma once

#include <stddef.h>
#include <stdint.h>

//
// FNV-1a, 64 bits.
//
// The offset basis is the canonical 14695981039346656037. (The original
// project used 1469598103934665603, which is the same value with one digit
// missing -- it still works as a hash, but it is not FNV-1a.)
//
namespace fnv1a {

constexpr uint64_t kOffsetBasis = 14695981039346656037ull;
constexpr uint64_t kPrime = 1099511628211ull;

constexpr uint64_t hash(const char* data, size_t length, uint64_t basis = kOffsetBasis)
{
    for (size_t i = 0; i < length; ++i) {
        basis ^= static_cast<uint8_t>(data[i]);
        basis *= kPrime;
    }
    return basis;
}

} // namespace fnv1a
