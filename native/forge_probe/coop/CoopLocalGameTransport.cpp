#include "CoopLocalGameTransport.h"
#include "CoopGameConnectionHolders.h"
#include "CoopLobbyRoute.h"
#include "CoopLocalPushMessage.h"
#include <cstring>
#include <memory>
#include <new>

namespace asar::coop_game {
namespace {

constexpr size_t kMaxPathBytes = 256;
constexpr size_t kMaxHostBytes = 128;

bool copyText(char* destination, size_t capacity, const char* source) noexcept {
    if (!destination || !capacity || !source) return false;
    size_t len = 0;
    while (len + 1 < capacity && source[len]) {
        destination[len] = source[len];
        ++len;
    }
    if (source[len] != 0) return false;
    destination[len] = 0;
    return len > 0;
}

bool equalsExact(const char* a, const char* b) noexcept {
    if (!a || !b) return false;
    return strcmp(a, b) == 0;
}

bool sameGuid(const GUID& a, const GUID& b) noexcept {
    return memcmp(&a, &b, sizeof(GUID)) == 0;
}

bool validGuid(const GUID& g) noexcept {
    const GUID zero{};
    return !sameGuid(g, zero);
}

bool validApi(const GameTransportApi& api) noexcept {
    return api.monotonicMilliseconds && api.isCurrentUpdateThread &&
        api.copyActiveGrant && api.copyGrant && api.validateQueue &&
        api.createSuccessTask && api.releaseTask &&
        api.buildMessage && api.releaseMessage &&
        api.acquireLease && api.dispatchLease && api.cancelLease &&
        api.finishLease && api.destroyLease;
}

template <class T>
bool safeRead(const void* address, T& value) noexcept {
    __try {
        memcpy(&value, address, sizeof(value));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct ProductionContext {
    asar::coop_local::NativeApi serviceLinkApi{};
    HolderApi holderApi{};
    bool (*isUpdateThread)(void* context) noexcept{};
    void* updateContext{};
    bool initialized{};
};

ProductionContext productionContext{};

bool __fastcall prodIsUpdateThread(void* ctx) noexcept {
    auto* prod = static_cast<ProductionContext*>(ctx);
    return prod && prod->isUpdateThread && prod->isUpdateThread(prod->updateContext);
}

uint64_t __fastcall prodMonotonic(void* ctx) noexcept {
    auto* prod = static_cast<ProductionContext*>(ctx);
    return prod->serviceLinkApi.monotonicMilliseconds(prod->serviceLinkApi.context);
}

bool __fastcall prodCopyActiveGrant(void*, uint64_t now, CoopGameSessionGrantOwned& owned) noexcept {
    return CopyActiveCoopGameSessionGrant(now, owned);
}

bool __fastcall prodCopyGrant(void*, uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                              uint64_t now, CoopGameSessionGrantOwned& owned) noexcept {
    return CopyCoopGameSessionGrant(xuid, identityRevision, leaseId, now, owned);
}

bool __fastcall prodValidateQueue(void* ctx, const void* queue) noexcept {
    auto* prod = static_cast<ProductionContext*>(ctx);
    return prod->serviceLinkApi.validateQueue(prod->serviceLinkApi.context, queue);
}

void* __fastcall prodCreateSuccessTask(void* ctx, void* output, uint32_t result) noexcept {
    auto* prod = static_cast<ProductionContext*>(ctx);
    return prod->serviceLinkApi.createSuccessTask(prod->serviceLinkApi.context, output, result);
}

void __fastcall prodReleaseTask(void* ctx, void* staging) noexcept {
    auto* prod = static_cast<ProductionContext*>(ctx);
    prod->serviceLinkApi.releaseTask(prod->serviceLinkApi.context, staging);
}

bool __fastcall prodBuildMessage(void*, const void* data, size_t size,
                                 asar::coop_local::TransportMessage& message) noexcept {
    return asar::coop_local::CreateCoopLocalPushMessageFromBytes(data, size, message);
}

void __fastcall prodReleaseMessage(void*, asar::coop_local::TransportMessage& message) noexcept {
    asar::coop_local::ReleaseCoopLocalPushMessage(message);
}

void* __fastcall prodAcquireLease(void* ctx, const void* messageHolder, const void* closeHolder,
                                  const GUID& gameId, const void* queue, uint32_t& failureKind) noexcept {
    failureKind = GameLeaseFailureNone;
    auto* prod = static_cast<ProductionContext*>(ctx);
    if (!prod || !prod->initialized) {
        failureKind = GameLeaseFailureValidation;
        return nullptr;
    }
    if (!prod->serviceLinkApi.validateQueue(prod->serviceLinkApi.context, queue)) {
        failureKind = GameLeaseFailureQueue;
        return nullptr;
    }

    uint32_t holderEpoch{};
    if (!closeHolder || !safeRead(static_cast<const unsigned char*>(closeHolder) + 32, holderEpoch) ||
        holderEpoch == 0) {
        failureKind = GameLeaseFailureEpoch;
        return nullptr;
    }

    Binding binding{};
    if (!prod->holderApi.ValidatePair(messageHolder, closeHolder, gameId, holderEpoch, binding)) {
        failureKind = GameLeaseFailureValidation;
        return nullptr;
    }

    uint32_t ownerEpoch{};
    if (!binding.owner ||
        !safeRead(static_cast<const unsigned char*>(binding.owner) + 0x24, ownerEpoch) ||
        ownerEpoch != holderEpoch) {
        failureKind = GameLeaseFailureEpoch;
        return nullptr;
    }

    auto* lease = new (std::nothrow) HolderLease();
    if (!lease) {
        failureKind = GameLeaseFailureValidation;
        return nullptr;
    }
    const QueueContract queueContract{ctx, &prodIsUpdateThread};
    if (!lease->Initialize(prod->holderApi, messageHolder, closeHolder, gameId, holderEpoch, queueContract)) {
        delete lease;
        failureKind = GameLeaseFailureValidation;
        return nullptr;
    }
    return lease;
}

bool __fastcall prodDispatchLease(void*, void* lease, const void* transportMessagePair) noexcept {
    return lease && static_cast<HolderLease*>(lease)->Dispatch(transportMessagePair);
}

void __fastcall prodCancelLease(void*, void* lease) noexcept {
    if (lease) static_cast<HolderLease*>(lease)->Cancel();
}

bool __fastcall prodFinishLease(void*, void* lease, bool notifyClose) noexcept {
    return lease && static_cast<HolderLease*>(lease)->Finish(notifyClose);
}

void __fastcall prodDestroyLease(void*, void* lease) noexcept {
    delete static_cast<HolderLease*>(lease);
}

} // namespace

bool MakeServiceLinkGameTransportApi(const asar::coop_local::NativeApi& serviceLinkApi,
                                     bool (*isUpdateThread)(void* context) noexcept,
                                     void* updateContext,
                                     GameTransportApi& outApi) noexcept {
    outApi = {};
    if (!serviceLinkApi.monotonicMilliseconds || !serviceLinkApi.validateQueue ||
        !serviceLinkApi.createSuccessTask || !serviceLinkApi.releaseTask ||
        !isUpdateThread || !asar::coop_local::CoopLocalPushMessageReady())
        return false;

    auto* forgeBase = GetModuleHandleW(nullptr);
    if (!forgeBase || !productionContext.holderApi.Initialize(forgeBase))
        return false;

    productionContext.serviceLinkApi = serviceLinkApi;
    productionContext.isUpdateThread = isUpdateThread;
    productionContext.updateContext = updateContext;
    productionContext.initialized = true;

    outApi.context = &productionContext;
    outApi.monotonicMilliseconds = &prodMonotonic;
    outApi.isCurrentUpdateThread = &prodIsUpdateThread;
    outApi.copyActiveGrant = &prodCopyActiveGrant;
    outApi.copyGrant = &prodCopyGrant;
    outApi.validateQueue = &prodValidateQueue;
    outApi.createSuccessTask = &prodCreateSuccessTask;
    outApi.releaseTask = &prodReleaseTask;
    outApi.buildMessage = &prodBuildMessage;
    outApi.releaseMessage = &prodReleaseMessage;
    outApi.acquireLease = &prodAcquireLease;
    outApi.dispatchLease = &prodDispatchLease;
    outApi.cancelLease = &prodCancelLease;
    outApi.finishLease = &prodFinishLease;
    outApi.destroyLease = &prodDestroyLease;
    return true;
}

struct GameTransport::Entry final {
    uint32_t method{};
    uint32_t user{};
    GUID gameSessionId{};
    char path[kMaxPathBytes]{};
    char host[kMaxHostBytes]{};
    void* lease{};

    bool cancelled{};
    bool notifyCloseOnFinalize{};
    bool leaseFinished{};
    bool delivering{};
    bool countedStopped{};

    bool deliveredCurrent{};
    uint64_t pendingUntil{};
    uint64_t attemptXuid{};
    uint64_t attemptIdentityRevision{};
    uint64_t attemptLeaseId{};
    uint32_t attemptRevision{};
    uint64_t lastAttemptTick{};
};

GameTransport::GameTransport(const GameTransportApi& api) noexcept
    : api_(api) {}

GameTransport::~GameTransport() noexcept {
    Reset();
}

bool GameTransport::Ready() const noexcept {
    return validApi(api_);
}

bool GameTransport::MatchesRoute(const Entry& entry, uint32_t method, uint32_t user,
                                 const char* path, const char* host) noexcept {
    if (entry.method != method || entry.user != user || !path || !host)
        return false;
    return equalsExact(entry.path, path) && _stricmp(entry.host, host) == 0;
}

void GameTransport::PublishStats() const noexcept {
    PublishCoopGameTransportStats(Snapshot());
}

asar::coop_local::TransportListenResult GameTransport::TryListen(
    const char* path, const char* host, const GUID& gameSessionId,
    const asar::coop_local::ListenRequest& nativeRequest,
    bool awaitGrant, const char** failureReason) noexcept {
    if (failureReason) *failureReason = nullptr;
    const auto fail = [&](const char* reason) noexcept {
        if (failureReason) *failureReason = reason;
        return asar::coop_local::TransportListenResult::ForwardOriginal;
    };
    if (!Ready() || !validGuid(gameSessionId) || !nativeRequest.taskOutput)
        return fail("not-ready-or-invalid-request");

    if (!asar::lobby_route::TryParseGameConnectionRoute(path, host, nativeRequest.method, nullptr))
        return fail("route-parse-failed");

    EntryPtr entry;
    try {
        entry = std::make_shared<Entry>();
    } catch (...) {
        return fail("entry-alloc-failed");
    }
    entry->method = nativeRequest.method;
    entry->user = nativeRequest.user;
    entry->gameSessionId = gameSessionId;
    if (awaitGrant) entry->pendingUntil = api_.monotonicMilliseconds(api_.context) + 20000;
    if (!copyText(entry->path, sizeof(entry->path), path) ||
        !copyText(entry->host, sizeof(entry->host), host))
        return fail("entry-copy-failed");

    // Reserve this {method, user, path, host} key before validating holders or
    // creating the task so concurrent duplicate Listen calls cannot double-acquire.
    AcquireSRWLockExclusive(&lock_);
    for (const auto& existing : active_) {
        if (MatchesRoute(*existing, entry->method, entry->user, entry->path, entry->host)) {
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

    uint32_t failureKind = GameLeaseFailureNone;
    void* lease = api_.acquireLease(
        api_.context, nativeRequest.messageHolder, nativeRequest.closeHolder,
        gameSessionId, nativeRequest.queue, failureKind);
    if (!lease) {
        AcquireSRWLockExclusive(&lock_);
        active_.remove(entry);
        stopping_.remove(entry);
        if (failureKind == GameLeaseFailureQueue) ++queueMismatches_;
        else if (failureKind == GameLeaseFailureEpoch) ++epochMismatches_;
        else ++validationFailures_;
        ReleaseSRWLockExclusive(&lock_);
        PublishStats();
        return fail(failureKind == GameLeaseFailureQueue
            ? "lease-queue-mismatch"
            : failureKind == GameLeaseFailureEpoch
                ? "lease-epoch-mismatch"
                : "lease-validation-failed");
    }

    asar::coop_local::TransportMessage staging{};
    const bool taskOk = api_.createSuccessTask(api_.context, &staging, 0) == &staging &&
        staging.object && staging.controlBlock;
    if (!taskOk) {
        if (staging.object || staging.controlBlock)
            api_.releaseTask(api_.context, &staging);
        api_.cancelLease(api_.context, lease);
        if (api_.isCurrentUpdateThread(api_.context) &&
            api_.finishLease(api_.context, lease, false)) {
            api_.destroyLease(api_.context, lease);
            AcquireSRWLockExclusive(&lock_);
            active_.remove(entry);
            stopping_.remove(entry);
            ++validationFailures_;
            ReleaseSRWLockExclusive(&lock_);
        } else {
            AcquireSRWLockExclusive(&lock_);
            entry->lease = lease;
            entry->cancelled = true;
            entry->notifyCloseOnFinalize = false;
            for (auto it = active_.begin(); it != active_.end(); ++it) {
                if (it->get() != entry.get()) continue;
                stopping_.splice(stopping_.end(), active_, it);
                break;
            }
            ++validationFailures_;
            ReleaseSRWLockExclusive(&lock_);
        }
        PublishStats();
        return fail("success-task-failed");
    }

    bool publish = false;
    AcquireSRWLockExclusive(&lock_);
    entry->lease = lease;
    for (const auto& active : active_) {
        if (active.get() == entry.get() && !entry->cancelled) {
            publish = true;
            ++localListenCount_;
            break;
        }
    }
    if (publish) {
        memcpy(nativeRequest.taskOutput, &staging, sizeof(staging));
        staging = {};
    } else {
        entry->notifyCloseOnFinalize = false;
    }
    ReleaseSRWLockExclusive(&lock_);
    PublishStats();

    if (!publish) {
        api_.releaseTask(api_.context, &staging);
        if (api_.isCurrentUpdateThread(api_.context))
            DrainStopping(false);
        return fail("cancelled-before-publish");
    }
    return asar::coop_local::TransportListenResult::LocalTaskCreated;
}

bool GameTransport::TryStop(uint32_t method, uint32_t user,
                            const char* path, const char* host) noexcept {
    if (!Ready() || !path || !host) return false;
    bool stopped{};
    AcquireSRWLockExclusive(&lock_);
    for (auto it = active_.begin(); it != active_.end(); ++it) {
        if (!MatchesRoute(**it, method, user, path, host)) continue;
        (*it)->cancelled = true;
        (*it)->notifyCloseOnFinalize = false;
        stopping_.splice(stopping_.end(), active_, it);
        ++stopCount_;
        stopped = true;
        break;
    }
    ReleaseSRWLockExclusive(&lock_);

    if (!stopped) return false;
    if (api_.isCurrentUpdateThread(api_.context)) DrainStopping(false);
    PublishStats();
    return true;
}

void GameTransport::DrainStopping(bool) noexcept {
    if (!api_.isCurrentUpdateThread(api_.context)) return;

    for (;;) {
        EntryPtr next;
        void* lease{};
        bool notifyClose{};
        AcquireSRWLockExclusive(&lock_);
        for (auto it = stopping_.begin(); it != stopping_.end(); ++it) {
            auto& entry = *it;
            if (!entry->lease || entry->delivering) continue;
            next = entry;
            lease = entry->lease;
            notifyClose = entry->notifyCloseOnFinalize;
            entry->delivering = true;
            break;
        }
        ReleaseSRWLockExclusive(&lock_);
        if (!next) break;

        if (!next->leaseFinished) {
            api_.cancelLease(api_.context, lease);
            if (!api_.finishLease(api_.context, lease, notifyClose)) {
                AcquireSRWLockExclusive(&lock_);
                next->delivering = false;
                ReleaseSRWLockExclusive(&lock_);
                break;
            }
        }

        bool destroyNow = false;
        AcquireSRWLockExclusive(&lock_);
        next->delivering = false;
        next->leaseFinished = true;
        if (!next->delivering) {
            stopping_.remove(next);
            next->lease = nullptr;
            if (!next->countedStopped) {
                ++stoppedCount_;
                next->countedStopped = true;
            }
            if (notifyClose) ++closeDispatchedCount_;
            destroyNow = true;
        }
        ReleaseSRWLockExclusive(&lock_);
        if (destroyNow) api_.destroyLease(api_.context, lease);
    }
}

uint32_t GameTransport::Update() noexcept {
    if (!Ready() || !api_.isCurrentUpdateThread(api_.context)) return 0;

    const auto now = api_.monotonicMilliseconds(api_.context);
    AcquireSRWLockExclusive(&lock_);
    for (auto it = active_.begin(); it != active_.end();) {
        auto current = it++;
        auto& entry = **current;
        if (!entry.lease || !entry.pendingUntil || now < entry.pendingUntil) continue;
        entry.cancelled = true;
        entry.notifyCloseOnFinalize = true;
        stopping_.splice(stopping_.end(), active_, current);
    }
    ReleaseSRWLockExclusive(&lock_);
    DrainStopping(false);
    auto grant = std::unique_ptr<CoopGameSessionGrantOwned>(
        new (std::nothrow) CoopGameSessionGrantOwned{});
    if (!grant || !api_.copyActiveGrant(api_.context, now, *grant)) {
        PublishStats();
        return 0;
    }

    std::list<EntryPtr> snapshot;
    AcquireSRWLockShared(&lock_);
    for (const auto& entry : active_) {
        if (!entry->cancelled && entry->lease && sameGuid(entry->gameSessionId, grant->gameId))
            snapshot.push_back(entry);
    }
    ReleaseSRWLockShared(&lock_);

    uint32_t attempted = 0;
    for (const auto& entry : snapshot) {
        void* lease{};
        bool skip = false;
        AcquireSRWLockExclusive(&lock_);
        if (entry->cancelled || !entry->lease) {
            skip = true;
        } else if (entry->deliveredCurrent &&
            entry->attemptXuid == grant->xuid &&
            entry->attemptIdentityRevision == grant->identityRevision &&
            entry->attemptRevision == grant->revision) {
            entry->attemptLeaseId = grant->leaseId;
            skip = true;
        } else if (!entry->deliveredCurrent &&
            entry->attemptXuid == grant->xuid &&
            entry->attemptIdentityRevision == grant->identityRevision &&
            entry->attemptLeaseId == grant->leaseId &&
            entry->attemptRevision == grant->revision &&
            now >= entry->lastAttemptTick &&
            now - entry->lastAttemptTick < asar::coop_local::kDeliveryRetryCooldownMilliseconds) {
            skip = true;
        } else {
            entry->delivering = true;
            lease = entry->lease;
        }
        ReleaseSRWLockExclusive(&lock_);
        if (skip) continue;

        auto exact = std::unique_ptr<CoopGameSessionGrantOwned>(
            new (std::nothrow) CoopGameSessionGrantOwned{});
        asar::coop_local::TransportMessage pushMessage{};
        bool dispatched = false;
        const auto checkNow = api_.monotonicMilliseconds(api_.context);
        if (exact &&
            api_.copyGrant(api_.context, grant->xuid, grant->identityRevision,
                grant->leaseId, checkNow, *exact) &&
            exact->revision == grant->revision &&
            sameGuid(exact->gameId, entry->gameSessionId) &&
            exact->snapshotBytes > 0 &&
            api_.buildMessage(api_.context, exact->snapshot, exact->snapshotBytes, pushMessage)) {
            ++attempted;
            dispatched = api_.dispatchLease(api_.context, lease, &pushMessage);
            api_.releaseMessage(api_.context, pushMessage);
        }

        AcquireSRWLockExclusive(&lock_);
        entry->delivering = false;
        ++deliveryAttemptCount_;
        entry->attemptXuid = grant->xuid;
        entry->attemptIdentityRevision = grant->identityRevision;
        entry->attemptLeaseId = grant->leaseId;
        entry->attemptRevision = grant->revision;
        entry->lastAttemptTick = checkNow;
        entry->deliveredCurrent = dispatched;
        if (dispatched) {
            entry->pendingUntil = 0;
            ++deliveredCount_;
        }
        ReleaseSRWLockExclusive(&lock_);
    }

    DrainStopping(false);
    PublishStats();
    return attempted;
}

void GameTransport::Reset() noexcept {
    if (!Ready()) return;

    AcquireSRWLockExclusive(&lock_);
    for (const auto& entry : active_) {
        entry->cancelled = true;
        entry->notifyCloseOnFinalize = true;
    }
    stopping_.splice(stopping_.end(), active_);
    ReleaseSRWLockExclusive(&lock_);

    if (api_.isCurrentUpdateThread(api_.context)) {
        DrainStopping(true);
    }
    PublishStats();
}

CoopGameSessionTransportStats GameTransport::Snapshot() const noexcept {
    CoopGameSessionTransportStats stats{};
    stats.ready = Ready() ? 1u : 0u;
    AcquireSRWLockShared(&lock_);
    stats.localListen = localListenCount_;
    stats.stop = stopCount_;
    stats.deliveryAttempt = deliveryAttemptCount_;
    stats.activeSubscriptions = active_.size();
    stats.stoppedSubscriptions = stoppedCount_;
    stats.delivered = deliveredCount_;
    stats.validationFailures = validationFailures_;
    stats.epochMismatches = epochMismatches_;
    stats.queueMismatches = queueMismatches_;
    stats.closeDispatched = closeDispatchedCount_;
    ReleaseSRWLockShared(&lock_);
    return stats;
}

} // namespace asar::coop_game
