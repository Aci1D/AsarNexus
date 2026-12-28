#include "CoopLocalSubscription.h"
#include "ImageProfiles.h"
#include "CoopLobbyRoute.h"
#include "CoopNativeTaskOptions.h"
#include <algorithm>
#include <atomic>
#include <cstring>
#include <new>

namespace asar::coop_local {
namespace {

constexpr uintptr_t kSuccessTaskRva = 0x226B0;
constexpr uintptr_t kMessageHolderVtableRva = 0x390F150;
constexpr uintptr_t kCloseHolderVtableRva = 0x390F180;
constexpr uintptr_t kMessageHolderCopyRva = 0x25CC5E0;
constexpr uintptr_t kMessageHolderCallRva = 0x25CE350;
constexpr uintptr_t kMessageHolderDeleteRva = 0x25CD1E0;
constexpr uintptr_t kCloseHolderCopyRva = 0x25CCB50;
constexpr uintptr_t kCloseHolderCallRva = 0x25CE9E0;
constexpr uintptr_t kCloseHolderDeleteRva = 0x25CDE10;
constexpr uintptr_t kSharedOwnerResetRva = 0x72BD0;
constexpr uintptr_t kNetworkLobbyConnectionQueueRva = 0x50B46C8;
constexpr uintptr_t kNetworkLobbyConnectionQueueVtableRva = 0x33242D8;
constexpr uintptr_t kNetworkLobbyConnectionNameRva = 0x331B710;
constexpr uintptr_t kNetworkLobbyConnectionNameTableRva = 0x46C6AC0;
constexpr unsigned char kSuccessTaskEntry[]{
    0x40, 0x55, 0x56, 0x57, 0x48, 0x8d, 0x6c, 0x24,
    0xb9, 0x48, 0x81, 0xec, 0xc0, 0x00, 0x00, 0x00,
    0x48, 0xc7, 0x45, 0xbf, 0xfe, 0xff, 0xff, 0xff,
    0x48, 0x89, 0x9c, 0x24, 0xe8, 0x00, 0x00, 0x00};

thread_local const Subscription* currentDelivery{};
thread_local const Subscription* currentFinalizer{};

class DeliveryThreadScope final {
public:
    explicit DeliveryThreadScope(const Subscription* subscription) noexcept
        : previous_(currentDelivery) {
        currentDelivery = subscription;
    }
    ~DeliveryThreadScope() noexcept {
        currentDelivery = previous_;
    }
    DeliveryThreadScope(const DeliveryThreadScope&) = delete;
    DeliveryThreadScope& operator=(const DeliveryThreadScope&) = delete;

private:
    const Subscription* previous_{};
};

class FinalizerThreadScope final {
public:
    explicit FinalizerThreadScope(const Subscription* subscription) noexcept
        : previous_(currentFinalizer) {
        currentFinalizer = subscription;
    }
    ~FinalizerThreadScope() noexcept {
        currentFinalizer = previous_;
    }
    FinalizerThreadScope(const FinalizerThreadScope&) = delete;
    FinalizerThreadScope& operator=(const FinalizerThreadScope&) = delete;

private:
    const Subscription* previous_{};
};

bool sameGuid(const GUID& left, const GUID& right) noexcept {
    return memcmp(&left, &right, sizeof(GUID)) == 0;
}

bool valid(const NativeApi& api) noexcept {
    return api.monotonicMilliseconds && api.copyActiveGrant && api.copyGrant &&
        api.createSuccessTask && api.releaseTask &&
        api.copyMessageHolder && api.copyCloseHolder &&
        api.deleteMessageHolder && api.deleteCloseHolder &&
        api.invokeMessageHolder && api.invokeCloseHolder && api.validateQueue;
}

void copyPath(char (&destination)[512], const char* source) noexcept {
    destination[0] = 0;
    if (!source) return;
    size_t length{};
    while (length + 1 < sizeof(destination) && source[length]) ++length;
    memcpy(destination, source, length);
    destination[length] = 0;
}

bool validCurrentGrant(const CoopLobbyGrantOwned& grant) noexcept {
    return grant.xuid && grant.identityRevision && grant.leaseId &&
        grant.snapshotBytes && grant.snapshotBytes <= CoopLobbyGrantMaxSnapshotBytes;
}

bool sameGrantContent(const CoopLobbyGrantOwned& expected,
                      const CoopLobbyGrantOwned& current) noexcept {
    return expected.nonce == current.nonce &&
        expected.revision == current.revision &&
        expected.snapshotBytes == current.snapshotBytes &&
        memcmp(expected.snapshot, current.snapshot,
            expected.snapshotBytes) == 0;
}

struct NativeContext {
    unsigned char* forgeBase{};
    unsigned char* serviceLinkBase{};
    uintptr_t messageVtable{};
    uintptr_t closeVtable{};
};
NativeContext native{};
std::atomic<NativeContext*> publishedNative{nullptr};
INIT_ONCE nativeOnce = INIT_ONCE_STATIC_INIT;

struct NativeInitRequest {
    unsigned char* forgeBase{};
    unsigned char* serviceLinkBase{};
};

template<class T>
bool readValue(uintptr_t address, T& value) noexcept {
    __try {
        value = *reinterpret_cast<const T*>(address);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool verifyImage(unsigned char* base, asar::profiles::PeIdentity fingerprint,
                 DWORD entryRva, const unsigned char* entryBytes,
                 size_t entryByteCount) noexcept {
    if (!base) return false;
    __try {
        IMAGE_NT_HEADERS64 nt{};
        if (!asar::profiles::ReadAmd64Pe(base, nt) || !asar::profiles::MatchesAmd64Pe(nt, fingerprint) ||
            nt.OptionalHeader.AddressOfEntryPoint != entryRva)
            return false;
        if (!entryBytes || !entryByteCount ||
            memcmp(entryBytes, base + entryRva, entryByteCount) != 0)
            return false;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

BOOL CALLBACK initializeNative(PINIT_ONCE, PVOID parameter,
                               PVOID*) noexcept {
    auto& request = *static_cast<NativeInitRequest*>(parameter);
    __try {
        uintptr_t readable{};
        if (!readValue(
                reinterpret_cast<uintptr_t>(request.forgeBase), readable))
            return FALSE;

        constexpr unsigned char forgeEntry[]{
            0x48, 0x83, 0xec, 0x28, 0xe8, 0x43, 0x03, 0x00, 0x00};
        constexpr unsigned char serviceLinkEntry[]{
            0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x74,
            0x24, 0x10, 0x57, 0x48, 0x83, 0xec, 0x20, 0x49};
        if (!verifyImage(request.forgeBase, asar::profiles::kForgeExe,
                asar::profiles::kForgeEntryPoint, forgeEntry, sizeof(forgeEntry)) ||
            !verifyImage(request.serviceLinkBase, asar::profiles::kForgeServiceLinkDll,
                asar::profiles::kForgeServiceLinkEntryPoint, serviceLinkEntry, sizeof(serviceLinkEntry)) ||
            memcmp(request.serviceLinkBase + kSuccessTaskRva,
                kSuccessTaskEntry, sizeof(kSuccessTaskEntry)) != 0)
            return FALSE;

        NativeContext candidate{};
        candidate.forgeBase = request.forgeBase;
        candidate.serviceLinkBase = request.serviceLinkBase;
        candidate.messageVtable = reinterpret_cast<uintptr_t>(
            candidate.forgeBase + kMessageHolderVtableRva);
        candidate.closeVtable = reinterpret_cast<uintptr_t>(
            candidate.forgeBase + kCloseHolderVtableRva);

        uintptr_t target{};
        if (!readValue(candidate.messageVtable, target) ||
            target != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kMessageHolderCopyRva) ||
            !readValue(candidate.messageVtable + 0x10, target) ||
            target != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kMessageHolderCallRva) ||
            !readValue(candidate.messageVtable + 0x20, target) ||
            target != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kMessageHolderDeleteRva) ||
            !readValue(candidate.closeVtable, target) ||
            target != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kCloseHolderCopyRva) ||
            !readValue(candidate.closeVtable + 0x10, target) ||
            target != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kCloseHolderCallRva) ||
            !readValue(candidate.closeVtable + 0x20, target) ||
            target != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kCloseHolderDeleteRva))
            return FALSE;

