#pragma once
#include <windows.h>
#include <array>
#include <cstdint>

namespace asar {

// Live Forge RVAs for interface font / node-graph handle checks
// (package 1.194.6192.2).  CampaignMarkUi already covers cache retention at
// 0x29EECBC; this module only installs the three missing handleValid redirects.
inline constexpr uint32_t UiFontSetCallRva = 0x1710A0E;
inline constexpr uint32_t UiFontCallRva = 0x1710A5B;
inline constexpr uint32_t UiFontGraphCallRva = 0x1C03FAE;
inline constexpr uint32_t UiFontHandleValidRva = 0x1105050;
inline constexpr uint32_t UiFontSetStubRva = 0x1715B80;
inline constexpr uint32_t UiFontStubRva = 0x1715C30;
inline constexpr uint32_t UiFontGraphStubRva = 0x1BFADD0;
inline constexpr uint32_t UiFontTagTableRva = 0x6C0B500;
inline constexpr uint32_t UiFontAssetPoolRva = 0x5F20768;

struct UiFontGuardSite {
    uint32_t call;
    uint32_t stub;
    LONG relativeBefore;
    std::array<unsigned char, 5> callBefore;
    std::array<unsigned char, 16> stubBefore;
};

struct UiFontGuardPatch {
    unsigned char* image{};
    std::array<UiFontGuardSite, 3> sites{};
    bool prepared{};
    bool installed{};
};

DWORD PrepareUiFontGuard(unsigned char* image, UiFontGuardPatch& patch) noexcept;
bool UiFontGuardUnchanged(const UiFontGuardPatch& patch) noexcept;
DWORD CommitUiFontGuard(UiFontGuardPatch& patch) noexcept;
// Restores CALL+stub bytes while pages are still writable.  Safe to call after
// a successful Commit when a later install step fails (e.g. GPU commit).
DWORD RollbackUiFontGuard(UiFontGuardPatch& patch) noexcept;
bool UiFontGuardPatchContains(uintptr_t image, uintptr_t rip) noexcept;

struct UiFontGuardState {
    uint32_t installed, skipped, repaired;
};
UiFontGuardState ObserveUiFontGuard() noexcept;

}
