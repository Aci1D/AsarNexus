#pragma once
#include "NativePatchSet.h"
#include <cstdint>
#include <string>

// Apply Forge's own combat dialogue switches; readiness does not prove playback.
//
// The engine has three console switches for AI dialogue, and their handlers write one byte each in the game's global
// block:
//
//   ai_dialogue_enable          0x1120B80  globals+0x9A4   combat dialogue on/off
//   ai_dialogue_updating_enable 0x1120C30  globals+0x9C4   update dialogue tags at runtime from stimuli
//   ai_player_dialogue_enable   0x1121510  globals+0x9A8   player combat dialogue
//
// Installation runs on a probe thread without native AI TLS. Service at the
// existing native update boundary and retry after level initialization/reset.
namespace asar::aidialogue {
inline constexpr uint32_t DialogueHandlerRva = 0x1120B80;
inline constexpr uint32_t SlotRva = 0x5F1D56C;
inline constexpr uint32_t ThreadBlockOffset = 0x13A8;
inline constexpr uint32_t DialogueOffset = 0x9A4;
inline constexpr uint32_t UpdatingOffset = 0x9C4;
inline constexpr uint32_t PlayerOffset = 0x9A8;

struct Switches {
    bool readable = false;
    uint8_t dialogue = 0, updating = 0, player = 0;
};
struct Status {
    uint32_t installed, readable, restored;
    uint32_t dialogue, updating, player;   // current values
    uint32_t beforeDialogue, beforeUpdating, beforePlayer;
    uint32_t samples, contextMisses, thread, ready;
};
    Switches ReadSwitches(uintptr_t globals) noexcept;
    uint32_t EnableSwitches(uintptr_t globals) noexcept;
}

namespace asar {
aidialogue::Status ObserveAiDialogue() noexcept;
std::string AiDialogueEvidence();
// Fails closed: a mismatched build or an unreadable block returns an error and nothing is written.
DWORD PrepareAiDialogue(unsigned char* image) noexcept;
DWORD PrepareAiVoiceSelection(unsigned char* image, NativePatchSet& patches);
// Arm application; the remote probe thread cannot supply native AI TLS.
void CommitAiDialogue(bool apply) noexcept;
void ServiceAiDialogue() noexcept;
void RollbackAiDialogue() noexcept;
}
