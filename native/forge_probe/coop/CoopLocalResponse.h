#pragma once

#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <span>
#include <string_view>

struct CoopLocalResponseHeader {
    std::string_view name;
    std::string_view value;
};

// ServiceLink response +0x50 copies this value; HTTP headers alone do not
// populate the native download object's TimedExpiryEntity. Ticks are 100 ns.
struct CoopLocalResponseTimeInfo {
    uint32_t mode{};
    uint8_t cacheable{};
    uint8_t reserved[3]{};
    int64_t adjustedTick{};
    int64_t expiry{};
};
static_assert(sizeof(CoopLocalResponseTimeInfo) == 24);
static_assert(offsetof(CoopLocalResponseTimeInfo, adjustedTick) == 8);
static_assert(offsetof(CoopLocalResponseTimeInfo, expiry) == 16);

// Uses the clock actually imported by the validated ServiceLink image.
bool CoopLocalResponseClockTicks(int64_t& ticks) noexcept;

// The response data is copied before CreateCoopLocalResponseTask returns.
// Content-Type is intentionally preserved byte-for-byte; Join expects
// "application/x-bond-compact-binary".
struct CoopLocalResponseOwned {
    std::span<const std::byte> body;
    std::string_view contentType;
    uint16_t httpStatus = 200;
    std::span<const CoopLocalResponseHeader> headers;
    CoopLocalResponseTimeInfo timeInfo{};
};

// ServiceLink+0x1CF160 has 17 contiguous slots (+0x00 through +0x80).
// The vtable at +0x1CF1E8 belongs to a different outbound object.
inline constexpr uint32_t CoopLocalResponseAbiSlotCount = 17;

// Response +0x10 output. When +0x08 Error() is true, Forge passes a 64-byte
// stack buffer to +0x10 and throws it as i343::ServiceLink::ServiceLinkException
// (Forge RVA 0x25B4600 and its siblings). ServiceLink's own constructor builds
// it: vptr, __std_exception_data, std::string message at +0x18, int32 request
// state at +0x38, int32 HTTP status at +0x3C.
inline constexpr size_t CoopServiceLinkExceptionSize = 0x40;

// Builds that object in output with ServiceLink's constructor, so the message
// belongs to ServiceLink's allocator exactly as on the native path. Returns
// ERROR_SUCCESS, or the image/entry validation error with output untouched.
DWORD CoopLocalResponseBuildServiceLinkException(void* output, uint16_t httpStatus);

DWORD CreateCoopLocalResponseTask(
    void* outTask,
    const CoopLocalResponseOwned& owned,
    const void* taskOptions) noexcept;

struct CoopPendingResponseEvent {
    void* object{};
    void* control{};
};

DWORD CreateCoopPendingResponseTask(
    void* outTask,
    CoopPendingResponseEvent* outEvent,
    const void* taskOptions) noexcept;

DWORD CompleteCoopPendingResponseTask(
    CoopPendingResponseEvent* event,
    const CoopLocalResponseOwned& owned) noexcept;

void ReleaseCoopPendingResponseEvent(
    CoopPendingResponseEvent* event) noexcept;
