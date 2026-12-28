#pragma once
#include "CampaignBootstrap.h"
#include <cstdint>
#include <string>

namespace asar::campaign {

std::string LocalEntryRouteEvidence();
DWORD PrepareCoopReturnRoute(CampaignLocalEntryRoute& route, bool journal = false) noexcept;
void IncrementMenuObservationRetries() noexcept;
uint32_t GetMenuObservationRetries() noexcept;

} // namespace asar::campaign
