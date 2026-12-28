#pragma once
#include "CoopLocalSubscription.h"
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <list>
#include <memory>

namespace asar::coop_local {

inline constexpr char kLobbyTransportHost[] =
    "lobby.svc.halowaypoint.com";
inline constexpr char kLobbyPluralTransportHost[] =
    "lobbies.svc.halowaypoint.com";
inline constexpr char kLobbyTransportScheme[] = "https";
inline constexpr char kLobbyTransportWebSocketScheme[] = "wss";
inline constexpr uint64_t kDeliveryRetryCooldownMilliseconds = 500;

// The Hook resolves these values from the native ServiceLink Uri while the
// original Listen call is active. nativeUri is retained only as an identity
// handle through Subscription::TryAcquire; no Uri field is retained.
struct TransportListenRequest {
    uint32_t method{};
    uint32_t user{};
    const char* path{};
    const char* host{};
    const char* fullUri{};
    const void* nativeUri{};
    const void* messageHolder{};
    const void* closeHolder{};
    const void* queue{};
    void* taskOutput{};
};

enum class TransportListenResult {
    // The caller must invoke the original Dispatcher Listen and return its
    // result unchanged.
    ForwardOriginal,
    // A checked local task pair was committed to taskOutput. The Hook returns
    // taskOutput from the Listen slot. This is task creation, not Connected.
    LocalTaskCreated,
};

struct TransportStatus {
    uint64_t localListen{};
    uint64_t stop{};
    uint64_t deliveryAttempt{};
    uint64_t active{};
    uint64_t stopped{};
};

// Ready only answers whether this transport is configured and structurally
// able to consider a local Listen. It does not inspect a grant, create a task,
// or imply a native subscription, native message parse, snapshot consumption,
// or lobby Connected state.
class LobbyTransport final {
public:
    LobbyTransport(const NativeApi& api,
                   const MessageFactory& factory) noexcept;
    ~LobbyTransport() noexcept;
    LobbyTransport(const LobbyTransport&) = delete;
    LobbyTransport& operator=(const LobbyTransport&) = delete;

    bool Ready() const noexcept;

    // A successful result means that one subscription now owns checked copies
    // of both native holders and has published no more than one success task
    // for the exact {fullUri, method, user} key. A duplicate, validation
    // failure, absent factory, or exhausted owner allocation forwards the
    // original call.
    TransportListenResult TryListen(
        const TransportListenRequest& request,
        const char** failureReason = nullptr) noexcept;

    // Hook-facing overload. path and host are copied for registry matching;
    // all native pointers and taskOutput remain borrowed from nativeRequest
    // only for the duration of this call.
    TransportListenResult TryListen(
        const char* path, const char* host,
        const ListenRequest& nativeRequest,
        const char** failureReason = nullptr) noexcept;

    // Called by the Dispatcher Stop slot. The key match is byte-exact on the
    // complete URI and exact on method and user. On a match, the entry is first
    // retired under the registry lock; holder finalization runs after unlock.
    // Returns true only when this call matched and retired an active entry.
    bool Stop(uint32_t method, uint32_t user, const char* fullUri) noexcept;

    // Hook-facing exact path/host key. Returns true only when this call matched
    // a local subscription and its Stop completed. The Hook keeps the original
    // Dispatcher Stop bool separate from this handled result.
    bool TryStop(uint32_t method, uint32_t user, const char* path,
                 const char* host) noexcept;

    // Update and Reset are called by the Forge update-thread Hook. Update
    // performs at most one holder invocation attempt per subscription during a
    // 500 ms same-revision cooldown. A true/false return from the injected
    // invoke callback is not treated as proof that Forge parsed the message.
    // The return counts ordered holder invocation attempts started.
    uint32_t Update() noexcept;

    // Stops and retires every active subscription. Use only on the update
    // thread. Strong references stay in the retired list until Update/Reset can
    // prove no delivery owned by this registry is still active.
    void Reset() noexcept;

    // Counters are sampled under the registry lock. deliveryAttempt counts
    // Deliver calls, while a holder's own build/invoke/release evidence must
    // remain in CoopLocalPushMessage diagnostics.
    TransportStatus Snapshot() const noexcept;

private:
    struct Entry;
    using EntryPtr = std::shared_ptr<Entry>;

    static bool Matches(const Entry& entry, uint32_t method, uint32_t user,
                        const char* fullUri) noexcept;
    static bool MatchesRoute(const Entry& entry, uint32_t method,
                             uint32_t user, const char* path,
                             const char* host) noexcept;
    void StopRetired() noexcept;
    void ReclaimRetired() noexcept;

    NativeApi api_{};
    MessageFactory factory_{};
    mutable SRWLOCK lock_ = SRWLOCK_INIT;
    std::list<EntryPtr> active_;
    std::list<EntryPtr> retired_;
    uint64_t localListenCount_{};
    uint64_t stopCount_{};
    uint64_t deliveryAttemptCount_{};
    uint64_t stoppedCount_{};
};

} // namespace asar::coop_local
