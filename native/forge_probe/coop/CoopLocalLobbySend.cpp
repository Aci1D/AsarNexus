#include "CoopLocalLobbySend.h"
#include "CoopHopperContent.h"
#include "CoopJoinHandleGrant.h"
#include "CoopLobbyGrant.h"
#include "CoopLobbyJoinWire.h"
#include "CoopLobbyRoute.h"
#include "CoopLocalResponse.h"
#include "CoopNativeTaskOptions.h"

#include <algorithm>
#include <array>
#include <bcrypt.h>
#include <cstring>
#include <limits>
#include <memory>
#include <string>

namespace {
constexpr uint64_t kPendingJoinTimeoutMs = 20000;
struct TaskPair { void* object{}; void* control{}; };

struct PendingJoinSlot {
    GUID partyGuid{};
    uint64_t xuid{}, identityRevision{};
    uint64_t createdTick{};
    std::array<CoopPendingResponseEvent, 4> events{};
    size_t count{};
};

SRWLOCK pendingLock = SRWLOCK_INIT;
std::array<PendingJoinSlot, 4> pendingJoins{};

void ReleaseTask(TaskPair& task) noexcept {
    if (task.control) {
        auto* counter = static_cast<volatile LONG*>(task.control);
        auto** table = *static_cast<void***>(task.control);
        using Release = void(__fastcall*)(void*);
        if (InterlockedDecrement(counter + 2) == 0) {
            reinterpret_cast<Release>(table[0])(task.control);
            if (InterlockedDecrement(counter + 3) == 0)
                reinterpret_cast<Release>(table[1])(task.control);
        }
    }
    task = {};
}

void CompletePendingJoin(CoopPendingResponseEvent& event, bool ready, uint32_t nonce = 0) noexcept {
    if (!event.object && !event.control) return;
    const auto body = EncodeCoopAcceptedJoin(nonce);
    const auto payload = ready ? std::as_bytes(std::span(body.bytes, body.size)) : std::span<const std::byte>{};
    const CoopLocalResponseOwned response{
        payload, asar::lobby_outbound::BondContentType, static_cast<uint16_t>(ready ? 200 : 503), {}};
    (void)CompleteCoopPendingResponseTask(&event, response);
}

bool IsJoinType(const char* typeName) noexcept {
    return asar::lobby_outbound::IsLobbyJoinTypeName(typeName);
}

bool IsLobbyMessageType(const char* typeName) noexcept {
    return asar::lobby_outbound::IsLobbyCommandTypeName(typeName);
}

bool Current(const asar::lobby_outbound::Request& request,
    CoopLobbyGrantOwned& grant) noexcept {
    const auto& authorization = request.authorization;
    return CopyCoopLobbyGrant(authorization.xuid, authorization.identityRevision,
        authorization.leaseId, GetTickCount64(), grant) &&
        !memcmp(&authorization.lobbyGuid, &grant.lobbyGuid, sizeof(GUID)) &&
        asar::lobby_route::MatchesParty(request.path, grant.lobbyGuid);
}

bool ActiveForParty(const asar::lobby_outbound::Request& request,
    CoopLobbyGrantOwned& grant) noexcept {
    return CopyActiveCoopLobbyGrant(GetTickCount64(), grant) &&
        request.authorization.xuid == grant.xuid &&
        request.authorization.identityRevision == grant.identityRevision &&
        !memcmp(&request.authorization.lobbyGuid, &grant.lobbyGuid, sizeof(GUID)) &&
        asar::lobby_route::MatchesParty(request.path, grant.lobbyGuid);
}

bool RespondUnavailable(void* taskOutput) noexcept {
    CoopNativeTaskOptions options;
    if (options.Initialize()) return false;
    const CoopLocalResponseOwned response{{}, asar::lobby_outbound::BondContentType, 503, {}};
    TaskPair staging{};
    const auto error = CreateCoopLocalResponseTask(&staging, response, options.Data());
    if (error || !staging.object || !staging.control) {
        ReleaseTask(staging);
        return false;
    }
    memcpy(taskOutput, &staging, sizeof(staging));
    return true;
}

// Encoded once; a failed allocation leaves the static empty and is retried.
std::span<const std::byte> HopperDefinition() noexcept {
    static std::vector<uint8_t> encoded;
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    if (encoded.empty()) {
        try { encoded = asar::hopper_content::EncodeDefinition(); }
        catch (...) { encoded.clear(); }
        if (encoded.size() != asar::hopper_content::DefinitionBytes) encoded.clear();
    }
    const auto bytes = std::as_bytes(std::span(encoded.data(), encoded.size()));
    ReleaseSRWLockExclusive(&lock);
    return bytes;
}

bool CurrentHopper(const asar::lobby_outbound::Request& request,
    CoopLobbyGrantOwned& grant) noexcept {
    const auto& auth = request.authorization;
    const auto now = GetTickCount64();
    return auth.leaseId && CopyActiveCoopLobbyGrant(now, grant) &&
        grant.leaseId >= auth.leaseId &&
        auth.xuid == grant.xuid && auth.identityRevision == grant.identityRevision &&
        !memcmp(&auth.lobbyGuid, &grant.lobbyGuid, sizeof(GUID)) &&
        asar::lobby_route::MatchesParty(request.path, grant.lobbyGuid) &&
        CopyCoopLobbyGrant(auth.xuid, auth.identityRevision, grant.leaseId, now, grant) &&
        !memcmp(&auth.lobbyGuid, &grant.lobbyGuid, sizeof(GUID)) &&
        asar::lobby_route::MatchesParty(request.path, grant.lobbyGuid);
}

std::string HopperEtag(std::span<const std::byte> payload) {
    std::array<unsigned char, 32> digest{};
    if (BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0,
            reinterpret_cast<PUCHAR>(const_cast<std::byte*>(payload.data())),
            static_cast<ULONG>(payload.size()), digest.data(),
            static_cast<ULONG>(digest.size())) < 0) return {};
    constexpr char hex[] = "0123456789abcdef";
    std::string value(34, '"');
    for (size_t i = 0; i < 16; ++i) {
        value[1 + i * 2] = hex[digest[i] >> 4];
        value[2 + i * 2] = hex[digest[i] & 15];
    }
    return value;
}

