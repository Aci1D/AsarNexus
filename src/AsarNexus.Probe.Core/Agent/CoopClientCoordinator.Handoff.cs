using System.Globalization;
using System.Net;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

internal sealed partial class CoopClientCoordinator
{
    private sealed record DeferredMissionAdvance(ulong MissionGeneration, byte[] GameSessionStateBytes, Guid? ExpectedMatchId);

    private DeferredMissionAdvance? deferredMissionAdvance;

    private void RecordDeferredMissionAdvance(ulong missionGeneration, byte[]? bytes, Guid? expectedMatchId)
    {
        if (missionGeneration <= 1 || bytes is not { Length: > 0 })
            return;
        if (missionGeneration > (deferredMissionAdvance?.MissionGeneration ?? 0))
            deferredMissionAdvance = new DeferredMissionAdvance(missionGeneration, bytes, expectedMatchId);
    }

    private void HandleAdvanceMissionOnActor(AdvanceMissionPayload payload)
    {
        if (payload.RoomGeneration != activeRoomGeneration || payload.MatchGeneration != activeMatchGeneration ||
            payload.MatchId == Guid.Empty || payload.MissionGeneration <= 1 ||
            payload.GameSessionStateBytes is not { Length: > 0 })
            return;

        if (phase == CoopClientPhase.ArmingHandoff && activeMatchTransport is null)
        {
            RecordDeferredMissionAdvance(payload.MissionGeneration, payload.GameSessionStateBytes, payload.MatchId);
            return;
        }

        ReplaceMissionGrant(payload.MissionGeneration, payload.GameSessionStateBytes, payload.MatchId);
    }

    private void ReplaceMissionGrant(ulong missionGeneration, byte[]? bytes, Guid? expectedMatchId = null)
    {
        if (phase is not (CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch) ||
            activeMatchTransport is not { GameGrant: var grant } armed ||
            missionGeneration <= grant.MissionGeneration || bytes is not { Length: > 0 })
            return;

        try
        {
            var state = ForgeGameSessionCodec.DecodeGameSessionState(bytes);
            if (state.State != GameSessionStage.InGame || state.GameSessionActivationNonce != 1 ||
                !Guid.TryParse(state.GameSessionGrainId, out var gameId) || gameId != grant.GameId ||
                state.MatchSettings is not { Length: > 0 } settings ||
                (expectedMatchId is { } matchId &&
                 (!Guid.TryParse(ForgeMatchCodec.DecodeMatchSettings(settings)["matchId"] as string, out var decoded) || decoded != matchId)))
                return;
        }
        catch (WireException ex)
        {
            actor.ReportCoopFailure("COOP_MISSION_STATE_INVALID", ex.Message);
            return;
        }

        activeMatchTransport = armed with { GameGrant = grant with { MissionGeneration = missionGeneration, SnapshotBytes = bytes } };
        SignalNativeLoop();
    }

    private string? CheckArmedMatchTransportFailure(ArmedMatchTransport armed, LocalLobbyCampaignHandoff handoff)
    {
        if (armed.Transport.ProcessHasExited || !actor.IsActiveTransport(armed.Transport))
            return "FORGE_EXITED";
        if (armed.Relay is { IsRunning: false })
            return "CLIENT_UDP_RELAY_STOPPED";
        if (!TryParseGameIdGuid(handoff.GameId16, out var expectedGameId) || expectedGameId != armed.GameGrant.GameId)
            return "HANDOFF_GAME_ID_MISMATCH";
        return null;
    }

