#pragma once
#include <windows.h>
#include <array>
#include <cstdint>
namespace asar {
inline constexpr uint32_t PregameCheckRva = 0x21e5750, PregameStatusCallRva = 0x27c182d,
    PregameStartCallRva = 0x27befcf, PregameStubRva = 0x27c5fd0;
struct PregamePatch {
    unsigned char* image{};
    std::array<unsigned char, 16> before{}, jump{};
    bool installed{};
};
// Prepare/recheck do not mutate code. Commit belongs to CampaignBridge's
// suspended-thread transaction, with all three pages already writable.
DWORD PrepareCampaignPregame(unsigned char* image, PregamePatch& patch) noexcept;
bool CampaignPregameUnchanged(const PregamePatch& patch) noexcept;
void CommitCampaignPregame(PregamePatch& patch) noexcept;
// Restores stub + CALL displacements while pages are writable (install txn).
DWORD RollbackCampaignPregame(PregamePatch& patch) noexcept;
bool CampaignPregamePatchContains(uintptr_t image, uintptr_t rip) noexcept;
}
