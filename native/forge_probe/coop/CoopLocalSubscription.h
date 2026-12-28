#pragma once
#include "CoopLobbyGrant.h"
#include <cstddef>
#include <cstdint>
#include <memory>

namespace asar::coop_local {

inline constexpr uint32_t kListenMethod = 2;
inline constexpr size_t kHolderBytes = 64;
inline constexpr uint32_t kListenSuccessResult = 0;

// A copied std::function holder. Native holders are 64-byte objects whose
// first qword is their vtable; the exact size is part of the Dispatcher ABI.
struct alignas(16) Holder {
    unsigned char bytes[kHolderBytes]{};
};
static_assert(sizeof(Holder) == kHolderBytes);

// This is a raw owner pair for the native TransportMessage shared_ptr. It is
// not a C++ std::shared_ptr because the message and its control block are
// allocated by Forge. The factory releases both through its own release ABI.
struct TransportMessage {
    void* object{};
    void* controlBlock{};
};

// Stable fields are xuid, identityRevision and party. leaseId and revision are
// refreshed only when the current grant is for that same identity and party.
struct GrantKey {
    uint64_t xuid{};
    uint64_t identityRevision{};
    uint64_t leaseId{};
    int32_t nonce{};
    uint32_t revision{};
    GUID party{};
};
static_assert(sizeof(GrantKey) == 48);

struct ListenRequest {
    uint32_t method{};
    uint32_t user{};
    const char* path{};       // owned only for the duration of TryAcquire
    const void* uri{};
    const void* messageHolder{};
    const void* closeHolder{};
    const void* queue{};
    void* taskOutput{};
};

enum class AcquireResult {
    Acquired,
    ForwardOriginal,
};

// The builder must use the supplied current grant to construct the complete
// LobbySessionParameters message. It transfers the returned owner pair to the
// subscription, which releases it after invoking the native message holder.
struct MessageFactory {
    void* context{};
    bool (*build)(void* context, const CoopLobbyGrantOwned& current,
                  TransportMessage& message) noexcept{};
    void (*release)(void* context, TransportMessage& message) noexcept{};
};

struct NativeApi {
    void* context{};
    uint64_t (*monotonicMilliseconds)(void* context) noexcept{};
    bool (*copyActiveGrant)(void* context, uint64_t now,
                            CoopLobbyGrantOwned& owned) noexcept{};
    bool (*copyGrant)(void* context, uint64_t xuid, uint64_t identityRevision,
                      uint64_t leaseId, uint64_t now,
                      CoopLobbyGrantOwned& owned) noexcept{};

    // The ServiceLink factory consumes Forge's scheduler/cancellation options
    // while producing a two-qword, shared_ptr-style caller-owned task.
    void* (*createSuccessTask)(void* context, void* output, uint32_t result) noexcept{};
    // Releases a partially written staging task in the exceptional case where
    // the factory returned without transferring a complete owner pair.
    void (*releaseTask)(void* context, void* staging) noexcept{};

    bool (*copyMessageHolder)(void* context, const void* source,
                              void* destination) noexcept{};
    bool (*copyCloseHolder)(void* context, const void* source,
                            void* destination) noexcept{};
    void (*deleteMessageHolder)(void* context, void* holder) noexcept{};
    void (*deleteCloseHolder)(void* context, void* holder) noexcept{};
    bool (*invokeMessageHolder)(void* context, void* holder,
                                const TransportMessage& message) noexcept{};
    void (*invokeCloseHolder)(void* context, void* holder) noexcept{};
    // The queue is a runtime-initialized Forge named-queue descriptor. This
    // gate verifies its stable address, vtable and name before interception.
    bool (*validateQueue)(void* context, const void* queue) noexcept{};
};

// Resolves and independently verifies the Forge main image and ServiceLink
// image. holder/task addresses are never mixed across those module bases. The
// caller-owned Uri is never retained; only its paths are copied.
bool MakeServiceLinkNativeApi(void* serviceLinkImageBase,
                              NativeApi& api) noexcept;

bool SameStableGrantIdentity(const GrantKey& key,
                             const CoopLobbyGrantOwned& current) noexcept;
bool SameGrantParty(const GrantKey& key,
                    const CoopLobbyGrantOwned& current) noexcept;

class Subscription final {
public:
    ~Subscription() noexcept;
    Subscription(const Subscription&) = delete;
    Subscription& operator=(const Subscription&) = delete;

// Copies both native holders before publishing the local Listen task. The
// caller's task output is treated as uninitialized and is written only after
// the factory result and a final exact-grant check both succeed. Any failure
// releases copied holders in reverse order and forwards the original call.
    static std::unique_ptr<Subscription> TryAcquire(
        const NativeApi& api, const ListenRequest& request,
        AcquireResult& result) noexcept;

    // Revalidates the current grant, builds the message from that exact copy,
    // then repeats the active/exact checks before invoking the copied holder.
    // The second check requires the same nonce, revision and snapshot so a
    // grant change during message construction cannot deliver stale data.
    bool Deliver(const MessageFactory& factory) noexcept;

    // Idempotent. New deliveries are blocked first; in-flight holder calls are
    // drained before close is invoked once (when notifyClose is true) and
    // holders are deleted in reverse. A Stop re-entered from this
    // subscription's delivery/finalizer thread returns immediately; the outer
    // delivery completes finalization.
    void Stop(bool notifyClose = true) noexcept;

    // Releases the task pair exactly once while it is still unreturned to the
    // ServiceLink slot. The registry calls this only when TryListen completed
    // concurrently with cancellation and must forward the original call.
    // It is never called after the Hook has returned the local task.
    void ReleaseUnreturnedTask() noexcept;

    GrantKey Key() const noexcept;
    bool IsPendingWithinGrace(uint64_t now,
                              uint64_t timeoutMilliseconds) const noexcept;
    bool TryBindPendingGrant(const CoopLobbyGrantOwned& current) noexcept;
    uint32_t User() const noexcept;
    const void* Queue() const noexcept;
    void* Task() const noexcept;

private:
    Subscription(const NativeApi& api, const ListenRequest& request) noexcept;
    bool Initialize() noexcept;
    bool BeginDelivery() noexcept;
    bool CanInvoke() noexcept;
    void EndDelivery() noexcept;
    void FinalizeStop() noexcept;
    void RefreshKey(const CoopLobbyGrantOwned& current) noexcept;

    NativeApi api_{};
    ListenRequest request_{};
    Holder messageHolder_{};
    Holder closeHolder_{};

    mutable SRWLOCK lock_ = SRWLOCK_INIT;
    CONDITION_VARIABLE drained_ = CONDITION_VARIABLE_INIT;
    GrantKey key_{};
    uint64_t pendingCreatedTick_{};
    char path_[512]{};
    enum class State : uint32_t { Running, Stopping, Stopped };
    State state_{State::Running};
    uint32_t inFlight_{};
    bool finalizationStarted_{};
    bool notifyClose_{true};
    bool messageCopied_{};
    bool closeCopied_{};
    bool taskCreated_{};
};

} // namespace asar::coop_local
