#include "NativeTests.h"

#include "CoopBridgeQueue.h"
#include "CoopCoreLobbyLan.h"
#include "CoopGameSessionGrant.h"
#include "CoopJoinHandleGrant.h"
#include "CoopLobbyGrant.h"
#include <chrono>
#include <cstring>

namespace {
template<class Command>
DWORD request(DWORD (*dispatch)(ProbeFrame&) noexcept, const Command& command, bool upload = false) {
    ProbeFrame frame{};
    frame.requested = sizeof(command) + (upload ? 1u : 0u);
    memcpy(frame.bytes, &command, sizeof(command));
    return dispatch(frame);
}

void testBridgeQueue() {
    CoopBridgeQueue queue;
    CoopBridgeCommand acquire{};
    acquire.action = 2;
    acquire.instanceGeneration = 4;
    acquire.generation = 8;
    acquire.activationNonce = 12;
    check(queue.submit(acquire) == ERROR_SUCCESS, "Acquire is admitted");
    auto cancel = acquire;
    cancel.action = 4;
    check(queue.submit(cancel) == ERROR_SUCCESS &&
        queue.submit(acquire) == ERROR_REVISION_MISMATCH, "Cancel only a queued acquisition and retain the high-water mark");
    CoopBridgeCommand taken{};
    check(!queue.take(taken), "Cancelled work is never applied");
    ++acquire.generation;
    check(queue.submit(acquire) == ERROR_SUCCESS && queue.take(taken), "Update thread claims acquisition");
    ++cancel.generation;
    check(queue.submit(cancel) == ERROR_NOT_FOUND, "Action 4 cannot cancel a claimed command");
    CoopBridgeObservation observation{};
    check(queue.observe(0, observation) == ERROR_SUCCESS && observation.eventCount == 0,
        "Admission and claim publish no completion event");
    CoopBridgeEvent event{};
    event.enabled = 1;
    queue.complete(taken, event);
    check(queue.observe(0, observation) == ERROR_SUCCESS && observation.eventCount == 1 &&
        observation.events[0].action == 2 && observation.events[0].enabled == 1 &&
        observation.events[0].generation == acquire.generation, "Applied acquisition publishes its correlated event");
    auto release = acquire;
    release.action = 3;
    check(queue.submit(release) == ERROR_SUCCESS && queue.take(taken), "Release is admitted and claimed");
    struct Lobby { uint8_t lan{1}; bool allowClear{}; unsigned clearCalls{}; } lobby;
    const auto isLan = +[](void* state) { return static_cast<Lobby*>(state)->lan; };
    const auto setLan = +[](void* state, uint8_t value) {
        auto& native = *static_cast<Lobby*>(state);
        ++native.clearCalls;
        if (native.allowClear) native.lan = value;
    };
    const auto finishRelease = [&](void* active) {
        CoopBridgeEvent completed{};
        completed.error = ClearCoreLobbyLan(active, isLan, setLan);
        queue.complete(taken, completed);
    };
    finishRelease(nullptr);
    check(queue.observe(1, observation) == ERROR_SUCCESS && observation.eventCount == 0,
        "Missing CoreLobby keeps release pending without announcing completion");
    ++acquire.generation;
    check(queue.submit(acquire) == ERROR_SUCCESS && queue.take(taken) &&
        taken.action == 3 && taken.generation == release.generation, "New acquisition cannot overtake release");
    finishRelease(&lobby);
    check(queue.observe(1, observation) == ERROR_SUCCESS && observation.eventCount == 0 &&
        queue.take(taken) && taken.action == 3, "LAN still armed keeps release pending");
    lobby.allowClear = true;
    finishRelease(&lobby);
    check(queue.observe(1, observation) == ERROR_SUCCESS && observation.eventCount == 1 &&
        observation.events[0].action == 3 && observation.events[0].error == ERROR_SUCCESS &&
        observation.events[0].activationNonce == release.activationNonce && !lobby.lan &&
        queue.take(taken) && taken.action == 2, "Observed disarm completes release and unblocks acquisition");

    lobby.lan = 1;
    const auto clear = [&] { return ClearCoreLobbyLan(&lobby, isLan, setLan); };
    const auto before = lobby.clearCalls;
    check(PrepareCoreLobbyLanJoin(true, [] { return true; }, clear) == ERROR_ALREADY_EXISTS &&
        lobby.clearCalls == before && lobby.lan, "An active game grant retains LAN ownership");
    check(PrepareCoreLobbyLanJoin(true, [] { return false; }, clear) == ERROR_SUCCESS &&
        lobby.clearCalls == before + 1 && !lobby.lan, "A new LAN join clears unowned residual LAN state");

    // Partial failure rollback in ExecuteCoopEndpointAcquire must restore root, disarm LAN,
    // clear owned/owner/active, and allow the next generation to acquire without ERROR_BUSY.
    {
        struct FakeRoot {
            std::string address{"10.0.0.1"};
            std::string host{"10.0.0.1"};
            bool enabled{false};
        } root;
        CoopBridgeEndpointOwner currentOwner{};
        bool isOwned = false;
        LONG activeOwned = 0;
        unsigned disarmCalls = 0;

        const auto runAcquire = [&](const CoopBridgeEndpointOwner& claim, const char* target,
            DWORD lanResult, bool rootValidAfterApply) {
            const auto prevAddress = root.address;
            const auto prevHost = root.host;
            const auto prevEnabled = root.enabled;
            return ExecuteCoopEndpointAcquire(
                currentOwner,
                isOwned,
                claim,
                [&]() noexcept {
                    root.address = target;
                    root.host = target;
                    root.enabled = true;
                },
                [&]() noexcept { return lanResult; },
                [&]() noexcept { return rootValidAfterApply; },
                [&]() noexcept {
                    root.address = prevAddress;
                    root.host = prevHost;
                    root.enabled = prevEnabled;
                },
                [&]() noexcept { ++disarmCalls; return ERROR_SUCCESS; },
                [&](bool active) noexcept { InterlockedExchange(&activeOwned, active ? 1 : 0); });
        };

        const CoopBridgeEndpointOwner gen1{1, 1, 100, CoopBridgeEndpointSource};
        check(runAcquire(gen1, "127.0.0.1", ERROR_NOT_READY, true) == ERROR_NOT_READY &&
            !isOwned && currentOwner.generation == 0 && activeOwned == 0 && disarmCalls == 1 &&
            root.address == "10.0.0.1" && root.host == "10.0.0.1" && !root.enabled,
            "Failed armCoreLobbyLan rolls back root, disarms LAN, and clears ownership");

        const CoopBridgeEndpointOwner gen2{1, 2, 101, CoopBridgeEndpointSource};
        check(runAcquire(gen2, "127.0.0.1", ERROR_SUCCESS, false) == ERROR_INVALID_DATA &&
            !isOwned && currentOwner.generation == 0 && activeOwned == 0 && disarmCalls == 2 &&
            root.address == "10.0.0.1" && root.host == "10.0.0.1" && !root.enabled,
            "Invalid root post-check rolls back root, disarms LAN, and clears ownership");

        const CoopBridgeEndpointOwner gen3{1, 3, 102, CoopBridgeEndpointSource};
        check(runAcquire(gen3, "127.0.0.1", ERROR_SUCCESS, true) == ERROR_SUCCESS &&
            isOwned && currentOwner.generation == 3 && activeOwned == 1 &&
            root.address == "127.0.0.1" && root.host == "127.0.0.1" && root.enabled,
            "Next generation acquires cleanly after rolled-back failures");
    }
}
}

