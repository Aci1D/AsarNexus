#include "CampaignAutoAdvance.h"
#include "CampaignBootstrap.h"
#include "CampaignCompletionObserver.h"
#include "CoopBridge.h"
#include "NativePatchSet.h"
#include <array>
#include <atomic>
#include <cstring>
#include <intrin.h>
#include <sstream>

namespace asar {
namespace {
auto* const image = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
std::array<std::atomic<uint64_t>, 6> calls{};
std::atomic<uint64_t> lanActivityPreserved{};
std::atomic<uint64_t> soloEndgameDispatched{};
std::atomic<uint64_t> soloEndgameDuplicateSuppressed{};
thread_local uintptr_t gSuppressedSoloTaskOut{};
std::atomic<uint32_t> lastMap{}, lastMission{}, lastThread{};
std::atomic<bool> lastCoopPgcr{};

template<class T> bool read(uintptr_t at, T& v) noexcept {
    SIZE_T bytes{};
    return at >= 65536 && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(at), &v, sizeof(v), &bytes) && bytes == sizeof(v);
}

bool readCampaignState(bool scoring, CampaignAutoAdvanceState& s) noexcept {
    uint32_t index{}; uintptr_t tls{}, game{}; uint8_t won{}, requested{};
    if (!read(reinterpret_cast<uintptr_t>(image + 0x5f1d56c), index) || index >= 1088 ||
        !read(__readgsqword(0x58) + index * sizeof(uintptr_t), tls) || !read(tls + 0x15a0, game) || !game ||
        !read(game + 8, s.mode) || !read(game + 12, s.simulation) ||
        !read(game + 0x36038, s.mission) || !read(game + 0x3603c, s.map) ||
        !read(game + 0x56758, won) || !read(game + 0x56750, requested) || !read(game + 0x56754, s.reason)) return false;
    s.scoring = scoring;
    s.won = won != 0;
    s.endRequested = requested != 0;
    s.registered = CampaignHasRoute(s.map);
    return true;
}

bool isActiveCoopCampaign() noexcept {
    uint32_t index{}, mode{}, simulation{};
    uintptr_t tls{}, game{};
    return read(reinterpret_cast<uintptr_t>(image + 0x5f1d56c), index) && index < 1088 &&
        read(__readgsqword(0x58) + index * sizeof(uintptr_t), tls) &&
        read(tls + 0x15a0, game) && game &&
        read(game + 8, mode) && mode == 1 &&
        read(game + 12, simulation) && simulation == 2;
}

// Invoked from 0x135ECD1 inside Game_RequestExitExperience when *(0x641A8E0) == 2.
// Preserves activity == 3 (Campaign) in Co-op Campaign while leaving session+408->vt+160 matchId intact.
uint32_t __fastcall resolveLanRequestActivity(uint32_t originalActivity) noexcept {
    const auto error = GetLastError();
    const bool coop = isActiveCoopCampaign();
    const uint32_t resolved = ResolveLanEndGameActivity(originalActivity, coop);
    if (resolved == 3u) lanActivityPreserved.fetch_add(1, std::memory_order_relaxed);
    SetLastError(error);
    return resolved;
}

// Invoked at 0x2560E21 inside ClientEndGameHandler::Enter (call 0x2336E60).
// Undoes the 0x2560E19 cmovz activity=3->0 clamp only for Co-op Campaign under LAN mode.
uintptr_t __fastcall setClientEndGameActivity(uintptr_t handler, uint32_t activity) {
    const auto error = GetLastError();
    uint32_t lanMode{};
    if (activity == 0u && read(reinterpret_cast<uintptr_t>(image + 0x641a8e0), lanMode) &&
        lanMode == 2u && isActiveCoopCampaign()) {
        activity = 3u;
        lanActivityPreserved.fetch_add(1, std::memory_order_relaxed);
    }
    SetLastError(error);
    return reinterpret_cast<uintptr_t(__fastcall*)(uintptr_t, uint32_t)>(image + 0x2336e60)(handler, activity);
}

// A-W1 (PID 42632 / A-SCHED): Guard ClientEndGameHandler::Update (0x2561443 -> 0x255FAD0)
// and its chained .then(0x2560AC0) call (0x2561461 -> 0x255EDC0) against per-frame
// re-entry while handler+91 (actionInFlight) is set, preventing Queue 23 ("Default",
// capacity 256) exhaustion while Loom decompresses cin_060.
uintptr_t* __fastcall soloEndgameActionHook(uintptr_t handler, uintptr_t* taskOut, const uint32_t* actionPtr) {
    gSuppressedSoloTaskOut = 0;
    const auto error = GetLastError();
    uint32_t action = 0;
    uint8_t endComplete = 0, actionInFlight = 0, actionSucceeded = 0;
    if (actionPtr && read(reinterpret_cast<uintptr_t>(actionPtr), action) && action == 2u &&
        handler &&
        read(handler + 88, endComplete) &&
        read(handler + 91, actionInFlight) &&
        read(handler + 92, actionSucceeded)) {
        const SoloEndgameDispatchState state{
            handler,
            action,
            endComplete != 0,
            actionInFlight != 0,
            actionSucceeded != 0,
        };
        if (!ShouldDispatchSoloEndgameAction(state)) {
            if (taskOut) {
                taskOut[0] = 0;
                taskOut[1] = 0;
                gSuppressedSoloTaskOut = reinterpret_cast<uintptr_t>(taskOut);
            }
            soloEndgameDuplicateSuppressed.fetch_add(1, std::memory_order_relaxed);
            SetLastError(error);
            return taskOut;
        }
        soloEndgameDispatched.fetch_add(1, std::memory_order_relaxed);
    }
    SetLastError(error);
    return reinterpret_cast<uintptr_t*(__fastcall*)(uintptr_t, uintptr_t*, const uint32_t*)>(image + 0x255fad0)(
        handler, taskOut, actionPtr);
}

uintptr_t* __fastcall soloEndgameThenHook(const uintptr_t* taskIn, uintptr_t* taskOut, uintptr_t* handlerSlot) {
    if (gSuppressedSoloTaskOut &&
        reinterpret_cast<uintptr_t>(taskIn) == gSuppressedSoloTaskOut &&
        taskIn && taskIn[0] == 0 && taskIn[1] == 0) {
        gSuppressedSoloTaskOut = 0;
        if (taskOut) {
            taskOut[0] = 0;
            taskOut[1] = 0;
        }
        return taskOut;
    }
    gSuppressedSoloTaskOut = 0;
    return reinterpret_cast<uintptr_t*(__fastcall*)(const uintptr_t*, uintptr_t*, uintptr_t*)>(image + 0x255edc0)(
        taskIn, taskOut, handlerSlot);
}

template<CampaignScoringPolicySite Site> bool __fastcall completionScoringPolicy() {
    const auto scoring = reinterpret_cast<bool(__fastcall*)()>(image + 0x131d6d0)();
    const auto error = GetLastError();
    CampaignAutoAdvanceState state{};
    bool result = scoring;
    bool overridden = false;
    if (readCampaignState(scoring, state)) {
        result = ResolveCampaignScoringPolicy(Site, state, overridden);
        if (overridden) {
            lastMap.store(state.map, std::memory_order_relaxed);
            lastMission.store(state.mission, std::memory_order_relaxed);
            lastThread.store(GetCurrentThreadId(), std::memory_order_relaxed);
            lastCoopPgcr.store(state.simulation == 2, std::memory_order_relaxed);
            calls[static_cast<size_t>(Site)].fetch_add(1, std::memory_order_relaxed);
        }
    } else if constexpr (Site == CampaignScoringPolicySite::ClientEndGameExit) {
        // After world teardown on disconnect, 0x131D6D0 returns false once game == nullptr.
        // If campaignarcade PGCR (0x6415D98 == 4) is still open, keep 0x255FD43 true so
        // 0x255FAD0 executes 0x1DDE280 (clear 0x6415D98) and returns cleanly to lobby.
        uint32_t postgameUi{};
        if (!scoring && (CoopBridgeHasActiveEndpoint() || asar::campaign::IsCoopMatchReturnLatched()) &&
            read(reinterpret_cast<uintptr_t>(image + 0x6415d98), postgameUi) && postgameUi == 4u) {
            result = true;
            lastCoopPgcr.store(true, std::memory_order_relaxed);
            calls[static_cast<size_t>(Site)].fetch_add(1, std::memory_order_relaxed);
        }
    }
    SetLastError(error);
    return result;
}

struct Site { uint32_t rva; std::array<unsigned char, 16> expected; const void* hook; };
}

