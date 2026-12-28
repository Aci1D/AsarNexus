#pragma once
#include <cstdint>

// LocalDS 97230 simulation script table lookup guard.
//
// `0x21CCD90` calls `0xEC7A30(mgr, scriptId)` at `0x21CCDDA` to look up a scenario
// simulation script entry and checks `test rax, rax; je 0x21CCE37` at `0x21CCDE2`.
// `0xEC7A30` indexes `[r8 + 0x50]` (`count0 = (end0 - begin0) >> 3`) and
// `[r8 + 0x68]` (`count1 = (end1 - begin1) >> 3`) without checking `r8 != nullptr`,
// `scriptId >= 0`, or `scriptId < count0 + count1`, faulting when a network/scenario
// script ID exceeds the loaded tables (observed at ~105s in LocalDS).
//
// Guarding `0x21CCDDA` validates both tables under SEH and returns nullptr for any
// negative, out-of-range, or unreadable entry so `0x21CCDE2` skips safely.
namespace dsprobe::simScript {
inline constexpr uint32_t LookupFuncRva = 0x0EC7A30u;
inline constexpr uint32_t CallerFuncRva = 0x21CCD90u;
inline constexpr uint32_t CallLookupRva = 0x21CCDDAu;
inline constexpr uint32_t NullCheckRva = 0x21CCDE2u;
inline constexpr size_t MaxSaneScriptCount = 0x1000000u;

struct Stats {
    uint64_t kept;
    uint64_t refused;
    int32_t lastRefusedId;
    uint64_t lastTotalCount;
};

Stats simScriptStats() noexcept;
} // namespace dsprobe::simScript

namespace dsprobe {
bool installSimScriptGuard() noexcept;
}
