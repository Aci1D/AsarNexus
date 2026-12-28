#pragma once
#include "CampaignInputBindings.h"
namespace asar {
// The profile importer already restores regroup and any saved tracking row.
// Bridge only the absent on-foot tracking row using Vehicle's real binding.
struct CampaignScanRegistration {
    int slot{-1};
    InputBindingEntry previous{}, registered{};
};
using RegisterScanBinding = InputBindingEntry*(__fastcall*)(InputBindingMap*, int, int,
    uint8_t, uint8_t, unsigned, uint8_t, int, uint8_t);
DWORD MaintainCampaignScanBinding(InputBindingMap&, const InputBindingMap&, bool active,
    CampaignScanRegistration&, RegisterScanBinding) noexcept;
DWORD PrepareCampaignScanInput(unsigned char*) noexcept;
void UpdateCampaignScanInput(unsigned char*, uintptr_t input, bool enabled) noexcept;
std::string CampaignScanInputEvidence();
}
