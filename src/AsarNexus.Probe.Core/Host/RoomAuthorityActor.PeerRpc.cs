using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Networking;

namespace AsarNexus.Probe.Core.Host;

public sealed partial class RoomAuthorityActor
{
    private void HandlePeerFrame(PeerFrameReceived message)
    {
        if (!IsActiveRoom(message.RoomGeneration))
        {
            return;
        }

        var env = message.Envelope;
        var frame = env.Frame;
        if (frame.RoomGeneration != 0 && frame.RoomGeneration != roomGeneration)
        {
            SendPeerError(env.ConnectionId, frame.RequestId, "ROOM_GENERATION_MISMATCH",
                "The frame targets a different room generation.");
            return;
        }

        try
        {
            switch (frame.Type)
            {
                case CoopPeerMessageTypes.RedeemLocalBootstrap:
                    HandleRedeemLocalBootstrap(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.RedeemLocalBootstrapRequest));
                    break;
                case CoopPeerMessageTypes.RedeemInvite:
                    HandleRedeemInvite(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.RedeemInviteRequest));
                    break;
                case CoopPeerMessageTypes.RebindSeat:
                    HandleRebindSeat(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.RebindSeatRequest));
                    break;
                case CoopPeerMessageTypes.ReportClientStage:
                    HandleReportClientStage(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.ReportClientStageRequest));
                    break;
                case CoopPeerMessageTypes.ReportNativeLobbyState:
                    HandleReportNativeLobbyState(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.ReportNativeLobbyStateRequest));
                    break;
                case CoopPeerMessageTypes.DetachForgeProcess:
                    HandleDetachForgeProcess(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.DetachForgeProcessRequest));
                    break;
                case CoopPeerMessageTypes.BindForgeIdentity:
                    HandleBindForgeIdentity(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.BindForgeIdentityRequest));
                    break;
                case CoopPeerMessageTypes.SubmitMailbox:
                    HandleSubmitMailbox(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.SubmitMailboxRequest));
                    break;
                case CoopPeerMessageTypes.RequestRoomState:
                    HandleRequestRoomState(env);
                    break;
                case CoopPeerMessageTypes.LeaveSession:
                    HandleLeaveSession(env);
                    break;
                case CoopPeerMessageTypes.HandoffAck:
                    HandleHandoffAck(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.HandoffAckRequest));
                    break;
                case CoopPeerMessageTypes.TmsManifestSync:
                    HandleTmsManifestSync(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.CoopTmsPeerManifest));
                    break;
                case CoopPeerMessageTypes.TmsPullSlot:
                    HandleTmsPullSlot(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.TmsPullSlotRequest));
                    break;
                case CoopPeerMessageTypes.TmsPushChunk:
                    HandleTmsPushChunk(env, CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.CoopTmsPeerChunkFrame));
                    break;
                default:
                    SendPeerError(env.ConnectionId, frame.RequestId, "PEER_MESSAGE_UNSUPPORTED",
                        $"Unsupported peer message type '{frame.Type}'.");
                    break;
            }
        }
        catch (InvalidDataException ex)
        {
            SendPeerError(env.ConnectionId, frame.RequestId, "PEER_PAYLOAD_INVALID", ex.Message);
        }
    }

    private void HandleRedeemLocalBootstrap(PeerFrameEnvelope env, RedeemLocalBootstrapRequest req)
    {
        var current = room!;
        if (roomPhase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "MATCH_IN_PROGRESS_NO_DROP_IN",
                "Cannot join while a dedicated server match is in progress.");
            return;
        }

        if (!MatchesRoomScope(current, req.RoomId, req.RoomGeneration))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "ROOM_IDENTITY_MISMATCH",
                "RoomId or RoomGeneration does not match the active host.");
            return;
        }

        var parsedSecret = LocalBootstrapSecret.Parse(req.LocalBootstrapSecret);
        if (current.BootstrapGrant is null || parsedSecret is null ||
            !current.BootstrapGrant.TryRedeemStage(parsedSecret, env.ConnectionId, env.IsLoopback))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "LOCAL_BOOTSTRAP_REJECTED",
                "One-time local bootstrap verification failed.");
            return;
        }

        if (!current.Ledger.TryStageLocalLeader(
                env.ConnectionId, env.ConnectionInstanceId, req.DisplayName, req.LocalBundleReady,
                out var seat, out var errorCode) || seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, errorCode, "Could not stage local leader seat.");
            return;
        }

        current.UdpProbe.RegisterSession(seat.ProbeSessionId, (byte)seat.Slot, seat.ProbeSecret);
        SendStageSeatResult(current, seat, env.Frame.RequestId, FormattableString.Invariant($"127.0.0.1:{current.ResolveLocalUdpProbePort()}"));
        BroadcastRoomState();
    }

    private void HandleRedeemInvite(PeerFrameEnvelope env, RedeemInviteRequest req)
    {
        var current = room!;
        if (!MatchesRoomScope(current, req.RoomId, req.RoomGeneration))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "ROOM_IDENTITY_MISMATCH",
                "RoomId or RoomGeneration does not match the active host.");
            return;
        }

        if (!current.Ledger.TryStageRemoteInvite(
                roomPhase,
                env.ConnectionId,
                env.ConnectionInstanceId,
                env.IsLoopback,
                req.InviteToken,
                req.DisplayName,
                req.LocalBundleReady,
                TimeProvider.GetUtcNow(),
                out var seat,
                out var errorCode) || seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, errorCode, $"Invitation rejected ({errorCode}).");
            return;
        }

        current.UdpProbe.RegisterSession(seat.ProbeSessionId, (byte)seat.Slot, seat.ProbeSecret);
        SendStageSeatResult(current, seat, env.Frame.RequestId, current.RoomOptions.Network.AdvertisedUdpEndpoint);
        BroadcastRoomState();
    }

    private void HandleRebindSeat(PeerFrameEnvelope env, RebindSeatRequest req)
    {
        var current = room!;
        if (!MatchesRoomScope(current, req.RoomId, req.RoomGeneration))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "ROOM_IDENTITY_MISMATCH",
                "RoomId or RoomGeneration does not match the active host.");
            return;
        }

        if (!current.Ledger.TryRebindSeat(
                roomPhase,
                env.ConnectionId,
                env.ConnectionInstanceId,
                env.IsLoopback,
                req.Slot,
                req.RebindSecret,
                req.KnownXuid,
                TimeProvider.GetUtcNow(),
                out var seat,
                out var supersededConnectionId,
                out var errorCode) || seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, errorCode, $"Seat rebind rejected ({errorCode}).");
            return;
        }

        if (supersededConnectionId != Guid.Empty)
            current.TlsServer.AbortConnection(supersededConnectionId, "SEAT_SUPERSEDED");

        if (seat.Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess)
        {
            current.BootstrapGrant?.TryTransferLoopbackConnection(env.ConnectionId, env.IsLoopback);
        }

        var udpEndpoint = seat.Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess
            ? FormattableString.Invariant($"127.0.0.1:{current.ResolveLocalUdpProbePort()}")
            : current.RoomOptions.Network.AdvertisedUdpEndpoint;
        SendStageSeatResult(current, seat, env.Frame.RequestId, udpEndpoint);

        // 4P-P0-2 / 4P-P1-4: Re-emit PrepareHandoff BEFORE BroadcastRoomState so an original StartupRoster
        // member reconnecting during PreparingMatch / HandingOff / InGame can re-arm Relay + Action 34 + Action 2
        // without leaking GameSessionGrainId or starving HandoffAck.
        if (roomPhase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame &&
            seat.InStartupRoster &&
            current.ActiveTicket is not null)
        {
            _ = TrySendPrepareHandoffToSeat(current, seat);
        }

        BroadcastRoomState();

        if (roomPhase == CoopRoomPhase.OpenLobby)
        {
            FlushDeferredTmsSyncsForSeat(current, seat);
            if (seat.ForgeProcessBound && seat.VerifiedXuid is { } xuid)
                EnqueueBoundSeatManifestSync(current, seat.ConnectionId, xuid, current.Projector.RoomRevision);
        }
    }

    private void SendStageSeatResult(ActiveRoomState current, SeatRecord seat, string requestId, string udpEndpoint)
    {
        var stageResult = new StageSeatResult(
            seat.Slot,
            seat.IsLeader,
            seat.RebindSecret,
            new UdpProbeTicket(udpEndpoint, seat.ProbeSessionId, seat.ProbeSecret.ToArray()),
            seat.ConnectionInstanceId);

        current.Projector.NextRoomRevision();
        Publish("RoomUpdated");
        current.TlsServer.TrySendPayload(seat.ConnectionId, requestId,
            CoopPeerMessageTypes.StageSeatResult, stageResult, PeerJson.StageSeatResult, current.Projector.RoomRevision);
    }

    private void HandleReportClientStage(PeerFrameEnvelope env, ReportClientStageRequest req)
    {
        var current = room!;
        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "SEAT_NOT_STAGED", "Connection does not hold an active seat.");
            return;
        }

        if (seat.IsLocalHostSeat)
        {
            // Local host leader shares the machine with LocalDS (127.0.0.1:1343) and stays UDP-ready without external probes.
            seat.UdpVerified = true;
            seat.UdpRttMs = null;
        }
        else if (req.UdpEchoObserved)
        {
            // Anti-spoofing cross-check: remote peer claiming UdpEchoObserved=true MUST match a recent server receipt.
            var probePhaseActive = roomPhase == CoopRoomPhase.OpenLobby;
            if (probePhaseActive)
            {
                if (!current.UdpProbe.HasRecentServerReceipt(seat.ProbeSessionId, udpReceiptMaxAge))
                {
                    seat.UdpVerified = false;
                    seat.UdpRttMs = null;
                    current.Projector.NextRoomRevision();
                    SendPeerError(env.ConnectionId, env.Frame.RequestId, "UDP_SERVER_RECEIPT_MISSING",
                        "Server has not received a recent HMAC-verified UDP probe packet for this seat.");
                    BroadcastRoomState();
                    Publish("RoomUpdated");
                    return;
                }

                seat.UdpVerified = true;
                seat.UdpRttMs = req.UdpRttMs;
            }
            else if (!seat.UdpVerified)
            {
                SendPeerError(env.ConnectionId, env.Frame.RequestId, "UDP_PROBE_INACTIVE",
                    "Cannot verify UDP connectivity while the host UDP probe is inactive during an active match.");
                return;
            }
        }
        else
        {
            seat.UdpVerified = false;
            seat.UdpRttMs = null;
        }

        seat.LocalBundleReady = req.LocalBundleReady;
        if (seat.ForgeProcessBound && req.ForgeStage == CoopSeatLifecycle.LaunchingForge && seat.Lifecycle == CoopSeatLifecycle.Staged &&
            roomPhase == CoopRoomPhase.OpenLobby)
        {
            seat.Lifecycle = CoopSeatLifecycle.LaunchingForge;
        }

        current.Projector.NextRoomRevision();
        Publish("RoomUpdated");
        current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);
        BroadcastRoomState();
    }

    private void HandleReportNativeLobbyState(PeerFrameEnvelope env, ReportNativeLobbyStateRequest req)
    {
        var current = room!;
        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "SEAT_NOT_STAGED", "Connection does not hold an active seat.");
            return;
        }

        if (string.IsNullOrEmpty(req.ConnectionInstanceId) ||
            !string.Equals(req.ConnectionInstanceId, seat.ConnectionInstanceId, StringComparison.Ordinal))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "CONNECTION_INSTANCE_MISMATCH",
                "Native lobby evidence targets a missing or stale connection instance.");
            return;
        }

        if (!seat.ForgeProcessBound ||
            seat.BoundForgePid != req.ForgePid ||
            seat.BoundForgeCreation != req.ForgeCreationFileTime ||
            seat.IdentityRevision != req.IdentityRevision)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "FORGE_PROCESS_GENERATION_MISMATCH",
                "Native lobby evidence does not match the currently bound Forge process identity.");
            return;
        }

        if (roomPhase != CoopRoomPhase.OpenLobby)
        {
            current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
                CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);
            return;
        }

        var evidenceValid = req.InCoreLobbyReady &&
                            req.ProviderKind == 1u &&
                            req.PartyGuid == current.Ledger.SharedPartyGuid &&
                            req.Connected &&
                            req.ReadError == 0u &&
                            !req.Connecting &&
                            !req.Recovery &&
                            req.FrontendSafe;

        if (evidenceValid)
        {
            current.Projector.ObservePartyJoin(seat);
            seat.ConfirmedPartyMembership = true;
            seat.Lifecycle = CoopSeatLifecycle.InCoreLobby;
        }
        else if (!seat.InStartupRoster)
        {
            if (req.PartyGuid != current.Ledger.SharedPartyGuid)
            {
                seat.JoinedNativeLobby = false;
                seat.ConfirmedPartyMembership = false;
                seat.Lifecycle = CoopSeatLifecycle.Staged;
            }
            else if (seat.Lifecycle == CoopSeatLifecycle.InCoreLobby)
            {
                seat.Lifecycle = CoopSeatLifecycle.IdentityBound;
            }
        }

        current.Projector.NextRoomRevision();
        Publish("RoomUpdated");
        current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);
        BroadcastRoomState();
    }

    private void HandleDetachForgeProcess(PeerFrameEnvelope env, DetachForgeProcessRequest req)
    {
        var current = room!;
        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "SEAT_NOT_STAGED", "Connection does not hold an active seat.");
            return;
        }

        if (!string.IsNullOrEmpty(req.ConnectionInstanceId) &&
            !string.Equals(req.ConnectionInstanceId, seat.ConnectionInstanceId, StringComparison.Ordinal))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "CONNECTION_INSTANCE_MISMATCH",
                "Detach request targets a stale connection instance.");
            return;
        }

        // A duplicate exit or a superseded PID/Creation cannot change the current seat.
        if (!seat.ForgeProcessBound ||
            seat.BoundForgePid != req.ForgePid || seat.BoundForgeCreation != req.ForgeCreationFileTime)
        {
            current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
                CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);
            return;
        }

        // E-02/E-03 decoupling: Forge process exit invalidates process binding & native lobby readiness
        // (immediately revoking LeaderLobbyReady if leader) WITHOUT kicking or removing the room seat!
        current.Ledger.DetachForgeProcess(seat);
        current.Projector.NextRoomRevision();
        Publish("RoomUpdated");
        current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);
        BroadcastRoomState();
        if (roomPhase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            var starter = current.ActiveTrigger is { StarterXuid: var xuid } ? current.Ledger.FindByXuid(xuid) : null;
            if (starter is not { ForgeProcessBound: true } ||
                !current.Ledger.Seats.Any(s => s.IsOnline && s.InStartupRoster && s.ForgeProcessBound))
                BeginMatchCleanup(current, completed: false, playedLevel: null, reason: "FORGE_EXITED");
            else if (roomPhase == CoopRoomPhase.PreparingMatch)
                TryCompleteTwoPhaseHandoff(current);
        }
    }

    private void HandleBindForgeIdentity(PeerFrameEnvelope env, BindForgeIdentityRequest req)
    {
        var current = room!;
        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "SEAT_NOT_STAGED",
                "Connection must stage a seat before binding a Forge identity.");
            return;
        }

        if (req.ForgePid <= 0 || req.ForgeCreationFileTime <= 0)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "FORGE_PROCESS_INVALID",
                "Valid Forge PID and creation timestamp are required to bind identity.");
            return;
        }

        if (roomPhase != CoopRoomPhase.OpenLobby && !seat.InStartupRoster)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "MATCH_IN_PROGRESS_NO_DROP_IN",
                "Match admission is closed; seat remains waiting in the room until the current match ends.");
            return;
        }

        if (!CoopTmsConstants.TryValidateXuid(req.Xuid, out var parsedXuid, out _))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "XUID_INVALID",
                "A valid non-zero canonical decimal XUID is required.");
            return;
        }

        if (!current.Ledger.TryCheckIdentityEligibility(seat, parsedXuid, roomPhase, out var eligibilityError))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, eligibilityError,
                $"Forge identity binding rejected ({eligibilityError}).");
            return;
        }

        // Local bootstrap-anchored seat must complete cross-process Agent IPC + Win32 OpenProcess elevation outside Actor.
        if (seat.Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess)
        {
            var gen = roomGeneration;
            var connId = env.ConnectionId;
            var instanceId = env.ConnectionInstanceId;
            var isLoopback = env.IsLoopback;
            var requestId = env.Frame.RequestId;
            _ = Task.Run(async () =>
            {
                var verification = await localIdentityVerifier
                    .VerifyAsync(req.ForgePid, req.ForgeCreationFileTime, parsedXuid, CancellationToken.None)
                    .ConfigureAwait(false);
                await PostActorEventAsync(new LocalIdentityVerified(
                    gen, connId, instanceId, isLoopback, requestId, req, verification)).ConfigureAwait(false);
            });
            return;
        }

        // Remote invitation connection is PERMANENTLY locked to AuthenticatedRemotePeer even on 127.0.0.1.
        CompleteBindIdentity(current, seat, parsedXuid, req.IdentityRevision, req.ForgePid, req.ForgeCreationFileTime,
            PeerOriginKind.AuthenticatedRemotePeer, env.Frame.RequestId);
    }

    private void HandleLocalIdentityVerified(LocalIdentityVerified verified)
    {
        if (!IsActiveRoom(verified.RoomGeneration))
        {
            return;
        }

        var current = room!;
        var seat = current.Ledger.FindByConnection(verified.ConnectionId);
        if (seat is null || !string.Equals(seat.ConnectionInstanceId, verified.ConnectionInstanceId, StringComparison.Ordinal))
        {
            return;
        }

        if (roomPhase != CoopRoomPhase.OpenLobby && !seat.InStartupRoster)
        {
            SendPeerError(verified.ConnectionId, verified.RequestId, "MATCH_IN_PROGRESS_NO_DROP_IN",
                "Seat is not in the frozen startup roster.");
            return;
        }

        if (seat.ForgeProcessBound && verified.Request.IdentityRevision <= seat.IdentityRevision &&
            (seat.BoundForgePid != verified.Request.ForgePid || seat.BoundForgeCreation != verified.Request.ForgeCreationFileTime))
        {
            SendPeerError(verified.ConnectionId, verified.RequestId, "FORGE_PROCESS_GENERATION_MISMATCH",
                "A newer Forge process is bound to this seat.");
            return;
        }

        if (!CoopTmsConstants.TryValidateXuid(verified.Request.Xuid, out var parsedXuid, out _) ||
            !current.Ledger.TryCheckIdentityEligibility(seat, parsedXuid, roomPhase, out _))
        {
            SendPeerError(verified.ConnectionId, verified.RequestId, "LOCAL_PROCESS_VERIFICATION_FAILED",
                "Local Forge identity is no longer eligible.");
            return;
        }

        var localDsTarget = new EndpointTarget("127.0.0.1", UdpConnectivityProbe.DefaultPort);
        var route = current.BootstrapGrant?.TryBindLiveProcess(
            verified.ConnectionId,
            verified.Verification.Registered,
            verified.Verification.VerifiedLive,
            verified.IsLoopback,
            localDsTarget);

        if (route is null || route.Value.Origin != PeerOriginKind.VerifiedLocalProcess)
        {
            var code = verified.Verification.FailureCode ?? "LOCAL_PROCESS_VERIFICATION_FAILED";
            SendPeerError(verified.ConnectionId, verified.RequestId, "LOCAL_PROCESS_VERIFICATION_FAILED",
                $"Cross-process local Forge verification failed ({code}).");
            return;
        }

        CompleteBindIdentity(current, seat, parsedXuid, verified.Request.IdentityRevision,
            verified.Request.ForgePid, verified.Request.ForgeCreationFileTime,
            PeerOriginKind.VerifiedLocalProcess, verified.RequestId);
    }

    private void CompleteBindIdentity(
        ActiveRoomState current,
        SeatRecord seat,
        ulong parsedXuid,
        ulong identityRevision,
        int forgePid,
        long forgeCreation,
        PeerOriginKind resolvedOrigin,
        string requestId)
    {
        var nonce = current.Ledger.BindIdentity(seat, parsedXuid, identityRevision, resolvedOrigin, forgePid, forgeCreation);
        if (seat.IsLeader)
        {
            SeedLeaderVerifiedResumeFromStore(current, parsedXuid);
        }

        var revision = current.Projector.NextRoomRevision();
        var result = new BindForgeIdentityResult(
            seat.ConnectionInstanceId,
            seat.Slot,
            seat.IsLeader,
            nonce,
            revision,
            current.Ledger.SharedPartyGuid,
            1UL);

        Publish("RoomUpdated");
        current.TlsServer.TrySendPayload(seat.ConnectionId, requestId,
            CoopPeerMessageTypes.BindForgeIdentityResult, result, PeerJson.BindForgeIdentityResult, revision);
        BroadcastRoomState();
        EnqueueBoundSeatManifestSync(current, seat.ConnectionId, parsedXuid, revision);
    }

    private void HandleSubmitMailbox(PeerFrameEnvelope env, SubmitMailboxRequest req)
    {
        var current = room!;
        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null || !seat.ForgeProcessBound || seat.VerifiedXuid is null || seat.ClientActivationNonce is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "IDENTITY_NOT_BOUND",
                "Bind Forge identity before submitting native lobby mailbox entries.");
            return;
        }

        var entries = req.Entries ?? [];
        var receipts = new MailboxRequestReceipt[entries.Length];
        var mailboxTrace = MailboxTrace;
        var outcomes = (onMailboxObserved is not null || mailboxTrace is not null) ? new MailboxProcessOutcome[entries.Length] : null;
        var anyStateChanged = false;
        StartCampaignTrigger? startTrigger = null;
        var cancelMatch = false;
        string? cancelMatchReason = null;
        List<ulong>? kickTargetXuids = null;

        for (var i = 0; i < entries.Length; i++)
        {
            var outcome = current.Projector.ProcessMailboxEntry(current.Ledger, seat, roomPhase, entries[i]);
            receipts[i] = outcome.Receipt;
            if (outcomes is not null)
            {
                outcomes[i] = outcome;
            }
            anyStateChanged |= outcome.RoomStateChanged;
            if (outcome.StartCampaign is not null)
            {
                startTrigger = outcome.StartCampaign;
            }

            if (outcome.CancelMatchRequested)
            {
                cancelMatch = true;
                cancelMatchReason = outcome.CancelMatchReason ?? cancelMatchReason;
            }

            if (outcome.KickTargetXuid is { } kickXuid)
            {
                (kickTargetXuids ??= []).Add(kickXuid);
            }
        }

        if (kickTargetXuids is not null)
        {
            foreach (var targetXuid in kickTargetXuids)
            {
                if (current.Ledger.TryKickByXuid(targetXuid, out var kickedSeat, out _))
                {
                    ApplyMemberRemovalSideEffects(kickedSeat, "KICKED_BY_LEADER");
                    anyStateChanged = true;
                }
            }
        }

        if (startTrigger is not null && roomPhase == CoopRoomPhase.OpenLobby)
        {
            if (BeginPreparingMatch(current, startTrigger))
            {
                anyStateChanged = true;
            }
            else if (anyStateChanged)
            {
                current.Projector.NextRoomRevision();
            }
        }
        else if (cancelMatch && roomPhase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            BeginMatchCleanup(current, completed: false, playedLevel: null, reason: cancelMatchReason ?? "LEADER_CANCELLED");
            current.Projector.NextRoomRevision();
            anyStateChanged = true;
        }
        else if (anyStateChanged)
        {
            current.Projector.NextRoomRevision();
        }

        if ((onMailboxObserved is not null || mailboxTrace is not null) && outcomes is not null)
        {
            var actorXuid = seat.VerifiedXuid ?? 0ul;
            var rev = current.Projector.RoomRevision;
            var initialized = current.Projector.LobbyInitialized;
            var currentActivity = current.Projector.CurrentActivity;
            var focusActivity = current.Projector.FocusActivity;
            var selectionBytes = current.Projector.CampaignSelectionBytes?.Length ?? 0;
            for (var i = 0; i < outcomes.Length; i++)
            {
                var r = outcomes[i].Receipt;
                var disposition = !r.Applied ? "Rejected" : (outcomes[i].IsBenign ? "Benign" : "Applied");
                onMailboxObserved?.Invoke(new HostMailboxObservation(
                    Slot: seat.Slot,
                    ActorXuid: actorXuid,
                    Sequence: r.Sequence,
                    Method: r.Method,
                    Path: r.Path,
                    TypeName: r.TypeName,
                    ResolvedCommand: r.Subject ?? string.Empty,
                    Disposition: disposition,
                    Code: r.Code,
                    RoomRevision: rev,
                    LobbyInitialized: initialized,
                    CurrentActivity: currentActivity,
                    FocusActivity: focusActivity,
                    CampaignSelectionBytes: selectionBytes));
                if (mailboxTrace is not null)
                {
                    var cmd = System.Text.Json.JsonEncodedText.Encode(r.Subject ?? string.Empty);
                    var path = System.Text.Json.JsonEncodedText.Encode(r.Path ?? string.Empty);
                    var typeName = System.Text.Json.JsonEncodedText.Encode(r.TypeName ?? string.Empty);
                    var code = System.Text.Json.JsonEncodedText.Encode(r.Code ?? string.Empty);
                    var requestsMatchCancel = outcomes[i].CancelMatchRequested ? "true" : "false";
                    mailboxTrace(FormattableString.Invariant(
                        $"{{\"utc\":\"{TimeProvider.GetUtcNow():O}\",\"event\":\"host.mailbox\",\"slot\":{seat.Slot},\"seq\":{r.Sequence},\"method\":{r.Method},\"cmd\":\"{cmd}\",\"disp\":\"{disposition}\",\"code\":\"{code}\",\"path\":\"{path}\",\"typeName\":\"{typeName}\",\"requestsMatchCancel\":{requestsMatchCancel},\"rev\":{rev},\"init\":{(initialized ? "true" : "false")},\"activity\":{(int)currentActivity},\"selBytes\":{selectionBytes}}}"));
                }
            }
        }

        var replyBody = seat.IsOccupied && seat.ClientActivationNonce is not null
            ? current.Projector.ProjectLobbyParametersBytes(current.Ledger, seat, roomPhase)
            : null;
        var reply = new SubmitMailboxResult(receipts, current.Projector.RoomRevision, replyBody);
        if (anyStateChanged)
        {
            Publish("RoomUpdated");
        }

        current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.SubmitMailboxResult, reply, PeerJson.SubmitMailboxResult, current.Projector.RoomRevision);

        if (anyStateChanged)
        {
            BroadcastRoomState();
        }
    }

    private void HandleRequestRoomState(PeerFrameEnvelope env)
    {
        var current = room!;
        var seat = current.Ledger.FindByConnection(env.ConnectionId);
        if (seat is null)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "SEAT_NOT_STAGED", "Connection does not hold a seat.");
            return;
        }

        var push = current.Projector.BuildRoomStatePush(
            current.Ledger, seat, roomPhase, clearGame: false, matchGeneration,
            current.Mission?.MissionGeneration ?? 0);
        if (current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.RoomStatePush, push, PeerJson.RoomStatePush, current.Projector.RoomRevision) && push.ClearGame)
            seat.PendingClearGameNotification = false;
    }

    private void HandleLeaveSession(PeerFrameEnvelope env)
    {
        var current = room!;
        if (!current.Ledger.TryLeaveSeat(env.ConnectionId, out var removed))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "SEAT_NOT_STAGED", "Connection does not hold a seat.");
            return;
        }

        current.TlsServer.TrySendPayload(env.ConnectionId, env.Frame.RequestId,
            CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, current.Projector.RoomRevision);
        ApplyMemberRemovalSideEffects(removed, kickReason: null);
        AdvanceAndBroadcast(current);
    }

    private void HandlePeerDisconnected(PeerDisconnected notice)
    {
        if (!IsActiveRoom(notice.RoomGeneration))
        {
            return;
        }

        var current = room!;
        var nowUtc = TimeProvider.GetUtcNow();
        if (!current.Ledger.MarkDisconnectedGrace(
                notice.Notice.ConnectionId,
                notice.Notice.ConnectionInstanceId,
                roomPhase,
                nowUtc,
                out var seat) || seat is null)
        {
            return;
        }

        Console.Error.WriteLine($"[HostPeer] Seat {seat.Slot} disconnected phase={roomPhase} reason={notice.Notice.Reason} conn={notice.Notice.ConnectionInstanceId} graceSec={(seat.GraceExpiresAtUtc - nowUtc)?.TotalSeconds:F0}");

        if (roomPhase == CoopRoomPhase.PreparingMatch)
        {
            if (current.ActiveTicket is not null && !current.Ledger.HasAnyOnlineStartupRosterSeat())
            {
                BeginMatchCleanup(current, completed: false, playedLevel: null, reason: "NO_ONLINE_HANDOFF_PEERS");
            }
            else
            {
                TryCompleteTwoPhaseHandoff(current);
            }
        }

        TryCompletePendingPostMatchLeaderTmsWait(current);
        AdvanceAndBroadcast(current);
    }

    private void HandlePeerRttUpdated(PeerRttUpdated sample)
    {
        if (!IsActiveRoom(sample.RoomGeneration))
        {
            return;
        }

        var seat = room!.Ledger.FindByConnection(sample.Sample.ConnectionId);
        if (seat is null ||
            !string.Equals(seat.ConnectionInstanceId, sample.Sample.ConnectionInstanceId, StringComparison.Ordinal) ||
            seat.TcpRttMs == sample.Sample.TcpRttMs)
        {
            return;
        }

        seat.TcpRttMs = sample.Sample.TcpRttMs;
        Publish("RoomUpdated");
    }

    private static bool MatchesRoomScope(ActiveRoomState current, string? roomId, ulong reqGen) =>
        reqGen == current.Ledger.RoomGeneration &&
        Guid.TryParse(roomId, out var parsed) &&
        parsed == current.Ledger.RoomId;
}
