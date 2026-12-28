#include "NativeTests.h"

#include "CoopLocalLobbyTransport.h"
#include "CoopLobbyRoute.h"
#include "CoopLocalGameTransport.h"

using namespace asar::coop_local;

namespace {
using namespace asar::coop_game;

struct GameFixture {
    uint64_t now{1};
    unsigned closed{}, destroyed{}, dispatched{};
    bool updateThread{};
    bool hasGrant{};
    bool allowDispatch{true};
    CoopGameSessionGrantOwned grant{};

    static GameFixture& from(void* context) noexcept { return *static_cast<GameFixture*>(context); }
    GameTransportApi api() noexcept {
        GameTransportApi result{};
        result.context = this;
        result.monotonicMilliseconds = [](void* context) noexcept { return from(context).now; };
        result.isCurrentUpdateThread = [](void* context) noexcept { return from(context).updateThread; };
        result.copyActiveGrant = [](void* context, uint64_t, CoopGameSessionGrantOwned& out) noexcept {
            auto& entry = from(context);
            if (!entry.hasGrant) return false;
            out = entry.grant;
            return true;
        };
        result.copyGrant = [](void* context, uint64_t xuid, uint64_t identity, uint64_t lease,
            uint64_t, CoopGameSessionGrantOwned& out) noexcept {
            auto& entry = from(context);
            if (!entry.hasGrant || entry.grant.xuid != xuid ||
                entry.grant.identityRevision != identity || entry.grant.leaseId != lease)
                return false;
            out = entry.grant;
            return true;
        };
        result.validateQueue = [](void* context, const void* queue) noexcept { return context == queue; };
        result.createSuccessTask = [](void* context, void* output, uint32_t) noexcept -> void* {
            *static_cast<TransportMessage*>(output) = {context, context};
            return output;
        };
        result.releaseTask = [](void*, void* output) noexcept { *static_cast<TransportMessage*>(output) = {}; };
        result.buildMessage = [](void* context, const void*, size_t, TransportMessage& out) noexcept {
            out = {context, context};
            return true;
        };
        result.releaseMessage = [](void*, TransportMessage& out) noexcept { out = {}; };
        result.acquireLease = [](void* context, const void*, const void*, const GUID&, const void*,
            uint32_t&) noexcept { return context; };
        result.dispatchLease = [](void* context, void*, const void*) noexcept {
            auto& entry = from(context);
            if (!entry.allowDispatch) return false;
            ++entry.dispatched;
            return true;
        };
        result.cancelLease = [](void*, void*) noexcept {};
        result.finishLease = [](void* context, void*, bool notify) noexcept {
            auto& entry = from(context);
            if (!entry.updateThread) return false;
            if (notify) ++entry.closed;
            return true;
        };
        result.destroyLease = [](void* context, void*) noexcept { ++from(context).destroyed; };
        return result;
    }
};

void checkPendingGameSubscription() {
    constexpr char path[] = "/h5pc/gamesession/00000001-0000-0000-0000-000000000000";
    GUID game{};
    check(asar::lobby_route::TryParseGameConnectionRoute(path, kLobbyTransportHost, kListenMethod, &game),
        "GameSession listen fixture");
    GameFixture fixture;
    GameTransport transport(fixture.api());
    TransportMessage output{};
    const ListenRequest request{kListenMethod, 0, path, &fixture, &fixture, &fixture, &fixture, &output};
    check(transport.TryListen(path, kLobbyTransportHost, game, request, true) == TransportListenResult::LocalTaskCreated,
        "GameSession Listen publishes a local task before its grant");
    fixture.now = 20001;
    check(transport.Update() == 0 && transport.Snapshot().activeSubscriptions == 1,
        "A ServiceLink thread cannot finalize an expired pending subscription");
    fixture.updateThread = true;
    fixture.now = 20000;
    check(transport.Update() == 0 && transport.Snapshot().activeSubscriptions == 1 && fixture.closed == 0,
        "Pending subscription remains available before the 20-second boundary");
    ++fixture.now;
    check(transport.Update() == 0 && transport.Snapshot().activeSubscriptions == 0 &&
        fixture.closed == 1 && fixture.destroyed == 1, "Expired pending lease closes and releases on the update thread");

    // Failed rev N+1 delivery must clear deliveredCurrent so subsequent ticks retry after cooldown.
    fixture = {};
    fixture.updateThread = true;
    fixture.hasGrant = true;
    fixture.grant.xuid = 7;
    fixture.grant.identityRevision = 1;
    fixture.grant.leaseId = 1;
    fixture.grant.revision = 1;
    fixture.grant.gameId = game;
    fixture.grant.monotonicDeadline = 100000;
    fixture.grant.snapshotBytes = 4;
    output = {};
    check(transport.TryListen(path, kLobbyTransportHost, game, request, true) == TransportListenResult::LocalTaskCreated,
        "GameSession Listen attaches for revision retry test");
    check(transport.Update() == 1 && fixture.dispatched == 1, "Initial rev 1 delivers once");
    fixture.grant.revision = 2;
    fixture.allowDispatch = false;
    fixture.now += 500;
    check(transport.Update() == 1 && fixture.dispatched == 1, "Rev 2 initial attempt fails");
    fixture.allowDispatch = true;
    fixture.now += asar::coop_local::kDeliveryRetryCooldownMilliseconds + 1;
    check(transport.Update() == 1 && fixture.dispatched == 2,
        "Rev 2 retries and delivers after cooldown instead of staying suppressed");
    transport.Reset();
}

struct LobbyFixture {
    CoopLobbyGrantOwned grant{};
    uint64_t now{1000};
    unsigned delivered{}, closed{}, destroyed{};
    int32_t lastDeliveredNonce{};

