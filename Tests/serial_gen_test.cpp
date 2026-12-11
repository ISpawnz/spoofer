//
// User-mode test suite for the serial generator. The same serial_gen.cpp that
// is compiled into the driver is compiled here, which is the point: the
// format-preservation and bounds logic is tested without loading a driver.
//
// Build and run with Tests\run-tests.ps1.
//

#include <cstdio>
#include <cstring>
#include <cstdint>
#include <string>
#include <random>

#include "../Source/serial_gen.h"

namespace {

int g_checks = 0;
int g_failures = 0;

#define CHECK(expr)                                                        \
    do {                                                                   \
        ++g_checks;                                                        \
        if (!(expr)) {                                                     \
            ++g_failures;                                                  \
            std::printf("  FAIL %s:%d  %s\n", __FILE__, __LINE__, #expr);   \
        }                                                                  \
    } while (0)

bool is_digit(char c) { return c >= '0' && c <= '9'; }
bool is_upper(char c) { return c >= 'A' && c <= 'Z'; }
bool is_lower(char c) { return c >= 'a' && c <= 'z'; }
bool is_alnum(char c) { return is_digit(c) || is_upper(c) || is_lower(c); }
bool is_hex(char c) { return is_digit(c) || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f'); }

void copy_string(char* destination, size_t capacity, const char* source)
{
    strcpy_s(destination, capacity, source);
}

void test_null_and_empty()
{
    std::printf("null and empty inputs\n");

    CHECK(spoof_serial(nullptr, 16, 0, 1) == 0);

    char empty[4] = { 0 };
    CHECK(spoof_serial(empty, sizeof(empty), 0, 1) == 0);
    CHECK(empty[0] == 0);

    char untouched[4] = "abc";
    CHECK(spoof_serial(untouched, 0, 0, 1) == 0);
    CHECK(std::strcmp(untouched, "abc") == 0);
}

void test_format_is_preserved()
{
    std::printf("format preservation\n");

    const char* samples[] = {
        "50026B7782A1F3C7",
        "WD-WCC4M1234567",
        "S3Z8NB0K123456",
        "0000_0000_0000_0000.",
        "5VM0ABCD",
        "a1B2c3D4e5",
    };

    for (const char* sample : samples) {
        char buffer[64];
        copy_string(buffer, sizeof(buffer), sample);

        const size_t original_length = std::strlen(sample);
        const size_t written = spoof_serial(buffer, sizeof(buffer), 0, 0x1122334455667788ull);

        CHECK(written == original_length);
        CHECK(std::strlen(buffer) == original_length);
        CHECK(std::memcmp(buffer, sample, original_length) != 0);

        for (size_t i = 0; i < original_length; ++i) {
            const char before = sample[i];
            const char after = buffer[i];

            if (is_digit(before))
                CHECK(is_digit(after));
            else if (is_upper(before))
                CHECK(is_upper(after));
            else if (is_lower(before))
                CHECK(is_lower(after));
            else
                CHECK(after == before);
        }
    }
}

void test_hex_serial_stays_hex()
{
    std::printf("hex serials stay hex\n");

    for (int iteration = 0; iteration < 200; ++iteration) {
        char buffer[32];
        copy_string(buffer, sizeof(buffer), "50026B7782A1F3C7");

        spoof_serial(buffer, sizeof(buffer), 0, static_cast<uint64_t>(iteration));

        for (size_t i = 0; buffer[i] != 0; ++i)
            CHECK(is_hex(buffer[i]));
    }
}

void test_determinism()
{
    std::printf("determinism and boot seed\n");

    const uint64_t seed = 0xDEADBEEFCAFEBABEull;

    char first[64];
    char second[64];
    char other_boot[64];

    copy_string(first, sizeof(first), "WD-WCC4M1234567");
    copy_string(second, sizeof(second), "WD-WCC4M1234567");
    copy_string(other_boot, sizeof(other_boot), "WD-WCC4M1234567");

    spoof_serial(first, sizeof(first), 0, seed);
    spoof_serial(second, sizeof(second), 0, seed);
    spoof_serial(other_boot, sizeof(other_boot), 0, seed + 1);

    CHECK(std::strcmp(first, second) == 0);
    CHECK(std::strcmp(first, other_boot) != 0);
}

void test_each_disk_is_different()
{
    std::printf("distinct disks get distinct serials\n");

    char first[64];
    char second[64];

    copy_string(first, sizeof(first), "WD-WCC4M1234567");
    copy_string(second, sizeof(second), "WD-WCC4M7654321");

    spoof_serial(first, sizeof(first), 0, 42);
    spoof_serial(second, sizeof(second), 0, 42);

    CHECK(std::strcmp(first, second) != 0);
}

void test_smart_field()
{
    std::printf("fixed-width ATA field\n");

    char field[20];
    std::memcpy(field, "S3Z8NB0K123456      ", 20);

    char original[20];
    std::memcpy(original, field, 20);

    CHECK(spoof_serial(field, sizeof(field), sizeof(field), 0xAABBCCDD) == 20);
    CHECK(std::memcmp(field, original, 20) != 0);

    for (size_t i = 0; i < sizeof(field); ++i) {
        CHECK(field[i] != 0);
        CHECK(is_alnum(field[i]) == is_alnum(original[i]));
        if (original[i] == ' ')
            CHECK(field[i] == ' ');
    }
}

void test_capacity_bounds()
{
    std::printf("capacity bounds\n");

    unsigned char guard[32];
    std::memset(guard, 0x7F, sizeof(guard));
    std::memcpy(guard, "ABCDEFGH", 8);

    CHECK(spoof_serial(reinterpret_cast<char*>(guard), 8, 0, 7) == 8);

    for (size_t i = 8; i < sizeof(guard); ++i)
        CHECK(guard[i] == 0x7F);

    char terminated[8];
    std::memcpy(terminated, "ABCDEF", 7);
    terminated[7] = 0;

    CHECK(spoof_serial(terminated, sizeof(terminated), 0, 7) == 6);
    CHECK(terminated[6] == 0);
    CHECK(terminated[7] == 0);
}

void test_long_serial_is_clamped()
{
    std::printf("long serials are clamped\n");

    std::string input(300, 'A');
    std::string buffer = input;
    buffer.push_back('\0');

    CHECK(spoof_serial(&buffer[0], 64, 0, 9) == 64);
    CHECK(std::memcmp(buffer.data(), input.data(), 64) != 0);

    for (size_t i = 0; i < 64; ++i)
        CHECK(buffer[i] >= 'A' && buffer[i] <= 'Z');

    for (size_t i = 64; i < 300; ++i)
        CHECK(buffer[i] == 'A');

    CHECK(buffer[300] == 0);
}

void test_randomized_fuzz()
{
    std::printf("randomized fuzz\n");

    const char alphabet[] = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz -_./:";
    std::mt19937_64 random(0xC0FFEE);

    for (int iteration = 0; iteration < 5000; ++iteration) {
        const size_t length = 1 + static_cast<size_t>(random() % 40);

        std::string input;
        input.reserve(length);
        for (size_t i = 0; i < length; ++i)
            input.push_back(alphabet[random() % (sizeof(alphabet) - 1)]);

        char buffer[64];
        std::memcpy(buffer, input.data(), length);
        buffer[length] = 0;

        const uint64_t seed = random();
        const size_t written = spoof_serial(buffer, sizeof(buffer), 0, seed);

        CHECK(written == length);
        CHECK(std::strlen(buffer) == length);

        for (size_t i = 0; i < length; ++i) {
            const char before = input[i];
            const char after = buffer[i];

            if (is_digit(before))
                CHECK(is_digit(after));
            else if (is_upper(before))
                CHECK(is_upper(after));
            else if (is_lower(before))
                CHECK(is_lower(after));
            else
                CHECK(after == before);
        }
    }
}

} // namespace

int main()
{
    std::printf("serial_gen tests\n\n");

    test_null_and_empty();
    test_format_is_preserved();
    test_hex_serial_stays_hex();
    test_determinism();
    test_each_disk_is_different();
    test_smart_field();
    test_capacity_bounds();
    test_long_serial_is_clamped();
    test_randomized_fuzz();

    std::printf("\n%d checks, %d failure(s)\n", g_checks, g_failures);
    return g_failures == 0 ? 0 : 1;
}