        const auto queue = reinterpret_cast<uintptr_t>(
            candidate.forgeBase + kNetworkLobbyConnectionQueueRva);
        uintptr_t vtable{}, name{}, nameTable{};
        if (!readValue(queue, vtable) ||
            !readValue(queue + 8, name) ||
            !readValue(queue + 0x10, nameTable) ||
            vtable != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kNetworkLobbyConnectionQueueVtableRva) ||
            name != reinterpret_cast<uintptr_t>(
                candidate.forgeBase + kNetworkLobbyConnectionNameRva) ||
            nameTable != reinterpret_cast<uintptr_t>(
                candidate.forgeBase +
                    kNetworkLobbyConnectionNameTableRva))
            return FALSE;

        native = candidate;
        publishedNative.store(&native, std::memory_order_release);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return FALSE;
    }
    return TRUE;
}

uint64_t productionMonotonic(void*) noexcept {
    return GetTickCount64();
}

bool productionCopyActive(void*, uint64_t now,
                          CoopLobbyGrantOwned& owned) noexcept {
    return CopyActiveCoopLobbyGrant(now, owned);
}

bool productionCopyGrant(void*, uint64_t xuid, uint64_t identityRevision,
                         uint64_t leaseId, uint64_t now,
                         CoopLobbyGrantOwned& owned) noexcept {
    return CopyCoopLobbyGrant(xuid, identityRevision, leaseId, now, owned);
}

