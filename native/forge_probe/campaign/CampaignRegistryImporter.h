#pragma once
#include <windows.h>
#include <cstdint>
#include <sstream>
#include <string>
#include <vector>

namespace asar::campaign {

DWORD BeginCampaignRegistryImport(const std::vector<std::string>& paths) noexcept;
void ServiceRegistryImportTick() noexcept;
uint32_t GetRegistryImportPhase() noexcept;
uint32_t GetRegistryImportFault() noexcept;
DWORD GetRegistryImportThread() noexcept;
void AppendRegistryImportEvidence(std::ostringstream& out);

} // namespace asar::campaign
