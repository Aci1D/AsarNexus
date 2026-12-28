#include "CampaignCompletionObserver.h"
#include "CampaignBootstrap.h"
#include "CampaignBootstrapInternal.h"
#include "CampaignLocalEntryRouter.h"
#include "CampaignMenuGraphPatcher.h"
#include "CampaignEntryRoute.h"
#include "CampaignMenuRoute.h"
#include "CoopBridge.h"
#include "CampaignRequestIdentity.h"
#include <array>
#include <atomic>
#include <cstring>
#include <set>
#include <sstream>
#include <vector>

namespace asar::campaign {
namespace {

using CampaignVmUpdateFn = char(__fastcall*)(uintptr_t);
using ReportServiceReadyFn = bool(__fastcall*)(uintptr_t, uint32_t);
CampaignVmUpdateFn gOriginalCampaignVmUpdate{};
ReportServiceReadyFn gOriginalReportServiceReady{};
thread_local uintptr_t gUpdatingCampaignVm{};
std::atomic<uint64_t> gVmUpdateCalls{}, gVmUpdateReturns{}, gVmReadyTrue{}, gVmReadyFalse{}, gVmUpdateTick{};
std::atomic<uintptr_t> gLastUpdatedVm{}, gLastReadyQueryVm{};
std::atomic<uint32_t> gVmUpdateTid{}, gVmBeforeFlags{}, gVmAfterFlags{}, gVmContextBefore{}, gVmContextAfter{};

using DispatchUiEventByIndexFn = uintptr_t(__fastcall*)(int);
DispatchUiEventByIndexFn gOriginalDispatchUiEventByIndex{};
std::atomic<uint32_t> gCoopCarrierDispatches{}, gDeferredCoopReturns{}, gDeferredCoopReturnReplays{}, gCoopFallbackIntercepts{};
constexpr uint64_t kDeferredCoopReturnWindowMs = 60000ull;
std::atomic<uint64_t> gPendingCoopReturnUntilTick{};
SRWLOCK gCoopReturnTrackerLock = SRWLOCK_INIT;
asar::ManagedCoopReturnTracker gCoopReturnTracker{};
asar::CoopMatchReturnLatch gCoopMatchReturnLatch{};
std::atomic<bool> gCoopMatchReturnLatched{};
struct MainThreadWorldObservation {
    bool valid{}, inCampaignWorld{};
    uint32_t gameMode{}, simulationMode{};
    int32_t lifecycleState{-1};
};
MainThreadWorldObservation gObservedWorld{}; // protected by gCoopReturnTrackerLock

bool readCurrentGameModeAndSim(bool& inGameWorld, uint32_t& gameMode, uint32_t& simulationMode) noexcept {
    inGameWorld = false;
    gameMode = 0;
    simulationMode = 0;
    try {
        const auto tls = BootstrapValue<uintptr_t>(__readgsqword(0x58) + BootstrapValue<uint32_t>(BootstrapRva(0x5f1d56c)) * sizeof(uintptr_t));
        const auto game = BootstrapValue<uintptr_t>(tls + 0x15a0);
        inGameWorld = game && (BootstrapValue<uint8_t>(game) != 0 || BootstrapValue<uint8_t>(game + 1) != 0);
        if (!inGameWorld) return true;
        gameMode = BootstrapValue<uint32_t>(game + 8);
        simulationMode = BootstrapValue<uint32_t>(game + 12);
        return true;
    } catch (...) {
        return false;
    }
}

bool isPgcrVisible() noexcept {
    try {
        return BootstrapValue<uint32_t>(BootstrapRva(0x6415d98)) != 0;
    } catch (...) {
        return false;
    }
}

void clearManagedCoopReturnState() noexcept {
    gPendingCoopReturnUntilTick.store(0);
    AcquireSRWLockExclusive(&gCoopReturnTrackerLock);
    gCoopReturnTracker.Clear();
    ReleaseSRWLockExclusive(&gCoopReturnTrackerLock);
}

bool updateManagedCoopReturnState(uint64_t nowTick, bool inTheaterLobby, bool pgcrVisible,
    bool& armedOnMatchExit, bool publishMainThreadObservation) noexcept {
    armedOnMatchExit = false;
    bool inGameWorld{};
    uint32_t gameMode{}, simulationMode{};
    const bool stateReadOk = readCurrentGameModeAndSim(inGameWorld, gameMode, simulationMode);
    MainThreadWorldObservation observation{};
    if (publishMainThreadObservation && stateReadOk) {
        observation = {true, inGameWorld && gameMode == 1, gameMode, simulationMode};
        try { observation.lifecycleState = BootstrapValue<int32_t>(BootstrapRva(0x6418e98)); }
        catch (...) { observation.lifecycleState = -1; }
    }
    const bool coopEndpointActive = CoopBridgeHasActiveEndpoint();
    AcquireSRWLockExclusive(&gCoopReturnTrackerLock);
    if (observation.valid) gObservedWorld = observation;
    bool latched = gCoopMatchReturnLatch.Active(nowTick);
    if (stateReadOk) {
        latched = gCoopMatchReturnLatch.Update(
            nowTick, kDeferredCoopReturnWindowMs, inGameWorld, gameMode, simulationMode,
            coopEndpointActive, inTheaterLobby, pgcrVisible);
        gCoopMatchReturnLatched.store(latched, std::memory_order_release);
        const bool managedOwned =
            coopEndpointActive || latched || CampaignAcceptedRequests() != 0;
        armedOnMatchExit = gCoopReturnTracker.Update(
            nowTick, kDeferredCoopReturnWindowMs, inGameWorld, gameMode, simulationMode,
            managedOwned, inTheaterLobby, pgcrVisible);
    }
    const bool active = !pgcrVisible && gCoopReturnTracker.Active(nowTick);
    ReleaseSRWLockExclusive(&gCoopReturnTrackerLock);
    if (armedOnMatchExit) {
        gPendingCoopReturnUntilTick.store(nowTick + kDeferredCoopReturnWindowMs);
    }
    return active;
}

uint32_t readVmFlags(uintptr_t vm) noexcept {
    std::array<uint8_t, 4> flags{};
    SIZE_T n{};
    if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(vm + 96), flags.data(), flags.size(), &n) || n != flags.size())
        return UINT32_MAX;
    return flags[0] | (flags[1] << 8) | (flags[2] << 16) | (flags[3] << 24);
}

