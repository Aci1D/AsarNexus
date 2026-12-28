#pragma once
#include "CampaignInputBindings.h"
namespace asar {
class NativePatchSet;
DWORD PrepareCampaignDownedInput(unsigned char*, NativePatchSet&) noexcept;
void CommitCampaignDownedInput() noexcept;
void RollbackCampaignDownedInput() noexcept;
std::string CampaignDownedInputEvidence();
// Native Reload and context_primary merge into command+44 bit0. Restore the
// actual Reload binding in the downed map; the engine generates the request.
inline constexpr int DownedHelpAction = 48;
struct DownedReloadInput { PhysicalInputKey key{}; int hold{-1}; };
DWORD FindDownedReloadInput(const InputBindingMap&, DownedReloadInput&) noexcept;
using RegisterInputBinding = InputBindingEntry*(__fastcall*)(InputBindingMap*, int context, int action,
    uint8_t analog, uint8_t mouse, unsigned key, uint8_t modifier, int hold, uint8_t fixed);
// Accessed only by the native keyboard update thread. Keep the overwritten,
// inactive slot because native action/glyph lookups scan all 116 entries.
struct DownedHelpRegistration {
    int slot{-1}, blockedSlot{-1}, kind{};
    InputBindingEntry previous{}, registered{};
    InputBindingEntry blocked{};
};
// A null input removes the session-only registration. In map2 only the exact
// fixed skip_killcam binding may be suspended, and only while this is enabled.
DWORD SetDownedHelpBinding(InputBindingMap&, DownedHelpRegistration&, const DownedReloadInput*, RegisterInputBinding) noexcept;
}
