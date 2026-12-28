using System.Globalization;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Host;

public sealed partial class RoomAuthorityActor
{
    public static readonly TimeSpan DefaultLeaderPostMatchTmsSyncTimeout = TimeSpan.FromMilliseconds(2500);

    private sealed record PostMatchLeaderTmsWaitTimedOut(ulong RoomGeneration, ulong MatchGeneration) : MailboxEvent;

    private sealed class PendingPostMatchLeaderTmsWait(
        MatchCleanupCompleted cleanup,
        ulong leaderXuid,
        Dictionary<int, string> pendingExpectedShaBySlot,
        bool hadPublishedGame)
    {
        internal MatchCleanupCompleted Cleanup { get; } = cleanup;
        internal ulong LeaderXuid { get; } = leaderXuid;
        internal Dictionary<int, string> PendingExpectedShaBySlot { get; } = pendingExpectedShaBySlot;
        internal bool HadPublishedGame { get; } = hadPublishedGame;
        internal CancellationTokenSource TimeoutCts { get; } = new();
    }

    private PendingPostMatchLeaderTmsWait? pendingPostMatchClearGame;

    private void HandleHandoffAck(PeerFrameEnvelope env, HandoffAckRequest req)
    {
        var current = room!;
        if (roomPhase is not (CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame) ||
            req.MatchGeneration != matchGeneration)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "HANDOFF_GENERATION_MISMATCH",
                "No matching handoff is pending.");
            return;
        }

        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null || !seat.InStartupRoster || !seat.ForgeProcessBound)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "HANDOFF_SEAT_NOT_IN_ROSTER",
                "Seat is not part of the frozen match roster.");
            return;
        }

        current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);

        if (roomPhase == CoopRoomPhase.PreparingMatch)
        {
            if (!req.Ok)
            {
                var errorCode = string.IsNullOrWhiteSpace(req.ErrorCode) ? "CLIENT_HANDOFF_REJECTED" : req.ErrorCode;
                ReportOperationFailure(errorCode, $"Seat {seat.Slot} rejected match handoff ({errorCode}).");
                Publish("RoomUpdated");
                BeginMatchCleanup(current, completed: false, playedLevel: null, reason: errorCode);
                return;
            }

            seat.HandoffAcked = true;
            TryCompleteTwoPhaseHandoff(current);
            return;
        }

        // Mid-match reconnect HandoffAck (4P-P0-2): update the reconnecting seat without aborting live teammates.
        if (req.Ok)
        {
            seat.HandoffAcked = true;
            seat.Lifecycle = CoopSeatLifecycle.InMatch;
            AdvanceAndBroadcast(current);
        }
        else
        {
            seat.HandoffAcked = false;
        }
    }

    private bool BeginPreparingMatch(ActiveRoomState current, StartCampaignTrigger trigger)
    {
        // Freeze the online party members before starting the asynchronous DS launch.
        var roster = current.Ledger.FreezeStartupRoster();
        if (roster.Count == 0)
        {
            return false;
        }

        var nextMatchGen = ++matchGeneration;
        roomPhase = CoopRoomPhase.PreparingMatch;
        current.ActiveTrigger = new ActiveMatchStart(trigger.StarterXuid, trigger.VariantDefinition, trigger.VariantOptions, trigger.PreludeLevel);
        current.ActiveTicket = null;
        current.Mission = new CurrentMission(1, Guid.Empty, trigger.TargetLevel, trigger.CampaignClientStateBytes, []);
        current.StartupRosterCount = roster.Count;
        current.Projector.BeginPreparingMatch();
        current.Projector.NextRoomRevision();

        var launchRequest = new MatchLaunchRequest(
            RoomId: current.Ledger.RoomId,
            RoomGeneration: current.Ledger.RoomGeneration,
            MatchGeneration: nextMatchGen,
            SharedPartyGuid: current.Ledger.SharedPartyGuid,
            DsSelection: current.ResolvedSelection,
            TargetLevel: trigger.TargetLevel,
            PreludeLevel: trigger.PreludeLevel,
            VariantDefinition: trigger.VariantDefinition,
            VariantOptions: trigger.VariantOptions,
            CampaignClientStateBytes: trigger.CampaignClientStateBytes,
            StarterXuid: trigger.StarterXuid,
            StartupRoster: roster,
            VerifiedResume: trigger.ActiveResume);

        var gen = roomGeneration;
        current.StartMatchPrep(token => Task.Run(async () =>
        {
            try
            {
                // HARD PORT HANDOFF: completely close and release 1343/udp probe BEFORE launching LocalDS.
                await current.UdpProbe.StopAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var ticket = await matchBackend.StartMatchAsync(launchRequest, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    await PostActorEventAsync(new MatchBackendReady(gen, nextMatchGen, ticket)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled cleanly by leader abort or room stop.
            }
            catch (ForgeOperationException ex)
            {
                await PostActorEventAsync(new MatchBackendFailed(gen, nextMatchGen, ex.Code, ex.Message)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await PostActorEventAsync(new MatchBackendFailed(gen, nextMatchGen, "MATCH_START_FAILED", ex.Message)).ConfigureAwait(false);
            }
        }));

        return true;
    }

    private void HandleMatchBackendReady(MatchBackendReady ready)
    {
        if (room is null || ready.RoomGeneration != roomGeneration ||
            ready.MatchGeneration != matchGeneration || roomPhase != CoopRoomPhase.PreparingMatch)
        {
            return;
        }

        var current = room;
        var trigger = current.ActiveTrigger;
        if (trigger is null || current.Mission is not { } mission)
        {
            return;
        }

        if (!Guid.TryParse(ready.Ticket.LobbyActivityId, out var matchId) || matchId == Guid.Empty)
        {
            BeginMatchCleanup(current, completed: false, playedLevel: null, reason: "DS_MATCH_ID_INVALID");
            return;
        }
        current.Mission = mission with { MatchId = matchId, GameSessionStateBytes = ready.Ticket.GameSessionStateBytes };
        current.ActiveTicket = ready.Ticket with { GameSessionStateBytes = [] };
        var roster = current.Ledger.BuildActiveMatchRoster();
        var starterMissing = !roster.Any(m => m.Xuid == trigger.StarterXuid);
        if (roster.Count == 0 || starterMissing)
        {
            BeginMatchCleanup(current, completed: false, playedLevel: null,
                reason: roster.Count == 0 ? "ROSTER_EMPTY" : "STARTER_DEPARTED");
            return;
        }

        // If any member permanently left while LocalDS was starting up, immediately shrink the DS active roster.
        if (roster.Count < current.StartupRosterCount)
        {
            _ = DispatchRosterShrinkUpdateAsync(ready.MatchGeneration, roster);
        }

        var sentCount = 0;
        foreach (var seat in current.Ledger.Seats)
        {
            if (TrySendPrepareHandoffToSeat(current, seat, roster))
            {
                sentCount++;
            }
        }

        if (sentCount == 0)
        {
            BeginMatchCleanup(current, completed: false, playedLevel: null, reason: "NO_ONLINE_HANDOFF_PEERS");
            return;
        }

        var gen = roomGeneration;
        var matchGen = ready.MatchGeneration;
        current.StartHandoffTimeout(token => Task.Run(async () =>
        {
            try
            {
                await Task.Delay(handoffAckTimeout, TimeProvider, token).ConfigureAwait(false);
                await PostActorEventAsync(new HandoffAckTimedOut(gen, matchGen)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }));
    }

    private bool TrySendPrepareHandoffToSeat(
        ActiveRoomState current,
        SeatRecord seat,
        IReadOnlyList<LocalLobbyCampaignMember>? prebuiltRoster = null)
    {
        if (current.ActiveTrigger is not { } trigger ||
            current.ActiveTicket is not { } ticket ||
            current.Mission is not { } mission ||
            !seat.IsOnline ||
            !seat.InStartupRoster ||
            seat.ConnectionId == Guid.Empty ||
            seat.ClientActivationNonce is not { } nonce)
        {
            return false;
        }

        var roster = prebuiltRoster ?? current.Ledger.BuildActiveMatchRoster();
        var localDsEndpoint = new EndpointTarget("127.0.0.1", UdpConnectivityProbe.DefaultPort);
        _ = EndpointTarget.TryParse(current.RoomOptions.Network.AdvertisedUdpEndpoint, out var advertisedUdp, out _);

        // Enforces CoopPeerRoute invariant: LocalControlStaged is strictly rejected; VerifiedLocalProcess gets 127.0.0.1:1343,
        // AuthenticatedRemotePeer (even over 127.0.0.1 frpc) ALWAYS receives AdvertisedUdpEndpoint.
        var route = seat.Origin == PeerOriginKind.VerifiedLocalProcess
            ? new CoopPeerRoute(PeerOriginKind.VerifiedLocalProcess, localDsEndpoint)
            : CoopPeerRoute.ForAuthenticatedInvite(advertisedUdp);

        var handoff = new LocalLobbyCampaignHandoff(
            Schema: LocalLobbyCampaignHandoff.CurrentSchema,
            RoomId: current.Ledger.RoomId.ToString("D", CultureInfo.InvariantCulture),
            RoomGeneration: current.Ledger.RoomGeneration,
            MatchGeneration: ticket.MatchGeneration,
            SelectionRevision: ticket.SelectionRevision,
            RunId: ticket.RunId,
            DsCreation: ticket.DsCreation,
            GameId16: ticket.GameId16,
            Endpoint: route.GameEndpoint.ToString(),
            ReadySinceUtc: ticket.ReadySinceUtc,
            MapId: mission.TargetLevel.MapId,
            Mission: mission.TargetLevel.Mission,
            Sublevel: mission.TargetLevel.Sublevel,
            Difficulty: (uint)trigger.VariantOptions.Difficulty,
            Scenario: mission.TargetLevel.Scenario,
            Members: roster,
            ActivationNonce: nonce,
            GameSessionStateBytes: mission.GameSessionStateBytes,
            Scid: ticket.Scid,
            SessionTemplateName: ticket.SessionTemplateName,
            SessionName: ticket.SessionName,
            PreludeMapId: mission.MissionGeneration == 1 ? trigger.PreludeLevel?.MapId : null,
            PreludeScenario: mission.MissionGeneration == 1 ? trigger.PreludeLevel?.Scenario : null,
            MissionGeneration: mission.MissionGeneration);

        var payload = new PrepareHandoffPayload(
            seat.ConnectionInstanceId,
            current.Ledger.RoomGeneration,
            ticket.MatchGeneration,
            handoff);

        return current.TlsServer.TrySendPayload(
            seat.ConnectionId,
            $"handoff-{ticket.MatchGeneration}-{seat.Slot}-{Guid.NewGuid():N}"[..32],
            CoopPeerMessageTypes.PrepareHandoff,
            payload,
            PeerJson.PrepareHandoffPayload,
            current.Projector.RoomRevision);
    }

    private void TryCompleteTwoPhaseHandoff(ActiveRoomState current)
    {
        if (roomPhase != CoopRoomPhase.PreparingMatch || current.ActiveTicket is not { } ticket ||
            !current.Ledger.AllOnlineStartupRosterAcked())
        {
            return;
        }

        _ = current.CancelHandoffTimeout();

        roomPhase = CoopRoomPhase.HandingOff;
        current.Projector.PublishHandoffGameSession(ticket.GameSessionGrainId, ticket.LobbyActivityId);
        foreach (var seat in current.Ledger.Seats)
        {
            if (seat.IsOccupied && seat.InStartupRoster && seat.Lifecycle == CoopSeatLifecycle.ArmingHandoff)
            {
                seat.Lifecycle = CoopSeatLifecycle.InMatch;
            }
        }

        // FINAL STEP: only now broadcast RoomStatePush carrying GameSessionGrainId!
        AdvanceAndBroadcast(current);
    }

    private void HandleMatchBackendFailed(MatchBackendFailed failed)
    {
        if (!IsActiveRoom(failed.RoomGeneration) || failed.MatchGeneration != matchGeneration)
        {
            return;
        }

        ReportOperationFailure(failed.Code, failed.Message);
        BeginMatchCleanup(room!, completed: false, playedLevel: null, reason: failed.Code);
    }

    private void HandleHandoffAckTimedOut(HandoffAckTimedOut timedOut)
    {
        if (!IsActiveRoom(timedOut.RoomGeneration) ||
            timedOut.MatchGeneration != matchGeneration || roomPhase != CoopRoomPhase.PreparingMatch)
        {
            return;
        }

        ReportOperationFailure("HANDOFF_ACK_TIMEOUT", "Not all members confirmed handoff within the timeout window.");
        BeginMatchCleanup(room!, completed: false, playedLevel: null, reason: "HANDOFF_ACK_TIMEOUT");
    }

    private void HandleMatchInGameObserved(MatchInGameObserved inGame)
    {
        if (!IsActiveRoom(inGame.RoomGeneration) ||
            inGame.MatchGeneration != matchGeneration || roomPhase != CoopRoomPhase.HandingOff)
        {
            return;
        }

        roomPhase = CoopRoomPhase.InGame;
        AdvanceAndBroadcast(room!);
    }

    private void HandleMatchEndRequested(MatchEndRequested endReq)
    {
        if (!IsActiveRoom(endReq.RoomGeneration) ||
            endReq.MatchGeneration != matchGeneration ||
            roomPhase is not (CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame))
        {
            return;
        }

        BeginMatchCleanup(room!, endReq.Completed, endReq.PlayedLevel, endReq.Reason, endReq.DsOutcome);
    }

    private void HandleMissionAdvanceObserved(MissionAdvanceObserved observed)
    {
        if (!IsActiveRoom(observed.RoomGeneration) || observed.MatchGeneration != matchGeneration ||
            roomPhase != CoopRoomPhase.InGame || room is not { MatchCleanupRunning: false } current ||
            current.ActiveTrigger is not { } startup || current.Mission is not { } mission ||
            current.PendingMissionAdvance is not null ||
            observed.Advance.MatchId != mission.MatchId || observed.Advance.MissionNonce <= mission.LastAppliedMissionNonce ||
            !string.Equals(startup.VariantDefinition, ForgeCampaignCodec.DefaultVariantDefinition, StringComparison.OrdinalIgnoreCase))
            return;

        var roster = current.Ledger.BuildActiveMatchRoster();
        var level = CampaignCatalog.BuiltIn.ResolveNextPlayable(mission.TargetLevel);
        CampaignClientState campaign;
        try
        {
            campaign = ForgeCampaignCodec.DecodeCampaignClientState(observed.Advance.CampaignClientStateBytes);
        }
        catch (WireException ex)
        {
            const string code = "DS_STATE_EVENT_INVALID";
            ReportOperationFailure(code, ex.Message);
            BeginMatchCleanup(current, completed: false, mission.TargetLevel, reason: code);
            return;
        }
        if (level is null || campaign.MissionId != (int)level.Mission ||
            campaign.CampaignSlotId is not null || campaign.LevelOffset != 0 || campaign.SaveGameVersion is not null ||
            (!string.IsNullOrEmpty(campaign.GameVariantDefinition) &&
                !string.Equals(campaign.GameVariantDefinition, ForgeCampaignCodec.DefaultVariantDefinition, StringComparison.OrdinalIgnoreCase)) ||
            roster.Count == 0 || !roster.Any(m => m.Xuid == startup.StarterXuid))
        {
            const string code = "DS_MISSION_ADVANCE_INVALID";
            ReportOperationFailure(code, "Native mission advance did not describe the next fresh campaign scene and active roster.");
            BeginMatchCleanup(current, completed: false, mission.TargetLevel, reason: code);
            return;
        }

        var request = new MissionAdvanceRequest(observed.RoomGeneration, observed.MatchGeneration, mission.MatchId,
            Guid.NewGuid(), observed.Advance.MissionNonce, level, observed.Advance.CampaignClientStateBytes, roster);
        current.PendingMissionAdvance = request;
        _ = DispatchMissionAdvanceAsync(request);
    }

    private async Task DispatchMissionAdvanceAsync(MissionAdvanceRequest request)
    {
        try
        {
            var bytes = await matchBackend.ApplyMissionAdvanceAsync(request, CancellationToken.None).ConfigureAwait(false);
            await PostActorEventAsync(new MissionAdvanceApplied(request, bytes)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await PostActorEventAsync(new MatchBackendFailed(request.RoomGeneration, request.MatchGeneration,
                (ex as ForgeOperationException)?.Code ?? "DS_MISSION_ADVANCE_FAILED", ex.Message)).ConfigureAwait(false);
        }
    }

    private void HandleMissionAdvanceApplied(MissionAdvanceApplied applied)
    {
        var request = applied.Request;
        if (!IsActiveRoom(request.RoomGeneration) || request.MatchGeneration != matchGeneration ||
            roomPhase != CoopRoomPhase.InGame || room is not { MatchCleanupRunning: false } current ||
            !ReferenceEquals(current.PendingMissionAdvance, request) ||
            current.Mission is not { } mission || mission.MatchId != request.PreviousMatchId)
            return;

        var next = new CurrentMission(mission.MissionGeneration + 1, request.MatchId, request.TargetLevel,
            request.CampaignClientStateBytes, applied.GameSessionStateBytes, request.MissionNonce);
        current.Mission = next;
        current.PendingMissionAdvance = null;
        var level = next.TargetLevel;
        var payload = new AdvanceMissionPayload(request.RoomGeneration, request.MatchGeneration, next.MissionGeneration,
            next.MatchId, level.MapId, level.Mission, level.Sublevel, level.Scenario, next.GameSessionStateBytes);
        foreach (var seat in current.Ledger.Seats)
        {
            if (seat.IsOnline && seat.InStartupRoster && seat.ConnectionId != Guid.Empty)
                current.TlsServer.TrySendPayload(seat.ConnectionId, $"advance-{next.MatchId:N}"[..32],
                    CoopPeerMessageTypes.AdvanceMission, payload, PeerJson.AdvanceMissionPayload, current.Projector.RoomRevision);
        }
    }

    private void BeginMatchCleanup(
        ActiveRoomState current, bool completed, CampaignLevel? playedLevel, string? reason, ControlError? dsOutcome = null)
    {
        if (current.MatchCleanupRunning)
        {
            return;
        }

        var previousAttempt = current.PendingMatchCleanupRetry;
        if (previousAttempt is not null)
        {
            completed |= previousAttempt.Completed;
            playedLevel ??= previousAttempt.PlayedLevel;
            if (previousAttempt.Reason is not null)
            {
                reason = previousAttempt.Reason;
                dsOutcome = previousAttempt.DsOutcome;
            }
        }

        var end = new MatchEndRequested(roomGeneration, matchGeneration, completed,
            playedLevel ?? current.Mission?.TargetLevel, reason, dsOutcome);
        current.MatchCleanupRunning = true;
        if (previousAttempt is null)
        {
            TraceMatchTermination(current, end, "requested");
            if (end.DsFailure is { } failure)
            {
                ReportOperationFailure(failure.Code, failure.Message, failure.Detail);
                Publish("MatchLifecycleFailed");
            }
        }
        var prepDone = current.CancelMatchPrep();
        _ = current.CancelHandoffTimeout();

        current.MatchCleanupTask = Task.Run(async () =>
        {
            string? errorCode = null;
            var reopened = false;
            try
            {
                await matchBackend.StopMatchAsync(end.MatchGeneration, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ForgeOperationException ex)
            {
                await PostActorEventAsync(new MatchCleanupUnconfirmed(
                    end, ex.Code, ex.Message)).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                await PostActorEventAsync(new MatchCleanupUnconfirmed(
                    end, "MATCH_STOP_FAILED", ex.Message)).ConfigureAwait(false);
                return;
            }

            await prepDone.ConfigureAwait(false);
            if (!current.IsTearingDown)
            {
                try
                {
                    if (!current.UdpProbe.IsRunning)
                    {
                        current.UdpProbe.Start();
                        current.RecordUdpProbePort(current.UdpProbe.BoundPort);
                    }

                    if (current.IsTearingDown)
                    {
                        await current.UdpProbe.StopAsync().ConfigureAwait(false);
                        reopened = false;
                    }
                    else
                    {
                        reopened = current.UdpProbe.IsRunning;
                    }
                }
                catch (ForgeOperationException ex)
                {
                    errorCode ??= ex.Code;
                }
                catch (Exception)
                {
                    errorCode ??= "UDP_PROBE_REOPEN_FAILED";
                }
            }

            await PostActorEventAsync(new MatchCleanupCompleted(end, reopened, errorCode))
                .ConfigureAwait(false);
        });
    }

    private void HandleMatchCleanupUnconfirmed(MatchCleanupUnconfirmed failed)
    {
        if (!IsActiveRoom(failed.End.RoomGeneration) || failed.End.MatchGeneration != matchGeneration)
        {
            return;
        }

        var current = room!;
        current.MatchCleanupRunning = false;
        current.PendingMatchCleanupRetry = failed.End;
        TraceMatchTermination(current, failed.End, "stop-unconfirmed", failed.ErrorCode);
        ReportOperationFailure(failed.ErrorCode, failed.ErrorMessage, MatchTerminationContext(failed.End));
        Publish("MatchCleanupFailed");
    }

    private void HandleMatchCleanupCompleted(MatchCleanupCompleted done)
    {
        if (!IsActiveRoom(done.End.RoomGeneration) || done.End.MatchGeneration != matchGeneration)
        {
            return;
        }

        var current = room!;
        current.PendingMatchCleanupRetry = null;
        var hadPublishedGame = roomPhase is CoopRoomPhase.HandingOff or CoopRoomPhase.InGame;
        if (TryBeginPostMatchLeaderTmsWait(current, done, hadPublishedGame))
        {
            return;
        }

        FinalizeMatchCleanupCompleted(current, done, hadPublishedGame);
    }

    private bool TryBeginPostMatchLeaderTmsWait(
        ActiveRoomState current,
        MatchCleanupCompleted done,
        bool hadPublishedGame)
    {
        var leader = current.Ledger.FindLeader();
        if (leader is not { IsOnline: true, VerifiedXuid: { } leaderXuid } || leader.ConnectionId == Guid.Empty)
        {
            return false;
        }

        var leaderXuidStr = leaderXuid.ToString(CultureInfo.InvariantCulture);
        var deferredSlots = FindDeferredSlotsForXuid(current, leaderXuidStr);
        var unpulledSlots = GetUnpulledLeaderSlots(leaderXuid);
        var hasInFlightForLeader = GetActiveTmsWorkCount(leaderXuid) > 0;
        if (deferredSlots.Count == 0 && unpulledSlots.Count == 0 && !hasInFlightForLeader)
        {
            return false;
        }

        // Flush all pending leader co-op TMS manifests (slots 5..9) BEFORE broadcasting clearGame: true
        // (which tells Forge SessionGameStartStatus -> Ready -> mounts theater_lobby), so the leader can pull
        // every committed save slot and invoke op 49 Action 4 ForceRecheck(remountLobbyIfOnTheater: false) first.
        FlushDeferredTmsSyncsForSeat(current, leader);
        foreach (var (slotId, unpulled) in unpulledSlots)
        {
            if (!deferredSlots.TryGetValue(slotId, out var deferred) ||
                !string.Equals(deferred.Metadata.Scid, unpulled.Meta.Scid, StringComparison.Ordinal))
            {
                SendCommittedManifestToSeat(current, leader, unpulled.Meta, unpulled.TransferId, current.Projector.RoomRevision);
            }
        }

        var pendingExpectedShaBySlot = new Dictionary<int, string>();
        foreach (var (slotId, unpulled) in unpulledSlots)
        {
            pendingExpectedShaBySlot[slotId] = unpulled.Sha256Hex;
        }

        foreach (var (slotId, deferred) in deferredSlots)
        {
            pendingExpectedShaBySlot[slotId] = deferred.Metadata.Sha256Hex;
        }

        if (pendingExpectedShaBySlot.Count == 0 && !hasInFlightForLeader)
        {
            return false;
        }

        CancelPendingPostMatchLeaderTmsWait();
        var wait = new PendingPostMatchLeaderTmsWait(done, leaderXuid, pendingExpectedShaBySlot, hadPublishedGame);
        pendingPostMatchClearGame = wait;

        var waitGen = roomGeneration;
        var waitMatchGen = done.End.MatchGeneration;
        var waitTimeout = LeaderPostMatchTmsSyncTimeout;
        var waitCts = wait.TimeoutCts;
        _ = Task.Run(async () =>
        {
            try
            {
                if (waitTimeout > TimeSpan.Zero)
                {
                    await Task.Delay(waitTimeout, waitCts.Token).ConfigureAwait(false);
                }

                await PostActorEventAsync(new PostMatchLeaderTmsWaitTimedOut(waitGen, waitMatchGen))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
            {
            }
            finally
            {
                waitCts.Dispose();
            }
        });

        return true;
    }

    private void TryCompletePendingPostMatchLeaderTmsWait(ActiveRoomState current)
    {
        if (pendingPostMatchClearGame is not { } wait)
        {
            return;
        }

        var leader = current.Ledger.FindLeader();
        var leaderUnavailable = leader is null || !leader.IsOnline || leader.VerifiedXuid != wait.LeaderXuid;
        var syncCompleted = wait.PendingExpectedShaBySlot.Count == 0 && GetActiveTmsWorkCount(wait.LeaderXuid) == 0;
        if (!leaderUnavailable && !syncCompleted)
        {
            return;
        }

        CancelPendingPostMatchLeaderTmsWait();
        FinalizeMatchCleanupCompleted(current, wait.Cleanup, wait.HadPublishedGame);
    }

    private void HandlePostMatchLeaderTmsWaitTimedOut(PostMatchLeaderTmsWaitTimedOut timedOut)
    {
        if (!IsActiveRoom(timedOut.RoomGeneration) ||
            pendingPostMatchClearGame is not { } wait ||
            wait.Cleanup.End.MatchGeneration != timedOut.MatchGeneration)
        {
            return;
        }

        CancelPendingPostMatchLeaderTmsWait();
        FinalizeMatchCleanupCompleted(room!, wait.Cleanup, wait.HadPublishedGame);
    }

    private void CancelPendingPostMatchLeaderTmsWait()
    {
        if (pendingPostMatchClearGame is not { } wait)
        {
            return;
        }

        pendingPostMatchClearGame = null;
        try { wait.TimeoutCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void FinalizeMatchCleanupCompleted(ActiveRoomState current, MatchCleanupCompleted done, bool hadPublishedGame)
    {
        current.MatchCleanupRunning = false;
        current.ActiveTicket = null;
        current.ActiveTrigger = null;
        current.PendingMissionAdvance = null;
        current.StartupRosterCount = 0;
        current.Projector.ClearActiveGameSession();

        var cleanupCode = done.ErrorCode ?? (done.ProbeReopened ? null : "UDP_PROBE_REOPEN_FAILED");
        if (cleanupCode is not null)
        {
            var message = done.ErrorCode is not null
                ? $"Match cleanup completed with error ({done.ErrorCode}); UDP probe reopened={done.ProbeReopened}."
                : "Could not reopen the 1343/udp connectivity probe after match cleanup.";
            ReportOperationFailure(cleanupCode, message, MatchTerminationContext(done.End));
        }
        else if (done.End.DsFailure is { } failure)
        {
            ReportOperationFailure(failure.Code, failure.Message, failure.Detail);
        }
        TraceMatchTermination(current, done.End, "completed", cleanupCode);

        var participatedSlots = new HashSet<int>();
        foreach (var seat in current.Ledger.Seats)
        {
            if (seat.IsOccupied && seat.InStartupRoster)
            {
                participatedSlots.Add(seat.Slot);
            }
        }

        current.Ledger.SettleSeatsToOpenLobby(hadPublishedGame);
        roomPhase = CoopRoomPhase.OpenLobby;
        FlushDeferredTmsSyncs(current);
        AdvanceAndBroadcast(current, clearGame: true, clearGameSlots: participatedSlots);
        current.Mission = null;
    }

    private static string? MatchTerminationContext(MatchEndRequested end) =>
        end.Reason is null ? null : $"matchReason={end.Reason} {end.DsOutcome?.Message} {end.DsOutcome?.Detail}".TrimEnd();

    private void TraceMatchTermination(ActiveRoomState current, MatchEndRequested end, string stage, string? cleanupCode = null)
    {
        if (MatchTrace is not { } trace)
            return;

        var reason = JsonEncodedText.Encode(end.Reason ?? string.Empty);
        var map = JsonEncodedText.Encode(end.PlayedLevel?.Scenario ?? string.Empty);
        var message = JsonEncodedText.Encode(end.DsOutcome?.Message ?? string.Empty);
        var detail = JsonEncodedText.Encode(end.DsOutcome?.Detail ?? string.Empty);
        var cleanup = JsonEncodedText.Encode(cleanupCode ?? string.Empty);
        trace(FormattableString.Invariant(
            $"{{\"utc\":\"{TimeProvider.GetUtcNow():O}\",\"event\":\"host.match-termination\",\"stage\":\"{stage}\",\"roomGeneration\":{end.RoomGeneration},\"matchGeneration\":{end.MatchGeneration},\"roomRev\":{current.Projector.RoomRevision},\"roomPhase\":\"{roomPhase}\",\"reason\":\"{reason}\",\"won\":{(end.Completed ? "true" : "false")},\"matchMap\":\"{map}\",\"message\":\"{message}\",\"detail\":\"{detail}\",\"cleanupCode\":\"{cleanup}\"}}"));
    }

    private async Task DispatchRosterShrinkUpdateAsync(ulong targetMatchGen, IReadOnlyList<LocalLobbyCampaignMember> remainingRoster)
    {
        try
        {
            // The backend enqueues synchronously, preserving the room actor's removal order.
            await matchBackend.UpdateActiveRosterAsync(targetMatchGen, remainingRoster, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ForgeOperationException ex) when (ex.Code is "DS_MATCH_GENERATION_MISMATCH" or "DS_MATCH_STOPPING")
        {
            // Match teardown overtook application of the queued update.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("LocalDS roster update failed for match {0}: {1}", targetMatchGen, ex);
        }
    }

    private void ApplyMemberRemovalSideEffects(RemovedSeatInfo? removed, string? kickReason)
    {
        if (room is null || removed is not { } info)
        {
            return;
        }

        var current = room;
        if (info.ProbeSessionId != Guid.Empty)
        {
            current.UdpProbe.UnregisterSession(info.ProbeSessionId);
        }

        if (info.ConnectionId != Guid.Empty)
        {
            current.TlsServer.Disconnect(info.ConnectionId, kickReason is null ? null : new PeerKickedPayload(kickReason));
        }

        TryCompletePendingPostMatchLeaderTmsWait(current);

        var nextLeader = current.Ledger.FindLeader();
        var removedXuidStr = info.VerifiedXuid?.ToString(CultureInfo.InvariantCulture);
        if (removedXuidStr is not null && current.Projector.HasVerifiedResumeForLeader(removedXuidStr))
        {
            current.Projector.ClearVerifiedResumes();
            if (nextLeader?.VerifiedXuid is { } nextLeaderXuid)
            {
                SeedLeaderVerifiedResumeFromStore(current, nextLeaderXuid, overwriteExisting: true);
            }
        }
        else if (nextLeader is null)
        {
            current.Projector.ClearVerifiedResumes();
        }
        else if (nextLeader.VerifiedXuid is { } promotedLeaderXuid &&
                 !current.Projector.HasVerifiedResumeForLeader(promotedLeaderXuid.ToString(CultureInfo.InvariantCulture)))
        {
            SeedLeaderVerifiedResumeFromStore(current, promotedLeaderXuid, overwriteExisting: false);
        }

        current.Projector.ClearUnverifiedCampaignResumeSlot(nextLeader?.VerifiedXuid);

        if (!info.WasInStartupRoster ||
            roomPhase is not (CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame))
        {
            return;
        }

        var remainingRoster = current.Ledger.BuildActiveMatchRoster();
        var starterMissing = current.ActiveTrigger is { StarterXuid: var starter } &&
                             !remainingRoster.Any(m => m.Xuid == starter);
        if (remainingRoster.Count == 0 || starterMissing)
        {
            BeginMatchCleanup(current, completed: false, playedLevel: null,
                reason: remainingRoster.Count == 0 ? "ROSTER_EMPTY" : "STARTER_DEPARTED");
            return;
        }

        if (roomPhase == CoopRoomPhase.PreparingMatch && current.ActiveTicket is null)
        {
            return;
        }

        _ = DispatchRosterShrinkUpdateAsync(matchGeneration, remainingRoster);
        if (roomPhase == CoopRoomPhase.PreparingMatch)
        {
            if (!current.Ledger.HasAnyOnlineStartupRosterSeat())
            {
                BeginMatchCleanup(current, completed: false, playedLevel: null, reason: "NO_ONLINE_HANDOFF_PEERS");
            }
            else
            {
                TryCompleteTwoPhaseHandoff(current);
            }
        }
    }
}