void* productionCreateSuccessTask(void*, void* output, uint32_t result) noexcept {
    if (!output || !native.serviceLinkBase) return nullptr;
    CoopNativeTaskOptions options;
    if (options.Initialize()) return nullptr;
    using FactoryFn = void* (__fastcall*)(void* out, uint32_t value,
                                          const void* options);
    try {
        return reinterpret_cast<FactoryFn>(
            native.serviceLinkBase + kSuccessTaskRva)(
                output, result, options.Data());
    } catch (...) {
        return nullptr;
    }
}

void productionReleaseTask(void*, void* staging) noexcept {
    if (!staging || !native.serviceLinkBase) return;
    auto& owner = *static_cast<TransportMessage*>(staging);
    if (!owner.controlBlock) {
        // The factory owns allocation before it publishes a control block.
        // Without that owner identity there is no native handle that can
        // safely identify the partial object for release.
        owner = {};
        return;
    }
    using ResetSharedOwnerFn = void (__fastcall*)(
        TransportMessage* owner, void* object, void* controlBlock);
    try {
        reinterpret_cast<ResetSharedOwnerFn>(
            native.serviceLinkBase + kSharedOwnerResetRva)(&owner, nullptr,
                                                          nullptr);
    } catch (...) {
        owner = {};
    }
}

bool productionCopyHolder(void*, const void* source, void* destination,
                          uintptr_t expectedVtable,
                          uintptr_t copyRva) noexcept {
    uintptr_t vtable{};
    if (!source || !destination || !readValue(
            reinterpret_cast<uintptr_t>(source), vtable) ||
        vtable != expectedVtable)
        return false;
    using CopyFn = void* (__fastcall*)(const void* source, void* destination);
    try {
        return reinterpret_cast<CopyFn>(native.forgeBase + copyRva)(
            source, destination) == destination;
    } catch (...) {
        return false;
    }
}

bool productionCopyMessageHolder(void*, const void* source,
                                 void* destination) noexcept {
    return productionCopyHolder(nullptr, source, destination,
        native.messageVtable, kMessageHolderCopyRva);
}

bool productionCopyCloseHolder(void*, const void* source,
                               void* destination) noexcept {
    return productionCopyHolder(nullptr, source, destination,
        native.closeVtable, kCloseHolderCopyRva);
}