    static LobbyFixture& from(void* context) noexcept { return *static_cast<LobbyFixture*>(context); }
    NativeApi api() noexcept {
        NativeApi result{};
        result.context = this;
        result.monotonicMilliseconds = [](void* context) noexcept { return from(context).now; };
        result.copyActiveGrant = [](void* context, uint64_t, CoopLobbyGrantOwned& copy) noexcept {
            copy = from(context).grant;
            return true;
        };
        result.copyGrant = [](void* context, uint64_t xuid, uint64_t identity,
            uint64_t lease, uint64_t, CoopLobbyGrantOwned& copy) noexcept {
            copy = from(context).grant;
            return xuid == copy.xuid && identity == copy.identityRevision && lease == copy.leaseId;
        };
        result.createSuccessTask = [](void* context, void* output, uint32_t) noexcept -> void* {
            *static_cast<TransportMessage*>(output) = {context, context};
            return output;
        };
        result.releaseTask = [](void*, void* output) noexcept { *static_cast<TransportMessage*>(output) = {}; };
        result.copyMessageHolder = result.copyCloseHolder = [](void*, const void*, void*) noexcept { return true; };
        result.deleteMessageHolder = result.deleteCloseHolder = [](void* context, void*) noexcept { ++from(context).destroyed; };
        result.invokeMessageHolder = [](void* context, void*, const TransportMessage& message) noexcept {
            auto& fixture = from(context);
            ++fixture.delivered;
            fixture.lastDeliveredNonce = *static_cast<int32_t*>(message.object);
            return true;
        };
        result.invokeCloseHolder = [](void* context, void*) noexcept { ++from(context).closed; };
        result.validateQueue = [](void* context, const void* queue) noexcept { return context == queue; };
        return result;
    }

    MessageFactory factory() noexcept {
        return {this, [](void* context, const CoopLobbyGrantOwned& current, TransportMessage& message) noexcept {
            auto& fixture = from(context);
            if (current.nonce != fixture.grant.nonce) return false;
            message = {&fixture.grant.nonce, context};
            return true;
        }, [](void*, TransportMessage& message) noexcept { message = {}; }};
    }
};
}