    private static void SendHandoffAckFireAndForget(
        PeerSessionClient ackPeer,
        string ackConnInst,
        ulong ackMatchGen,
        bool ok,
        string? errorCode)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                _ = await ackPeer.SendHandoffAckAsync(
                    new HandoffAckRequest(ackMatchGen, Ok: ok, ErrorCode: errorCode, ConnectionInstanceId: ackConnInst),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private void HandlePrepareHandoffOnActor(PrepareHandoffPayload payload)
    {
        if (payload.RoomGeneration != activeRoomGeneration ||
            (!string.IsNullOrEmpty(payload.ConnectionInstanceId) &&
             !string.Equals(payload.ConnectionInstanceId, activeConnectionInstanceId, StringComparison.Ordinal)) ||
            phase is not (CoopClientPhase.InRoomLobby or CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch))
        {
            return;
        }

        if (payload.MatchGeneration < activeMatchGeneration || payload.MatchGeneration <= lastDisarmedMatchGeneration)
        {
            return;
        }

        if (payload.MatchGeneration == activeMatchGeneration)
        {
            // 4P-P0-2: Already armed for this exact MatchGeneration (e.g. TLS blip rebound via RebindSeat
            // while ClientUdpRelay + Action 34 + Action 2 stayed intact) -> validate transport health before re-acking.
            if (activeMatchTransport is { } armed && peer is not null)
            {
                var failureCode = CheckArmedMatchTransportFailure(armed, payload.Handoff);
                if (failureCode is null)
                {
                    ReplaceMissionGrant(payload.Handoff.MissionGeneration, payload.Handoff.GameSessionStateBytes);
                    SendHandoffAckFireAndForget(peer, activeConnectionInstanceId!, payload.MatchGeneration, ok: true, errorCode: null);
                    return;
                }

                if (phase == CoopClientPhase.InDedicatedMatch || failureCode == "FORGE_EXITED")
                {
                    actor.ReportCoopFailure(failureCode,
                        $"Cannot reuse armed match transport for MatchGeneration {payload.MatchGeneration} ({failureCode}).");
                    SendHandoffAckFireAndForget(peer, activeConnectionInstanceId!, payload.MatchGeneration, ok: false, errorCode: failureCode);
                    return;
                }

                // Still in ArmingHandoff (match not yet started) with a broken relay or mismatched game grant:
                // fall through to disarm the broken transport and re-arm cleanly.
            }
            else if (phase == CoopClientPhase.ArmingHandoff)
            {
                RecordDeferredMissionAdvance(payload.Handoff.MissionGeneration, payload.Handoff.GameSessionStateBytes, expectedMatchId: null);
                return;
            }
        }

        if (peer is null || !actor.TryGetActiveForge(out var transport, out var xuid, out var idRev))
        {
            return;
        }

        StopUdpKeepaliveOnActor();

        var drainReturn = returnBarrierWorker.DetachAndCancel();
        var previous = activeMatchTransport;
        activeMatchTransport = null;
        pendingPostMatchLobbyReport = false;

        activeMatchGeneration = payload.MatchGeneration;
        deferredMissionAdvance = null;
        phase = CoopClientPhase.ArmingHandoff;
        SignalNativeLoop();
        actor.PublishCoop("CoopArmingHandoff");

        var gen = coopSessionGen;
        var currentPeer = peer;
        var connInst = activeConnectionInstanceId!;
        var nonce = payload.Handoff.ActivationNonce != 0 ? payload.Handoff.ActivationNonce : clientActivationNonce;
        var priorSeq = lastBridgeSequence;
        var priorCmdGen = lastCommandGeneration;

        StartWorker(handoffWorker, ct => ExecuteFourStepHandoffAsync(
            gen, payload.Handoff, currentPeer, connInst, transport, xuid, idRev, nonce, priorSeq, priorCmdGen, drainReturn, previous, ct));
    }

    private void HandleHandoffArmedOnActor(HandoffArmedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen ||
            ev.MatchGeneration != activeMatchGeneration ||
            ev.MatchGeneration <= lastDisarmedMatchGeneration ||
            phase != CoopClientPhase.ArmingHandoff ||
            activeMatchTransport is not null ||
            !actor.IsActiveTransport(ev.Resources.Transport))
        {
            ev.Adopted.TrySetResult(false);
            return;
        }

        activeMatchTransport = ev.Resources;
        pendingPostMatchLobbyReport = false;
        lastBridgeSequence = Math.Max(lastBridgeSequence, ev.Resources.BridgeSequence);
        lastCommandGeneration = Math.Max(lastCommandGeneration, ev.CommandGeneration);
        ev.Adopted.TrySetResult(true);
    }