uint32_t readReportContextFlags() noexcept {
    auto* base = BootstrapImage();
    uintptr_t context{};
    SIZE_T n{};
    if (!ReadProcessMemory(GetCurrentProcess(), base + 0x63efed8, &context, sizeof(context), &n) || n != sizeof(context) || !context)
        return UINT32_MAX;
    uint8_t pending{}, cached{};
    if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(context), &pending, 1, &n) || n != 1 ||
        !ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(context + 48), &cached, 1, &n) || n != 1)
        return UINT32_MAX;
    return pending | (cached << 8);
}

bool __fastcall observeReportServiceReady(uintptr_t service, uint32_t activity) {
    const auto result = gOriginalReportServiceReady(service, activity);
    const auto returned = GetLastError();
    if (gUpdatingCampaignVm && activity == 3) {
        gLastReadyQueryVm.store(gUpdatingCampaignVm, std::memory_order_relaxed);
        if (result) gVmReadyTrue.fetch_add(1, std::memory_order_relaxed);
        else gVmReadyFalse.fetch_add(1, std::memory_order_relaxed);
    }
    SetLastError(returned);
    return result;
}

char __fastcall observeCampaignVmUpdate(uintptr_t vm) {
    const auto incoming = GetLastError();
    gVmUpdateCalls.fetch_add(1, std::memory_order_relaxed);
    gLastUpdatedVm.store(vm, std::memory_order_relaxed);
    gVmUpdateTick.store(GetTickCount64(), std::memory_order_relaxed);
    gVmUpdateTid.store(GetCurrentThreadId(), std::memory_order_relaxed);
    gVmBeforeFlags.store(readVmFlags(vm), std::memory_order_relaxed);
    gVmContextBefore.store(readReportContextFlags(), std::memory_order_relaxed);
    const auto previousVm = gUpdatingCampaignVm;
    gUpdatingCampaignVm = vm;
    char result{};
    DWORD returned{};
    __try {
        SetLastError(incoming);
        result = gOriginalCampaignVmUpdate(vm);
        returned = GetLastError();
        gVmUpdateReturns.fetch_add(1, std::memory_order_relaxed);
        gVmAfterFlags.store(readVmFlags(vm), std::memory_order_relaxed);
        gVmContextAfter.store(readReportContextFlags(), std::memory_order_relaxed);
    } __finally {
        gUpdatingCampaignVm = previousVm;
    }
    SetLastError(returned);
    return result;
}