DWORD PrepareCampaignAutoAdvance(unsigned char* candidate, NativePatchSet& patches) noexcept {
    if (candidate != image) return ERROR_INVALID_ADDRESS;

    // Call-site policy only across all 6 verified 0x131D6D0 sites: never replace
    // the global metagame predicate. Solo keeps its 4-site auto-advance flip;
    // Co-op follows X1 (native scoring on sites 0..4) and forces site 5 false for campaignarcade.
    const std::array<Site, 6> sites{{
        {0x135f802, {0xe8,0xc9,0xde,0xfb,0xff,0x84,0xc0,0x74,0x29,0x8b,0x93,0x3c,0x60,0x03,0x00,0x8b}, reinterpret_cast<void*>(&completionScoringPolicy<CampaignScoringPolicySite::GameEndReport>)},
        {0x135f886, {0xe8,0x45,0xde,0xfb,0xff,0x84,0xc0,0x75,0x28,0x8b,0x93,0x3c,0x60,0x03,0x00,0x8b}, reinterpret_cast<void*>(&completionScoringPolicy<CampaignScoringPolicySite::GameEndTransition>)},
        {0x2560ee2, {0xe8,0xe9,0xc7,0xdb,0xfe,0x84,0xc0,0x74,0x3e,0x48,0x8b,0xcf,0xe8,0xbd,0x5e,0xdd}, reinterpret_cast<void*>(&completionScoringPolicy<CampaignScoringPolicySite::ClientEndGameEnter>)},
        {0x25613ee, {0xe8,0xdd,0xc2,0xdb,0xfe,0x84,0xc0,0x0f,0x85,0xec,0x00,0x00,0x00,0x48,0x8b,0x4e}, reinterpret_cast<void*>(&completionScoringPolicy<CampaignScoringPolicySite::ClientEndGameUpdate>)},
        {0x255fd43, {0xe8,0x88,0xd9,0xdb,0xfe,0x84,0xc0,0x0f,0x85,0x32,0x01,0x00,0x00,0xe8,0x5b,0x86}, reinterpret_cast<void*>(&completionScoringPolicy<CampaignScoringPolicySite::ClientEndGameExit>)},
        {0x256a9b2, {0xe8,0x19,0x2d,0xdb,0xfe,0x84,0xc0,0x75,0x1a,0xc7,0x44,0x24,0x60,0x01,0x00,0x00}, reinterpret_cast<void*>(&completionScoringPolicy<CampaignScoringPolicySite::ClientTeardownAdvance>)},
    }};
    for (const auto& s : sites)
        if (memcmp(candidate + s.rva, s.expected.data(), s.expected.size()) || patches.Overlaps(candidate + s.rva, s.expected.size())) return ERROR_REVISION_MISMATCH;

    // Preserve activity == 3 (Campaign) across *(0x641A8E0) == 2 (LAN) in:
    // 1) Game_RequestExitExperience (0x135ECC8..0x135ECD7: cmp [rax+1790h],2; jnz; xor ebx,ebx; call 0x2078EA0)
    // 2) ClientEndGameHandler::Enter (0x2560E12..0x2560E25: cmp [rax+1790h],2; cmovz ebx,esi; mov edx,ebx; mov rcx,rdi; call 0x2336E60)
    constexpr std::array<unsigned char, 16> requestLanContext{
        0x83,0xb8,0x90,0x17,0x00,0x00,0x02,0x75,0x31,0x33,0xdb,0xe8,0xc8,0xa1,0xd1,0x00};
    constexpr std::array<unsigned char, 20> enterLanContext{
        0x83,0xb8,0x90,0x17,0x00,0x00,0x02,0x0f,0x44,0xde,0x8b,0xd3,0x48,0x8b,0xcf,0xe8,0x3a,0x60,0xdd,0xff};
    // 3) Solo Normal ClientEndGameHandler::Update (0x2561440..0x2561465):
    //    mov rcx, rsi; call 0x255FAD0; nop; mov [rsp+108h], rsi; lea r8, [rsp+108h];
    //    lea rdx, [rsp+38h]; mov rcx, rax; call 0x255EDC0
    constexpr std::array<unsigned char, 38> soloEndgameUpdateContext{
        0x48,0x8b,0xce,
        0xe8,0x88,0xe6,0xff,0xff,
        0x90,
        0x48,0x89,0xb4,0x24,0x08,0x01,0x00,0x00,
        0x4c,0x8d,0x84,0x24,0x08,0x01,0x00,0x00,
        0x48,0x8d,0x54,0x24,0x38,
        0x48,0x8b,0xc8,
        0xe8,0x5a,0xd9,0xff,0xff};
    if (memcmp(candidate + 0x135ecc8, requestLanContext.data(), requestLanContext.size()) ||
        patches.Overlaps(candidate + 0x135ecd1, 7) ||
        memcmp(candidate + 0x2560e12, enterLanContext.data(), enterLanContext.size()) ||
        patches.Overlaps(candidate + 0x2560e21, 5) ||
        memcmp(candidate + 0x2561440, soloEndgameUpdateContext.data(), soloEndgameUpdateContext.size()) ||
        patches.Overlaps(candidate + 0x2561443, 5) ||
        patches.Overlaps(candidate + 0x2561461, 5)) {
        return ERROR_REVISION_MISMATCH;
    }

    try {
        for (const auto& s : sites)
            if (const auto e = patches.Redirect(candidate + s.rva, std::span(s.expected).first(5), s.hook, true)) return e;

        // 48-byte aligned thunk replacing 7 bytes at 0x135ECD1 (xor ebx,ebx; call 0x2078EA0):
        //   00: sub rsp, 0x28          (align stack + shadow space)
        //   04: mov ecx, ebx           (pass original activity)
        //   06: call qword [rip+0x14]  (-> resolveLanRequestActivity, at +0x20)
        //   0C: mov ebx, eax           (3 for Co-op Campaign, 0 otherwise)
        //   0E: add rsp, 0x28          (restore stack)
        //   12: jmp qword [rip+0x10]   (tail-call 0x2078EA0 -> returns to 0x135ECD6 -> 0x135ECD8, at +0x28)
        std::array<unsigned char, 48> lanRequestThunk{
            0x48, 0x83, 0xec, 0x28,
            0x8b, 0xcb,
            0xff, 0x15, 0x14, 0x00, 0x00, 0x00,
            0x8b, 0xd8,
            0x48, 0x83, 0xc4, 0x28,
            0xff, 0x25, 0x10, 0x00, 0x00, 0x00,
            0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc,
            0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0,
        };
        const auto resolverAddr = reinterpret_cast<uintptr_t>(&resolveLanRequestActivity);
        const auto getLifeCycleAddr = reinterpret_cast<uintptr_t>(candidate + 0x2078ea0);
        memcpy(lanRequestThunk.data() + 0x20, &resolverAddr, sizeof(resolverAddr));
        memcpy(lanRequestThunk.data() + 0x28, &getLifeCycleAddr, sizeof(getLifeCycleAddr));
        const auto* thunk = patches.Emit(lanRequestThunk);
        if (const auto e = patches.Redirect(candidate + 0x135ecd1, std::span(requestLanContext).subspan(9, 7), thunk, true)) return e;
        if (const auto e = patches.Redirect(candidate + 0x2560e21, std::span(enterLanContext).subspan(15, 5), reinterpret_cast<void*>(&setClientEndGameActivity), true)) return e;
        if (const auto e = patches.Redirect(candidate + 0x2561443, std::span(soloEndgameUpdateContext).subspan(3, 5), reinterpret_cast<void*>(&soloEndgameActionHook), true)) return e;
        if (const auto e = patches.Redirect(candidate + 0x2561461, std::span(soloEndgameUpdateContext).subspan(33, 5), reinterpret_cast<void*>(&soloEndgameThenHook), true)) return e;
        return ERROR_SUCCESS;
    } catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}

