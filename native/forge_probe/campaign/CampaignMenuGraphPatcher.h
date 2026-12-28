#pragma once
#include "CampaignBootstrapInternal.h"
#include "NativePatchSet.h"
#include <cstdint>
#include <sstream>
#include <vector>

namespace asar::campaign {

uint32_t GetMenuPatchPhase() noexcept;

void LoadMenuGraphResources(ProbeFrame& frame);
void StepMenuGraphTick(const asar::CampaignMenuView& menu);

DWORD PrepareMainMenuGraphInitHook(unsigned char* image, asar::NativePatchSet& patches) noexcept;
void AppendMenuGraphEvidence(std::ostringstream& out);

} // namespace asar::campaign
