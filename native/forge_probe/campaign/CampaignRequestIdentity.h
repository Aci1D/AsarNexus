#pragma once

#include <windows.h>
#include <atomic>
#include <cstdint>

namespace asar {

struct CampaignObservationIdentity { uint64_t generation{}, tick{}; uint32_t mapId{UINT32_MAX}; };

// CampaignBridge serializes writers. Readers on the update and render paths
// may decline a sample if a campaign request is being published.
namespace campaign_identity {
inline std::atomic<uint64_t> sequence{}, tick{};
inline std::atomic<uint32_t> mapId{UINT32_MAX};
}

inline void BeginCampaignPresentation(uint32_t mapId) noexcept {
    using namespace campaign_identity;
    ++sequence;
    tick.store(GetTickCount64());
    campaign_identity::mapId.store(mapId);
    ++sequence;
}

inline bool TryObserveCampaignIdentity(CampaignObservationIdentity& identity) noexcept {
    using namespace campaign_identity;
    const auto before = sequence.load();
    const CampaignObservationIdentity snapshot{before / 2, tick.load(), mapId.load()};
    if ((before & 1) || sequence.load() != before) return false;
    identity = snapshot;
    return true;
}

inline CampaignObservationIdentity ObserveCampaignIdentity() noexcept {
    CampaignObservationIdentity identity{};
    (void)TryObserveCampaignIdentity(identity);
    return identity;
}

} // namespace asar
