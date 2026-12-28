#pragma once
#include <span>
#include <cstdint>
#include <cstring>
namespace asar {
// Validate the complete native transition array before changing its event key.
inline bool BindCampaignMenuRoute(std::span<unsigned char> rows, uint32_t nativeEvent,
    uint32_t campaignEvent, uint32_t lobby, bool& changed) {
    changed = false;
    if (rows.empty() || rows.size() % 108 || rows.size() / 108 >= 256) return false;
    unsigned char* match{}; uint32_t event{};
    for (size_t at = 0; at < rows.size(); at += 108) {
        uint32_t key{}, target{};
        memcpy(&key, rows.data() + at, 4); memcpy(&target, rows.data() + at + 4, 4);
        if (key != nativeEvent && key != campaignEvent) continue;
        if (match || target != lobby) return false;
        match = rows.data() + at; event = key;
    }
    if (!match) return false;
    if (event != campaignEvent) { memcpy(match, &campaignEvent, 4); changed = true; }
    return true;
}
}