void JournalCampaignAutoAdvance() noexcept {
    try {
        static std::array<uint64_t, 6> previous{};
        static uint64_t previousLan{};
        static uint64_t previousSoloDispatched{};
        static uint64_t previousSoloSuppressed{};
        std::array<uint64_t, 6> current{};
        for (size_t i = 0; i < current.size(); ++i) current[i] = calls[i].load(std::memory_order_relaxed);
        const auto currentLan = lanActivityPreserved.load(std::memory_order_relaxed);
        const auto currentSoloDispatched = soloEndgameDispatched.load(std::memory_order_relaxed);
        const auto currentSoloSuppressed = soloEndgameDuplicateSuppressed.load(std::memory_order_relaxed);
        if (current == previous && currentLan == previousLan &&
            currentSoloDispatched == previousSoloDispatched &&
            currentSoloSuppressed == previousSoloSuppressed) return;
        previous = current;
        previousLan = currentLan;
        previousSoloDispatched = currentSoloDispatched;
        previousSoloSuppressed = currentSoloSuppressed;
        std::ostringstream out;
        out << "{\"event\":\"campaign.score-attack-auto-advance\",\"tick\":" << GetTickCount64()
            << ",\"policyTid\":" << lastThread.load() << ",\"missionId\":" << lastMission.load()
            << ",\"mapId\":" << lastMap.load() << ",\"expectedNext\":" << CampaignExpectedNext(lastMap.load())
            << ",\"coopPgcr\":" << (lastCoopPgcr.load() ? "true" : "false")
            << ",\"endReportPolicy\":" << current[0] << ",\"endTransitionPolicy\":" << current[1]
            << ",\"enterPolicy\":" << current[2] << ",\"updatePolicy\":" << current[3]
            << ",\"exitPolicy\":" << current[4] << ",\"teardownPolicy\":" << current[5]
            << ",\"lanActivityPreserved\":" << currentLan
            << ",\"soloEndgameDispatched\":" << currentSoloDispatched
            << ",\"soloEndgameDuplicateSuppressed\":" << currentSoloSuppressed
            << ",\"nativeCampaignFlow\":true,\"scoringPreserved\":true}";
        const auto text = out.str(); CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
    } catch (...) {}
}
}