void TestCoopGrants() {
    testBridgeQueue();
    constexpr uint64_t xuid = 1001, identityRevision = 24;
    const auto expiry = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::system_clock::now().time_since_epoch()).count() + 30000;
    CoopLobbyGrantCommand lobby{};
    lobby.size = sizeof(lobby) + 1;
    lobby.version = CoopLobbyGrantVersion;
    lobby.action = CoopLobbyGrantAction;
    lobby.bodySize = CoopLobbyGrantHeaderSize + 1;
    lobby.xuid = xuid;
    lobby.identityRevision = identityRevision;
    lobby.leaseId = 1;
    lobby.lobbyGuid.Data1 = 0x1234;
    lobby.snapshotBytes = 1;
    lobby.expiresUnixMilliseconds = expiry;
    check(request(&CoopLobbyGrantRequest, lobby, true) == ERROR_NOT_READY, "Lobby grant requires current native identity");
    ServiceCoopLobbyGrant(xuid, identityRevision, true);
    lobby.revision = 5;
    auto sendLobby = [&](const CoopLobbyGrantCommand& cmd, unsigned char bodyByte) {
        ProbeFrame frame{};
        frame.requested = sizeof(cmd) + 1u;
        memcpy(frame.bytes, &cmd, sizeof(cmd));
        frame.bytes[sizeof(cmd)] = bodyByte;
        return CoopLobbyGrantRequest(frame);
    };
    auto revokeLobby = [&](uint64_t leaseId) {
        CoopLobbyGrantCommand revoke{};
        revoke.size = sizeof(revoke);
        revoke.version = CoopLobbyGrantVersion;
        revoke.action = CoopLobbyGrantAction;
        revoke.bodySize = CoopLobbyGrantHeaderSize;
        revoke.flags = CoopLobbyGrantRevokeFlag;
        revoke.xuid = xuid;
        revoke.identityRevision = identityRevision;
        revoke.leaseId = leaseId;
        return request(&CoopLobbyGrantRequest, revoke);
    };
    check(sendLobby(lobby, 0xAA) == ERROR_SUCCESS &&
        sendLobby(lobby, 0xAA) == ERROR_REVISION_MISMATCH, "Action 27 rejects equal-lease replay");

    // E-01 (FT-CL-06): same-scope lower logical revision MUST be rejected even with a higher leaseId!
    lobby.leaseId = 2;
    lobby.revision = 4;
    check(sendLobby(lobby, 0xBB) == ERROR_REVISION_MISMATCH,
        "E-01: Action 27 rejects lower logical revision even with higher leaseId");
    // Equal revision with different body MUST be rejected!
    lobby.leaseId = 3;
    lobby.revision = 5;
    check(sendLobby(lobby, 0xBB) == ERROR_REVISION_MISMATCH,
        "E-01: Action 27 rejects equal logical revision when snapshot bytes differ");
    // Equal revision with byte-identical snapshot succeeds (idempotent lease renewal).
    lobby.leaseId = 4;
    lobby.revision = 5;
    check(sendLobby(lobby, 0xAA) == ERROR_SUCCESS && HasActiveRoomCoopLobbyGrant(GetTickCount64()),
        "E-01: Action 27 allows byte-identical idempotent renewal and marks RoomBound active");
    RetireLocalStandbyCoopLobbyGrant();
    check(HasActiveRoomCoopLobbyGrant(GetTickCount64()),
        "R02-L1: provider departure retires no RoomBound grant");

    // E-01: Unknown flag values (0x101, 0x102, 0x200, 3) MUST be rejected with ERROR_INVALID_PARAMETER.
    for (uint32_t badFlag : {3u, 0x101u, 0x102u, 0x200u}) {
        auto bad = lobby;
        bad.leaseId = 5;
        bad.revision = 6;
        bad.flags = badFlag;
        check(sendLobby(bad, 0xCC) == ERROR_INVALID_PARAMETER,
            "E-01: Action 27 strictly rejects unknown flags");
    }

    // E-01: Explicit LocalStandby (0x100) occupies the SAME single active slot, sets scope=LocalStandby,
    // and HasActiveRoomCoopLobbyGrant returns false while HasActiveCoopLobbyGrant returns true.
    auto standby = lobby;
    standby.flags = CoopLobbyGrantLocalStandbyFlag;
    standby.leaseId = 5;
    standby.revision = 2;
    standby.lobbyGuid.Data1 = 0x2222;
    check(sendLobby(standby, 0x11) == ERROR_SUCCESS &&
        HasActiveCoopLobbyGrant(GetTickCount64()) &&
        !HasActiveRoomCoopLobbyGrant(GetTickCount64()),
        "E-01: LocalStandby (0x100) activates single slot without setting RoomBound");
    CoopLobbyGrantOwned ownedStandby{};
    check(CopyActiveCoopLobbyGrant(GetTickCount64(), ownedStandby) &&
        ownedStandby.scope == CoopLobbyGrantScope::LocalStandby &&
        ownedStandby.lobbyGuid.Data1 == 0x2222,
        "E-01: CopyActiveCoopLobbyGrant reports LocalStandby scope atomically");
    standby.leaseId = 6;
    standby.revision = 1;
    check(revokeLobby(5) == ERROR_SUCCESS && sendLobby(standby, 0x22) == ERROR_SUCCESS,
        "LocalStandby accepts revision 1 after revoking revision 2 of the same party");
    standby.leaseId = 7;
    standby.revision = 2;
    check(sendLobby(standby, 0x33) == ERROR_SUCCESS, "LocalStandby advances to revision 2");
    RetireLocalStandbyCoopLobbyGrant();
    standby.leaseId = 8;
    standby.revision = 1;
    check(!HasActiveCoopLobbyGrant(GetTickCount64()) && sendLobby(standby, 0x44) == ERROR_SUCCESS,
        "LocalStandby accepts revision 1 after retiring revision 2 of the same party");
    standby.leaseId = 9;
    check(sendLobby(standby, 0x55) == ERROR_SUCCESS,
        "LocalStandby uses lease ordering for changed bytes at the same revision");

    lobby.flags = CoopLobbyGrantUploadFlag;
    lobby.leaseId = 10;
    lobby.revision = UINT32_MAX;
    check(sendLobby(lobby, 0xDD) == ERROR_SUCCESS, "RoomBound accepts revision UINT32_MAX");
    lobby.leaseId = 11;
    check(sendLobby(lobby, 0xEE) == ERROR_REVISION_MISMATCH, "Active RoomBound rejects changed bytes at UINT32_MAX");
    lobby.revision = 1;
    check(revokeLobby(10) == ERROR_SUCCESS && sendLobby(lobby, 0xEE) == ERROR_SUCCESS &&
        HasActiveRoomCoopLobbyGrant(GetTickCount64()), "RoomBound accepts revision 1 after explicit revocation");

    CoopJoinHandleGrantCommand handle{};
    handle.size = sizeof(handle);
    handle.version = CoopJoinHandleGrantVersion;
    handle.action = CoopJoinHandleGrantAction;
    handle.xuid = xuid;
    handle.identityRevision = identityRevision;
    handle.leaseId = lobby.leaseId;
    handle.lobbyGuid = lobby.lobbyGuid;
    handle.targetLobbyGuid.Data1 = 0x5678;
    handle.handle[0] = 0x12;
    handle.expiresUnixMilliseconds = expiry;
    check(request(&CoopJoinHandleGrantRequest, handle) == ERROR_SUCCESS, "Action 35 v2 issues a bounded handle");
    CoopJoinHandleGrantOwned consumed{};
    const auto now = GetTickCount64();
    check(ConsumeCoopJoinHandleGrant(handle.handle, xuid, identityRevision, handle.lobbyGuid, now, consumed) &&
        consumed.targetLobbyGuid.Data1 == handle.targetLobbyGuid.Data1 &&
        !ConsumeCoopJoinHandleGrant(handle.handle, xuid, identityRevision, handle.lobbyGuid, now, consumed),
        "Join handle has one native consumer");

    CoopGameSessionGrantCommand game{};
    game.size = sizeof(game) + 1;
    game.version = CoopGameSessionGrantVersion;
    game.action = CoopGameSessionGrantAction;
    game.xuid = xuid;
    game.identityRevision = identityRevision;
    game.leaseId = 1;
    game.gameId.Data1 = 2;
    game.snapshotBytes = 1;
    game.expiresUnixMilliseconds = expiry;
    strcpy_s(game.scid, "offline-fixture");
    strcpy_s(game.templateName, "campaign");
    strcpy_s(game.sessionName, "attempt-1");
    ServiceCoopGameSessionGrant(xuid, identityRevision, true);
    check(request(&CoopGameSessionGrantRequest, game, true) == ERROR_SUCCESS &&
        request(&CoopGameSessionGrantRequest, game, true) == ERROR_REVISION_MISMATCH, "Action 34 rejects replay");
    ServiceCoopGameSessionGrant(0, identityRevision + 1, false);
    CoopGameSessionGrantOwned stale{};
    check(!CopyActiveCoopGameSessionGrant(GetTickCount64(), stale), "Identity change revokes the active grant");
}
