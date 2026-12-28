#include "CoopLobbyHooks.h"
#include "CoopGameSessionGrant.h"
#include "CoopJoinHandleGrant.h"
#include "CoopLobbyGrant.h"
#include "CoopLobbyOutbound.h"
#include "CoopLobbyRoute.h"
#include "CoopLocalGameTransport.h"
#include "CoopLocalLobbySend.h"
#include "CoopLocalLobbyTransport.h"
#include "CoopLocalPushMessage.h"
#include "NativePatchSet.h"
#include "ImageProfiles.h"
#include <atomic>
#include <new>
#include <cstring>
#include <stdexcept>

namespace {
constexpr uintptr_t kTableRva = 0x1D54A0;
constexpr uintptr_t kServiceTargets[] = {0xC8EB0, 0xC9710, 0xC9E90};
constexpr uintptr_t kSlotOffsets[] = {0x3284778, 0x3284728, 0x58, 0x60, 0x68};
constexpr uint32_t kSourceHookCount = 2;
constexpr uint32_t kHookCount = sizeof(kSlotOffsets) / sizeof(kSlotOffsets[0]);
constexpr uint32_t kCompleteMask = (1u << kHookCount) - 1;
constexpr char kCreatePartyExport[] =
    "?LobbyPartyManager_CreatePartyOfLocalUsers@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343"
    "@@SAXAEBV?$tuple@V?$STLVector@KV?$STLAllocParams@$00$04@i343@@V?$STLAllocator@KV?$STLAllocParams@$00$04@i343"
    "@@@2@@i343@@@std@@V?$function@$$A6AXJ@Z@6@@Z";
constexpr char kSetPartyExport[] =
    "?LobbyPartyManager_SetPartyGuid@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SAXU_GUID@@@Z";
constexpr char kGetPartyExport[] =
    "?LobbyPartyManager_GetPartyGuid@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SA?AU_GUID@@XZ";
// The caller-owned shared_ptr/task output is also returned in RAX.
using SendFn = void*(__fastcall*)(void*, void*, unsigned, unsigned, const void*, const void*);
using ListenFn = void*(__fastcall*)(void*, void*, unsigned, unsigned, const void*, const void*, const void*, const void*);
using StopFn = bool(__fastcall*)(void*, unsigned, unsigned, const void*);
using TextFn = const char*(__fastcall*)(const void*);
using CreatePartyFn = void(__fastcall*)(const void*, void*);
using SetPartyFn = void(__fastcall*)(const GUID*);
using GetPartyFn = GUID*(__fastcall*)(GUID*);
SRWLOCK stateLock = SRWLOCK_INIT;
SRWLOCK partyOriginLock = SRWLOCK_INIT;
asar::lobby_route::LocalPartyOrigin partyOrigin{};
uint64_t partyOriginRevision{};
bool trackingPartyOrigin{};
std::atomic<uint64_t> sendHits{}, listenHits{}, stopHits{};

uint32_t pending{}, installedMask{}, lastError{}, serviceThread{}, failureSlot{};
uint64_t expectedTarget{}, actualTarget{};
unsigned char* image{}; // published before first exchange, then immutable
unsigned char* slots[kHookCount]{};
const void* originals[kHookCount]{};
GetPartyFn getPartyGuid{};
TextFn getPath{}, getHost{}, getAmqpLink{}, getQuery{};
std::atomic<asar::coop_local::LobbyTransport*> localTransport{};
std::atomic<asar::coop_game::GameTransport*> localGameTransport{};
std::atomic<DWORD> hooksUpdateThreadId{};

bool isHooksUpdateThread(void*) noexcept {
    return hooksUpdateThreadId.load(std::memory_order_acquire) == GetCurrentThreadId();
}

bool localTransportReady() noexcept {
    const auto* transport = localTransport.load(std::memory_order_acquire);
    return transport && transport->Ready();
}

void configureLocalTransport() noexcept {
    if (!image || !asar::coop_local::CoopLocalPushMessageReady()) return;
    const bool needLobby = localTransport.load(std::memory_order_acquire) == nullptr;
    const bool needGame = localGameTransport.load(std::memory_order_acquire) == nullptr;
    if (!needLobby && !needGame) return;
    asar::coop_local::NativeApi api{};
    if (!asar::coop_local::MakeServiceLinkNativeApi(image, api)) return;
    if (needLobby) {
        // Keep this stable address until process exit. Reset releases native
        // holders; CRT teardown must never call game code from a destructor.
        auto* transport = new (std::nothrow) asar::coop_local::LobbyTransport(
            api, asar::coop_local::CoopLocalPushMessageFactory());
        if (transport) localTransport.store(transport, std::memory_order_release);
    }
    if (needGame) {
        asar::coop_game::GameTransportApi gameApi{};
        if (asar::coop_game::MakeServiceLinkGameTransportApi(
                api, &isHooksUpdateThread, nullptr, gameApi)) {
            auto* gameTransport = new (std::nothrow) asar::coop_game::GameTransport(gameApi);
            if (gameTransport) localGameTransport.store(gameTransport, std::memory_order_release);
        }
    }
}

bool __fastcall respondWhenReady(void* context,
    const asar::lobby_outbound::Request& request, void* out) noexcept {
    return RespondCoopLocalLobbySend(context, request, out);
}

const char* resolveEffectivePath(const void* uri) noexcept {
    const auto* nativePath = getPath ? getPath(uri) : nullptr;
    if (getAmqpLink && (!nativePath || nativePath[0] == 0 ||
        (nativePath[0] == '/' && nativePath[1] == 0))) {
        const auto* amqp = getAmqpLink(uri);
        if (amqp && amqp[0] != 0) return amqp;
    }
    return nativePath;
}

bool readLobbyUri(const void* uri, char (&path)[256], char (&host)[128]) noexcept {
    __try {
        const auto* nativePath = resolveEffectivePath(uri);
        const auto* nativeHost = getHost(uri);
        if (!asar::lobby_outbound::IsLobbyUri(nativePath, nativeHost)) return false;
        const auto pathLength = strnlen_s(nativePath, sizeof(path));
        const auto hostLength = strnlen_s(nativeHost, sizeof(host));
        if (pathLength >= sizeof(path) || hostLength >= sizeof(host)) return false;
        memcpy(path, nativePath, pathLength);
        path[pathLength] = 0;
        memcpy(host, nativeHost, hostLength + 1);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool readSendUri(const void* uri, unsigned method, char (&path)[256],
    char (&host)[128], char (&query)[256]) noexcept {
    __try {
        const auto* nativePath = resolveEffectivePath(uri);
        const auto* nativeHost = getHost(uri);
        if (!asar::lobby_route::IsLocallyAnsweredLobbyRoute(
                nativePath, nativeHost, method))
            return false;
        const bool hopper = asar::lobby_route::IsLobbyHopperGetRoute(
            nativePath, nativeHost, method);
        size_t pathLength = 0;
        while (pathLength < sizeof(path) &&
            nativePath[pathLength] &&
            nativePath[pathLength] != '?' &&
            nativePath[pathLength] != '#')
            ++pathLength;
        const auto hostLength = strnlen_s(nativeHost, sizeof(host));
        if (!pathLength || pathLength >= sizeof(path) ||
            hostLength >= sizeof(host))
            return false;
        const auto* nativeQuery = getQuery ? getQuery(uri) : nullptr;
        size_t queryLength = 0;
        if (nativeQuery && nativeQuery[0] != 0) {
            queryLength = strnlen_s(nativeQuery, sizeof(query));
            if (queryLength >= sizeof(query)) return false;
        } else if (nativePath[pathLength] == '?' ||
            nativePath[pathLength] == '#') {
            const auto* pathQuery = nativePath + pathLength;
            queryLength = strnlen_s(pathQuery, sizeof(query));
            if (queryLength >= sizeof(query)) return false;
            nativeQuery = pathQuery;
        }
        // The projected hopper reference carries no query; any query means a
        // different resource, which stays on its native route.
        if (hopper && queryLength) return false;
        memcpy(path, nativePath, pathLength);
        path[pathLength] = 0;
        memcpy(host, nativeHost, hostLength + 1);
        if (queryLength) memcpy(query, nativeQuery, queryLength + 1);
        else query[0] = 0;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool __fastcall authorizeSend(const asar::lobby_outbound::Authorization& authorization) noexcept {
    if (authorization.leaseId == 0) {
        const GUID empty{};
        return localTransportReady() &&
            memcmp(&authorization.lobbyGuid, &empty, sizeof(GUID)) != 0;
    }
    auto* grant = static_cast<CoopLobbyGrantOwned*>(HeapAlloc(GetProcessHeap(),0,sizeof(CoopLobbyGrantOwned)));
    if (!grant) return false;
    const auto current = CopyCoopLobbyGrant(authorization.xuid,authorization.identityRevision,
        authorization.leaseId,GetTickCount64(),*grant) &&
        memcmp(&authorization.lobbyGuid,&grant->lobbyGuid,sizeof(GUID)) == 0;
    HeapFree(GetProcessHeap(),0,grant);
    return current;
}

bool mayOwnLobbyGrant(const CoopLobbyGrantOwned& grant) noexcept {
    if (grant.scope == CoopLobbyGrantScope::RoomBound) return true;
    AcquireSRWLockShared(&partyOriginLock);
    const bool mayOwn = partyOrigin.MayOwnStandby(grant.lobbyGuid);
    ReleaseSRWLockShared(&partyOriginLock);
    return mayOwn;
}

bool activeOwnsLobbyRoute(const char* path, const char* host) {
    if (!path || !host) return false;
    auto* grant = static_cast<CoopLobbyGrantOwned*>(
        HeapAlloc(GetProcessHeap(), 0, sizeof(CoopLobbyGrantOwned)));
    if (!grant)
        throw std::runtime_error("lobby ownership check allocation failed");
    const bool owns = CopyActiveCoopLobbyGrant(GetTickCount64(), *grant) &&
        asar::lobby_route::MatchesParty(path, grant->lobbyGuid) && mayOwnLobbyGrant(*grant);
    HeapFree(GetProcessHeap(), 0, grant);
    return owns;
}

bool readGameConnectionUri(const void* uri, unsigned method, char (&path)[256],
                           char (&host)[128], GUID& gameSessionId) noexcept {
    __try {
        const auto* nativePath = resolveEffectivePath(uri);
        const auto* nativeHost = getHost(uri);
        if (!asar::lobby_route::TryParseGameConnectionRoute(
                nativePath, nativeHost, method, &gameSessionId))
            return false;
        const auto pathLength = strnlen_s(nativePath, sizeof(path));
        const auto hostLength = strnlen_s(nativeHost, sizeof(host));
        if (pathLength >= sizeof(path) || hostLength >= sizeof(host)) return false;
        memcpy(path, nativePath, pathLength);
        path[pathLength] = 0;
        memcpy(host, nativeHost, hostLength + 1);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool activeOwnsGameSession(const GUID& gameSessionId) noexcept {
    auto* grant = static_cast<CoopGameSessionGrantOwned*>(
        HeapAlloc(GetProcessHeap(), 0, sizeof(CoopGameSessionGrantOwned)));
    if (!grant) return false;
    const bool owns = CopyActiveCoopGameSessionGrant(GetTickCount64(), *grant) &&
        memcmp(&grant->gameId, &gameSessionId, sizeof(GUID)) == 0;
    HeapFree(GetProcessHeap(), 0, grant);
    return owns;
}

asar::lobby_route::LobbyGrantScopeKind activeLobbyGrantScope(uint64_t now) noexcept {
    if (!HasActiveCoopLobbyGrant(now)) return asar::lobby_route::LobbyGrantScopeKind::None;
    return HasActiveRoomCoopLobbyGrant(now)
        ? asar::lobby_route::LobbyGrantScopeKind::RoomBound
        : asar::lobby_route::LobbyGrantScopeKind::LocalStandby;
}

asar::lobby_route::LobbyGrantScopeKind scopeOfGrant(const CoopLobbyGrantOwned& grant, bool hasActive) noexcept {
    if (!hasActive) return asar::lobby_route::LobbyGrantScopeKind::None;
    return grant.scope == CoopLobbyGrantScope::RoomBound
        ? asar::lobby_route::LobbyGrantScopeKind::RoomBound
        : asar::lobby_route::LobbyGrantScopeKind::LocalStandby;
}

// Authorized Party A -> Party B switch target: an issued or recently answered
// Action 35 JoinHandle for the current identity pointing at `party`.
bool isAuthorizedPendingJoinTargetParty(const GUID& party, uint64_t now) noexcept {
    uint64_t xuid{}, identityRevision{};
    if (!CopyCoopLobbyIdentity(xuid, identityRevision)) return false;
    CoopJoinHandleGrantOwned handle{};
    if (!CopyCoopJoinHandleGrant(handle)) return false;
    if (handle.xuid != xuid || handle.identityRevision != identityRevision) return false;
    if (memcmp(&handle.targetLobbyGuid, &party, sizeof(GUID)) != 0) return false;
    if (handle.state == CoopJoinHandleIssued) {
        return now < handle.monotonicDeadline;
    }
    if (handle.state == CoopJoinHandleAnswered && handle.answerStatus == 200) {
        constexpr uint64_t kSwitchGraceMs = 20000;
        return now >= handle.answeredTick && (now - handle.answeredTick) < kSwitchGraceMs;
    }
    return false;
}

void __fastcall HookCreateParty(const void* localUsers, void* completion) {
    const auto incomingError = GetLastError();
    AcquireSRWLockExclusive(&partyOriginLock);
    if (trackingPartyOrigin) {
        partyOrigin.Created();
        ++partyOriginRevision;
    }
    ReleaseSRWLockExclusive(&partyOriginLock);
    SetLastError(incomingError);
    reinterpret_cast<CreatePartyFn>(originals[0])(localUsers, completion);
}

void __fastcall HookSetParty(const GUID* party) {
    const auto incomingError = GetLastError();
    const auto authorized = isAuthorizedPendingJoinTargetParty(*party, GetTickCount64());
    AcquireSRWLockExclusive(&partyOriginLock);
    if (trackingPartyOrigin && partyOrigin.Set(*party, authorized))
        ++partyOriginRevision;
    ReleaseSRWLockExclusive(&partyOriginLock);
    SetLastError(incomingError);
    reinterpret_cast<SetPartyFn>(originals[1])(party);
}

bool matchesProvenLocalCreatedParty(const GUID& party) noexcept {
    if (!localTransportReady()) return false;
    uint64_t xuid{}, identityRevision{};
    if (!CopyCoopLobbyIdentity(xuid, identityRevision)) return false;
    AcquireSRWLockShared(&partyOriginLock);
    const auto revision = partyOriginRevision;
    const bool local = partyOrigin.localPartyOriginActive;
    ReleaseSRWLockShared(&partyOriginLock);
    if (!local) return false;

    GUID managerParty{};
    getPartyGuid(&managerParty);
    AcquireSRWLockShared(&partyOriginLock);
    const bool matches = revision == partyOriginRevision && partyOrigin.Matches(managerParty, party);
    ReleaseSRWLockShared(&partyOriginLock);
    return matches;
}

void wrapAuthorizedSend(void* out, unsigned method, const void* uri) {
    char path[256]{}, host[128]{}, query[256]{};
    if (!readSendUri(uri, method, path, host, query)) return;
    auto* grant = static_cast<CoopLobbyGrantOwned*>(HeapAlloc(GetProcessHeap(),0,sizeof(CoopLobbyGrantOwned)));
    if (!grant)
        throw std::runtime_error("lobby authorization allocation failed");
    const auto now = GetTickCount64();
    const bool hasActiveGrant = CopyActiveCoopLobbyGrant(now, *grant);
    const auto lobbyScope = scopeOfGrant(*grant, hasActiveGrant);
    asar::lobby_route::JoinHandleRoute joinHandle{};
    if (asar::lobby_route::IsLobbyJoinHandleRoute(path, host, method)) {
        CoopJoinHandleGrantOwned handle{};
        const bool granted = hasActiveGrant &&
            asar::lobby_route::TryParseJoinHandleRoute(path, host, method, &joinHandle) &&
            PeekCoopJoinHandleGrant(joinHandle.handle, now, handle) &&
            handle.xuid == joinHandle.xuid && handle.xuid == grant->xuid &&
            handle.identityRevision == grant->identityRevision &&
            memcmp(&handle.lobbyGuid, &grant->lobbyGuid, sizeof(GUID)) == 0;
        const auto decision = asar::lobby_route::DecideJoinHandleSend(granted, lobbyScope);
        if (decision != asar::lobby_route::LobbySendDisposition::PassThrough) {
            const auto authorization = decision == asar::lobby_route::LobbySendDisposition::WrapActiveGrant ?
                asar::lobby_outbound::Authorization{
                    grant->xuid, grant->identityRevision, grant->leaseId,
                    grant->lobbyGuid, asar::lobby_outbound::AuthorizationBlockNativeFallback} :
                asar::lobby_outbound::Authorization{
                    0, 0, 0, {}, asar::lobby_outbound::AuthorizationBlockNativeFallback};
            const auto error = asar::lobby_outbound::WrapSend(
                out, path, host, method, image, asar::profiles::kForgeServiceLinkDll.sizeOfImage, respondWhenReady,
                nullptr, &authorization, authorizeSend, query);
            if (error) {
                HeapFree(GetProcessHeap(), 0, grant);
                throw std::runtime_error(
                    "join handle Send wrapper creation failed");
            }
        }
    } else {
        GUID routeParty{};
        const char* suffix{};
        const bool parsedParty = asar::lobby_route::TryParsePartyRoute(path, routeParty, suffix);
        const bool matchesActive = hasActiveGrant && parsedParty &&
            memcmp(&routeParty, &grant->lobbyGuid, sizeof(GUID)) == 0 && mayOwnLobbyGrant(*grant);
        const bool isHopper = asar::lobby_route::IsLobbyHopperGetRoute(path, host, method);
        const bool pendingTarget = !matchesActive && parsedParty && localTransportReady() &&
            isAuthorizedPendingJoinTargetParty(routeParty, now);
        const bool provenLocal = method == 2 && !matchesActive && !pendingTarget && parsedParty &&
            matchesProvenLocalCreatedParty(routeParty);
        const auto decision = asar::lobby_route::DecidePartySend(
            matchesActive, pendingTarget, provenLocal, isHopper, method, lobbyScope);
        if (decision == asar::lobby_route::LobbySendDisposition::WrapActiveGrant) {
            const asar::lobby_outbound::Authorization authorization{
                grant->xuid, grant->identityRevision, grant->leaseId,
                grant->lobbyGuid, asar::lobby_outbound::AuthorizationBlockNativeFallback};
            const auto error = asar::lobby_outbound::WrapSend(
                out, path, host, method, image, asar::profiles::kForgeServiceLinkDll.sizeOfImage, respondWhenReady,
                nullptr, &authorization, authorizeSend, query);
            if (error) {
                HeapFree(GetProcessHeap(), 0, grant);
                throw std::runtime_error(
                    "owned lobby Send wrapper creation failed");
            }
        } else if (decision == asar::lobby_route::LobbySendDisposition::WrapPendingTarget ||
                   decision == asar::lobby_route::LobbySendDisposition::WrapRejectLocal503) {
            asar::lobby_outbound::Authorization authorization{
                0, 0, 0,
                decision == asar::lobby_route::LobbySendDisposition::WrapPendingTarget ? routeParty : GUID{},
                asar::lobby_outbound::AuthorizationBlockNativeFallback};
            if (decision == asar::lobby_route::LobbySendDisposition::WrapPendingTarget) {
                CopyCoopLobbyIdentity(authorization.xuid, authorization.identityRevision);
            }
            const auto error = asar::lobby_outbound::WrapSend(
                out, path, host, method, image, asar::profiles::kForgeServiceLinkDll.sizeOfImage, respondWhenReady,
                nullptr, &authorization, authorizeSend, query);
            if (error) {
                HeapFree(GetProcessHeap(), 0, grant);
                throw std::runtime_error(
                    "pending lobby Send wrapper creation failed");
            }
        }
    }
    HeapFree(GetProcessHeap(),0,grant);
}

// No noexcept: original C++ exceptions must propagate to the original caller.
void* __fastcall HookSend(void* self, void* out, unsigned method, unsigned user, const void* uri, const void* queue) {
    sendHits.fetch_add(1, std::memory_order_relaxed);
    auto result = reinterpret_cast<SendFn>(originals[2])(self, out, method, user, uri, queue);
    const auto originalError = GetLastError();
    if (result == out) wrapAuthorizedSend(out,method,uri);
    SetLastError(originalError);
    return result;
}
void* __fastcall HookListen(void* self, void* out, unsigned method, unsigned user, const void* uri,
                           const void* a, const void* b, const void* queue) {
    listenHits.fetch_add(1, std::memory_order_relaxed);
    const auto incomingError = GetLastError();
    auto* transport = localTransport.load(std::memory_order_acquire);
    char path[256]{}, host[128]{};
    GUID gameSessionId{};
    const auto now = GetTickCount64();
    if (readLobbyUri(uri, path, host)) {
        const bool owned = activeOwnsLobbyRoute(path, host);
        GUID pendingParty{};
        const char* suffix{};
        const bool parsedParty = !owned && asar::lobby_route::TryParsePartyRoute(path, pendingParty, suffix);
        const bool pendingTarget = parsedParty && localTransportReady() &&
            isAuthorizedPendingJoinTargetParty(pendingParty, now);
        const bool provenLocal = method == 2 && parsedParty && !pendingTarget &&
            matchesProvenLocalCreatedParty(pendingParty);
        const auto decision = asar::lobby_route::DecidePartyListen(
            owned, pendingTarget, provenLocal, method);
        if (decision != asar::lobby_route::LobbyListenDisposition::PassThrough) {
            const asar::coop_local::ListenRequest request{
                method, user, path, uri, a, b, queue, out};
            const char* listenReason{};
            if (transport && transport->TryListen(path, host, request, &listenReason) ==
                asar::coop_local::TransportListenResult::LocalTaskCreated) {
                SetLastError(incomingError);
                return out;
            }
            // Local subscriptions stay local while awaiting a matching grant,
            // including when the task factory is temporarily unavailable.
            SetLastError(ERROR_NOT_READY);
            throw std::runtime_error(
                "owned lobby Listen local task creation failed");
        }
    } else if (readGameConnectionUri(uri, method, path, host, gameSessionId)) {
        const bool hasGameGrant = activeOwnsGameSession(gameSessionId);
        const auto decision = asar::lobby_route::DecideGameSessionListen(
            hasGameGrant, activeLobbyGrantScope(now));
        if (decision != asar::lobby_route::GameSessionDisposition::PassThrough) {
            auto* gameTransport = localGameTransport.load(std::memory_order_acquire);
            const asar::coop_local::ListenRequest request{
                method, user, path, uri, a, b, queue, out};
            const char* listenReason{};
            if (gameTransport && gameTransport->TryListen(path, host, gameSessionId, request, !hasGameGrant, &listenReason) ==
                asar::coop_local::TransportListenResult::LocalTaskCreated) {
                SetLastError(incomingError);
                return out;
            }
            SetLastError(ERROR_NOT_READY);
            throw std::runtime_error(
                "owned game connection Listen local task creation failed");
        }
    }
    SetLastError(incomingError);
    return reinterpret_cast<ListenFn>(originals[3])(self, out, method, user, uri, a, b, queue);
}
bool __fastcall HookStop(void* self, unsigned method, unsigned user, const void* uri) {
    stopHits.fetch_add(1, std::memory_order_relaxed);
    const auto incomingError = GetLastError();
    auto* transport = localTransport.load(std::memory_order_acquire);
    char path[256]{}, host[128]{};
    GUID gameSessionId{};
    const auto now = GetTickCount64();
    if (readLobbyUri(uri, path, host)) {
        const bool owned = activeOwnsLobbyRoute(path, host);
        if (transport && transport->TryStop(method, user, path, host)) {
            SetLastError(incomingError);
            return true;
        }
        if (owned) {
            // Stop only retires our local subscription. Never send this
            // lifecycle operation to the public lobby service.
            SetLastError(ERROR_NOT_READY);
            return true;
        }
    } else if (readGameConnectionUri(uri, method, path, host, gameSessionId)) {
        auto* gameTransport = localGameTransport.load(std::memory_order_acquire);
        if (gameTransport && gameTransport->TryStop(method, user, path, host)) {
            SetLastError(incomingError);
            return true;
        }
        const auto decision = asar::lobby_route::DecideGameSessionStop(
            activeOwnsGameSession(gameSessionId),
            IsLocalGrantedGameSessionId(gameSessionId),
            activeLobbyGrantScope(now));
        if (decision != asar::lobby_route::GameSessionDisposition::PassThrough) {
            SetLastError(ERROR_NOT_READY);
            return true;
        }
    }
    SetLastError(incomingError);
    return reinterpret_cast<StopFn>(originals[4])(self, method, user, uri);
}
const void* hooks[kHookCount] = {
    reinterpret_cast<void*>(&HookCreateParty), reinterpret_cast<void*>(&HookSetParty),
    reinterpret_cast<void*>(&HookSend), reinterpret_cast<void*>(&HookListen), reinterpret_cast<void*>(&HookStop)};

DWORD resolve() noexcept {
    if (image) return ERROR_SUCCESS;
    auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
    auto* forge = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    auto* wrapper = GetModuleHandleW(L"XboxLiveServicesWrapperLib_Release_UWP.dll");
    if (!base || !forge || !wrapper) return ERROR_MOD_NOT_FOUND;
    __try {
        if (!asar::profiles::MatchesAmd64Pe(base, asar::profiles::kForgeServiceLinkDll) ||
            !asar::profiles::MatchesAmd64Pe(forge, asar::profiles::kForgeExe) ||
            !asar::profiles::MatchesAmd64Pe(wrapper, asar::profiles::kForgeXboxWrapperDll))
            return ERROR_REVISION_MISMATCH;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return GetExceptionCode(); }
    const auto create = GetProcAddress(wrapper, kCreatePartyExport);
    const auto set = GetProcAddress(wrapper, kSetPartyExport);
    const auto get = GetProcAddress(wrapper, kGetPartyExport);
    if (!create || !set || !get) return ERROR_PROC_NOT_FOUND;
    // In-flight calls may outlive uninstall.
    if (const auto error = asar::NativePatchSet::PinModuleFor(hooks[0])) return error;
    if (const auto error = asar::NativePatchSet::PinModuleFor(base)) return error;
    if (const auto error = asar::NativePatchSet::PinModuleFor(forge)) return error;
    if (const auto error = asar::NativePatchSet::PinModuleFor(wrapper)) return error;
    originals[0] = reinterpret_cast<const void*>(create);
    originals[1] = reinterpret_cast<const void*>(set);
    getPartyGuid = reinterpret_cast<GetPartyFn>(get);
    for (uint32_t i = 0; i < kHookCount; ++i) {
        if (i < kSourceHookCount) {
            slots[i] = forge + kSlotOffsets[i];
        } else {
            slots[i] = base + kTableRva + kSlotOffsets[i];
            originals[i] = base + kServiceTargets[i - kSourceHookCount];
        }
    }
    getPath = reinterpret_cast<TextFn>(base + 0xED610);
    getHost = reinterpret_cast<TextFn>(base + 0xED5E0);
    getAmqpLink = reinterpret_cast<TextFn>(base + 0xED590);
    getQuery = reinterpret_cast<TextFn>(base + 0xED640);
    image = base;
    return ERROR_SUCCESS;
}
DWORD exchange(uint32_t i, bool install) noexcept {
    auto* slot = slots[i];
    const auto before = reinterpret_cast<uint64_t>(install ? originals[i] : hooks[i]);
    const auto after = reinterpret_cast<uint64_t>(install ? hooks[i] : originals[i]);
    const auto error = asar::NativePatchSet::ExchangeInstruction(slot, 8, before, after);
    const auto actual = *reinterpret_cast<const uint64_t*>(slot);
    // Track actual ownership even when protection/flush failed after the CAS.
    if (actual == reinterpret_cast<uint64_t>(hooks[i])) installedMask |= 1u << i;
    else installedMask &= ~(1u << i);
    if (error) { failureSlot = static_cast<uint32_t>(kSlotOffsets[i]); expectedTarget = before; actualTarget = actual; }
    return error;
}
DWORD uninstall() noexcept {
    AcquireSRWLockExclusive(&partyOriginLock);
    trackingPartyOrigin = false;
    partyOrigin = {};
    ++partyOriginRevision;
    ReleaseSRWLockExclusive(&partyOriginLock);
    DWORD first{};
    for (uint32_t i = kHookCount; i-- > 0;) {
        if (installedMask & (1u << i)) {
            const auto error = exchange(i, false);
            if (!first) first = error;
        }
    }
    return first;
}
DWORD install() noexcept {
    if (installedMask == kCompleteMask) return ERROR_ALREADY_INITIALIZED;
    if (installedMask) return ERROR_INVALID_STATE;
    if (const auto error = resolve()) return error;
    for (uint32_t i = 0; i < kHookCount; ++i) {
        const auto actual = *reinterpret_cast<const uint64_t*>(slots[i]);
        if (actual != reinterpret_cast<uint64_t>(originals[i])) {
            failureSlot = static_cast<uint32_t>(kSlotOffsets[i]); expectedTarget = reinterpret_cast<uint64_t>(originals[i]); actualTarget = actual;
            return ERROR_REVISION_MISMATCH;
        }
    }
    configureLocalTransport();
    AcquireSRWLockExclusive(&partyOriginLock);
    trackingPartyOrigin = true;
    ReleaseSRWLockExclusive(&partyOriginLock);
    for (uint32_t i = 0; i < kHookCount; ++i) {
        if (const auto error = exchange(i, true)) {
            const auto slot = failureSlot; const auto expected = expectedTarget, actual = actualTarget;
            const auto rollbackError = uninstall();
            if (rollbackError) return rollbackError;
            failureSlot = slot; expectedTarget = expected; actualTarget = actual;
            return error;
        }
    }
    return ERROR_SUCCESS;
}
void fill(CoopLobbyHookObservation& out, uint64_t after, bool control) noexcept {
    out.size = sizeof(out); out.version = CoopLobbyHookVersion;
    out.error = lastError; out.threadId = serviceThread;
    // The three existing ServiceLink bits acknowledge the whole installation.
    // A partial transaction stays distinguishable from both 0 and 7.
    out.installedMask = installedMask == kCompleteMask ? 7u :
        installedMask == 0 ? 0u : 8u | (installedMask >> kSourceHookCount);
    out.pending = pending;
    out.moduleBase = reinterpret_cast<uint64_t>(image);
    out.failureSlot = failureSlot; out.expectedTarget = expectedTarget; out.actualTarget = actualTarget;
    out.sendHits = sendHits.load(std::memory_order_relaxed);
    out.listenHits = listenHits.load(std::memory_order_relaxed);
    out.stopHits = stopHits.load(std::memory_order_relaxed);
    out.sequence = out.sendHits + out.listenHits + out.stopHits;
    if (!control && after > out.sequence) out.error = ERROR_INVALID_PARAMETER;
}


}

void ServiceCoopLobbyHooks() noexcept {
    hooksUpdateThreadId.store(GetCurrentThreadId(), std::memory_order_release);
    AcquireSRWLockExclusive(&stateLock);
    const auto reset = pending == CoopLobbyHookOpUninstall;
    if (pending) {
        serviceThread = GetCurrentThreadId(); failureSlot = 0; expectedTarget = actualTarget = 0;
        lastError = pending == CoopLobbyHookOpInstall ? install() : uninstall();
        pending = 0;
    }
    const auto enabled = installedMask == kCompleteMask;
    ReleaseSRWLockExclusive(&stateLock);
    // Native holders can synchronously re-enter Dispatcher. Never call them
    // while holding stateLock or from an IPC command thread.
    if (reset) {
        ResetCoopPendingLobbySend();
        if (auto* transport = localTransport.load(std::memory_order_acquire)) transport->Reset();
        if (auto* gameTransport = localGameTransport.load(std::memory_order_acquire)) gameTransport->Reset();
    } else if (enabled) {
        configureLocalTransport();
        ServiceCoopPendingLobbySend();
        if (auto* transport = localTransport.load(std::memory_order_acquire)) (void)transport->Update();
        if (auto* gameTransport = localGameTransport.load(std::memory_order_acquire)) (void)gameTransport->Update();
    }
}
DWORD CoopLobbyHookRequest(ProbeFrame& frame) noexcept {
    if (frame.requested != sizeof(CoopLobbyHookCommand)) return ERROR_INVALID_PARAMETER;
    CoopLobbyHookCommand command{}; memcpy(&command, frame.bytes, sizeof(command));
    if (command.size != sizeof(command) || command.version != CoopLobbyHookVersion || command.reserved ||
        (command.action != CoopLobbyHookControlAction && command.action != CoopLobbyHookMailboxAction)) return ERROR_INVALID_PARAMETER;
    if (command.action == CoopLobbyHookControlAction && command.afterSequence != CoopLobbyHookOpInstall &&
        command.afterSequence != CoopLobbyHookOpUninstall) return ERROR_INVALID_PARAMETER;
    auto& out = *reinterpret_cast<CoopLobbyHookObservation*>(frame.bytes); memset(&out, 0, sizeof(out));
    AcquireSRWLockExclusive(&stateLock);
    DWORD error{};
    if (command.action == CoopLobbyHookControlAction) {
        if (pending && command.afterSequence != CoopLobbyHookOpUninstall) error = ERROR_BUSY;
        else if (command.afterSequence == CoopLobbyHookOpInstall && installedMask) error = ERROR_ALREADY_INITIALIZED;
        else { pending = static_cast<uint32_t>(command.afterSequence); lastError = ERROR_SUCCESS; }
    }
    fill(out, command.afterSequence, command.action == CoopLobbyHookControlAction);
    if (error) out.error = error;
    ReleaseSRWLockExclusive(&stateLock);
    // Install errors stay in the observation so diagnostics retain targets.
    frame.returned = sizeof(out);
    return ERROR_SUCCESS;
}