// Only immutable hopper content tolerates a rotated lease. Commands keep
// exact-lease checks. Every GET still binds the current identity and Party.
bool RespondHopperDefinition(const asar::lobby_outbound::Request& request,
    void* taskOutput) noexcept {
    if (request.authorization.leaseId == 0)
        return RespondUnavailable(taskOutput);
    auto grant = std::unique_ptr<CoopLobbyGrantOwned>(
        new (std::nothrow) CoopLobbyGrantOwned{});
    if (!grant || !CurrentHopper(request, *grant))
        return RespondUnavailable(taskOutput);
    const auto payload = HopperDefinition();
    if (payload.empty())
        return RespondUnavailable(taskOutput);
    CoopNativeTaskOptions options;
    if (options.Initialize())
        return RespondUnavailable(taskOutput);
    int64_t ticks{};
    if (!CoopLocalResponseClockTicks(ticks) || !CurrentHopper(request, *grant))
        return RespondUnavailable(taskOutput);
    const auto now = GetTickCount64();
    if (grant->monotonicDeadline <= now)
        return RespondUnavailable(taskOutput);
    // Read the native clock before the monotonic clock: rounding down cannot
    // extend cache lifetime past the control grant, including subsecond TTLs.
    const auto seconds = (std::min)(uint64_t{300}, (grant->monotonicDeadline - now) / 1000);
    const auto duration = static_cast<int64_t>(seconds * 10000000);
    if (ticks > (std::numeric_limits<int64_t>::max)() - duration)
        return RespondUnavailable(taskOutput);
    try {
        const auto etag = HopperEtag(payload);
        if (etag.empty()) return RespondUnavailable(taskOutput);
        const auto cacheControl = std::string("private, max-age=") + std::to_string(seconds);
        const std::array<CoopLocalResponseHeader, 2> headers{{
            {"Cache-Control", cacheControl}, {"ETag", etag}}};
        const CoopLocalResponseOwned response{
            payload, asar::lobby_outbound::BondContentType, 200, headers,
            {2, 1, {}, ticks, ticks + duration}};
        TaskPair staging{};
        const auto error = CreateCoopLocalResponseTask(&staging, response, options.Data());
        if (error || !staging.object || !staging.control ||
            !CurrentHopper(request, *grant) || grant->monotonicDeadline < now + seconds * 1000) {
            ReleaseTask(staging);
            return RespondUnavailable(taskOutput);
        }
        memcpy(taskOutput, &staging, sizeof(staging));
        return true;
    } catch (...) { return RespondUnavailable(taskOutput); }
}