void TestLobbyTransport() {
    constexpr char path[] = "/lobby/00000001-0000-0000-0000-000000000000";
    constexpr char uri[] = "https://lobby.svc.halowaypoint.com/lobby/00000001-0000-0000-0000-000000000000";
    LobbyFixture fixture;
    const char* suffix{};
    check(asar::lobby_route::TryParsePartyRoute(path, fixture.grant.lobbyGuid, suffix), "Native Party route fixture");
    fixture.grant.xuid = 1;
    fixture.grant.identityRevision = 2;
    fixture.grant.leaseId = 3;
    fixture.grant.monotonicDeadline = 100000;
    fixture.grant.nonce = 10;
    fixture.grant.revision = 1;
    fixture.grant.snapshotBytes = 1;
    LobbyTransport transport(fixture.api(), fixture.factory());
    TransportMessage output{};
    const TransportListenRequest request{kListenMethod, 0, path, kLobbyTransportHost, uri,
        &fixture, &fixture, &fixture, &fixture, &output};
    check(transport.TryListen(request) == TransportListenResult::LocalTaskCreated && output.controlBlock,
        "First local Listen publishes one task");
    check(transport.Update() == 1 && fixture.delivered == 1 && fixture.lastDeliveredNonce == 10,
        "First grant is delivered through the holder");
    ++fixture.grant.leaseId;
    ++fixture.grant.revision;
    fixture.grant.nonce = 11;
    ++fixture.now;
    check(transport.Update() == 1 && fixture.delivered == 2 && fixture.lastDeliveredNonce == 11 &&
        fixture.closed == 0 && transport.Snapshot().active == 1, "Nonce rotation delivers to the existing holder");
    check(transport.TryStop(kListenMethod, 0, path, kLobbyTransportHost), "Retire the first subscription");
    output = {};
    check(transport.TryListen(request) == TransportListenResult::LocalTaskCreated &&
        transport.Snapshot().active == 1, "Same Party may reenter before retired-list reclamation");
    transport.Reset();
    check(fixture.destroyed == 4, "Two subscriptions release both native holder copies");
    checkPendingGameSubscription();

    // E-01 / E-G01 / E-G04: Unified Send / Listen / Stop routing table verification.
    {
        using namespace asar::lobby_route;
        // LocalStandby: non-local GameSession Listen/Stop MUST pass through; active/historical local stays local.
        check(DecideGameSessionListen(false, LobbyGrantScopeKind::LocalStandby) == GameSessionDisposition::PassThrough &&
            DecideGameSessionStop(false, false, LobbyGrantScopeKind::LocalStandby) == GameSessionDisposition::PassThrough &&
            DecideGameSessionListen(true, LobbyGrantScopeKind::LocalStandby) == GameSessionDisposition::LocalOwned &&
            DecideGameSessionStop(false, true, LobbyGrantScopeKind::LocalStandby) == GameSessionDisposition::LocalOwned,
            "E-01/E-G04: LocalStandby passes non-local /gameSession/* through while keeping owned/historical local");
        // RoomBound: zero-leak grace intercepts /gameSession/* Listen/Stop even before GameSessionGrant upload.
        check(DecideGameSessionListen(false, LobbyGrantScopeKind::RoomBound) == GameSessionDisposition::LocalRoomGrace &&
            DecideGameSessionStop(false, false, LobbyGrantScopeKind::RoomBound) == GameSessionDisposition::LocalRoomGrace &&
            DecideGameSessionStop(false, true, LobbyGrantScopeKind::None) == GameSessionDisposition::LocalOwned,
            "E-01: RoomBound retains zero-leak /gameSession/* protection and historical Stop stays local after revoke");
        // JoinHandle: issued handle wraps in both scopes; unknown handle passes through in LocalStandby/None, local-503 in RoomBound.
        check(DecideJoinHandleSend(true, LobbyGrantScopeKind::LocalStandby) == LobbySendDisposition::WrapActiveGrant &&
            DecideJoinHandleSend(true, LobbyGrantScopeKind::RoomBound) == LobbySendDisposition::WrapActiveGrant &&
            DecideJoinHandleSend(false, LobbyGrantScopeKind::LocalStandby) == LobbySendDisposition::PassThrough &&
            DecideJoinHandleSend(false, LobbyGrantScopeKind::None) == LobbySendDisposition::PassThrough &&
            DecideJoinHandleSend(false, LobbyGrantScopeKind::RoomBound) == LobbySendDisposition::WrapRejectLocal503,
            "E-01/E-G04: JoinHandle routing passes foreign handles through outside RoomBound");
        const GUID localParty{0x123};
        const GUID foreignParty{0x456};
        LocalPartyOrigin origin{};
        check(!origin.Matches(foreignParty, foreignParty), "LF-01 does not adopt a Party present before attach");
        origin.Created();
        check(!origin.Matches({}, localParty) && !origin.Matches(localParty, foreignParty),
            "LF-01 requires the exact non-empty Wrapper Party GUID");
        const auto provenLocal = origin.Matches(localParty, localParty);
        for (const auto scope : {LobbyGrantScopeKind::None, LobbyGrantScopeKind::LocalStandby, LobbyGrantScopeKind::RoomBound}) {
            check(DecidePartySend(false, false, provenLocal, false, 2, scope) == LobbySendDisposition::WrapPendingTarget &&
                DecidePartyListen(false, false, provenLocal, 2) == LobbyListenDisposition::LocalPending,
                "LF-01 keeps locally created Party Listen and PUT on the pending local path in every scope");
        }
        origin.Set(foreignParty, true);
        check(origin.Matches(localParty, localParty), "An authorized switch preserves the local creation marker");
        origin.Set(foreignParty, false);
        const auto provenForeign = origin.Matches(foreignParty, foreignParty);
        check(!provenForeign && !origin.MayOwnStandby(foreignParty) &&
            InlineIsEqualGUID(origin.lastForeignSetParty, foreignParty),
            "A foreign SetPartyGuid retires the local creation marker and rules out standby ownership");
        for (const auto scope : {LobbyGrantScopeKind::None, LobbyGrantScopeKind::LocalStandby}) {
            check(DecidePartySend(false, false, provenForeign, false, 2, scope) == LobbySendDisposition::PassThrough &&
                DecidePartyListen(false, false, provenForeign, 2) == LobbyListenDisposition::PassThrough,
                "LF-01 leaves the foreign Party on ServiceLink outside RoomBound");
        }
        check(DecidePartySend(true, false, false, false, 2, LobbyGrantScopeKind::LocalStandby) == LobbySendDisposition::WrapActiveGrant &&
            DecidePartySend(false, true, false, false, 2, LobbyGrantScopeKind::LocalStandby) == LobbySendDisposition::WrapPendingTarget &&
            DecidePartySend(false, false, false, true, 1, LobbyGrantScopeKind::None) == LobbySendDisposition::PassThrough &&
            DecidePartySend(false, false, false, true, 1, LobbyGrantScopeKind::RoomBound) == LobbySendDisposition::WrapRejectLocal503 &&
            DecidePartyListen(true, false, false, 2) == LobbyListenDisposition::LocalActiveGrant &&
            DecidePartyListen(true, false, false, 1) == LobbyListenDisposition::PassThrough &&
            DecidePartyListen(false, true, false, 2) == LobbyListenDisposition::LocalPending,
            "Existing active, authorized pending and hopper route contracts hold");
    }
}