uintptr_t __fastcall dispatchCampaignUiEventByIndex(int eventIndex) {
    if (eventIndex == 7 || eventIndex == 8 || eventIndex == 3) {
        const auto incoming = GetLastError();
        const uint32_t currentMenuPhase = GetMenuPatchPhase();
        const auto now = GetTickCount64();
        const bool pgcrVisible = isPgcrVisible();
        bool armedOnExit = false;
        const bool postGameCoopReturnActive = !pgcrVisible && (
            updateManagedCoopReturnState(now, false, pgcrVisible, armedOnExit, false) ||
            gPendingCoopReturnUntilTick.load() > now);
        bool ready = false;
        if (currentMenuPhase >= 4 && !pgcrVisible && (eventIndex == 7 || postGameCoopReturnActive)) {
            CampaignLocalEntryRoute route{};
            ready = PrepareCoopReturnRoute(route, postGameCoopReturnActive) == ERROR_SUCCESS &&
                route.carrierEvent == BootstrapMenuHash("goto_campaign_solo");
        }
        const auto action = asar::ResolveCampaignCoopDispatch(
            eventIndex, currentMenuPhase, ready, postGameCoopReturnActive, pgcrVisible);
        if (action == asar::CampaignUiDispatchDisposition::RemapToSoloCarrier) {
            if (eventIndex == 8 || eventIndex == 3) {
                ++gCoopFallbackIntercepts;
                std::ostringstream out;
                out << "{\"event\":\"campaign.coop-fallback-intercepted\",\"tick\":" << now
                    << ",\"tid\":" << GetCurrentThreadId()
                    << ",\"originalEventIndex\":" << eventIndex
                    << ",\"remappedEventIndex\":6}";
                const auto text = out.str();
                CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
            }
            eventIndex = 6;
            ++gCoopCarrierDispatches;
            clearManagedCoopReturnState();
        } else if (action == asar::CampaignUiDispatchDisposition::DeferCoopReturn) {
            if (gPendingCoopReturnUntilTick.exchange(now + kDeferredCoopReturnWindowMs) == 0) {
                std::ostringstream out;
                out << "{\"event\":\"campaign.coop-return-deferred\",\"tick\":" << now
                    << ",\"tid\":" << GetCurrentThreadId() << ",\"menuPhase\":" << currentMenuPhase
                    << ",\"originalEventIndex\":" << eventIndex << '}';
                const auto text = out.str();
                CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
            }
            if (eventIndex == 8 || eventIndex == 3) {
                ++gCoopFallbackIntercepts;
            }
            ++gDeferredCoopReturns;
            SetLastError(incoming);
            return 0;
        }
        SetLastError(incoming);
    }
    return gOriginalDispatchUiEventByIndex(eventIndex);
}

} // namespace

