#pragma once
#include <cstdint>
#include <cstring>
#include <span>
#include <string>
namespace asar {
// Campaign activity numbers observed at the native entry callback and in the
// main-menu Lua binding: 6 is the solo activity, 3 is the coop activity.
constexpr uint32_t CampaignActivitySolo = 6;
constexpr uint32_t CampaignActivityCoop = 3;
// Native 213EFA0 maps an activity number to the post-admission screen index.
// Screen 6 emits goto_campaign_solo, screen 7 emits goto_campaign_coop. The
// screen index, not the activity number, is what the dispatcher consumes.
constexpr uint32_t CampaignCarrierSolo = 6;
constexpr uint32_t CampaignCarrierCoop = 3;
struct CampaignCarrierRoute {
    uint32_t carrier{};       // CampaignCarrierSolo / CampaignCarrierCoop, or 0
    uint32_t event{};         // transition key that was found for this carrier
    uint32_t fallback{};      // 1 when the requested activity had no own route
    uint32_t soloPresent{};   // the live graph has goto_campaign_solo -> lobby
    uint32_t coopPresent{};   // the live graph has goto_campaign_coop -> lobby
    uint32_t rows{};          // transition rows that matched either campaign key
    bool found() const noexcept { return carrier != 0 && event != 0; }
};
// Bind the page carrier to the route that is really registered instead of to
// the local identity. A transition only counts when its destination is the
// campaign lobby; duplicate keys, unknown array sizes and unusable destinations
// are rejected rather than guessed. When both campaign keys exist the requested
// activity wins; otherwise the single installed carrier is used and flagged.
inline CampaignCarrierRoute SelectCampaignCarrier(std::span<const unsigned char> rows,
    uint32_t requestedActivity, uint32_t soloEvent, uint32_t coopEvent, uint32_t lobby) {
    CampaignCarrierRoute route{};
    if (requestedActivity != CampaignActivitySolo && requestedActivity != CampaignActivityCoop) return route;
    if (rows.empty() || rows.size() % 108 || rows.size() / 108 >= 256) return route;
    for (size_t at = 0; at < rows.size(); at += 108) {
        uint32_t key{}, target{};
        memcpy(&key, rows.data() + at, 4);
        memcpy(&target, rows.data() + at + 4, 4);
        if (key != soloEvent && key != coopEvent) continue;
        if (target != lobby) continue;
        if (key == soloEvent) {
            if (route.soloPresent) return {};   // ambiguous: refuse to pick one
            route.soloPresent = 1;
        } else {
            if (route.coopPresent) return {};
            route.coopPresent = 1;
        }
        ++route.rows;
    }
    const auto wantsCoop = requestedActivity == CampaignActivityCoop;
    if (wantsCoop ? route.coopPresent : route.soloPresent) {
        route.carrier = wantsCoop ? CampaignCarrierCoop : CampaignCarrierSolo;
        route.fallback = 0;
    } else if (route.soloPresent) {
        route.carrier = CampaignCarrierSolo; route.fallback = wantsCoop ? 1 : 0;
    } else if (route.coopPresent) {
        route.carrier = CampaignCarrierCoop; route.fallback = wantsCoop ? 0 : 1;
    }
    route.event = route.carrier == CampaignCarrierSolo ? soloEvent :
        route.carrier == CampaignCarrierCoop ? coopEvent : 0;
    if (!route.found()) return {};
    return route;
}

enum class CampaignUiDispatchDisposition : uint8_t {
    PassThrough = 0,
    RemapToSoloCarrier = 1,
    DeferCoopReturn = 2,
};

// Native OnLobbyActivityComplete (+0x213EFA0) emits index 7 (goto_campaign_coop)
// before mainmenu finishes reloading at match exit, and when the co-op session has
// already cleared/terminated during mainmenu reload it can also fall back to index 8
// (goto_custom_game, CustomGame = 0) or index 3 (goto_main_menu, Menus = 5). Calling
// those events into main_menu drops the player outside theater_lobby, so remap/defer
// them to index 6 (goto_campaign_solo -> theater_lobby) while post-game co-op return
// is active. Normal Custom Games / Main Menu navigation stays PassThrough otherwise.
inline CampaignUiDispatchDisposition ResolveCampaignCoopDispatch(
    int eventIndex, uint32_t menuPhase, bool soloCarrierReady,
    bool postGameCoopReturnActive = false,
    bool pgcrVisible = false) noexcept {
    if (menuPhase < 4 || pgcrVisible) return CampaignUiDispatchDisposition::PassThrough;
    if (eventIndex == 7) {
        if (soloCarrierReady) return CampaignUiDispatchDisposition::RemapToSoloCarrier;
        return postGameCoopReturnActive
            ? CampaignUiDispatchDisposition::DeferCoopReturn
            : CampaignUiDispatchDisposition::PassThrough;
    }
    const bool isCoopReturnFallbackEvent =
        postGameCoopReturnActive && (eventIndex == 8 || eventIndex == 3);
    if (!isCoopReturnFallbackEvent)
        return CampaignUiDispatchDisposition::PassThrough;
    return soloCarrierReady ? CampaignUiDispatchDisposition::RemapToSoloCarrier
                            : CampaignUiDispatchDisposition::DeferCoopReturn;
}

inline uint32_t ResolveCampaignGraphInitialEvent(
    uint32_t initialEvent,
    bool isMainMenuGraph,
    uint32_t menuPhase,
    bool postGameCoopReturnActive,
    uint32_t gotoCustomGameHash,
    uint32_t gotoCampaignCoopHash,
    uint32_t gotoMainMenuHash,
    uint32_t gotoCampaignSoloHash,
    bool pgcrVisible = false) noexcept {
    if (!postGameCoopReturnActive || !isMainMenuGraph || menuPhase < 4 || pgcrVisible)
        return initialEvent;
    if (initialEvent == gotoCustomGameHash ||
        initialEvent == gotoCampaignCoopHash ||
        initialEvent == gotoMainMenuHash)
        return gotoCampaignSoloHash;
    return initialEvent;
}

struct CoopMatchReturnLatch {
    bool latched{};
    bool inCoopMatch{};
    uint64_t returnWindowUntilTick{};

