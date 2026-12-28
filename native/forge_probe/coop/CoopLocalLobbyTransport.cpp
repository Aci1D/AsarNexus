#include "CoopLocalLobbyTransport.h"
#include "CoopLobbyRoute.h"
#include <cstring>
#include <new>

namespace asar::coop_local {
namespace {

constexpr size_t kMaxPathBytes = 512;
constexpr size_t kMaxHostBytes = 256;
constexpr size_t kMaxFullUriBytes = 1024;

bool validApi(const NativeApi& api) noexcept {
    return api.monotonicMilliseconds && api.copyActiveGrant &&
        api.copyGrant && api.createSuccessTask && api.releaseTask &&
        api.copyMessageHolder && api.copyCloseHolder &&
        api.deleteMessageHolder && api.deleteCloseHolder &&
        api.invokeMessageHolder && api.invokeCloseHolder &&
        api.validateQueue;
}

bool validFactory(const MessageFactory& factory) noexcept {
    return factory.build && factory.release;
}

bool validGrant(const CoopLobbyGrantOwned& grant,
                uint64_t now) noexcept {
    return grant.xuid && grant.identityRevision && grant.leaseId &&
        grant.monotonicDeadline > now &&
        grant.snapshotBytes &&
        grant.snapshotBytes <= CoopLobbyGrantMaxSnapshotBytes;
}

bool sameGuid(const GUID& left, const GUID& right) noexcept {
    return memcmp(&left, &right, sizeof(GUID)) == 0;
}

char lowerAscii(char value) noexcept {
    return value >= 'A' && value <= 'Z'
        ? static_cast<char>(value + ('a' - 'A'))
        : value;
}

bool equalsAsciiIgnoreCase(const char* left, size_t leftBytes,
                           const char* right, size_t rightBytes) noexcept {
    if (!left || !right || leftBytes != rightBytes) return false;
    for (size_t i = 0; i < leftBytes; ++i) {
        if (lowerAscii(left[i]) != lowerAscii(right[i])) return false;
    }
    return true;
}

bool startsWithAsciiIgnoreCase(
        const char* value, const char* prefix, size_t prefixBytes) noexcept {
    if (!value || !prefix) return false;
    for (size_t i = 0; i < prefixBytes; ++i) {
        if (!value[i] || lowerAscii(value[i]) != lowerAscii(prefix[i]))
            return false;
    }
    return true;
}

bool equalsExact(const char* left, const char* right) noexcept {
    if (!left || !right) return false;
    while (*left && *right) {
        if (*left++ != *right++) return false;
    }
    return *left == *right;
}

bool copyText(char* destination, size_t capacity,
              const char* source) noexcept {
    if (!destination || !capacity || !source) return false;
    size_t length{};
    while (length < capacity && source[length]) ++length;
    if (length >= capacity) return false;
    memcpy(destination, source, length);
    destination[length] = 0;
    return true;
}

bool matchesLobbyHost(const char* host) noexcept {
    if (!host) return false;
    size_t length{};
    while (host[length]) ++length;
    return equalsAsciiIgnoreCase(host, length, kLobbyTransportHost,
               sizeof(kLobbyTransportHost) - 1) ||
        equalsAsciiIgnoreCase(host, length, kLobbyPluralTransportHost,
            sizeof(kLobbyPluralTransportHost) - 1);
}

bool fullUriMatches(const char* fullUri, const char* path) noexcept {
    if (!fullUri || !path) return false;
    constexpr const char* schemes[]{
        kLobbyTransportScheme, kLobbyTransportWebSocketScheme};
    constexpr const char* hosts[]{
        kLobbyTransportHost, kLobbyPluralTransportHost};
    for (const auto* scheme : schemes) {
        size_t schemeBytes{};
        while (scheme[schemeBytes]) ++schemeBytes;
        if (!startsWithAsciiIgnoreCase(fullUri, scheme, schemeBytes) ||
            fullUri[schemeBytes] != ':' ||
            fullUri[schemeBytes + 1] != '/' ||
            fullUri[schemeBytes + 2] != '/')
            continue;
        const auto* host = fullUri + schemeBytes + 3;
        for (const auto* candidateHost : hosts) {
            size_t hostBytes{};
            while (candidateHost[hostBytes]) ++hostBytes;
            if (!startsWithAsciiIgnoreCase(host, candidateHost, hostBytes) ||
                host[hostBytes] != '/')
                continue;
            if (equalsExact(host + hostBytes, path)) return true;
        }
    }
    return false;
}

bool validLobbyPathHost(const char* path, const char* host) noexcept {
    if (!path || !host || !matchesLobbyHost(host))
        return false;
    constexpr const char* kPrefixes[]{
        "/h5pc/lobbies/",
        "/h5pc/lobby/",
        "/lobbies/",
        "/lobby/",
    };
    for (const auto* prefix : kPrefixes) {
        const auto len = strlen(prefix);
        if (strncmp(path, prefix, len) == 0 && path[len] != 0)
            return true;
    }
    return false;
}

bool validLobbyRequest(const TransportListenRequest& request) noexcept {
    if (request.method != kListenMethod || !request.fullUri ||
        !request.nativeUri || !request.messageHolder ||
        !request.closeHolder || !request.queue || !request.taskOutput ||
        !validLobbyPathHost(request.path, request.host))
        return false;
    return fullUriMatches(request.fullUri, request.path);
}

bool makeCanonicalFullUri(
        const char* path, const char* host,
        char* destination, size_t capacity) noexcept {
    if (!path || !host || !destination || !capacity) return false;
    size_t hostLength{};
    while (host[hostLength]) ++hostLength;
    const bool plural = equalsAsciiIgnoreCase(
        host, hostLength, kLobbyPluralTransportHost,
        sizeof(kLobbyPluralTransportHost) - 1);
    const char* prefix = plural
        ? "https://lobbies.svc.halowaypoint.com"
        : "https://lobby.svc.halowaypoint.com";
    const size_t prefixBytes = plural ? 36u : 34u;
    size_t pathBytes{};
    while (path[pathBytes]) ++pathBytes;
    if (prefixBytes + pathBytes + 1 > capacity) return false;
    memcpy(destination, prefix, prefixBytes);
    memcpy(destination + prefixBytes, path, pathBytes);
    destination[prefixBytes + pathBytes] = 0;
    return true;
}

} // namespace

struct LobbyTransport::Entry final {
    uint32_t method{};
    uint32_t user{};
    char path[kMaxPathBytes]{};
    char host[kMaxHostBytes]{};
    char fullUri[kMaxFullUriBytes]{};
    std::unique_ptr<Subscription> subscription;

