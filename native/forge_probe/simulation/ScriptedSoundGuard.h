#pragma once
#include "NativePatchSet.h"
#include <cstdint>
#include <string>

// Scenario scripted sound placement bounds guard.
//
// Entity type 19 state updates (`0x27973E0`) unpack 10-bit `scripted_sound_placements` indices from simulation state
// packets and pass them directly to activate (`0xAA25C0` -> `0xAA27B0`) and deactivate (`0xAA25D0`). Neither callee
// checks the scenario's `scripted_sound_placements` block count (`scnr+0x6A4`) before indexing `scnr+0x694 + 0x84*i`,
// so an out-of-range index faults in `[rbp+0x44]`/`[rbp+0x54]` (observed live in w3_halsey at `0xAA2614` with index
// `0x230` against 76 scenario placements).
//
// Redirecting both call sites in `0x27973E0` drops invalid indices before entry while preserving every in-bounds call.
namespace asar::scriptedSounds {
inline constexpr uint32_t ScenarioGlobalRva = 0x5A62538;
inline constexpr uint32_t PlacementsOffset = 0x694;
inline constexpr uint32_t PlacementCountOffset = 0x6A4;
inline constexpr uint32_t PlacementStride = 0x84;
inline constexpr uint32_t ElementFlagsOffset = 0x1C;
inline constexpr uint32_t ElementSoundsOffset = 0x44;
inline constexpr uint32_t ElementSoundCountOffset = 0x54;
inline constexpr uint32_t SoundSlotStride = 0x28;
inline constexpr uint32_t SoundSlotHandleOffset = 0x24;

inline constexpr uint32_t ActivateRva = 0xAA25C0;
inline constexpr uint32_t ActivateImplRva = 0xAA27B0;
inline constexpr uint32_t DeactivateRva = 0xAA25D0;
inline constexpr uint32_t CallActivateRva = 0x2797418;
inline constexpr uint32_t CallDeactivateRva = 0x279741F;

struct Status {
    uint32_t available, kept, refused, unreadable, activateRefused, deactivateRefused;
    int32_t lastIndex, lastCount;
    uint32_t lastActivate;
};
}
namespace asar {
scriptedSounds::Status ObserveScriptedSoundGuard() noexcept;
std::string ScriptedSoundGuardEvidence();

DWORD PrepareScriptedSoundGuard(unsigned char* image, NativePatchSet& patches);
void CommitScriptedSoundGuard() noexcept;
void RollbackScriptedSoundGuard() noexcept;
}
