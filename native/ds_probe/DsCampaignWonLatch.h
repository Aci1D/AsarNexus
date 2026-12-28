#pragma once
#include <array>
#include <cstdint>

namespace dsprobe {
class DsCampaignWonLatch {
    uint64_t host{};
    std::array<unsigned char, 16> match{};
    bool won{};
public:
    bool observe(uint64_t hostObject, const std::array<unsigned char, 16>& matchId) noexcept {
        if (hostObject != host || matchId != match) {
            host = hostObject;
            match = matchId;
            won = false;
        }
        return won;
    }
    void latch() noexcept { won = true; }
};
}