void productionDeleteHolder(void*, void* holder, uintptr_t expectedVtable,
                            uintptr_t deleteRva) noexcept {
    uintptr_t vtable{};
    if (!holder || !readValue(reinterpret_cast<uintptr_t>(holder), vtable) ||
        vtable != expectedVtable)
        return;
    using DeleteFn = void (__fastcall*)(void* holder, bool freeAllocation);
    try {
        reinterpret_cast<DeleteFn>(
            native.forgeBase + deleteRva)(holder, false);
    } catch (...) {
    }
}

void productionDeleteMessageHolder(void*, void* holder) noexcept {
    productionDeleteHolder(nullptr, holder, native.messageVtable,
        kMessageHolderDeleteRva);
}

void productionDeleteCloseHolder(void*, void* holder) noexcept {
    productionDeleteHolder(nullptr, holder, native.closeVtable,
        kCloseHolderDeleteRva);
}

bool productionInvokeMessageHolder(void*, void* holder,
                                   const TransportMessage& message) noexcept {
    uintptr_t vtable{};
    if (!holder || !readValue(reinterpret_cast<uintptr_t>(holder), vtable) ||
        vtable != native.messageVtable)
        return false;
    using CallFn = unsigned char (__fastcall*)(void* holder, const void* message);
    try {
        return reinterpret_cast<CallFn>(
            native.forgeBase + kMessageHolderCallRva)(holder, &message) != 0;
    } catch (...) {
        return false;
    }
}

void productionInvokeCloseHolder(void*, void* holder) noexcept {
    uintptr_t vtable{};
    if (!holder || !readValue(reinterpret_cast<uintptr_t>(holder), vtable) ||
        vtable != native.closeVtable)
        return;
    using CallFn = void (__fastcall*)(void* holder);
    try {
        reinterpret_cast<CallFn>(
            native.forgeBase + kCloseHolderCallRva)(holder);
    } catch (...) {
    }
}

bool productionValidateQueue(void*, const void* queue) noexcept {
    if (!native.forgeBase ||
        queue != native.forgeBase + kNetworkLobbyConnectionQueueRva)
        return false;
    uintptr_t vtable{}, name{}, nameTable{};
    return readValue(reinterpret_cast<uintptr_t>(queue), vtable) &&
        readValue(reinterpret_cast<uintptr_t>(queue) + 8, name) &&
        readValue(reinterpret_cast<uintptr_t>(queue) + 0x10, nameTable) &&
        vtable == reinterpret_cast<uintptr_t>(
            native.forgeBase + kNetworkLobbyConnectionQueueVtableRva) &&
        name == reinterpret_cast<uintptr_t>(
            native.forgeBase + kNetworkLobbyConnectionNameRva) &&
        nameTable == reinterpret_cast<uintptr_t>(
            native.forgeBase + kNetworkLobbyConnectionNameTableRva);
}

} // namespace

bool SameGrantParty(const GrantKey& key,
                    const CoopLobbyGrantOwned& current) noexcept {
    return sameGuid(key.party, current.lobbyGuid);
}

bool SameStableGrantIdentity(const GrantKey& key,
                             const CoopLobbyGrantOwned& current) noexcept {
    return key.xuid && key.identityRevision && key.xuid == current.xuid &&
        key.identityRevision == current.identityRevision &&
        SameGrantParty(key, current);
}

