#pragma once
#include <cstddef>
#include <cstdint>

namespace dsprobe {

constexpr size_t kKnownSkullCount = 16;
constexpr uint32_t kAllKnownSkullsMask = 0xFFFFu;

struct DecodedCampaignVariant {
    bool valid{};
    bool hasOptions{};
    uint32_t difficulty{1};
    uint32_t skullMask{};
    uint32_t optionCount{};
};

// Returns true when CampaignClientState is resuming a co-op save slot (5..9)
// or specifies a CoreSaveLocalOverride; variant options from lobby must not
// overwrite the save header's options in that case.
constexpr bool isCoopResumeCampaignState(uint8_t slotId, bool slotMissing, bool hasLocalOverride) noexcept {
    return hasLocalOverride || (!slotMissing && slotId >= 5 && slotId <= 9);
}

// Temporarily sets PlayerSelectionManager+0x55 = 1 ONLY when activePlayers == 1,
// bypassing RemainingPlayerMustSelectMainCharacter for 1-player co-op while
// preserving 2-4p enforcement unchanged.
struct SoloHeroBypassGuard {
    uint8_t* heroOccupied{};
    uint8_t previous{};
    bool applied{};
    SoloHeroBypassGuard(uint32_t activePlayers, uint8_t* heroFlag) noexcept
        : heroOccupied(heroFlag) {
        if (activePlayers == 1 && heroOccupied) {
            previous = *heroOccupied;
            *heroOccupied = 1;
            applied = true;
        }
    }
    ~SoloHeroBypassGuard() noexcept {
        if (applied && heroOccupied) *heroOccupied = previous;
    }
    SoloHeroBypassGuard(const SoloHeroBypassGuard&) = delete;
    SoloHeroBypassGuard& operator=(const SoloHeroBypassGuard&) = delete;
};

const char* knownSkullOptionName(size_t index) noexcept;

// Decodes CompactBinary v2 CampaignClientState -> GameVariantOptions (field 2).
// Accepts empty/absent/partial options (untouched difficulty defaults to Normal,
// untouched skulls default to off); validates every present option against the
// 17 approved Halo 5 keys (difficulty 0..3 + up to 16 bool skulls in engine
// GameSkull bit order 0..15 including Blue=0xE8C3F103, no duplicates).
bool tryDecodeCampaignVariantFromClientState(
    const unsigned char* clientBytes,
    size_t clientLen,
    DecodedCampaignVariant* out) noexcept;

// Controlled opt-in flag (ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1) for single-player
// co-op testing only; never alters biped pointers directly.
bool soloSelectionOverrideEnabled() noexcept;

// Installs controlled DS solo character-selection branch override only when
// ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1 and verified instruction bytes match.
bool tryInstallSoloSelectionOverride(uintptr_t imageBase) noexcept;

// Samples active player selection phases/choices from the simulation main thread
// (read-only) so reportWorker can log confirmed slots without calling into TLS from outside.
void sampleSelectionSlotsOnMainThread(uintptr_t imageBase) noexcept;
void sampleSelectionSlotsFromPool(uintptr_t poolAddress) noexcept;

// Read-only selection/pregame transition logger invoked from DsReport.
void observeReportSelectionState(
    uint32_t lifecycle,
    uint32_t pregame,
    uint32_t hostState,
    uint32_t members,
    uint32_t validMask) noexcept;

} // namespace dsprobe
