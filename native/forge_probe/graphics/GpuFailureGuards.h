#pragma once
#include <windows.h>
#include <array>
#include <cstdint>

namespace asar {
// Derived from the registered 1.194.6192.2 image, not an exception-resume shim.
// Evidence: artifacts/crash-review-34272-20261007/guard-profile.json.
inline constexpr uint32_t ResourceResultRva = 0x157ab2e, TimestampMapResultRva = 0x15dd23d;
inline constexpr size_t ResourceResultBytes = 15, TimestampMapResultBytes = 16;
inline constexpr size_t ResourceGuardOffset = 160, TimestampGuardOffset = 256;
inline constexpr size_t GuardTableOffset = 352, GpuGuardCodeBytes = 376;
struct GpuFailureGuardProfile {
    std::array<unsigned char, 594> resource{};
    std::array<unsigned char, 259> timestamp{};
    std::array<unsigned char, 964> caller{};
};
DWORD PrepareGpuFailureGuards(const unsigned char* image, GpuFailureGuardProfile& profile) noexcept;
bool GpuFailureGuardsUnchanged(const unsigned char* image, const GpuFailureGuardProfile& profile) noexcept;
// Preserve the API CALLs, RSP and native cleanup. The timestamp's memcpy CALL
// is relocated with its original arguments and a registered original frame.
bool BuildGpuFailureGuardThunks(unsigned char* block, uintptr_t resourceSuccess, uintptr_t resourceCleanup,
    uintptr_t timestampCopy, uintptr_t timestampSuccess, uintptr_t timestampCleanup) noexcept;
bool BuildGpuFailureGuardPatch(unsigned char* output, size_t bytes, uintptr_t destination) noexcept;
DWORD RegisterGpuFailureGuardUnwind(unsigned char* block, DWORD64 imageBase,
    const RUNTIME_FUNCTION& resourceFrame, const RUNTIME_FUNCTION& timestampFrame) noexcept;
void UnregisterGpuFailureGuardUnwind(unsigned char* block) noexcept;
}