    bool cancelled{};
    bool stopCompleted{};
    bool countedStopped{};
    uint32_t deliveries{};

    bool attempted{};
    uint64_t attemptXuid{};
    uint64_t attemptIdentityRevision{};
    int32_t attemptNonce{};
    uint32_t attemptRevision{};
    GUID attemptParty{};
    uint64_t lastAttemptTick{};
};

LobbyTransport::LobbyTransport(
        const NativeApi& api, const MessageFactory& factory) noexcept
    : api_(api), factory_(factory) {}

LobbyTransport::~LobbyTransport() noexcept {
    Reset();
}

bool LobbyTransport::Ready() const noexcept {
    return validApi(api_) && validFactory(factory_);
}

bool LobbyTransport::Matches(
        const Entry& entry, uint32_t method, uint32_t user,
        const char* fullUri) noexcept {
    return entry.method == method && entry.user == user &&
        equalsExact(entry.fullUri, fullUri);
}

bool LobbyTransport::MatchesRoute(
        const Entry& entry, uint32_t method, uint32_t user,
        const char* path, const char* host) noexcept {
    if (entry.method != method || entry.user != user ||
        !path || !host)
        return false;
    size_t hostBytes{};
    while (host[hostBytes]) ++hostBytes;
    size_t storedHostBytes{};
    while (entry.host[storedHostBytes]) ++storedHostBytes;
    return equalsExact(entry.path, path) &&
        equalsAsciiIgnoreCase(entry.host, storedHostBytes,
            host, hostBytes);
}

TransportListenResult LobbyTransport::TryListen(
        const TransportListenRequest& request,
        const char** failureReason) noexcept {
    if (failureReason) *failureReason = nullptr;
    const auto fail = [&](const char* reason) noexcept {
        if (failureReason) *failureReason = reason;
        return TransportListenResult::ForwardOriginal;
    };
    if (!Ready() || !validLobbyRequest(request))
        return fail("not-ready-or-invalid-request");

    EntryPtr entry;
    try {
        entry = std::make_shared<Entry>();
    } catch (...) {
        return fail("entry-alloc-failed");
    }
    entry->method = request.method;
    entry->user = request.user;
    if (!copyText(entry->path, sizeof(entry->path), request.path) ||
        !copyText(entry->host, sizeof(entry->host), request.host) ||
        !copyText(entry->fullUri, sizeof(entry->fullUri),
            request.fullUri))
        return fail("entry-copy-failed");

    // Reserve the exact Stop key before the native task factory can publish a
    // task. Concurrent duplicate Listen calls therefore cannot both acquire
    // independent local tasks.
    AcquireSRWLockExclusive(&lock_);
    for (const auto& existing : active_) {
        if (MatchesRoute(*existing, request.method, request.user,
                request.path, request.host)) {
            ReleaseSRWLockExclusive(&lock_);
            return fail("duplicate-active-route");
        }
    }
    try {
        active_.push_back(entry);
    } catch (...) {
        ReleaseSRWLockExclusive(&lock_);
        return fail("active-list-alloc-failed");
    }
    ReleaseSRWLockExclusive(&lock_);

    ListenRequest nativeRequest{};
    nativeRequest.method = request.method;
    nativeRequest.user = request.user;
    nativeRequest.path = request.path;
    nativeRequest.uri = request.nativeUri;
    nativeRequest.messageHolder = request.messageHolder;
    nativeRequest.closeHolder = request.closeHolder;
    nativeRequest.queue = request.queue;
    nativeRequest.taskOutput = request.taskOutput;

    AcquireResult acquireResult = AcquireResult::ForwardOriginal;
    auto unique = Subscription::TryAcquire(
        api_, nativeRequest, acquireResult);
    if (!unique ||
        acquireResult != AcquireResult::Acquired) {
        AcquireSRWLockExclusive(&lock_);
        active_.remove(entry);
        retired_.remove(entry);
        ReleaseSRWLockExclusive(&lock_);
        return fail("subscription-acquire-failed");
    }

    bool publish = false;
    Subscription* acquiredSubscription{};
    AcquireSRWLockExclusive(&lock_);
    entry->subscription = std::move(unique);
    for (const auto& active : active_) {
        if (active.get() != entry.get()) continue;
        publish = !entry->cancelled;
        acquiredSubscription = entry->subscription.get();
        if (publish) ++localListenCount_;
        break;
    }
    if (!acquiredSubscription)
        acquiredSubscription = entry->subscription.get();
    entry->stopCompleted = false;
    ReleaseSRWLockExclusive(&lock_);

    if (!publish) {
        // Reset/Stop retired the reservation while the native factory ran.
        // The task pair has not yet reached the Hook, so suppress closeHolder
        // (matching CoopLocalGameTransport) and release the unreturned task.
        if (acquiredSubscription) acquiredSubscription->Stop(false);
        if (acquiredSubscription)
            acquiredSubscription->ReleaseUnreturnedTask();
        AcquireSRWLockExclusive(&lock_);
        entry->stopCompleted = true;
        if (!entry->countedStopped) {
            ++stoppedCount_;
            entry->countedStopped = true;
        }
        ReleaseSRWLockExclusive(&lock_);
        return fail("cancelled-before-publish");
    }

    return TransportListenResult::LocalTaskCreated;
}

TransportListenResult LobbyTransport::TryListen(
        const char* path, const char* host,
        const ListenRequest& nativeRequest,
        const char** failureReason) noexcept {
    if (failureReason) *failureReason = nullptr;
    const auto fail = [&](const char* reason) noexcept {
        if (failureReason) *failureReason = reason;
        return TransportListenResult::ForwardOriginal;
    };
    if (!Ready() || !validLobbyPathHost(path, host))
        return fail("not-ready-or-invalid-request");
    char fullUri[kMaxFullUriBytes]{};
    if (!makeCanonicalFullUri(path, host, fullUri, sizeof(fullUri)))
        return fail("invalid-uri-too-long");
    const TransportListenRequest request{
        nativeRequest.method, nativeRequest.user, path, host, fullUri,
        nativeRequest.uri, nativeRequest.messageHolder,
        nativeRequest.closeHolder, nativeRequest.queue,
        nativeRequest.taskOutput};
    return TryListen(request, failureReason);
}

bool LobbyTransport::Stop(
        uint32_t method, uint32_t user, const char* fullUri) noexcept {
    if (!fullUri) return false;

    EntryPtr stopping;
    Subscription* subscription{};
    AcquireSRWLockExclusive(&lock_);
    for (auto it = active_.begin(); it != active_.end(); ++it) {
        if (!Matches(**it, method, user, fullUri)) continue;
        stopping = *it;
        subscription = stopping->subscription.get();
        stopping->cancelled = true;
        stopping->stopCompleted = false;
        ++stopCount_;
        retired_.splice(retired_.end(), active_, it);
        break;
    }
    ReleaseSRWLockExclusive(&lock_);
    if (!stopping) return false;

    if (subscription) {
        subscription->Stop();
        AcquireSRWLockExclusive(&lock_);
        stopping->stopCompleted = true;
        if (!stopping->countedStopped) {
            ++stoppedCount_;
            stopping->countedStopped = true;
        }
        ReleaseSRWLockExclusive(&lock_);
    } else {
        // A concurrent acquisition owns the placeholder. Its completion path
        // observes cancelled and stops the subscription after it is built.
        AcquireSRWLockExclusive(&lock_);
        if (!stopping->subscription)
            stopping->stopCompleted = true;
        ReleaseSRWLockExclusive(&lock_);
    }
    return true;
}

bool LobbyTransport::TryStop(
        uint32_t method, uint32_t user, const char* path,
        const char* host) noexcept {
    if (!validLobbyPathHost(path, host)) return false;

    EntryPtr stopping;
    Subscription* subscription{};
    AcquireSRWLockExclusive(&lock_);
    for (auto it = active_.begin(); it != active_.end(); ++it) {
        if (!MatchesRoute(**it, method, user, path, host)) continue;
        stopping = *it;
        subscription = stopping->subscription.get();
        stopping->cancelled = true;
        stopping->stopCompleted = false;
        ++stopCount_;
        retired_.splice(retired_.end(), active_, it);
        break;
    }
    ReleaseSRWLockExclusive(&lock_);
    if (!stopping) return false;

    if (subscription) {
        subscription->Stop();
        AcquireSRWLockExclusive(&lock_);
        stopping->stopCompleted = true;
        if (!stopping->countedStopped) {
            ++stoppedCount_;
            stopping->countedStopped = true;
        }
        ReleaseSRWLockExclusive(&lock_);
    } else {
        AcquireSRWLockExclusive(&lock_);
        if (!stopping->subscription)
            stopping->stopCompleted = true;
        ReleaseSRWLockExclusive(&lock_);
    }
    return true;
}

void LobbyTransport::StopRetired() noexcept {
    for (;;) {
        EntryPtr pending;
        Subscription* subscription{};
        AcquireSRWLockExclusive(&lock_);
        for (const auto& retired : retired_) {
            if (retired->stopCompleted) continue;
            if (!retired->subscription) {
                retired->stopCompleted = true;
                continue;
            }
            pending = retired;
            subscription = retired->subscription.get();
            break;
        }
        ReleaseSRWLockExclusive(&lock_);
        if (!pending) break;
        if (subscription) subscription->Stop();
        AcquireSRWLockExclusive(&lock_);
        pending->stopCompleted = true;
        if (!pending->countedStopped) {
            ++stoppedCount_;
            pending->countedStopped = true;
        }
        ReleaseSRWLockExclusive(&lock_);
    }
}

uint32_t LobbyTransport::Update() noexcept {
    if (!Ready()) return 0;

    // Stop any subscription that a concurrent Stop/Reset already retired but
    // whose acquisition was still using the shared entry. Native calls occur
    // after the registry lock is released.
    StopRetired();

    bool hasActive = false;
    AcquireSRWLockShared(&lock_);
    hasActive = !active_.empty();
    ReleaseSRWLockShared(&lock_);
    if (!hasActive) {
        ReclaimRetired();
        return 0;
    }

    constexpr uint64_t kPendingGrantTimeoutMilliseconds = 20000;
    const auto now = api_.monotonicMilliseconds(api_.context);
    CoopLobbyGrantOwned current{};
    if (!api_.copyActiveGrant(api_.context, now, current) ||
        !validGrant(current, now)) {
        AcquireSRWLockExclusive(&lock_);
        for (auto it = active_.begin(); it != active_.end();) {
            const auto& entry = *it;
            if (!entry->subscription) {
                ++it;
                continue;
            }
            if (!entry->cancelled &&
                entry->subscription->IsPendingWithinGrace(
                    now, kPendingGrantTimeoutMilliseconds)) {
                ++it;
                continue;
            }
            entry->cancelled = true;
            auto remove = it++;
            retired_.splice(retired_.end(), active_, remove);
        }
        ReleaseSRWLockExclusive(&lock_);
        StopRetired();
        ReclaimRetired();
        return 0;
    }

    struct Attempt {
        EntryPtr entry;
        Subscription* subscription{};
    };
    std::list<Attempt> attempts;
    bool retiredStale = false;

    AcquireSRWLockExclusive(&lock_);
    for (auto it = active_.begin(); it != active_.end();) {
        const auto& entry = *it;
        if (entry->cancelled || !entry->subscription ||
            entry->deliveries) {
            ++it;
            continue;
        }
        auto key = entry->subscription->Key();
        if (key.leaseId == 0) {
            if (!entry->subscription->IsPendingWithinGrace(
                    now, kPendingGrantTimeoutMilliseconds)) {
                entry->cancelled = true;
                auto remove = it++;
                retired_.splice(retired_.end(), active_, remove);
                retiredStale = true;
                continue;
            }
            if (!entry->subscription->TryBindPendingGrant(current)) {
                ++it;
                continue;
            }
            key = entry->subscription->Key();
        }
        if (!SameStableGrantIdentity(key, current) ||
            current.leaseId < key.leaseId) {
            entry->cancelled = true;
            auto remove = it++;
            retired_.splice(retired_.end(), active_, remove);
            retiredStale = true;
            continue;
        }

        const bool sameAttemptIdentity = entry->attempted &&
            entry->attemptXuid == current.xuid &&
            entry->attemptIdentityRevision == current.identityRevision &&
            entry->attemptNonce == current.nonce &&
            sameGuid(entry->attemptParty, current.lobbyGuid);
        const bool newAttemptIdentity = !sameAttemptIdentity;
        const bool newRevision =
            !entry->attempted || entry->attemptRevision != current.revision;
        const bool cooldownElapsed =
            !entry->attempted || now < entry->lastAttemptTick ||
            now - entry->lastAttemptTick >=
                kDeliveryRetryCooldownMilliseconds;
        if (!newAttemptIdentity && !newRevision && !cooldownElapsed) {
            ++it;
            continue;
        }

        try {
            attempts.push_back(
                Attempt{entry, entry->subscription.get()});
        } catch (...) {
            ++it;
            continue;
        }
        ++entry->deliveries;
        ++deliveryAttemptCount_;
        entry->attempted = true;
        entry->attemptXuid = current.xuid;
        entry->attemptIdentityRevision = current.identityRevision;
        entry->attemptNonce = current.nonce;
        entry->attemptRevision = current.revision;
        entry->attemptParty = current.lobbyGuid;
        entry->lastAttemptTick = now;
        ++it;
    }
    ReleaseSRWLockExclusive(&lock_);

    if (retiredStale) StopRetired();

    uint32_t started{};
    for (const auto& attempt : attempts) {
        ++started;
        if (attempt.subscription)
            (void)attempt.subscription->Deliver(factory_);
        AcquireSRWLockExclusive(&lock_);
        if (attempt.entry->deliveries)
            --attempt.entry->deliveries;
        ReleaseSRWLockExclusive(&lock_);
    }

    ReclaimRetired();
    return started;
}

void LobbyTransport::Reset() noexcept {
    AcquireSRWLockExclusive(&lock_);
    for (const auto& entry : active_)
        entry->cancelled = true;
    retired_.splice(retired_.end(), active_);
    ReleaseSRWLockExclusive(&lock_);

    StopRetired();
    ReclaimRetired();
}

TransportStatus LobbyTransport::Snapshot() const noexcept {
    TransportStatus status{};
    AcquireSRWLockShared(&lock_);
    status.localListen = localListenCount_;
    status.stop = stopCount_;
    status.deliveryAttempt = deliveryAttemptCount_;
    status.stopped = stoppedCount_;
    for (const auto& entry : active_) {
        if (entry->subscription && !entry->cancelled)
            ++status.active;
    }
    ReleaseSRWLockShared(&lock_);
    return status;
}

void LobbyTransport::ReclaimRetired() noexcept {
    std::list<EntryPtr> reclaim;
    AcquireSRWLockExclusive(&lock_);
    for (auto it = retired_.begin(); it != retired_.end();) {
        if ((*it)->deliveries || !(*it)->stopCompleted) {
            ++it;
            continue;
        }
        auto remove = it++;
        reclaim.splice(reclaim.end(), retired_, remove);
    }
    ReleaseSRWLockExclusive(&lock_);
    // reclaim and its final Subscription references are destroyed only after
    // the registry lock is released.
}

} // namespace asar::coop_local