void ObserveTransitionState() noexcept {
    static ULONGLONG next{};
    static std::array<uint32_t, 25> previous{};
    static uint64_t generation{};
    static bool captured{};
    static std::atomic_flag busy = ATOMIC_FLAG_INIT;
    if (busy.test_and_set(std::memory_order_acquire)) return;
    struct Release { std::atomic_flag& flag; ~Release() { flag.clear(std::memory_order_release); } } release{busy};
    const auto now = GetTickCount64();
    if ((!CampaignAcceptedRequests() && !CoopBridgeHasActiveEndpoint() && !IsCoopMatchReturnLatched()) || now < next) return;
    next = now + 500;
    try {
        const auto tls = BootstrapValue<uintptr_t>(__readgsqword(0x58) + BootstrapValue<uint32_t>(BootstrapRva(0x5f1d56c)) * sizeof(uintptr_t));
        const auto game = BootstrapValue<uintptr_t>(tls + 0x15a0);
        if (!game || BootstrapValue<uint32_t>(game + 8) != 1) return;
        asar::CampaignObservationIdentity identity{};
        if (!asar::TryObserveCampaignIdentity(identity)) return;
        std::array<uint32_t, 25> state{
            BootstrapValue<uint32_t>(game + 0x3603c), BootstrapValue<uint8_t>(game + 0x56758),
            BootstrapValue<uint8_t>(game + 0x56750), BootstrapValue<uint32_t>(game + 0x56754), BootstrapValue<uint32_t>(BootstrapRva(0x6418e98)),
            0, 0, 0, BootstrapValue<uint32_t>(BootstrapRva(0x6415d98)), BootstrapValue<uint8_t>(BootstrapRva(0x5e58ecf)), BootstrapValue<uint32_t>(BootstrapRva(0x59b7864)),
            BootstrapValue<uint32_t>(game + 0x36038), BootstrapValue<uint8_t>(game + 0x56751), BootstrapValue<uint8_t>(game + 0x5675a),
            BootstrapValue<uint8_t>(game + 0x5675b), BootstrapValue<uint8_t>(BootstrapRva(0x5e58ed0)), BootstrapValue<uint32_t>(BootstrapRva(0x5e58ed4)),
            BootstrapValue<uint32_t>(BootstrapRva(0x5e58ee8)), BootstrapValue<uint32_t>(BootstrapRva(0x5e58ee8) + 0x36030),
            BootstrapValue<uint32_t>(BootstrapRva(0x5e58ee8) + 0x36034), BootstrapValue<uint32_t>(BootstrapRva(0x5e58ee8) + 0x36038 + 0x1150), 0, 0, 0, 0};
        CampaignObservePreload(state[0]);
        if (state[4] == 4) {
            const auto activity = BootstrapValue<uintptr_t>(BootstrapRva(0x6418e98) + 0x18 + 4 * sizeof(uintptr_t));
            state[5] = BootstrapValue<uint32_t>(activity + 0x48);
            state[6] = BootstrapValue<uint8_t>(activity + 0x58);
            state[7] = BootstrapValue<uint8_t>(activity + 0x59);
            state[21] = BootstrapValue<uint8_t>(activity + 0x5a);
            state[22] = BootstrapValue<uint32_t>(activity + 0x60);
            state[23] = BootstrapValue<uint8_t>(activity + 0x64);
            state[24] = BootstrapValue<uint32_t>(activity + 0xc);
        }
        if (captured && previous == state && generation == identity.generation) return;
        previous = state; captured = true; generation = identity.generation;
        std::ostringstream out;
        out << "{\"event\":\"campaign.transition-state\",\"tick\":" << now << ",\"tid\":" << GetCurrentThreadId()
            << ",\"mapId\":" << state[0] << ",\"expectedNext\":" << CampaignExpectedNext(state[0])
            << ",\"won\":" << state[1] << ",\"endRequested\":" << state[2]
            << ",\"endReason\":" << state[3] << ",\"activity\":" << state[4] << ",\"entryMenu\":" << state[5]
            << ",\"endComplete\":" << state[6] << ",\"reportAcknowledged\":" << state[7]
            << ",\"postgameUi\":" << state[8] << ",\"changeState\":" << state[9] << ",\"loadingScreen\":" << state[10]
            << ",\"missionId\":" << state[11] << ",\"endProcessed\":" << state[12] << ",\"advanceRequested\":" << state[13]
            << ",\"terminalRequested\":" << state[14] << ",\"changeWithoutOptions\":" << state[15] << ",\"changeTick\":" << state[16]
            << ",\"pendingMode\":" << state[17] << ",\"pendingMission\":" << state[18] << ",\"pendingMap\":" << state[19]
            << ",\"pendingScnr\":" << state[20] << ",\"activityExitRequested\":" << state[21]
            << ",\"activityCounter\":" << state[22] << ",\"activityUiLatch\":" << state[23]
            << ",\"activityStartTick\":" << state[24] << '}';
        const auto text = out.str();
        CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
    } catch (...) {}
}

void SynchronizeReportBindingTrial() noexcept {
}

