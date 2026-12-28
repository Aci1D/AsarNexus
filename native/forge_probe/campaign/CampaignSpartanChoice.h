#pragma once
#include "ProbeProtocol.h"
#include <array>
#include <atomic>
#include <cstdint>

namespace asar {
enum class SpartanChoiceState : uint32_t { Disabled, EnabledWaiting, Applied, PendingRestore, NativeDefault, Refused };
constexpr bool ValidSpartanChoice(const SpartanChoiceOptions& o) noexcept {
    return o.magic == 0x53505341 && (o.version == 1 ? !o.reserved : o.version == 2 && o.reserved <= 2) && o.enabled <= 1 &&
        (o.osiris <= 3 || o.osiris == 255) && (o.blueTeam <= 3 || o.blueTeam == 255);
}
constexpr bool SpartanUsesInGameSelection(const SpartanChoiceOptions& o) noexcept {
    return o.reserved == 1;
}
constexpr bool SpartanWantsObservation(const SpartanChoiceOptions& o) noexcept {
    return SpartanUsesInGameSelection(o) ||
        (o.enabled != 0 && (o.osiris != 255 || o.blueTeam != 255));
}

inline bool ObserveCampaignVoiceUnit(std::array<std::atomic<uintptr_t>, 4>& previousBySlot,
    uint8_t slot, uintptr_t unit) noexcept {
    return previousBySlot[slot].exchange(unit, std::memory_order_relaxed) != unit;
}

// Called by the existing game UI maintenance callback. No dedicated worker.
void ServiceCampaignSpartanChoice() noexcept;
DWORD CampaignSpartanChoiceRequest(ProbeFrame& frame, unsigned char* image) noexcept;
bool CampaignInGameSelectionRequested() noexcept;
bool CampaignSelectionUiMountRequested() noexcept;
void CampaignApplySelectedSpartan(uint32_t slot) noexcept;
void CampaignSelectionAssetsReady(bool ready) noexcept;
bool CampaignSelectionAssetsReady() noexcept;
class NativePatchSet;
DWORD PrepareCampaignSpartanChoice(unsigned char* image, NativePatchSet& patches) noexcept;
DWORD PrepareCampaignCharacterSelection(unsigned char* image, NativePatchSet& patches) noexcept;
// Shared manager/allocator hooks are installed once by SpartanChoice.
uintptr_t CampaignEnterCharacterSelection(uintptr_t manager);
void CampaignPrepareCharacterSelectionAllocation(uintptr_t manager);
uint32_t CampaignSelectionLuaStatus(uintptr_t environment) noexcept;
}