bool MakeServiceLinkNativeApi(void* serviceLinkImageBase,
                              NativeApi& api) noexcept {
    api = {};
    auto* forgeBase = reinterpret_cast<unsigned char*>(
        GetModuleHandleW(nullptr));
    auto* serviceLinkBase = static_cast<unsigned char*>(
        serviceLinkImageBase
            ? serviceLinkImageBase
            : GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
    constexpr unsigned char forgeEntry[]{
        0x48, 0x83, 0xec, 0x28, 0xe8, 0x43, 0x03, 0x00, 0x00};
    constexpr unsigned char serviceLinkEntry[]{
        0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x74,
        0x24, 0x10, 0x57, 0x48, 0x83, 0xec, 0x20, 0x49};
    const auto currentServiceLink = reinterpret_cast<unsigned char*>(
        GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
    if (!forgeBase || !serviceLinkBase || !currentServiceLink ||
        serviceLinkBase != currentServiceLink ||
        !verifyImage(forgeBase, asar::profiles::kForgeExe, asar::profiles::kForgeEntryPoint,
            forgeEntry, sizeof(forgeEntry)) ||
        !verifyImage(serviceLinkBase, asar::profiles::kForgeServiceLinkDll, asar::profiles::kForgeServiceLinkEntryPoint,
            serviceLinkEntry, sizeof(serviceLinkEntry)) ||
        memcmp(serviceLinkBase + kSuccessTaskRva,
            kSuccessTaskEntry, sizeof(kSuccessTaskEntry)) != 0)
        return false;

    NativeInitRequest request{forgeBase, serviceLinkBase};
    if (!InitOnceExecuteOnce(&nativeOnce, initializeNative, &request,
            nullptr))
        return false;

    auto* context = publishedNative.load(std::memory_order_acquire);
    if (!context || context->forgeBase != forgeBase ||
        context->serviceLinkBase != serviceLinkBase)
        return false;

    api.context = context;
    api.monotonicMilliseconds = &productionMonotonic;
    api.copyActiveGrant = &productionCopyActive;
    api.copyGrant = &productionCopyGrant;
    api.createSuccessTask = &productionCreateSuccessTask;
    api.releaseTask = &productionReleaseTask;
    api.copyMessageHolder = &productionCopyMessageHolder;
    api.copyCloseHolder = &productionCopyCloseHolder;
    api.deleteMessageHolder = &productionDeleteMessageHolder;
    api.deleteCloseHolder = &productionDeleteCloseHolder;
    api.invokeMessageHolder = &productionInvokeMessageHolder;
    api.invokeCloseHolder = &productionInvokeCloseHolder;
    api.validateQueue = &productionValidateQueue;
    return true;
}

Subscription::Subscription(const NativeApi& api,
                           const ListenRequest& request) noexcept
    : api_(api), request_(request) {
    copyPath(path_, request.path);
}

std::unique_ptr<Subscription> Subscription::TryAcquire(
    const NativeApi& api, const ListenRequest& request,
    AcquireResult& result) noexcept {
    result = AcquireResult::ForwardOriginal;
    if (!valid(api) || request.method != kListenMethod || !request.path ||
        !request.uri || !request.messageHolder || !request.closeHolder ||
        !request.queue || !request.taskOutput ||
        !api.validateQueue(api.context, request.queue))
        return {};

    auto subscription = std::unique_ptr<Subscription>(
        new (std::nothrow) Subscription(api, request));
    if (!subscription) return {};
    if (!subscription->Initialize()) return {};
    result = AcquireResult::Acquired;
    return subscription;
}

bool Subscription::Initialize() noexcept {
    CoopLobbyGrantOwned current{};
    GUID pendingParty{};
    const char* routeSuffix{};
    const auto now = api_.monotonicMilliseconds(api_.context);
    const bool matchedInitialGrant = api_.copyActiveGrant(api_.context, now, current) &&
        validCurrentGrant(current) && lobby_route::MatchesParty(path_, current.lobbyGuid);
    if (!matchedInitialGrant &&
        !lobby_route::TryParsePartyRoute(path_, pendingParty, routeSuffix))
        return false;

    if (!api_.copyMessageHolder(api_.context, request_.messageHolder,
            &messageHolder_))
        return false;
    messageCopied_ = true;

    if (!api_.copyCloseHolder(api_.context, request_.closeHolder,
            &closeHolder_)) {
        api_.deleteMessageHolder(api_.context, &messageHolder_);
        messageCopied_ = false;
        return false;
    }
    closeCopied_ = true;

    if (matchedInitialGrant) {
        key_.xuid = current.xuid;
        key_.identityRevision = current.identityRevision;
        key_.leaseId = current.leaseId;
        key_.nonce = current.nonce;
        key_.revision = current.revision;
        key_.party = current.lobbyGuid;
    } else {
        key_ = {};
        key_.party = pendingParty;
        pendingCreatedTick_ = now;
    }

    const auto recheckGrantOrPending = [&](uint64_t checkNow) noexcept -> bool {
        if (key_.leaseId != 0) {
            CoopLobbyGrantOwned checkActive{};
            CoopLobbyGrantOwned checkExact{};
            if (!api_.copyActiveGrant(api_.context, checkNow, checkActive) ||
                !validCurrentGrant(checkActive) ||
                !SameStableGrantIdentity(key_, checkActive) ||
                checkActive.leaseId < key_.leaseId ||
                !api_.copyGrant(api_.context, checkActive.xuid,
                    checkActive.identityRevision, checkActive.leaseId,
                    checkNow, checkExact) ||
                !validCurrentGrant(checkExact) ||
                !SameStableGrantIdentity(key_, checkExact) ||
                checkExact.leaseId != checkActive.leaseId)
                return false;
            key_.leaseId = checkExact.leaseId;
            key_.nonce = checkExact.nonce;
            key_.revision = checkExact.revision;
            return true;
        }
        CoopLobbyGrantOwned candidate{};
        if (!api_.copyActiveGrant(api_.context, checkNow, candidate) ||
            !validCurrentGrant(candidate) || !sameGuid(key_.party, candidate.lobbyGuid))
            return true;
        CoopLobbyGrantOwned exact{};
        if (!api_.copyGrant(api_.context, candidate.xuid,
                candidate.identityRevision, candidate.leaseId,
                checkNow, exact) ||
            !validCurrentGrant(exact) ||
            !sameGuid(key_.party, exact.lobbyGuid) ||
            exact.leaseId != candidate.leaseId)
            return false;
        key_.xuid = exact.xuid;
        key_.identityRevision = exact.identityRevision;
        key_.leaseId = exact.leaseId;
        key_.nonce = exact.nonce;
        key_.revision = exact.revision;
        return true;
    };

    // The task reports success immediately. Revalidate immediately before
    // producing it so an identity or party replacement cannot inherit
    // a Listen continuation for the previous room.
    const auto finalNow = api_.monotonicMilliseconds(api_.context);
    if (!recheckGrantOrPending(finalNow)) {
        api_.deleteCloseHolder(api_.context, &closeHolder_);
        closeCopied_ = false;
        api_.deleteMessageHolder(api_.context, &messageHolder_);
        messageCopied_ = false;
        return false;
    }

    // The native task factory treats taskOutput as an uninitialized out-param.
    // Build into a zeroed staging pair and move the completed owner pair into
    // the caller's storage only after every post-factory validation succeeds.
    TransportMessage stagingTask{};
    const auto task = api_.createSuccessTask(api_.context, &stagingTask, kListenSuccessResult);
    if (task != &stagingTask || !stagingTask.object ||
        !stagingTask.controlBlock) {
        api_.releaseTask(api_.context, &stagingTask);
        api_.deleteCloseHolder(api_.context, &closeHolder_);
        closeCopied_ = false;
        api_.deleteMessageHolder(api_.context, &messageHolder_);
        messageCopied_ = false;
        return false;
    }

    // The task now exists, but ownership has not reached the caller. Recheck
    // after the factory so an identity replacement during its execution also
    // releases this staging task and forwards the original Listen call.
    const auto postTaskNow = api_.monotonicMilliseconds(api_.context);
    if (!recheckGrantOrPending(postTaskNow)) {
        api_.releaseTask(api_.context, &stagingTask);
        api_.deleteCloseHolder(api_.context, &closeHolder_);
        closeCopied_ = false;
        api_.deleteMessageHolder(api_.context, &messageHolder_);
        messageCopied_ = false;
        return false;
    }

    memcpy(request_.taskOutput, &stagingTask, sizeof(stagingTask));
    taskCreated_ = true;
    return true;
}

Subscription::~Subscription() noexcept {
    Stop();
}

bool Subscription::BeginDelivery() noexcept {
    AcquireSRWLockExclusive(&lock_);
    if (state_ != State::Running) {
        ReleaseSRWLockExclusive(&lock_);
        return false;
    }
    ++inFlight_;
    ReleaseSRWLockExclusive(&lock_);
    return true;
}

bool Subscription::CanInvoke() noexcept {
    AcquireSRWLockShared(&lock_);
    const auto running = state_ == State::Running;
    ReleaseSRWLockShared(&lock_);
    return running;
}

void Subscription::EndDelivery() noexcept {
    bool finalize = false;
    AcquireSRWLockExclusive(&lock_);
    if (inFlight_) --inFlight_;
    if (!inFlight_ && state_ == State::Stopping && !finalizationStarted_) {
        finalizationStarted_ = true;
        finalize = true;
    }
    WakeAllConditionVariable(&drained_);
    ReleaseSRWLockExclusive(&lock_);
    if (finalize) FinalizeStop();
}

void Subscription::RefreshKey(const CoopLobbyGrantOwned& current) noexcept {
    AcquireSRWLockExclusive(&lock_);
    if (key_.xuid == current.xuid &&
        key_.identityRevision == current.identityRevision &&
        sameGuid(key_.party, current.lobbyGuid)) {
        key_.leaseId = current.leaseId;
        key_.nonce = current.nonce;
        key_.revision = current.revision;
    }
    ReleaseSRWLockExclusive(&lock_);
}

bool Subscription::Deliver(const MessageFactory& factory) noexcept {
    if (!factory.build || !factory.release || !BeginDelivery()) return false;
    const DeliveryThreadScope deliveryScope(this);

    bool invoked = false;
    bool built = false;
    TransportMessage message{};
    CoopLobbyGrantOwned current{};
    CoopLobbyGrantOwned verified{};
    const auto now = api_.monotonicMilliseconds(api_.context);

    AcquireSRWLockShared(&lock_);
    const auto captured = key_;
    ReleaseSRWLockShared(&lock_);

    if (api_.copyActiveGrant(api_.context, now, current) &&
        validCurrentGrant(current) &&
        SameStableGrantIdentity(captured, current) &&
        current.leaseId >= captured.leaseId &&
        api_.copyGrant(api_.context, current.xuid,
            current.identityRevision, current.leaseId, now, verified) &&
        validCurrentGrant(verified) &&
        SameStableGrantIdentity(captured, verified) &&
        verified.leaseId == current.leaseId &&
        sameGuid(captured.party, verified.lobbyGuid)) {
        try {
            built = factory.build(factory.context, verified, message);
        } catch (...) {
            built = false;
        }
        if (built && message.object) {
            CoopLobbyGrantOwned postActive{};
            CoopLobbyGrantOwned postExact{};
            const auto postNow =
                api_.monotonicMilliseconds(api_.context);
            if (api_.copyActiveGrant(api_.context, postNow, postActive) &&
                validCurrentGrant(postActive) &&
                SameStableGrantIdentity(captured, postActive) &&
                postActive.leaseId >= verified.leaseId &&
                sameGrantContent(verified, postActive) &&
                api_.copyGrant(api_.context, postActive.xuid,
                    postActive.identityRevision, postActive.leaseId, postNow,
                    postExact) &&
                validCurrentGrant(postExact) &&
                SameStableGrantIdentity(captured, postExact) &&
                postExact.leaseId == postActive.leaseId &&
                sameGrantContent(postActive, postExact) &&
                CanInvoke()) {
                RefreshKey(postExact);
                try {
                    invoked = api_.invokeMessageHolder(api_.context,
                        &messageHolder_, message);
                } catch (...) {
                    invoked = false;
                }
            }
        }
    }

    if (built || message.object || message.controlBlock)
        factory.release(factory.context, message);
    EndDelivery();
    return invoked;
}

void Subscription::Stop(bool notifyClose) noexcept {
    bool finalize = false;
    AcquireSRWLockExclusive(&lock_);
    if (!notifyClose)
        notifyClose_ = false;
    if (state_ == State::Stopped) {
        ReleaseSRWLockExclusive(&lock_);
        return;
    }
    if (state_ == State::Running)
        state_ = State::Stopping;

    const auto reentrant =
        currentDelivery == this || currentFinalizer == this;
    if (reentrant) {
        ReleaseSRWLockExclusive(&lock_);
        return;
    }

    if (!finalizationStarted_ && !inFlight_) {
        finalizationStarted_ = true;
        finalize = true;
    }
    if (finalize) {
        ReleaseSRWLockExclusive(&lock_);
        FinalizeStop();
        return;
    }
    while (state_ != State::Stopped)
        SleepConditionVariableSRW(&drained_, &lock_, INFINITE, 0);
    ReleaseSRWLockExclusive(&lock_);
}

void Subscription::ReleaseUnreturnedTask() noexcept {
    TransportMessage task{};
    AcquireSRWLockExclusive(&lock_);
    if (!taskCreated_) {
        ReleaseSRWLockExclusive(&lock_);
        return;
    }
    taskCreated_ = false;
    memcpy(&task, request_.taskOutput, sizeof(task));
    memset(request_.taskOutput, 0, sizeof(task));
    ReleaseSRWLockExclusive(&lock_);

    if (task.object || task.controlBlock)
        api_.releaseTask(api_.context, &task);
}

void Subscription::FinalizeStop() noexcept {
    const FinalizerThreadScope finalizerScope(this);
    bool shouldNotifyClose = true;
    AcquireSRWLockShared(&lock_);
    shouldNotifyClose = notifyClose_;
    ReleaseSRWLockShared(&lock_);
    if (closeCopied_) {
        if (shouldNotifyClose)
            api_.invokeCloseHolder(api_.context, &closeHolder_);
        api_.deleteCloseHolder(api_.context, &closeHolder_);
        closeCopied_ = false;
    }
    if (messageCopied_) {
        api_.deleteMessageHolder(api_.context, &messageHolder_);
        messageCopied_ = false;
    }

    AcquireSRWLockExclusive(&lock_);
    state_ = State::Stopped;
    WakeAllConditionVariable(&drained_);
    ReleaseSRWLockExclusive(&lock_);
}

GrantKey Subscription::Key() const noexcept {
    AcquireSRWLockShared(&lock_);
    const auto key = key_;
    ReleaseSRWLockShared(&lock_);
    return key;
}

bool Subscription::IsPendingWithinGrace(
    uint64_t now, uint64_t timeoutMilliseconds) const noexcept {
    AcquireSRWLockShared(&lock_);
    const bool pending = state_ == State::Running && key_.leaseId == 0 &&
        (now < pendingCreatedTick_ ||
         now - pendingCreatedTick_ < timeoutMilliseconds);
    ReleaseSRWLockShared(&lock_);
    return pending;
}

bool Subscription::TryBindPendingGrant(
    const CoopLobbyGrantOwned& current) noexcept {
    if (!validCurrentGrant(current)) return false;
    AcquireSRWLockExclusive(&lock_);
    if (state_ != State::Running) {
        ReleaseSRWLockExclusive(&lock_);
        return false;
    }
    if (key_.leaseId == 0) {
        if (!sameGuid(key_.party, current.lobbyGuid)) {
            ReleaseSRWLockExclusive(&lock_);
            return false;
        }
        key_.xuid = current.xuid;
        key_.identityRevision = current.identityRevision;
        key_.leaseId = current.leaseId;
        key_.nonce = current.nonce;
        key_.revision = current.revision;
        ReleaseSRWLockExclusive(&lock_);
        return true;
    }
    const bool ok = SameStableGrantIdentity(key_, current) &&
        current.leaseId >= key_.leaseId;
    ReleaseSRWLockExclusive(&lock_);
    return ok;
}

uint32_t Subscription::User() const noexcept {
    return request_.user;
}

const void* Subscription::Queue() const noexcept {
    return request_.queue;
}

void* Subscription::Task() const noexcept {
    return taskCreated_ ? request_.taskOutput : nullptr;
}

} // namespace asar::coop_local