    private void ApplyMatchHandoffOnActor(RoomStatePush push)
    {
        if (phase != CoopClientPhase.ArmingHandoff || activeMatchTransport is null ||
            push.MatchGeneration != activeMatchGeneration || !push.ParticipantInCurrentMatch ||
            push.RoomPhase is not (CoopRoomPhase.HandingOff or CoopRoomPhase.InGame))
            return;

        phase = CoopClientPhase.InDedicatedMatch;
        if (deferredMissionAdvance is { } deferred)
        {
            deferredMissionAdvance = null;
            ReplaceMissionGrant(deferred.MissionGeneration, deferred.GameSessionStateBytes, deferred.ExpectedMatchId);
        }
        SignalNativeLoop();
        DrainPendingTmsManifestsOnActor();
        actor.PublishCoop("CoopInDedicatedMatch");
    }

    private void HandleHandoffFailedOnActor(HandoffFailedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || ev.MatchGeneration != activeMatchGeneration)
            return;

        lastBridgeSequence = Math.Max(lastBridgeSequence, ev.BridgeSequence);
        lastCommandGeneration = Math.Max(lastCommandGeneration, ev.CommandGeneration);
        if (ev.Code == "PEER_DISCONNECTED" && activeMatchTransport is not null)
            return; // Rebind can acknowledge the same already-armed tuple.
        if (ev.Code != "PEER_DISCONNECTED")
        {
            lastDisarmedMatchGeneration = Math.Max(lastDisarmedMatchGeneration, ev.MatchGeneration);
        }
        if (activeMatchTransport is { Endpoint.MatchGeneration: var armedGen } prior && armedGen == ev.MatchGeneration)
        {
            activeMatchTransport = null;
            StartWorker(returnBarrierWorker, async ct =>
            {
                _ = await DisarmArmedTransportAsync(prior).ConfigureAwait(false);
            });
        }
        if (phase == CoopClientPhase.ArmingHandoff)
        {
            deferredMissionAdvance = null;
            phase = CoopClientPhase.InRoomLobby;
            SignalNativeLoop();
            DrainPendingTmsManifestsOnActor();
        }
        actor.ReportCoopFailure(ev.Code, ev.Message);
        actor.PublishCoop("CoopHandoffFailed");
    }

    private void BeginPostMatchReturnBarrierOnActor()
    {
        deferredMissionAdvance = null;
        var drainHandoff = handoffWorker.DetachAndCancel();
        var drainOldReturn = returnBarrierWorker.DetachAndCancel();

        var gen = coopSessionGen;
        var matchGen = activeMatchGeneration;
        lastDisarmedMatchGeneration = Math.Max(lastDisarmedMatchGeneration, matchGen);
        var capturedTransport = activeMatchTransport;
        activeMatchTransport = null;
        SignalNativeLoop();

        var hasForge = actor.TryGetActiveForge(out var transport, out var xuid, out var idRev);
        var priorSeq = lastBridgeSequence;
        if (peer is null || !hasForge)
        {
            pendingPostMatchLobbyReport = peer is null && hasForge;
            if (phase is CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch)
            {
                phase = CoopClientPhase.InRoomLobby;
                SignalNativeLoop();
            }

            ChainBackgroundCleanup(async () =>
            {
                await drainHandoff().ConfigureAwait(false);
                await drainOldReturn().ConfigureAwait(false);
                var disarmedSeq = capturedTransport is not null
                    ? await DisarmArmedTransportAsync(capturedTransport, tryCancelQueuedFirst: false).ConfigureAwait(false)
                    : priorSeq;
                await actor.PostCoopEventAsync(
                    new PostMatchReturnedEvent(gen, matchGen, UdpVerified: false, UdpRttMs: null, disarmedSeq, Error: null, ReportedToHost: false),
                    CancellationToken.None).ConfigureAwait(false);
            });
            return;
        }

        pendingPostMatchLobbyReport = false;
        var currentPeer = peer;
        var currentTms = tmsSync;
        var ticket = activeUdpTicket;
        var slot = (byte)Math.Max(0, seatSlot);
        var bundleReady = localBundleReady;
        var localHost = isLocalBootstrap;
        var connInst = activeConnectionInstanceId ?? string.Empty;
        var forgePid = attachedForgePid;
        var forgeCreation = attachedForgeCreation;
        var roomParty = sharedPartyGuid;

        StartWorker(returnBarrierWorker, async ct =>
        {
            await drainHandoff().ConfigureAwait(false);
            await drainOldReturn().ConfigureAwait(false);
            await ExecutePostMatchReturnBarrierAsync(
                gen, matchGen, currentPeer, connInst, forgePid, forgeCreation, roomParty,
                transport, xuid, idRev, capturedTransport, currentTms, ticket, slot, bundleReady, localHost, priorSeq, ct).ConfigureAwait(false);
        });
    }

    private void HandlePostMatchReturnedOnActor(PostMatchReturnedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby)
            return;

        lastBridgeSequence = Math.Max(lastBridgeSequence, ev.BridgeSequence);
        if (ev.MatchGeneration != activeMatchGeneration)
            return;

        if (ev.Error is not null)
        {
            actor.ReportCoopFailure(ev.Error.Code, ev.Error.Message);
        }

        pendingPostMatchLobbyReport = !ev.ReportedToHost;
        if (ev.ReportedToHost)
        {
            udpVerified = ev.UdpVerified;
            udpRttMs = ev.UdpRttMs;
        }

        if (phase is CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch)
        {
            phase = CoopClientPhase.InRoomLobby;
        }

        SignalNativeLoop();
        DrainPendingTmsManifestsOnActor();
        if (ev.ReportedToHost && peer is not null && lastKnownRoomPhase == CoopRoomPhase.OpenLobby && activeUdpTicket is not null)
        {
            StartUdpKeepaliveOnActor();
        }
        actor.PublishCoop("CoopReturnedToLobby");
    }

    private void TriggerAutoLeaveOnActor(string reason, bool voluntary)
    {
        if (TryLeaveDuringJoin(reason, voluntary))
            return;
        if (phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby)
            return;

        var leave = BeginLeaveOnActor(voluntary, reason);
        actor.PublishCoop("CleanupStarted");

        ChainBackgroundCleanup(async () =>
        {
            var result = await leave(CancellationToken.None).ConfigureAwait(false);
            await actor.PostCoopEventAsync(new LeaveFinishedEvent(result)).ConfigureAwait(false);
        });
    }


    // ------------------------------------------------------------------
    // Four-Step Zero-Leak Handoff (Relay -> Action 34 -> Action 2 Applied -> HandoffAck)
    // ------------------------------------------------------------------

    private async Task ExecuteFourStepHandoffAsync(
        ulong gen,
        LocalLobbyCampaignHandoff handoff,
        PeerSessionClient currentPeer,
        string connInst,
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        int activationNonce,
        ulong priorBridgeSequence,
        ulong priorCommandGen,
        Func<Task> drainReturn,
        ArmedMatchTransport? previous,
        CancellationToken ct)
    {
        ClientUdpRelay? relay = null;
        ulong? uploadedGameLeaseId = null;
        ArmedBridgeEndpoint? enqueuedEndpoint = null;
        var bridgeConfirmedFailed = false;
        var currentSeq = priorBridgeSequence;
        var currentCmdGen = priorCommandGen;

        try
        {
            await drainReturn().ConfigureAwait(false);
            if (previous is not null)
                currentSeq = await DisarmArmedTransportAsync(previous).ConfigureAwait(false);

            // The native loop owns late Action 3 acknowledgements and the final lease/relay release.
            var started = timeProvider.GetTimestamp();
            while (ReferenceEquals(Volatile.Read(ref pendingTransportDisarm)?.Transport, transport) && !transport.ProcessHasExited)
            {
                if (timeProvider.GetElapsedTime(started) >= (options.HandoffEventTimeout ?? TimeSpan.FromSeconds(10)))
                    throw new ForgeOperationException("COOP_BRIDGE_DISARM_TIMEOUT", "Forge did not release the previous match transport.");
                await Task.Delay(options.NativeLoopLobbyInterval ?? TimeSpan.FromMilliseconds(200), timeProvider, ct)
                    .ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();

            if (handoff.GameSessionStateBytes is not { Length: > 0 } gameBytes)
            {
                throw new ForgeOperationException("HANDOFF_GAME_STATE_MISSING",
                    "PrepareHandoff omitted Action 34 GameSessionStateBytes.");
            }

            var gameGuid = ParseGameIdGuid(handoff.GameId16);
            var scid = string.IsNullOrWhiteSpace(handoff.Scid) ? CoopTmsConstants.ServerScid : handoff.Scid;
            var template = string.IsNullOrWhiteSpace(handoff.SessionTemplateName) ? "asarnexus-local-campaign" : handoff.SessionTemplateName;
            var sessionName = string.IsNullOrWhiteSpace(handoff.SessionName)
                ? gameGuid.ToString("D", CultureInfo.InvariantCulture)
                : handoff.SessionName;

            // STEP 1: Resolve endpoint via system DNS; if not 127.0.0.1:1343, start session-scoped ClientUdpRelay.
            ResolvedEndpoint resolved;
            try
            {
                resolved = await endpointResolver.ResolveAsync(handoff.Endpoint, ct).ConfigureAwait(false);
            }
            catch (EndpointResolutionException ex)
            {
                throw new ForgeOperationException(ex.Code, ex.Message, ex);
            }

            if (!(resolved.Address.Equals(IPAddress.Loopback) && resolved.Port == ClientUdpRelay.DefaultLocalPort))
            {
                relay = new ClientUdpRelay(resolved.ToIPEndPoint(), options.RelayLocalPort ?? ClientUdpRelay.DefaultLocalPort);
                relay.Start();
            }

            // STEP 2: Upload Action 34 GameSessionGrant and confirm error == 0 && leaseId == expected.
            var gameLeaseId = await UploadGameSessionGrantAsync(
                transport, xuid, idRev, gameGuid, revision: 1,
                scid, template, sessionName, gameBytes, ct).ConfigureAwait(false);
            uploadedGameLeaseId = gameLeaseId;

            // STEP 3: Enqueue Action 2 (127.0.0.1:1343) and wait for main-thread CoopBridgeEvent proving error==0 && enabled==1.
            var preObsFrame = await ExchangeCheckedAsync(
                transport,
                CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction1Observe(), offset: 0),
                ct,
                permittedError: CoopNativeFrames.ErrorMoreData).ConfigureAwait(false);
            var preObs = CoopNativeFrames.DecodeAction1Observation(preObsFrame.Payload);
            currentSeq = preObs.Sequence;
            currentCmdGen = Math.Max(currentCmdGen, preObs.CommandGeneration) + 1;
            var instanceGen = handoff.DsCreation != 0 ? handoff.DsCreation : (ulong)Environment.ProcessId;
            var effectiveNonce = activationNonce != 0 ? activationNonce : 1;

            var a2Bytes = CoopNativeFrames.EncodeAction2Enable(
                ipv4Address: "127.0.0.1",
                port: ClientUdpRelay.DefaultLocalPort,
                instanceGeneration: instanceGen,
                generation: currentCmdGen,
                activationNonce: effectiveNonce,
                expectedXuid: xuid,
                identityRevision: idRev);
            enqueuedEndpoint = new ArmedBridgeEndpoint(handoff.MatchGeneration, instanceGen, currentCmdGen, effectiveNonce);
            _ = await ExchangeCheckedAsync(transport, CoopNativeFrames.ToOp39Frame(a2Bytes), ct).ConfigureAwait(false);

            var eventTimeout = options.HandoffEventTimeout ?? TimeSpan.FromSeconds(10);
            var bridgeEvent = await WaitForBridgeEventAsync(
                transport,
                afterSequence: currentSeq,
                expectedAction: CoopNativeFrames.CoopBridgeActionEnable,
                instanceGen: instanceGen,
                generation: currentCmdGen,
                activationNonce: effectiveNonce,
                timeout: eventTimeout,
                ct).ConfigureAwait(false);
            currentSeq = Math.Max(currentSeq, bridgeEvent.Sequence);

            if (bridgeEvent.Error != CoopNativeFrames.ErrorSuccess || !bridgeEvent.Enabled)
            {
                bridgeConfirmedFailed = true;
                throw new ForgeOperationException("COOP_BRIDGE_ARM_REJECTED",
                    $"Main-thread Action 2 rejected with error={bridgeEvent.Error}, enabled={bridgeEvent.Enabled}.");
            }

            if (options.OnHandoffBeforeAdopt is { } beforeAdopt)
                await beforeAdopt(handoff.MatchGeneration, ct).ConfigureAwait(false);

            var missionGeneration = Math.Max(1ul, handoff.MissionGeneration);
            var grantState = new ActiveGameGrantState(
                handoff.MatchGeneration, gameLeaseId, gameGuid, 1, scid, template, sessionName, gameBytes,
                missionGeneration, missionGeneration);
            var resources = new ArmedMatchTransport(
                transport, xuid, idRev, grantState, enqueuedEndpoint, relay, currentSeq);

            var armed = new HandoffArmedEvent(gen, handoff.MatchGeneration, resources, currentCmdGen);
            var delivered = await actor.TryPostCoopEventAsync(armed, CancellationToken.None).ConfigureAwait(false);
            relay = null;
            enqueuedEndpoint = null;
            uploadedGameLeaseId = null;
            if (!delivered || !await armed.Adopted.Task.ConfigureAwait(false))
            {
                _ = await DisarmArmedTransportAsync(resources).ConfigureAwait(false);
                return;
            }

            // The Actor owns rollback before the Host can publish Starting.
            var ack = await currentPeer.SendHandoffAckAsync(
                new HandoffAckRequest(handoff.MatchGeneration, Ok: true, ErrorCode: null, ConnectionInstanceId: connInst),
                ct).ConfigureAwait(false);
            if (!ack.Ok)
                throw new ForgeOperationException(ack.ErrorCode ?? "HANDOFF_FAILED", "Host rejected handoff acknowledgement.");
        }
        catch (Exception ex)
        {
            var cancelledByCaller = ex is OperationCanceledException && ct.IsCancellationRequested;
            var errorCode = ex is ForgeOperationException fex ? fex.Code
                : cancelledByCaller ? "HANDOFF_CANCELLED"
                : "HANDOFF_FAILED";
            var errorMessage = ex.Message;

            // Complete zero-leak rollback before acknowledging failure!
            currentSeq = await DisarmMatchTransportAsync(
                transport,
                xuid,
                idRev,
                enqueuedEndpoint,
                uploadedGameLeaseId,
                relay,
                currentSeq,
                tryCancelQueuedFirst: !bridgeConfirmedFailed,
                CancellationToken.None).ConfigureAwait(false);
            relay = null;

            if (!cancelledByCaller && !currentPeer.IsClosed)
            {
                try
                {
                    _ = await currentPeer.SendHandoffAckAsync(
                        new HandoffAckRequest(handoff.MatchGeneration, Ok: false, ErrorCode: errorCode, ConnectionInstanceId: connInst),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }

            if (!cancelledByCaller)
            {
                await actor.PostCoopEventAsync(
                    new HandoffFailedEvent(gen, handoff.MatchGeneration, errorCode, errorMessage, currentSeq, currentCmdGen),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    // ------------------------------------------------------------------
    // Post-Match Disarm & PGCR Return Barrier
    // ------------------------------------------------------------------

    private async Task ExecutePostMatchReturnBarrierAsync(
        ulong gen,
        ulong matchGen,
        PeerSessionClient currentPeer,
        string connInst,
        int forgePid,
        long forgeCreation,
        Guid roomParty,
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        ArmedMatchTransport? capturedTransport,
        TmsClientSync? currentTms,
        UdpProbeTicket? udpTicket,
        byte slot,
        bool bundleReady,
        bool localHost,
        ulong priorSeq,
        CancellationToken ct)
    {
        var currentSeq = priorSeq;
        ControlError? error = null;
        var reportedToHost = false;
        var verifiedUdp = false;
        int? rttMs = null;
        // M32: Return task owns the exact captured old match tuple until disarm finishes,
        // even if op 12 wait is cancelled by Leave/teardown or throws an I/O fault.
        var pendingDisarm = capturedTransport;

        try
        {
            var pollDelay = options.PostMatchPollInterval ?? TimeSpan.FromMilliseconds(150);
            var inGameHoldBudget = options.PgcrAction27HoldTimeout ?? DefaultPgcrAction27HoldTimeout;
            var inGameHoldStart = timeProvider.GetTimestamp();
            while (!ct.IsCancellationRequested && !transport.ProcessHasExited &&
                   timeProvider.GetElapsedTime(inGameHoldStart) < inGameHoldBudget)
            {
                var status = await ReadOp12StatusAsync(transport, ct).ConfigureAwait(false);
                if (status.HasPayload && status.LifecycleState != 3)
                {
                    break;
                }

                await DelayQuietlyAsync(pollDelay, ct).ConfigureAwait(false);
            }

            // 1. Idempotently disarm captured match transport before PGCR barrier checks.
            if (pendingDisarm is { } toDisarm)
            {
                pendingDisarm = null;
                currentSeq = await DisarmArmedTransportAsync(toDisarm, tryCancelQueuedFirst: false).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();

            // 2. Wait for PGCR closed + lobby settled + Action 36/37 clear + Action 34 revoked
            var barrierStart = timeProvider.GetTimestamp();
            while (!ct.IsCancellationRequested && !transport.ProcessHasExited)
            {
                var settled = await IsPostMatchBarrierClearAsync(transport, ct).ConfigureAwait(false);
                if (settled)
                {
                    break;
                }

                if (timeProvider.GetElapsedTime(barrierStart) > TimeSpan.FromMinutes(10))
                {
                    throw new ForgeOperationException("POST_MATCH_RETURN_TIMEOUT",
                        "Timed out waiting for PGCR dismissal and CoreLobby return barrier.");
                }

                await DelayQuietlyAsync(pollDelay, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            // 3. Push any dirty TMS slots before reporting InCoreLobby
            if (currentTms is { IsConfigured: true } && !currentPeer.IsClosed && !transport.ProcessHasExited)
            {
                try { _ = await currentTms.PollDirtyAndPushAsync(currentPeer, transport, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            // 4. Re-verify UDP 1343 echo now that Host reopened UdpConnectivityProbe (skip for local host leader)
            if (localHost)
            {
                verifiedUdp = true;
                rttMs = null;
            }
            else if (udpTicket is not null)
            {
                await using var reProbe = CreateUdpProbeClient(udpTicket, slot);
                var burst = await reProbe.BurstProbeAsync(ct).ConfigureAwait(false);
                verifiedUdp = burst.Succeeded;
                rttMs = burst.RttMs;
            }

            // 5. Report updated UDP/bundle + confirmed live native CoreLobby evidence back to Host ONLY after full barrier cleared!
            if (!currentPeer.IsClosed)
            {
                _ = await currentPeer.ReportClientStageAsync(
                    new ReportClientStageRequest(
                        UdpEchoObserved: verifiedUdp,
                        UdpRttMs: rttMs,
                        LocalBundleReady: bundleReady),
                    ct).ConfigureAwait(false);

                var epReply = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
                var ep = CoopNativeFrames.DecodeAction26Observation(epReply.Payload);
                var frontendSafe = await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false);
                var readyInLobby = ep.Error == 0 &&
                                   ep.Current.ReadError == 0 &&
                                   ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                                   ep.Current.LobbyGuid == roomParty &&
                                   ep.Current.Connected &&
                                   !ep.Current.Connecting &&
                                   !ep.Current.Recovery &&
                                   frontendSafe;

                var ack = await currentPeer.ReportNativeLobbyStateAsync(
                    new ReportNativeLobbyStateRequest(
                        ConnectionInstanceId: connInst,
                        AdmissionGeneration: 1UL,
                        ForgePid: forgePid,
                        ForgeCreationFileTime: forgeCreation,
                        IdentityRevision: idRev,
                        ProviderKind: ep.Current.ProviderKind,
                        PartyGuid: ep.Current.LobbyGuid,
                        CoreLobbyGeneration: ep.Current.Generation,
                        Connected: ep.Current.Connected,
                        ReadError: ep.Current.ReadError,
                        Connecting: ep.Current.Connecting,
                        Recovery: ep.Current.Recovery,
                        FrontendSafe: frontendSafe,
                        InCoreLobbyReady: readyInLobby,
                        ClearPostMatchReturn: false),
                    ct).ConfigureAwait(false);
                reportedToHost = readyInLobby && ack.Ok;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            error = ToControlError(ex, "POST_MATCH_RETURN_FAILED");
        }
        finally
        {
            if (pendingDisarm is { } remaining)
            {
                pendingDisarm = null;
                currentSeq = await DisarmArmedTransportAsync(remaining, tryCancelQueuedFirst: false).ConfigureAwait(false);
            }
        }

        await actor.PostCoopEventAsync(
            new PostMatchReturnedEvent(gen, matchGen, verifiedUdp, rttMs, currentSeq, error, ReportedToHost: reportedToHost),
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<bool> IsPostMatchBarrierClearAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        // A. op 12 JSON evidence: PGCR dismissed & lobby/menu settled
        var op12 = await ReadOp12StatusAsync(transport, ct).ConfigureAwait(false);
        if (!op12.HasPayload || op12.CoopPgcr || op12.PostgameUi > 0 || op12.ReturnLatched ||
            op12.InCampaignWorld == true || op12.LifecycleState is 2 or 3 or 4 or 5)
        {
            return false;
        }

        var lobbySettled = op12.Screen && op12.ScreenReady != false &&
            (op12.Node == CoopNativeFrames.TheaterLobbyNodeHash || op12.MainMenu);
        if (!lobbySettled)
        {
            return false;
        }

        // B. Action 36 Observe: lan == 0 && dedicatedGate == 0
        var a36Reply = await ExchangeCheckedAsync(
            transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction36Observe()), ct).ConfigureAwait(false);
        var a36 = CoopNativeFrames.DecodeAction36Observation(a36Reply.Payload);
        if (a36.Latest.Lan || a36.Latest.DedicatedGate) return false;

        // C. Action 37 Observe: routeInitializingGate == 0
        var a37Reply = await ExchangeCheckedAsync(
            transport,
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction37(CoopNativeFrames.SessionDocumentBoundaryObserveFlag)),
            ct).ConfigureAwait(false);
        var a37 = CoopNativeFrames.DecodeAction37Observation(a37Reply.Payload);
        if (a37.RouteInitializingGate != 0) return false;

        // D. Action 34 Query: activeLeaseId == 0 (revoked)
        var a34Reply = await ExchangeCheckedAsync(
            transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction34Query()), ct).ConfigureAwait(false);
        var a34 = CoopNativeFrames.DecodeAction34QueryReply(a34Reply.Payload);
        return a34.ActiveLeaseId == 0;
    }

}
