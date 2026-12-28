#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <span>

namespace asar {
// Version-bound layout: 250a560 copies the mode/mission/map prefix, then
// 1101680 copies the complete 0x1178-byte descriptor from request +0x0c.
// 0x114c and 0x1150 in that descriptor are distinct map and scnr identities.
inline constexpr size_t CampaignRequestBytes = 0x1288;
inline constexpr size_t CampaignDescriptorOffset = 0x0c;
inline constexpr size_t CampaignModuleOffset = CampaignDescriptorOffset + 8;
inline constexpr size_t CampaignModuleCapacity = 0x1048 - 8;
inline constexpr size_t CampaignDescriptorMapOffset = CampaignDescriptorOffset + 0x114c;
inline constexpr size_t CampaignDescriptorScenarioOffset = CampaignDescriptorOffset + 0x1150;

struct CampaignRouteChange { uint32_t mapBefore{}, scenarioBefore{}; };

inline bool BindCampaignRoute(std::span<unsigned char> request, uint32_t map,
    uint32_t scenario, std::span<const unsigned char> modules, CampaignRouteChange& change) noexcept {
    if (request.size() != CampaignRequestBytes || modules.empty() || modules.size() > CampaignModuleCapacity ||
        map <= 3 || scenario == std::numeric_limits<uint32_t>::max()) return false;
    uint32_t mode{}, selected{};
    std::memcpy(&mode, request.data(), sizeof(mode));
    std::memcpy(&selected, request.data() + 8, sizeof(selected));
    if (mode != 1 || selected != map) return false;
    std::memcpy(&change.mapBefore, request.data() + CampaignDescriptorMapOffset, sizeof(uint32_t));
    std::memcpy(&change.scenarioBefore, request.data() + CampaignDescriptorScenarioOffset, sizeof(uint32_t));
    // Rebind only module data. Live evidence showed the native request already
    // carries the correct scnr identity; its map field can legitimately be 5.
    // Preserve both identities and all native campaign/profile state.
    std::memset(request.data() + CampaignModuleOffset, 0, CampaignModuleCapacity);
    const auto bytes = static_cast<uint32_t>(modules.size());
    std::memcpy(request.data() + CampaignDescriptorOffset, &bytes, sizeof(bytes));
    std::memcpy(request.data() + CampaignModuleOffset, modules.data(), modules.size());
    return true;
}
}