// The Party named by a join handle must still be the identity's lobby grant.
// A rotated lease inside that Party is accepted; any other change is not.
bool CurrentJoinHandleParty(const asar::lobby_outbound::Request& request,
    CoopLobbyGrantOwned& grant) noexcept {
    const auto& auth = request.authorization;
    return auth.leaseId && CopyActiveCoopLobbyGrant(GetTickCount64(), grant) &&
        grant.leaseId >= auth.leaseId &&
        auth.xuid == grant.xuid && auth.identityRevision == grant.identityRevision &&
        !memcmp(&auth.lobbyGuid, &grant.lobbyGuid, sizeof(GUID));
}

// FP C1: Lobby_RegisterJoinLobbyHandle sent by NetJoinLanSession. The 200
// answer names only the Party bound to the handle by op39 action 35, once.
// An unknown, expired, answered or foreign handle is a local 503: Forge
// resets LAN on the error path, and nothing reaches the public lobby host.
bool RespondJoinHandle(const asar::lobby_outbound::Request& request,
    void* taskOutput) noexcept {
    // Halo Waypoint's live OnlineUriDirectory attaches query parameters to
    // Lobby_RegisterJoinLobbyHandle (same as Lobby_JoinLobby), while
    // ServiceLink separates them out of Uri::GetPath into Uri::GetQuery.
    // Path/host/method canonicalization, empty body, XUID match, and the
    // single-use JoinHandle grant remain strictly enforced.
    asar::lobby_route::JoinHandleRoute route{};
    if (!asar::lobby_route::TryParseJoinHandleRoute(
            request.path, request.host, request.method, &route) ||
        request.bodyBytes || route.xuid != request.authorization.xuid)
        return RespondUnavailable(taskOutput);
    auto grant = std::unique_ptr<CoopLobbyGrantOwned>(
        new (std::nothrow) CoopLobbyGrantOwned{});
    if (!grant || !CurrentJoinHandleParty(request, *grant))
        return RespondUnavailable(taskOutput);
    CoopJoinHandleGrantOwned handle{};
    if (!ConsumeCoopJoinHandleGrant(route.handle, request.authorization.xuid,
            request.authorization.identityRevision, request.authorization.lobbyGuid,
            GetTickCount64(), handle))
        return RespondUnavailable(taskOutput);
    const auto body = EncodeCoopJoinHandleAccepted(handle.targetLobbyGuid);
    bool answered = false;
    CoopNativeTaskOptions options;
    if (!options.Initialize() && CurrentJoinHandleParty(request, *grant)) {
        const CoopLocalResponseOwned response{
            std::as_bytes(std::span(body.bytes, body.size)),
            asar::lobby_outbound::BondContentType, 200, {}};
        TaskPair staging{};
        const auto error = CreateCoopLocalResponseTask(&staging, response, options.Data());
        if (error || !staging.object || !staging.control ||
            !CurrentJoinHandleParty(request, *grant)) {
            ReleaseTask(staging);
        } else {
            memcpy(taskOutput, &staging, sizeof(staging));
            answered = true;
        }
    }
    NoteCoopJoinHandleAnswer(route.handle, answered ? 200 : 503);
    return answered || RespondUnavailable(taskOutput);
}
}