void ObserveReportWindowState() noexcept {
    static ULONGLONG next{};
    static std::array<uint64_t, 40> previous{};
    static bool captured{};
    static uint32_t samples{}, lastError{};
    static uint64_t generation{};
    const auto now = GetTickCount64();
    asar::CampaignObservationIdentity identity{};
    if (!asar::TryObserveCampaignIdentity(identity)) return;
    if (generation != identity.generation) { generation = identity.generation; captured = false; samples = lastError = 0; }
    if (BootstrapReportPhase() != 3 || (!CampaignAcceptedRequests() && !CoopBridgeHasActiveEndpoint() && !IsCoopMatchReturnLatched()) || now < next || samples >= 256) return;
    next = now + 250;
    try {
        std::array<uint64_t, 40> state{};
        state[0] = BootstrapValue<uint32_t>(BootstrapRva(0x6415d98));
        const auto ui = BootstrapValue<uintptr_t>(BootstrapRva(0x590e758));
        state[1] = ui ? BootstrapValue<uint32_t>(ui + 0x600) : UINT32_MAX;
        const auto menu = BootstrapInspect(0xea73f2b4, nullptr);
        state[2] = menu.receiver; state[3] = menu.name; state[4] = menu.screen;
        if (menu.receiver) {
            state[5] = BootstrapValue<uint32_t>(menu.receiver + 368);
            state[6] = BootstrapValue<uint32_t>(menu.receiver + 372);
        }
        if (menu.screen) {
            state[26] = BootstrapValue<uint32_t>(menu.screen + 272);
            state[27] = BootstrapValue<uintptr_t>(menu.screen + 472);
            const auto window = BootstrapValue<uintptr_t>(menu.screen + 480);
            state[7] = window;
            if (window) {
                state[8] = BootstrapValue<uintptr_t>(window) - reinterpret_cast<uintptr_t>(BootstrapImage());
                if (state[8] == 0x36e3610) {
                    state[9] = BootstrapValue<uintptr_t>(window + 776);
                    const auto vm = BootstrapValue<uintptr_t>(window + 784);
                    state[10] = vm;
                    if (vm) {
                        state[11] = BootstrapValue<uint8_t>(vm + 96);
                        state[12] = BootstrapValue<uint8_t>(vm + 97);
                        state[13] = BootstrapValue<uint8_t>(vm + 99);
                        state[14] = BootstrapValue<uint8_t>(vm + 173);
                        state[28] = gVmUpdateCalls.load(); state[29] = gVmUpdateReturns.load();
                        state[30] = gLastUpdatedVm.load(); state[31] = gVmUpdateTick.load(); state[32] = gVmUpdateTid.load();
                        state[33] = gVmReadyTrue.load(); state[34] = gVmReadyFalse.load(); state[35] = gLastReadyQueryVm.load();
                        state[36] = gVmBeforeFlags.load(); state[37] = gVmAfterFlags.load();
                        state[38] = gVmContextBefore.load(); state[39] = gVmContextAfter.load();
                    }
                }
            }
        }
        const auto context = BootstrapValue<uintptr_t>(BootstrapRva(0x63efed8));
        state[15] = context;
        if (context) {
            state[16] = BootstrapValue<uint8_t>(context); state[17] = BootstrapValue<uint32_t>(context + 4);
            state[18] = BootstrapValue<uint32_t>(context + 40); state[19] = BootstrapValue<uint32_t>(context + 44);
            const auto report = BootstrapValue<uintptr_t>(context + 32);
            state[20] = report ? BootstrapValue<uint8_t>(report) : 0;
            state[24] = BootstrapValue<uint8_t>(context + 125);
            state[25] = report ? BootstrapValue<uint8_t>(report + 120) : 0;
        }
        const auto history = BootstrapRva(0x6981c80) + 512 + 24 * 3;
        const auto begin = BootstrapValue<uintptr_t>(history), end = BootstrapValue<uintptr_t>(history + 8);
        Require(end >= begin && end - begin <= 1024 * 1024 && (end - begin) % 20 == 0);
        state[21] = (end - begin) / 20;
        state[22] = end > begin ? BootstrapValue<uint8_t>(end - 4) : 0;
        state[23] = BootstrapValue<uint32_t>(BootstrapRva(0x6981c80) + 788);
        if (captured && state == previous && !lastError) return;
        previous = state; captured = true; lastError = 0; ++samples;
        std::ostringstream out;
        out << "{\"event\":\"campaign.report-window-state\",\"tick\":" << now << ",\"tid\":" << GetCurrentThreadId()
            << ",\"postgameUi\":" << state[0] << ",\"uiPhase\":" << state[1] << ",\"receiver\":" << state[2]
            << ",\"nodeHash\":" << state[3] << ",\"screen\":" << state[4] << ",\"screenArgument0\":" << state[5]
            << ",\"screenArgument1\":" << state[6] << ",\"window\":" << state[7] << ",\"windowVtableRva\":" << state[8]
            << ",\"initialFocus\":" << state[9] << ",\"viewModel\":" << state[10]
            << ",\"eePendingStored\":" << state[11] << ",\"hasExitExperienceStored\":" << state[12]
            << ",\"populationPending\":" << state[13] << ",\"reportError\":" << state[14]
            << ",\"context\":" << state[15] << ",\"refreshPending\":" << state[16]
            << ",\"reportActivity\":" << state[17] << ",\"cursor\":" << state[18] << ",\"count\":" << state[19]
            << ",\"isMatchOver\":" << state[20] << ",\"historyCount\":" << state[21] << ",\"latestReady\":" << state[22]
            << ",\"serviceActivity\":" << state[23] << ",\"contextError\":" << state[24] << ",\"reportSucceeded\":" << state[25]
            << ",\"screenLoadPhase\":" << state[26] << ",\"luaEnvironment\":" << state[27]
            << ",\"vmVirtualUpdateCalls\":" << state[28] << ",\"vmVirtualUpdateReturns\":" << state[29]
            << ",\"lastUpdatedVm\":" << state[30] << ",\"vmUpdateTick\":" << state[31] << ",\"vmUpdateTid\":" << state[32]
            << ",\"vmReadyQueryTrue\":" << state[33] << ",\"vmReadyQueryFalse\":" << state[34] << ",\"lastReadyQueryVm\":" << state[35]
            << ",\"vmBeforeFlags\":" << state[36] << ",\"vmAfterFlags\":" << state[37]
            << ",\"vmContextBeforeFlags\":" << state[38] << ",\"vmContextAfterFlags\":" << state[39] << '}';
        const auto text = out.str();
        CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
    } catch (const BootstrapFailure& f) {
        if (lastError == f.code) return;
        lastError = f.code; ++samples;
        std::ostringstream out;
        out << "{\"event\":\"campaign.report-window-read-failed\",\"tick\":" << now << ",\"error\":" << f.code << '}';
        const auto text = out.str();
        CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
    } catch (...) {}
}

