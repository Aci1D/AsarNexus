#pragma once
#include "NativePatchSet.h"
#include <array>
#include <cstdint>
#include <string>

// Missing shield/body vitality record guard (`maximum_shield_vitality`).
//
// `0x28EEDD0` evaluates shield/body vitality object functions for an `hlmt` model
// definition by calling `0x28441F0` (per-variant shield record) and `0x28441D0`
// (default body record) at 6 call sites (`0x28EEDE7`, `0x28EEE12`, `0x28EEE3D`,
// `0x28EEE68`, `0x28EEE93`, `0x28EEEA5`), then dereferencing `[rax+0x10..0x48]`
// without checking for `nullptr` (observed live crash at `0x28EEE17` on w3_halsey).
//
// Guarding ONLY the 6 call sites inside `0x28EEDD0` returns a zeroed record
// (`0.0f` values, matching `0x2965780`'s missing-record fallback semantics) whenever
// `0x28441F0`/`0x28441D0` returns null or faults, leaving checked callers elsewhere
// untouched, and logs the missing `hlmt` tag ID once per unique tag.
namespace asar::shieldVitality {
inline constexpr uint32_t LookupFuncRva = 0x28EEDD0;
inline constexpr uint32_t BodyGetRva = 0x28441D0;
inline constexpr uint32_t VitalityGetRva = 0x28441F0;

inline constexpr std::array<uint32_t, 3> BodyCallSites{
    0x28EEDE7u, // [rax + 0x10..0x18]
    0x28EEE3Du, // [rax + 0x40..0x48]
    0x28EEE93u  // [rax + 0x28..0x30]
};
inline constexpr std::array<uint32_t, 3> VitalityCallSites{
    0x28EEE12u, // [rax + 0x10..0x18] (live crash at 0x28EEE17)
    0x28EEE68u, // [rax + 0x40..0x48]
    0x28EEEA5u  // [rax + 0x28..0x30]
};

inline constexpr uint32_t TagGlobalIdOffset = 0x08;
inline constexpr uint32_t TagHandleOffset = 0x0C;
inline constexpr size_t FallbackRecordBytes = 0x50;

struct Status {
    uint32_t available;
    uint64_t kept;
    uint64_t refused;
    uint32_t lastMissingHlmtTag;
    uint32_t lastMissingHlmtHandle;
};
} // namespace asar::shieldVitality

namespace asar {
shieldVitality::Status ObserveShieldVitalityGuard() noexcept;
std::string ShieldVitalityGuardEvidence();

DWORD PrepareShieldVitalityGuard(unsigned char* image, NativePatchSet& patches);
void CommitShieldVitalityGuard() noexcept;
void RollbackShieldVitalityGuard() noexcept;
} // namespace asar