bool __fastcall RespondCoopLocalLobbySend(void*,
    const asar::lobby_outbound::Request& request,void* taskOutput) noexcept {
    if (!taskOutput) return false;
    if (!(request.authorization.flags &
            asar::lobby_outbound::AuthorizationBlockNativeFallback))
        return false;
    // Checked before the command rules: a GET and the body-less join handle
    // PUT have no typeName and that is not a malformed command.
    if (asar::lobby_route::IsLobbyJoinHandleRoute(
            request.path, request.host, request.method))
        return RespondJoinHandle(request, taskOutput);
    if (asar::lobby_route::IsLobbyHopperGetRoute(
            request.path, request.host, request.method))
        return RespondHopperDefinition(request, taskOutput);
    if (!asar::lobby_route::IsLobbyControlRoute(
            request.path, request.host, request.method))
        return false;
    if (!request.typeName || !request.typeName[0])
        return RespondUnavailable(taskOutput);

    const bool isJoin = IsJoinType(request.typeName);
    const bool isLobbyMessage = IsLobbyMessageType(request.typeName);
    if (!isJoin && !isLobbyMessage)
        return RespondUnavailable(taskOutput);
    if (isLobbyMessage && (!request.body || request.bodyBytes == 0))
        return RespondUnavailable(taskOutput);

    auto grant = std::unique_ptr<CoopLobbyGrantOwned>(
        new (std::nothrow) CoopLobbyGrantOwned{});
    if (!grant)
        return RespondUnavailable(taskOutput);

    if (request.authorization.leaseId == 0) {
        const auto* bareType = asar::lobby_outbound::UnqualifiedLobbyServiceTypeName(
            request.typeName);
        const bool isEarlyRoster = isLobbyMessage && bareType &&
            strcmp(bareType, "PartyRosterUpdateRequest") == 0;
        if (isEarlyRoster) {
            const char* suffix{};
            if (!asar::lobby_route::TryParsePartyRoute(
                    request.path, grant->lobbyGuid, suffix) ||
                memcmp(&request.authorization.lobbyGuid, &grant->lobbyGuid,
                    sizeof(GUID)) != 0)
                return RespondUnavailable(taskOutput);
            CoopNativeTaskOptions options;
            if (options.Initialize())
                return RespondUnavailable(taskOutput);
            const CoopLocalResponseOwned response{
                {}, asar::lobby_outbound::BondContentType, 200, {}};
            TaskPair staging{};
            const auto error = CreateCoopLocalResponseTask(
                &staging, response, options.Data());
            if (error || !staging.object || !staging.control) {
                ReleaseTask(staging);
                return RespondUnavailable(taskOutput);
            }
            memcpy(taskOutput, &staging, sizeof(staging));
            return true;
        }
        uint64_t xuid{}, identityRevision{};
        if (!isJoin || !CopyCoopLobbyIdentity(xuid, identityRevision) ||
            request.authorization.xuid != xuid || request.authorization.identityRevision != identityRevision ||
            !asar::lobby_route::TryParseJoinPartyGuid(request.path, grant->lobbyGuid) ||
            memcmp(&request.authorization.lobbyGuid, &grant->lobbyGuid, sizeof(GUID)) != 0)
            return RespondUnavailable(taskOutput);

        if (ActiveForParty(request, *grant)) {
            const auto nonce = grant->nonce;
            const auto body = EncodeCoopAcceptedJoin(nonce);
            CoopNativeTaskOptions options;
            if (options.Initialize())
                return RespondUnavailable(taskOutput);
            if (!ActiveForParty(request, *grant) || grant->nonce != nonce)
                return RespondUnavailable(taskOutput);
            const CoopLocalResponseOwned response{
                std::as_bytes(std::span(body.bytes, body.size)),
                asar::lobby_outbound::BondContentType, 200, {}};
            TaskPair staging{};
            const auto error = CreateCoopLocalResponseTask(&staging, response, options.Data());
            if (error || !staging.object || !staging.control ||
                !ActiveForParty(request, *grant) || grant->nonce != nonce) {
                ReleaseTask(staging);
                return RespondUnavailable(taskOutput);
            }
            memcpy(taskOutput, &staging, sizeof(staging));
            return true;
        }

        CoopNativeTaskOptions options;
        if (options.Initialize())
            return RespondUnavailable(taskOutput);
        TaskPair staging{};
        CoopPendingResponseEvent pendingEvent{};
        const auto error = CreateCoopPendingResponseTask(&staging, &pendingEvent, options.Data());
        if (error || !staging.object || !staging.control ||
            !pendingEvent.object || !pendingEvent.control) {
            ReleaseTask(staging);
            ReleaseCoopPendingResponseEvent(&pendingEvent);
            return RespondUnavailable(taskOutput);
        }
        const auto now = GetTickCount64();
        AcquireSRWLockExclusive(&pendingLock);
        const auto& party = request.authorization.lobbyGuid;
        auto slot = std::find_if(pendingJoins.begin(), pendingJoins.end(), [&](const PendingJoinSlot& value) {
            return value.count && value.xuid == xuid && value.identityRevision == identityRevision &&
                !memcmp(&value.partyGuid, &party, sizeof(GUID));
        });
        if (slot == pendingJoins.end()) {
            slot = std::find_if(pendingJoins.begin(), pendingJoins.end(),
                [](const PendingJoinSlot& value) { return !value.count; });
            if (slot != pendingJoins.end()) *slot = {party, xuid, identityRevision, now};
        }
        const bool accepted = slot != pendingJoins.end() && slot->count < slot->events.size();
        if (accepted) slot->events[slot->count++] = pendingEvent;
        ReleaseSRWLockExclusive(&pendingLock);
        if (!accepted) CompletePendingJoin(pendingEvent, false);
        memcpy(taskOutput, &staging, sizeof(staging));
        return true;
    }

    if (!Current(request, *grant))
        return RespondUnavailable(taskOutput);
    const auto nonce = grant->nonce;
    const auto body = EncodeCoopAcceptedJoin(nonce);
    CoopNativeTaskOptions options;
    if (options.Initialize())
        return RespondUnavailable(taskOutput);
    // Options initialization can cross a native update. Recheck before
    // producing the task, without substituting any newer lease or nonce.
    if (!Current(request, *grant) || grant->nonce != nonce)
        return RespondUnavailable(taskOutput);
    const std::span<const std::byte> payload = isJoin
        ? std::as_bytes(std::span(body.bytes, body.size))
        : std::span<const std::byte>{};
    const CoopLocalResponseOwned response{
        payload, asar::lobby_outbound::BondContentType, 200, {}};
    TaskPair staging{};
    const auto error = CreateCoopLocalResponseTask(&staging, response, options.Data());
    if (error || !staging.object || !staging.control ||
        !Current(request, *grant) || grant->nonce != nonce) {
        ReleaseTask(staging);
        return RespondUnavailable(taskOutput);
    }
    // Execute receives unconstructed task return storage. Transfer the native
    // pair only after construction and the final exact-lease validation.
    memcpy(taskOutput, &staging, sizeof(staging));
    return true;
}

