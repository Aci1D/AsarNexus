#pragma once
#include <cstdint>

namespace asar {

enum class CampaignScoringPolicySite : uint8_t {
    GameEndReport = 0,          // forge+0x135F802 (game_end -> Game_RequestExitExperience)
    GameEndTransition = 1,      // forge+0x135F886 (game_end post-transition branch)
    ClientEndGameEnter = 2,     // forge+0x2560EE2 (ClientEndGameHandler::Enter -> 0x1DDECA0)
    ClientEndGameUpdate = 3,    // forge+0x25613EE (ClientEndGameHandler::Update PGCR hold)
    ClientEndGameExit = 4,      // forge+0x255FD43 (0x255FAD0 post-disconnect PGCR cleanup)
    ClientTeardownAdvance = 5,  // forge+0x256A9B2 (ClientTeardown_MoveToTeardown: MUST be false)
};

// Solo: only successful local Score Attack completion uses the ordinary
// campaign end policy while preserving Score Attack gameplay/scoring/saves.
// Co-op: aligned strictly with X1 original game_Release.exe — Campaign PGCR is shown
// only when Score Attack (campaignarcade, scoring == true) is enabled; sites 0..4
// return native scoring untouched, while site 5 (forge+0x256A9B2) is forced false
// for campaignarcade so Forge never stalls in WaitingForMissionAdvance.
struct CampaignAutoAdvanceState {
    uint32_t mode{}, simulation{}, mission{}, map{}, reason{};
    bool registered{}, scoring{}, won{}, endRequested{};
    bool hasNextSubMap{};
};

constexpr bool UseCampaignAutoAdvance(const CampaignAutoAdvanceState& s) noexcept {
    return s.registered && s.scoring && s.mode == 1 && s.simulation <= 1 &&
        s.mission < 15 && s.map > 3 && s.map != UINT32_MAX && s.won &&
        (!s.endRequested || s.reason == 5);
}

constexpr bool UseCoopTeardownStallGuard(const CampaignAutoAdvanceState& s) noexcept {
    return s.registered && s.mode == 1 && s.simulation == 2 && s.scoring &&
        s.mission < 15 && s.map > 3 && s.map != UINT32_MAX;
}

constexpr bool ResolveCampaignScoringPolicy(
    CampaignScoringPolicySite site,
    const CampaignAutoAdvanceState& s,
    bool& overridden) noexcept {
    overridden = false;
    if (UseCampaignAutoAdvance(s)) {
        if (static_cast<uint8_t>(site) <= static_cast<uint8_t>(CampaignScoringPolicySite::ClientEndGameUpdate)) {
            overridden = true;
            return false;
        }
        return s.scoring;
    }
    if (site == CampaignScoringPolicySite::ClientTeardownAdvance && UseCoopTeardownStallGuard(s)) {
        overridden = true;
        return false;
    }
    return s.scoring;
}

// Preserves Campaign activity (3) under SystemLink/LAN (*(0x641A8E0) == 2) only
// during Co-op Campaign, leaving Custom/MP clamping to 0 unchanged.
constexpr uint32_t ResolveLanEndGameActivity(uint32_t originalActivity, bool isCoopCampaign) noexcept {
    return (isCoopCampaign && originalActivity == 3u) ? 3u : 0u;
}

// A-SCHED (PID 42632): ClientEndGameHandler::Update (0x2561330 @ 0x2561443/0x2561461)
// calls CampaignEndGameAction(2) + .then() every frame without checking handler+91
// (actionInFlight) or handler+92 (actionSucceeded), flooding Queue 23 ("Default",
// capacity 256) with completed task<bool> continuations while Loom decompresses cin_060.
// ClientEndGameHandler is a static singleton (RVA 0x641AA80); Enter (0x2560DC0) clears
// +88/+91/+92 on every mission entry, 0x2560B00 clears +91 (leaving +92=0) on retryable
// failure (<=5) and sets +92=1 on success or >5 retries, and final-mission 0x2560AA0
// sets +92=1, +91=0, +90=1. Use pure native state with zero second dispatch state.
struct SoloEndgameDispatchState {
    uintptr_t handler{};
    uint32_t action{};
    bool endComplete{};
    bool actionInFlight{};
    bool actionSucceeded{};
};

constexpr bool ShouldDispatchSoloEndgameAction(const SoloEndgameDispatchState& s) noexcept {
    return s.handler != 0 && s.action == 2u &&
        !s.endComplete && !s.actionInFlight && !s.actionSucceeded;
}

}