void ServiceDeferredCoopReturn() noexcept {
    const uint64_t now = GetTickCount64();
    const bool pgcrVisible = isPgcrVisible();
    bool alreadyInLobby = false;
    bool inLobbyLoading = false;
    try {
        const auto menu = BootstrapInspect();
        if (menu.name == BootstrapMenuHash("theater_lobby")) {
            if (menu.screen != 0) alreadyInLobby = true;
            else inLobbyLoading = true;
        }
    } catch (...) {}
    bool armedOnExit = false;
    (void)updateManagedCoopReturnState(now, alreadyInLobby || inLobbyLoading, pgcrVisible, armedOnExit, true);
    if (pgcrVisible) return;
    const uint64_t until = gPendingCoopReturnUntilTick.load();
    if (!until || !gOriginalDispatchUiEventByIndex) return;
    const bool timedOut = now >= until;
    bool soloCarrierReady = false;
    if (!alreadyInLobby && !inLobbyLoading && !timedOut) {
        CampaignLocalEntryRoute route{};
        soloCarrierReady = PrepareCoopReturnRoute(route, true) == ERROR_SUCCESS &&
            route.carrierEvent == BootstrapMenuHash("goto_campaign_solo");
    }
    bool clearPending = false, expired = false;
    const bool replay = asar::ShouldReplayDeferredCoopReturn(
        true, timedOut, alreadyInLobby, GetMenuPatchPhase(), soloCarrierReady, clearPending, &expired, pgcrVisible);
    if (clearPending) clearManagedCoopReturnState();
    if (replay) {
        ++gCoopCarrierDispatches; ++gDeferredCoopReturnReplays;
        std::ostringstream out;
        out << "{\"event\":\"campaign.coop-return-replayed\",\"tick\":" << now << ",\"tid\":" << GetCurrentThreadId() << '}';
        const auto text = out.str();
        CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
        gOriginalDispatchUiEventByIndex(6);
    } else if (clearPending) {
        std::ostringstream out;
        out << "{\"event\":\"campaign.coop-return-cleared\",\"tick\":" << now << ",\"tid\":" << GetCurrentThreadId()
            << ",\"timedOut\":" << (expired ? "true" : "false")
            << ",\"alreadyInLobby\":" << (alreadyInLobby ? "true" : "false") << '}';
        const auto text = out.str();
        CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
    }
}