    bool Update(
        uint64_t nowTick,
        uint64_t windowMs,
        bool inGameWorld,
        uint32_t gameMode,
        uint32_t simulationMode,
        bool coopEndpointActive,
        bool inTheaterLobby,
        bool pgcrVisible) noexcept {
        if (inGameWorld && gameMode == 1 && simulationMode == 2 &&
            (coopEndpointActive || latched)) {
            latched = true;
            inCoopMatch = true;
            returnWindowUntilTick = 0;
            return true;
        }
        if (!latched) {
            return false;
        }
        // Keep the latch armed across the entire PGCR lifetime (0x6415D98 != 0)
        // even after Action 3 releases the active endpoint early.
        if (pgcrVisible) {
            inCoopMatch = false;
            returnWindowUntilTick = 0;
            return true;
        }
        if (inTheaterLobby) {
            Clear();
            return false;
        }
        if (inCoopMatch || returnWindowUntilTick == 0) {
            inCoopMatch = false;
            returnWindowUntilTick = nowTick + windowMs;
        }
        if (nowTick >= returnWindowUntilTick) {
            Clear();
            return false;
        }
        return true;
    }

    bool Active(uint64_t nowTick) const noexcept {
        if (!latched) return false;
        if (inCoopMatch || returnWindowUntilTick == 0) return true;
        return nowTick < returnWindowUntilTick;
    }

    void Clear() noexcept {
        latched = false;
        inCoopMatch = false;
        returnWindowUntilTick = 0;
    }
};

struct ManagedCoopReturnTracker {
    bool inManagedCoopMatch{};
    uint64_t pendingUntilTick{};

