#pragma once
#include "NativePatchSet.h"
#include <windows.h>
#include <cstdint>
#include <span>

namespace asar {

constexpr uint32_t FreeTypeDecomposeCallRva = 0x2ed71c1;
constexpr uint32_t FreeTypeOutlineDecomposeRva = 0x2e8f970;
constexpr uint32_t FreeTypeFindCellRva = 0x2ed7310;
constexpr uint32_t FreeTypeCellOverflowRva = 0x2ed738c;

struct FreeTypeGuardObservation {
    uint32_t installed{};
    uint64_t splits{};
};

struct FreeTypeGuardTarget {
    unsigned char* decomposeCallSite{};
    unsigned char* cellOverflowSite{};
    int (__fastcall* outlineDecompose)(void* outline, const void* funcs, void* user){};
    unsigned char* (__fastcall* findCell)(void* ras){};
};

DWORD PrepareFreeTypeRasterGuardTarget(
    const FreeTypeGuardTarget& target,
    std::span<const unsigned char> expectedDecomposeCall,
    std::span<const unsigned char> expectedOverflowSite,
    NativePatchSet& patches) noexcept;

DWORD InstallFreeTypeRasterGuardOnStartup() noexcept;
DWORD PrepareFreeTypeRasterGuard(unsigned char* image, NativePatchSet& patches) noexcept;
void MarkFreeTypeRasterGuardCommitted() noexcept;
FreeTypeGuardObservation ObserveFreeTypeRasterGuard() noexcept;

} // namespace asar