bool IsManagedCoopPostGameReturnActive() noexcept {
    if (isPgcrVisible()) return false;
    const uint64_t now = GetTickCount64();
    AcquireSRWLockShared(&gCoopReturnTrackerLock);
    const bool active = gCoopReturnTracker.Active(now);
    ReleaseSRWLockShared(&gCoopReturnTrackerLock);
    return active || gPendingCoopReturnUntilTick.load() > now;
}

bool IsCoopMatchReturnLatched() noexcept {
    return gCoopMatchReturnLatched.load(std::memory_order_acquire);
}

DWORD PrepareCoopReturnDispatchHook(unsigned char* image, asar::NativePatchSet& patches) {
    const unsigned char dispatchPrologue[]{0x48,0x89,0x5c,0x24,0x10,0x48,0x89,0x7c,0x24,0x18,0x55,0x48,0x8b,0xec};
    if (memcmp(image + 0x1dddd50, dispatchPrologue, sizeof(dispatchPrologue)) != 0) return ERROR_REVISION_MISMATCH;
    std::array<unsigned char, 28> continuation{};
    memcpy(continuation.data(), dispatchPrologue, sizeof(dispatchPrologue));
    continuation[14] = 0xff; continuation[15] = 0x25;
    const auto resume = reinterpret_cast<uintptr_t>(image + 0x1dddd50 + sizeof(dispatchPrologue));
    memcpy(continuation.data() + 20, &resume, sizeof(resume));
    gOriginalDispatchUiEventByIndex = reinterpret_cast<DispatchUiEventByIndexFn>(patches.Emit(continuation));
    return patches.Redirect(image + 0x1dddd50, dispatchPrologue, reinterpret_cast<void*>(&dispatchCampaignUiEventByIndex), false);
}

void AppendCompletionObserverEvidence(std::ostringstream& out, uint32_t postgameUi) {
    AcquireSRWLockShared(&gCoopReturnTrackerLock);
    const auto observation = gObservedWorld;
    ReleaseSRWLockShared(&gCoopReturnTrackerLock);
    const auto latched = IsCoopMatchReturnLatched();
    out << ",\"coopCarrierDispatches\":" << gCoopCarrierDispatches.load()
        << ",\"deferredCoopReturns\":" << gDeferredCoopReturns.load()
        << ",\"deferredCoopReturnReplays\":" << gDeferredCoopReturnReplays.load()
        << ",\"coopFallbackIntercepts\":" << gCoopFallbackIntercepts.load()
        << ",\"coopMatchReturnLatched\":" << (latched ? "true" : "false")
        << ",\"coopPgcr\":" << (postgameUi != 0 && (CoopBridgeHasActiveEndpoint() || latched) ? "true" : "false");
    if (observation.valid) {
        out << ",\"inCampaignWorld\":" << (observation.inCampaignWorld ? "true" : "false")
            << ",\"gameMode\":" << observation.gameMode
            << ",\"simulationMode\":" << observation.simulationMode
            << ",\"lifecycleState\":" << observation.lifecycleState;
    }
}

} // namespace asar::campaign

DWORD asar::PrepareCampaignCompletionObservation(unsigned char* image, NativePatchSet& patches) noexcept {
    using namespace asar::campaign;
    if (image != BootstrapImage()) return ERROR_INVALID_ADDRESS;
    try {
        auto* vmSlot = reinterpret_cast<void**>(image + 0x3705cc8 + 0x50);
        auto* readySlot = reinterpret_cast<void**>(image + 0x38ba880 + 0x60);
        if (const auto e = patches.Pointer(vmSlot, image + 0x1767650, reinterpret_cast<void*>(&observeCampaignVmUpdate))) return e;
        if (const auto e = patches.Pointer(readySlot, image + 0x230f910, reinterpret_cast<void*>(&observeReportServiceReady))) return e;
        gOriginalCampaignVmUpdate = reinterpret_cast<CampaignVmUpdateFn>(image + 0x1767650);
        gOriginalReportServiceReady = reinterpret_cast<ReportServiceReadyFn>(image + 0x230f910);
        return ERROR_SUCCESS;
    } catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}