    bool Update(
        uint64_t nowTick,
        uint64_t windowMs,
        bool inGameWorld,
        uint32_t gameMode,
        uint32_t simulationMode,
        bool managedCoopOwned,
        bool inTheaterLobby,
        bool pgcrVisible = false) noexcept {
        if (inGameWorld && gameMode == 1 && simulationMode == 2 && managedCoopOwned) {
            inManagedCoopMatch = true;
            pendingUntilTick = 0;
            return false;
        }
        // While campaign PGCR (0x6415D98 != 0) is visible, hold the post-game return
        // state suspended so CampaignCompletionObserver never hijacks campaign_carnage.
        if (pgcrVisible) {
            if (pendingUntilTick != 0) {
                inManagedCoopMatch = true;
                pendingUntilTick = 0;
            }
            return false;
        }
        if (inTheaterLobby) {
            inManagedCoopMatch = false;
            pendingUntilTick = 0;
            return false;
        }
        if (inManagedCoopMatch) {
            inManagedCoopMatch = false;
            pendingUntilTick = nowTick + windowMs;
            return true;
        }
        if (pendingUntilTick != 0 && nowTick >= pendingUntilTick) {
            pendingUntilTick = 0;
        }
        return false;
    }

    bool Active(uint64_t nowTick) const noexcept {
        return inManagedCoopMatch || (pendingUntilTick != 0 && nowTick < pendingUntilTick);
    }

    void Clear() noexcept {
        inManagedCoopMatch = false;
        pendingUntilTick = 0;
    }
};

inline bool ShouldReplayDeferredCoopReturn(
    bool deferred, bool timedOut, bool alreadyInLobby, uint32_t menuPhase, bool soloCarrierReady,
    bool& clearPending, bool* expired = nullptr, bool pgcrVisible = false) noexcept {
    clearPending = false;
    if (expired) *expired = false;
    if (!deferred || pgcrVisible) return false;
    if (alreadyInLobby) {
        clearPending = true;
        return false;
    }
    if (timedOut) {
        clearPending = true;
        if (expired) *expired = true;
        return false;
    }
    if (menuPhase >= 4 && soloCarrierReady) {
        clearPending = true;
        return true;
    }
    return false;
}

enum class CampaignCarrierContext : uint8_t {
    ForegroundMainMenu = 0,
    PostGameCoopReturn = 1,
};

struct CampaignMenuNodeSnapshot {
    uint32_t menuPhase{};
    uint32_t registryPhase{};
    bool retainedAssetsReady{};
    bool hasReceiver{};
    uint32_t nodeName{};
    bool hasScreen{};
    uint32_t screenLoadPhase{};
    bool hasScreenWindow{};
};

inline bool IsMenuNodeReadyForCarrier(
    const CampaignMenuNodeSnapshot& s,
    CampaignCarrierContext context,
    uint32_t mainMenuHash,
    uint32_t lobbyHash) noexcept
{
    if (s.menuPhase < 4 || !s.hasReceiver || s.nodeName == 0) return false;
    if (context == CampaignCarrierContext::ForegroundMainMenu) {
        return s.nodeName == mainMenuHash && s.hasScreen &&
               s.screenLoadPhase == 2 && s.hasScreenWindow;
    }
    // PostGameCoopReturn: requires registry & retained UI assets armed.
    if (s.registryPhase != 3 || !s.retainedAssetsReady) return false;
    // If already on theater_lobby (even while its screen is still loading), do not re-dispatch.
    if (s.nodeName == lobbyHash) return false;
    // Screenless initial node (e.g. 'off') is immediately eligible via 'any' transition;
    // if a transient screen object exists, wait for loadPhase == 2 + window so we don't race XAML load.
    return !s.hasScreen || (s.screenLoadPhase == 2 && s.hasScreenWindow);
}

constexpr bool IsPostgameUiBlockingReturn(uint32_t postgameUi) noexcept {
    return postgameUi != 0;
}

inline std::string FormatCoopObservationFields(uint32_t postgameUi, bool selectionAssets) {
    return std::string(",\"postgameUi\":") + std::to_string(postgameUi) +
        ",\"selectionAssets\":" + (selectionAssets ? "true" : "false");
}
}