void ServiceCoopPendingLobbySend() noexcept {
    const auto now = GetTickCount64();
    auto grant = std::unique_ptr<CoopLobbyGrantOwned>(new (std::nothrow) CoopLobbyGrantOwned{});
    const bool hasGrant = grant && CopyActiveCoopLobbyGrant(now, *grant);
    uint64_t xuid{}, identityRevision{};
    const bool hasIdentity = CopyCoopLobbyIdentity(xuid, identityRevision);
    std::array<PendingJoinSlot, 4> ready{};
    std::array<bool, 4> accepted{};
    AcquireSRWLockExclusive(&pendingLock);
    for (size_t i = 0; i < pendingJoins.size(); ++i) {
        auto& slot = pendingJoins[i];
        if (!slot.count) continue;
        const bool expired = now >= slot.createdTick && now - slot.createdTick >= kPendingJoinTimeoutMs;
        const bool current = hasIdentity && slot.xuid == xuid && slot.identityRevision == identityRevision;
        accepted[i] = current && !expired && hasGrant && slot.xuid == grant->xuid &&
            slot.identityRevision == grant->identityRevision && !memcmp(&slot.partyGuid, &grant->lobbyGuid, sizeof(GUID));
        if (accepted[i] || !current || expired) {
            ready[i] = slot;
            slot = {};
        }
    }
    ReleaseSRWLockExclusive(&pendingLock);
    for (size_t i = 0; i < ready.size(); ++i) {
        for (size_t j = 0; j < ready[i].count; ++j)
            CompletePendingJoin(ready[i].events[j], accepted[i], hasGrant ? static_cast<uint32_t>(grant->nonce) : 0);
    }
}

void ResetCoopPendingLobbySend() noexcept {
    AcquireSRWLockExclusive(&pendingLock);
    auto pending = pendingJoins;
    pendingJoins = {};
    ReleaseSRWLockExclusive(&pendingLock);
    for (auto& slot : pending)
        for (size_t i = 0; i < slot.count; ++i)
            CompletePendingJoin(slot.events[i], false);
}
