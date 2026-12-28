#pragma once
#include "CoopGameSessionGrant.h"
#include "CoopLocalLobbyTransport.h"
#include <windows.h>
#include <cstdint>
#include <list>
#include <memory>

namespace asar::coop_game {

enum : uint32_t {
    GameLeaseFailureNone = 0,
    GameLeaseFailureQueue = 1,
    GameLeaseFailureEpoch = 2,
    GameLeaseFailureValidation = 3,
};

struct GameTransportApi {
    void* context{};
    uint64_t (*monotonicMilliseconds)(void* context) noexcept{};
    bool (*isCurrentUpdateThread)(void* context) noexcept{};
    bool (*copyActiveGrant)(void* context, uint64_t now, CoopGameSessionGrantOwned& owned) noexcept{};
    bool (*copyGrant)(void* context, uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                      uint64_t now, CoopGameSessionGrantOwned& owned) noexcept{};
    bool (*validateQueue)(void* context, const void* queue) noexcept{};
    void* (*createSuccessTask)(void* context, void* output, uint32_t result) noexcept{};
    void (*releaseTask)(void* context, void* staging) noexcept{};
    bool (*buildMessage)(void* context, const void* data, size_t size,
                         asar::coop_local::TransportMessage& message) noexcept{};
    void (*releaseMessage)(void* context, asar::coop_local::TransportMessage& message) noexcept{};
    void* (*acquireLease)(void* context, const void* messageHolder, const void* closeHolder,
                          const GUID& gameId, const void* queue, uint32_t& failureKind) noexcept{};
    bool (*dispatchLease)(void* context, void* lease, const void* transportMessagePair) noexcept{};
    void (*cancelLease)(void* context, void* lease) noexcept{};
    bool (*finishLease)(void* context, void* lease, bool notifyClose) noexcept{};
    void (*destroyLease)(void* context, void* lease) noexcept{};
};

// Wires production HolderApi + HolderLease + CoopLocalPushMessage +
// ServiceLink queue/task primitives. isUpdateThread must return true only on
// the Forge update thread (ServiceCoopLobbyHooks).
bool MakeServiceLinkGameTransportApi(const asar::coop_local::NativeApi& serviceLinkApi,
                                     bool (*isUpdateThread)(void* context) noexcept,
                                     void* updateContext,
                                     GameTransportApi& outApi) noexcept;

// Local ServiceLink Listen/Stop/Update transport for /h5pc/gamesession/{id}
// (FP C4). Owns copied CoreGameSession weak holders via HolderLease and pushes
// Action 34 GameSessionState payloads on the Forge update thread.
class GameTransport final {
public:
    explicit GameTransport(const GameTransportApi& api) noexcept;
    ~GameTransport() noexcept;
    GameTransport(const GameTransport&) = delete;
    GameTransport& operator=(const GameTransport&) = delete;

    bool Ready() const noexcept;

    asar::coop_local::TransportListenResult TryListen(
        const char* path, const char* host, const GUID& gameSessionId,
        const asar::coop_local::ListenRequest& nativeRequest,
        bool awaitGrant, const char** failureReason = nullptr) noexcept;

    bool TryStop(uint32_t method, uint32_t user, const char* path,
                 const char* host) noexcept;

    uint32_t Update() noexcept;
    void Reset() noexcept;
    CoopGameSessionTransportStats Snapshot() const noexcept;

private:
    struct Entry;
    using EntryPtr = std::shared_ptr<Entry>;

    static bool MatchesRoute(const Entry& entry, uint32_t method, uint32_t user,
                             const char* path, const char* host) noexcept;
    void DrainStopping(bool notifyCloseDefault) noexcept;
    void PublishStats() const noexcept;

    GameTransportApi api_{};
    mutable SRWLOCK lock_ = SRWLOCK_INIT;
    std::list<EntryPtr> active_{};
    std::list<EntryPtr> stopping_{};
    uint64_t localListenCount_{};
    uint64_t stopCount_{};
    uint64_t deliveryAttemptCount_{};
    uint64_t stoppedCount_{};
    uint64_t deliveredCount_{};
    uint64_t validationFailures_{};
    uint64_t epochMismatches_{};
    uint64_t queueMismatches_{};
    uint64_t closeDispatchedCount_{};
};

} // namespace asar::coop_game
