#pragma once
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace asar {
inline constexpr uint32_t kCampaignSelectionVisorHostTagId = 0x5da21966u;
inline constexpr uint32_t kCampaignSelectionStartHostTagId = 0x357f0fecu;

struct SelectionUiInputEvent {
    uint32_t eventType{};
    uint32_t controllerIndex{};
    uint32_t buttonId{};
    uint16_t value{};
    uint16_t pad{};
    uint64_t timestamp{};
};
static_assert(sizeof(SelectionUiInputEvent) == 24);

inline constexpr bool CampaignSelectionVisible(
    uint32_t nativeState,
    bool resuming,
    bool localPlayerSpawned = false) noexcept {
    return !resuming && !localPlayerSpawned && nativeState >= 3 && nativeState <= 7;
}

inline constexpr bool CampaignSelectionShowHostMatches(uint32_t hostTagId) noexcept {
    return hostTagId == kCampaignSelectionVisorHostTagId;
}

inline constexpr bool ShouldSuppressNativeSelectionHide(
    int hideState,
    bool postUpdateSelectionVisible,
    bool localCampaign,
    bool assetsReady,
    bool uiMountRequested,
    bool coopActive) noexcept {
    return hideState != 0 && postUpdateSelectionVisible && !localCampaign &&
        assetsReady && uiMountRequested && coopActive;
}

inline constexpr bool ShouldAllowSelectionKeyboardUi(
    bool assetsReady,
    bool showing,
    bool uiMountRequested,
    bool managerSelectionActive) noexcept {
    return assetsReady && (showing || uiMountRequested) && managerSelectionActive;
}

inline constexpr bool RemapSelectionHorizontalInput(SelectionUiInputEvent& event) noexcept {
    if (event.eventType == 2u && event.buttonId == 18u) {
        event.eventType = 1u;
        event.buttonId = 20u;
        return true;
    }
    if (event.eventType == 4u && event.buttonId == 19u) {
        event.eventType = 3u;
        event.buttonId = 21u;
        return true;
    }
    return false;
}

// Retail character_select.luac (0x0038341C, OnUpdateCharacterItemState L299 pc=68..74)
// evaluates `onePlayerNeedsToChoose = (numActivePlayers - 1 == numPlayersAtLeastSelected)
// and needsMainCharacterSelected`. Require `numPlayersAtLeastSelected != 0` (equivalent to
// `numActivePlayers > 1`) so 1P selection keeps InitialFocusEnabled = true while 2P-4P
// co-op leader enforcement remains unchanged.
inline constexpr std::array<unsigned char, 28> kCharacterSelectOnePlayerCheckOriginal{
    0x54, 0x09, 0x02, 0x06, 0x08, 0x0A, 0x06, 0x00, 0x39, 0x00, 0x01, 0x00,
    0x0E, 0x06, 0x00, 0x06, 0x39, 0x00, 0x01, 0x00, 0x1A, 0x00, 0x01, 0x06,
    0x1A, 0x02, 0x00, 0x06,
};

inline constexpr std::array<unsigned char, 28> kCharacterSelectOnePlayerCheckPatched{
    0x54, 0x09, 0x02, 0x06, 0x08, 0x0A, 0x06, 0x00, 0x39, 0x00, 0x01, 0x00,
    0x08, 0x0B, 0x03, 0x00, 0x39, 0x00, 0x00, 0x00, 0x1A, 0x00, 0x01, 0x06,
    0x0E, 0x06, 0x00, 0x06,
};

inline bool PatchCharacterSelectSinglePlayerFreeChoice(unsigned char* data, size_t size) noexcept {
    constexpr unsigned char kHksMagic[6]{0x1B, 'L', 'u', 'a', 'Q', 0x0E};
    if (!data || size < sizeof(kHksMagic) + kCharacterSelectOnePlayerCheckOriginal.size() ||
        std::memcmp(data, kHksMagic, sizeof(kHksMagic)) != 0) {
        return false;
    }
    size_t matchOffset = 0;
    size_t matchCount = 0;
    const size_t limit = size - kCharacterSelectOnePlayerCheckOriginal.size();
    for (size_t offset = sizeof(kHksMagic); offset <= limit; ++offset) {
        if (std::memcmp(
                data + offset,
                kCharacterSelectOnePlayerCheckOriginal.data(),
                kCharacterSelectOnePlayerCheckOriginal.size()) == 0) {
            matchOffset = offset;
            if (++matchCount > 1) return false;
        }
    }
    if (matchCount != 1) return false;
    std::memcpy(data + matchOffset, kCharacterSelectOnePlayerCheckPatched.data(), kCharacterSelectOnePlayerCheckPatched.size());
    return true;
}

template<class Load>
inline int LoadCharacterSelectionLuaBuffer(bool selectionTag, const char* buffer, size_t size, Load load) {
    std::vector<unsigned char> copy;
    const char* selected = buffer;
    if (selectionTag && buffer && size >= 34u && size <= 65536u) {
        try {
            copy.resize(size);
            memcpy(copy.data(), buffer, size);
            if (PatchCharacterSelectSinglePlayerFreeChoice(copy.data(), copy.size()))
                selected = reinterpret_cast<const char*>(copy.data());
        } catch (...) {
            // Use the original bytes when a temporary copy cannot be prepared.
        }
    }
    return load(selected);
}
}
