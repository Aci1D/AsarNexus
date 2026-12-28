#pragma once
#include "NativePatchSet.h"
#include <cstdint>
#include <string>

// Scenario flock bounds guard.
//
// Flock entity creation (`0x2793550` -> `0x119B1A0`) unpacks a 7-bit scenario flock index from simulation creation
// packets without checking `scnr+0xDBC` before indexing `scnr+0xDAC + 0x1C0*i`. An out-of-range index reads unrelated
// scenario memory and faults inside `0x119AAF0` (`0x119B0E6`, observed live in w3_halsey with index `0x71` against 12
// scenario flocks).
//
// Redirecting the replication call site (`0x2793567`) returns `-1` for invalid or unreadable entries so `0x2793550`
// returns `false` and skips spawning cleanly, while preserving every valid flock call.
namespace asar::flock {
inline constexpr uint32_t ScenarioGlobalRva = 0x5A62538;
inline constexpr uint32_t FlocksOffset = 0xDAC;
inline constexpr uint32_t FlockCountOffset = 0xDBC;
inline constexpr uint32_t FlockStride = 0x1C0;
inline constexpr uint32_t SourcesOffset = 0x30;
inline constexpr uint32_t SourceCountOffset = 0x40;
inline constexpr uint32_t SourceStride = 0x2C;
inline constexpr uint32_t TargetsOffset = 0x4C;
inline constexpr uint32_t TargetCountOffset = 0x5C;
inline constexpr uint32_t TargetStride = 0x20;

inline constexpr uint32_t SpawnRva = 0x119B1A0;
inline constexpr uint32_t CreateObjectRva = 0x2793550;
inline constexpr uint32_t CallSpawnRva = 0x2793567;

struct Status {
    uint32_t available, kept, refused, unreadable;
    int32_t lastIndex, lastCount;
};
}
namespace asar {
flock::Status ObserveFlockGuard() noexcept;
std::string FlockGuardEvidence();

DWORD PrepareFlockGuard(unsigned char* image, NativePatchSet& patches);
void CommitFlockGuard() noexcept;
void RollbackFlockGuard() noexcept;
}
