using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

internal sealed partial class CoopClientCoordinator
{
    private sealed record TeardownSnapshot(
        ulong CoopGen,
        bool Voluntary,
        Func<Task>[] WorkerDrains,
        UdpProbeClient? UdpClient,
        PeerSessionClient? Peer,
        string? ConnectionInstanceId,
        TmsClientSync? TmsSync,
        NativeLoopController? LoopControllerToDispose,
        PendingLeaveSwitchAction? PendingLeaveSwitch,
        ForgeProbeTransport? Transport,
        ArmedMatchTransport? MatchTransport);


    // ------------------------------------------------------------------
    // True Leave & Kicked Teardown (LeavingToStandby -> LocalStandby)
    // ------------------------------------------------------------------

    private TeardownSnapshot CaptureTeardownSnapshot(bool voluntary, bool stopProcessNativeLoop = false)
    {
        var drains = new List<Func<Task>>(6)
        {
            udpKeepaliveWorker.DetachAndCancel(),
            handoffWorker.DetachAndCancel(),
            returnBarrierWorker.DetachAndCancel(),
            tmsWorker.DetachAndCancel(),
            reconnectWorker.DetachAndCancel(),
        };

        NativeLoopController? controllerToDispose = null;
        if (stopProcessNativeLoop)
        {
            drains.Add(nativeLoopWorker.DetachAndCancel());
            controllerToDispose = nativeLoopController;
            nativeLoopController = null;
        }

        var currentUdp = udpProbeClient;
        var currentPeer = peer;
        var currentConnInst = activeConnectionInstanceId;
        var currentMatchTransport = activeMatchTransport;
        var currentTms = tmsSync;
        var currentSharedParty = sharedPartyGuid;
        var knownStandby = localLobbyState.HasActiveParty ? localLobbyState.PartyGuid : lastSwitchedLocalStandbyParty;
        var roomGeneration = activeRoomGeneration;
        var currentRoomBytes = latestNativeLobbySnapshotBytes;
        var currentRoomRev = latestNativeLobbySnapshotRevision;
        var currentNonce = clientActivationNonce > 0 ? clientActivationNonce : 1;
        var touchedRoomParty = currentSharedParty != Guid.Empty &&
            (persistentSquadArmed is not null || activeRoomSwitch is not null || activePartyGuid == currentSharedParty);

        if (currentSharedParty != Guid.Empty)
        {
            retiredRoomPartyGuids.Add(currentSharedParty);
        }

        ResetRoomSessionState();
        var hasForge = actor.TryGetActiveForge(out var transport, out var xuid, out var idRev);

        PendingLeaveSwitchAction? pendingLeave = null;
        if (!stopProcessNativeLoop &&
            hasForge &&
            !transport.ProcessHasExited &&
            xuid != 0 && idRev != 0 &&
            touchedRoomParty &&
            nativeLoopController is not null)
        {
            // Run the room->standby party switch inside the single process-scoped native executor!
            var leaveActionId = ++nextNativeSwitchActionId;
            var sourceRev = currentRoomRev > 0
                ? CoopNativeFrames.RequireValidAction27Revision(currentRoomRev)
                : 1u;
            Guid destinationParty;
            do { destinationParty = Guid.NewGuid(); }
            while (retiredRoomPartyGuids.Contains(destinationParty) || destinationParty == knownStandby);
            pendingLeave = new PendingLeaveSwitchAction(
                Stamp: new(leaveActionId, activeLeavingGen, roomGeneration, attachedForgePid, attachedForgeCreation),
                SourceRoomPartyGuid: currentSharedParty,
                SourceRoomNonce: currentNonce,
                SourceRoomRevision: sourceRev,
                SourceRoomSnapshotBytes: currentRoomBytes,
                KnownStandbyPartyGuid: knownStandby,
                DestinationPartyGuid: destinationParty,
                Cancellation: new CancellationTokenSource(),
                Completed: new(TaskCreationOptions.RunContinuationsAsynchronously));
            activeLeaveSwitch = pendingLeave;
            if (!nativeLoopWorker.IsRunning && attachedForgePid > 0 && attachedForgeCreation > 0)
            {
                StartProcessNativeLoopOnActor(attachedForgePid, attachedForgeCreation, transport, xuid, idRev);
            }
            else
            {
                SignalNativeLoop();
            }
        }
        else if (!stopProcessNativeLoop)
        {
            SignalNativeLoop();
        }

        return new TeardownSnapshot(
            CoopGen: activeLeavingGen,
            Voluntary: voluntary,
            WorkerDrains: [.. drains],
            UdpClient: currentUdp,
            Peer: currentPeer,
            ConnectionInstanceId: currentConnInst,
            TmsSync: currentTms,
            LoopControllerToDispose: controllerToDispose,
            PendingLeaveSwitch: pendingLeave,
            Transport: transport,
            MatchTransport: currentMatchTransport);
    }

    private void ResetRoomSessionState()
    {
        // Note: nativeLoopController and retiredRoomPartyGuids are process-scoped, NEVER reset by room state resets.
        udpProbeClient = null;
        peer = null;
        activeClientConnectionId = null;
        activeConnectionInstanceId = null;
        boundForge = null;
        Volatile.Write(ref pendingForgeDetach, null);
        tmsSync = null;
        activeRoomId = Guid.Empty;
        activeRoomGeneration = 0;
        lastAppliedRoomRevision = 0;
        lastKnownRoomPhase = CoopRoomPhase.Stopped;
        activeAdvertisedTcp = string.Empty;
        activeAdvertisedUdp = string.Empty;
        activeInviteUri = null;
        activeFingerprintHex = string.Empty;
        activeRebindSecret = string.Empty;
        reconnecting = false;
        seatSlot = -1;
        isLeader = false;
        isLocalBootstrap = false;
        activeUdpTicket = null;
        udpVerified = false;
        udpRttMs = null;
        ResetUdpStageConfirmation();
        localBundleReady = false;
        joinRequest = null;
        clientActivationNonce = 0;
        sharedPartyGuid = Guid.Empty;
        persistentSquadArmed = null;
        activeRoomSwitch = null;
        latestNativeLobbySnapshotBytes = null;
        latestNativeLobbySnapshotRevision = 0;
        activeMatchGeneration = 0;
        lastDisarmedMatchGeneration = 0;
        activeMatchTransport = null;
        pendingPostMatchLobbyReport = false;
        pendingClearGameTmsBarrier = null;
        pendingTmsManifests.Clear();
    }

    private async Task<LeaveCompletedResult> ExecuteLeaveOrKickTeardownAsync(TeardownSnapshot snap, CancellationToken requestCancellation = default)
    {
        using var cancellation = snap.PendingLeaveSwitch?.Cancellation;
        using var request = requestCancellation.UnsafeRegister(
            static state => ((PendingLeaveSwitchAction?)state)?.Cancellation.Cancel(), snap.PendingLeaveSwitch);
        // 1. Drain captured background workers cleanly before disposing any shared resources
        foreach (var drain in snap.WorkerDrains)
        {
            await drain().ConfigureAwait(false);
        }
        snap.LoopControllerToDispose?.Dispose();

        // 2. Stop UDP probe immediately
        await DisposeQuietlyAsync(snap.UdpClient).ConfigureAwait(false);

        // 3. Idempotently disarm match transport (Action 3 bridge -> Action 34 revoke -> ClientUdpRelay)
        _ = await DisarmArmedTransportAsync(snap.MatchTransport,
            waitForBridge: snap.LoopControllerToDispose is not null).ConfigureAwait(false);

        // 4. Notify Host LeaveSession (if voluntary) and close TLS
        if (snap.Peer is not null)
        {
            if (snap.Voluntary && !snap.Peer.IsClosed && !string.IsNullOrEmpty(snap.ConnectionInstanceId))
            {
                try
                {
                    using var leaveCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    _ = await snap.Peer.LeaveSessionAsync(
                        new LeaveSessionRequest(snap.ConnectionInstanceId), leaveCts.Token).ConfigureAwait(false);
                }
                catch { }
            }

            await DisposeQuietlyAsync(snap.Peer).ConfigureAwait(false);
        }

        // 5. Dispose TMS sync engine
        await DisposeQuietlyAsync(snap.TmsSync).ConfigureAwait(false);

        // 6. Await the single process-scoped native executor's leave switch, if live.
        if (snap.PendingLeaveSwitch is { } pendingLeave)
        {
            return await pendingLeave.Completed.Task.ConfigureAwait(false);
        }

        return new(snap.CoopGen, null, snap.Transport?.ProcessHasExited == true
            ? LeaveSwitchTerminal.ProcessExited : LeaveSwitchTerminal.NoSwitchRequired);
    }

    internal Func<LeaveCompletedResult, Task<LeaveCompletedResult>> CaptureLeaveReconciliation()
    {
        if (activeLeaveSwitch is not { } leave ||
            leave.Stamp.ForgePid != attachedForgePid || leave.Stamp.ForgeCreation != attachedForgeCreation ||
            !actor.TryGetActiveForge(out var transport, out var xuid, out var idRev))
            return Task.FromResult;

        var retired = retiredRoomPartyGuids.ToArray();
        return async result =>
        {
            if (result.Stamp != leave.Stamp || result.Terminal is LeaveSwitchTerminal.DepartedRoomParty or
                LeaveSwitchTerminal.ProcessExited or LeaveSwitchTerminal.NoSwitchRequired)
                return result;
            if (transport.ProcessHasExited)
                return leave.Finish(LeaveSwitchTerminal.ProcessExited);

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3), timeProvider);
            try
            {
                var endpointFrame = await ExchangeCheckedAsync(transport,
                    CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), budget.Token).ConfigureAwait(false);
                var endpoint = CoopNativeFrames.DecodeAction26Observation(endpointFrame.Payload);
                var party = endpoint.Current.LobbyGuid;
                if (!HasLeftRoomParty(endpoint, leave.SourceRoomPartyGuid, retired))
                    return result;

                var grantFrame = await ExchangeCheckedAsync(transport,
                    CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction27Query()), budget.Token).ConfigureAwait(false);
                var grant = CoopNativeFrames.DecodeAction27QueryReply(grantFrame.Payload);
                if (grant.Error == CoopNativeFrames.ErrorSuccess &&
                    (grant.ActiveLeaseId == 0 ||
                     grant.ActiveLobbyGuid != leave.SourceRoomPartyGuid &&
                     grantFrame.Offset == CoopNativeFrames.LobbyGrantLocalStandbyFlag &&
                     grant.ActiveXuid == xuid && grant.ActiveIdentityRevision == idRev))
                    return leave.Finish(LeaveSwitchTerminal.DepartedRoomParty, party);
                return result;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or
                                       ObjectDisposedException or ForgeOperationException or InvalidDataException)
            {
                return transport.ProcessHasExited
                    ? leave.Finish(LeaveSwitchTerminal.ProcessExited)
                    : result with { Error = $"{result.Error} Native leave recheck: {ex.Message}".TrimStart() };
            }
        };
    }

    // ------------------------------------------------------------------
    // Unified Idempotent Match-Transport Disarm & Native Grant Helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Idempotently tears down match-scoped client transport state in reverse arming order:
    /// disarm Action 4/3 CoopBridge endpoint -> revoke Action 34 GameSessionGrant -> stop ClientUdpRelay.
    /// Never throws; safe to invoke repeatedly, with partial state, or after Forge exits.
    /// </summary>
    internal Task<ulong> DisarmArmedTransportAsync(
        ArmedMatchTransport? resources,
        bool tryCancelQueuedFirst = false,
        CancellationToken ct = default,
        bool waitForBridge = true) =>
        resources is null
            ? Task.FromResult(0UL)
            : DisarmMatchTransportAsync(
                resources.Transport,
                resources.Xuid,
                resources.IdentityRevision,
                resources.Endpoint,
                resources.GameGrant.LeaseId,
                resources.Relay,
                resources.BridgeSequence,
                tryCancelQueuedFirst,
                ct,
                resources,
                waitForBridge);

    internal async Task<ulong> DisarmMatchTransportAsync(
        ForgeProbeTransport? transport,
        ulong xuid,
        ulong idRev,
        ArmedBridgeEndpoint? endpoint,
        ulong? gameLeaseId,
        ClientUdpRelay? relay,
        ulong afterBridgeSequence,
        bool tryCancelQueuedFirst = false,
        CancellationToken ct = default,
        ArmedMatchTransport? armed = null,
        bool waitForBridge = true)
    {
        var currentSeq = afterBridgeSequence;
        if (transport is not null && !transport.ProcessHasExited)
        {
            if (endpoint is not null)
            {
                var removedFromQueue = false;
                if (tryCancelQueuedFirst)
                {
                    try
                    {
                        var cancelFrame = CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction4CancelQueued(
                            endpoint.InstanceGeneration, endpoint.CommandGeneration, endpoint.ActivationNonce));
                        var cancelReply = await transport.ExchangeAsync(cancelFrame, DefaultProbeExchangeTimeout, ct)
                            .ConfigureAwait(false);
                        removedFromQueue = cancelReply.Error == CoopNativeFrames.ErrorSuccess;
                    }
                    catch { }
                }

                if (!removedFromQueue)
                {
                    var (error, cursor) = await DisarmBridgeEndpointAsync(
                        transport, endpoint, currentSeq, waitForBridge, ct)
                        .ConfigureAwait(false);
                    currentSeq = cursor;
                    if (armed is not null && !transport.ProcessHasExited)
                    {
                        // A stale handoff can carry a tuple that Forge never owned. A different
                        // active match and native owner mismatch distinguish it from pending release.
                        if (error == CoopNativeFrames.ErrorRevisionMismatch &&
                            nativeLoopController?.CurrentTarget?.ActiveGameGrant is { } other &&
                            other.GameId != armed.GameGrant.GameId)
                        {
                            await RevokeGameSessionGrantQuietlyAsync(transport, xuid, idRev, armed.GameGrant.LeaseId)
                                .ConfigureAwait(false);
                            await DisposeQuietlyAsync(relay).ConfigureAwait(false);
                            return currentSeq;
                        }

                        if (error == CoopNativeFrames.ErrorSuccess)
                        {
                            try
                            {
                                await RevokeArmedGameGrantAsync(armed, ct).ConfigureAwait(false);
                                await DisposeQuietlyAsync(relay).ConfigureAwait(false);
                                return currentSeq;
                            }
                            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or
                                                       OperationCanceledException or ForgeOperationException or InvalidDataException)
                            {
                                // Let the loop retry grant retirement from the already applied Action 3 event.
                                --cursor;
                            }
                        }

                        var pending = armed with { BridgeSequence = cursor };
                        Interlocked.CompareExchange(ref pendingTransportDisarm, pending, null);
                        // ForgeExited may have run while the worker was publishing this transport.
                        if (transport.ProcessHasExited &&
                            ReferenceEquals(Interlocked.CompareExchange(ref pendingTransportDisarm, null, pending), pending))
                            await DisposeQuietlyAsync(relay).ConfigureAwait(false);
                        return currentSeq;
                    }
                }
            }

            if (gameLeaseId is { } leaseId && leaseId != 0 && xuid != 0 && idRev != 0)
            {
                await RevokeGameSessionGrantQuietlyAsync(transport, xuid, idRev, leaseId).ConfigureAwait(false);
            }
        }

        await DisposeQuietlyAsync(relay).ConfigureAwait(false);
        return currentSeq;
    }

    private async Task<ulong> UploadLobbyGrantAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        int nonce,
        uint revision,
        Guid lobbyGuid,
        byte[] snapshotBytes,
        CoopNativeFrames.CoopLobbyGrantScope scope,
        CancellationToken ct)
    {
        return await UploadGrantWithLeaseSyncAsync(
            transport,
            gameSession: false,
            DefaultLobbyGrantLifetime,
            "COOP_LOBBY_GRANT_UPLOAD_FAILED",
            "Action 27",
            (leaseId, expiresMs) => CoopNativeFrames.EncodeAction27Upload(
                xuid, idRev, leaseId, nonce, revision, lobbyGuid, expiresMs, snapshotBytes, scope),
            CoopNativeFrames.EncodeAction27Query,
            static q => CoopNativeFrames.DecodeAction27QueryReply(q.Payload).HighestLeaseId,
            static r =>
            {
                var parsed = CoopNativeFrames.DecodeAction27UploadReply(r.Payload);
                return (parsed.Error, parsed.LeaseId);
            },
            ct).ConfigureAwait(false);
    }

    private Task<ulong> UploadGameSessionGrantAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        Guid gameId,
        uint revision,
        string scid,
        string templateName,
        string sessionName,
        byte[] snapshotBytes,
        CancellationToken ct)
    {
        if (Volatile.Read(ref pendingTransportDisarm) is { } pending &&
            ReferenceEquals(pending.Transport, transport) && pending.GameGrant.GameId != gameId)
            throw new ForgeOperationException("CLEANUP_IN_PROGRESS", "Forge has not released the previous co-op transport.");
        return UploadGrantWithLeaseSyncAsync(
            transport,
            gameSession: true,
            DefaultGameGrantLifetime,
            "COOP_GAME_GRANT_UPLOAD_FAILED",
            "Action 34",
            (leaseId, expiresMs) => CoopNativeFrames.EncodeAction34Upload(
                xuid, idRev, leaseId, gameId, revision, expiresMs, scid, templateName, sessionName, snapshotBytes),
            CoopNativeFrames.EncodeAction34Query,
            static q => CoopNativeFrames.DecodeAction34QueryReply(q.Payload).HighestLeaseId,
            static r =>
            {
                var parsed = CoopNativeFrames.DecodeAction34Reply(r.Payload);
                return (parsed.Error, parsed.LeaseId);
            },
            ct);
    }

    private async Task<ulong> UploadGrantWithLeaseSyncAsync(
        ForgeProbeTransport transport,
        bool gameSession,
        TimeSpan lifetime,
        string errorCode,
        string label,
        Func<ulong, long, byte[]> encodeUpload,
        Func<byte[]> encodeQuery,
        Func<ProbeFrame, ulong> decodeQueryHighestLease,
        Func<ProbeFrame, (uint Error, ulong LeaseId)> decodeUploadReply,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var leaseId = transport.NextGrantLease(gameSession);
            var expiresMs = (timeProvider.GetUtcNow() + lifetime).ToUnixTimeMilliseconds();
            var reply = await transport.ExchangeAsync(
                CoopNativeFrames.ToOp39Frame(encodeUpload(leaseId, expiresMs)), DefaultProbeExchangeTimeout, ct)
                .ConfigureAwait(false);
            if (reply.Error == CoopNativeFrames.ErrorRevisionMismatch && attempt == 0)
            {
                var qFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(encodeQuery()), ct).ConfigureAwait(false);
                transport.ObserveGrantLease(gameSession, decodeQueryHighestLease(qFrame));
                continue;
            }

            if (reply.Error != CoopNativeFrames.ErrorSuccess)
            {
                throw new ForgeOperationException(errorCode, $"{label} upload failed with Win32 error {reply.Error}.");
            }

            var (parsedError, parsedLeaseId) = decodeUploadReply(reply);
            if (parsedError != CoopNativeFrames.ErrorSuccess || parsedLeaseId != leaseId)
            {
                throw new ForgeOperationException(errorCode,
                    $"{label} upload reply mismatch (error={parsedError}, lease={parsedLeaseId}).");
            }

            return leaseId;
        }

        throw new ForgeOperationException(errorCode, $"{label} lease synchronization failed.");
    }

    private async Task RevokeGameSessionGrantQuietlyAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        ulong leaseId)
    {
        try
        {
            var payload = CoopNativeFrames.EncodeAction34Revoke(xuid, idRev, leaseId);
            _ = await transport.ExchangeAsync(
                CoopNativeFrames.ToOp39Frame(payload), DefaultProbeExchangeTimeout, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { }
    }

    private async Task RevokeActiveLobbyGrantForPartyQuietlyAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        Guid partyGuid,
        CancellationToken ct)
    {
        try
        {
            await RevokeActiveLobbyGrantForPartyAsync(transport, xuid, idRev, partyGuid, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private static async Task RevokeActiveLobbyGrantForPartyAsync(
        ForgeProbeTransport transport, ulong xuid, ulong idRev, Guid partyGuid, CancellationToken ct)
    {
        if (partyGuid == Guid.Empty || xuid == 0 || idRev == 0 || transport.ProcessHasExited)
            return;

        var frame = await ExchangeCheckedAsync(transport,
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction27Query()), ct).ConfigureAwait(false);
        var grant = CoopNativeFrames.DecodeAction27QueryReply(frame.Payload);
        transport.ObserveGrantLease(gameSession: false, grant.HighestLeaseId);
        if (grant.Error != CoopNativeFrames.ErrorSuccess)
            throw new ForgeOperationException("COOP_LEAVE_CLEANUP_FAILED", $"Action 27 query failed with error {grant.Error}.");
        if (grant.ActiveLeaseId != 0 && grant.ActiveLobbyGuid == partyGuid &&
            grant.ActiveXuid == xuid && grant.ActiveIdentityRevision == idRev)
        {
            _ = await ExchangeCheckedAsync(transport, CoopNativeFrames.ToOp39Frame(
                CoopNativeFrames.EncodeAction27Revoke(xuid, idRev, grant.ActiveLeaseId)), ct).ConfigureAwait(false);
        }
    }

    private static async Task RevokeArmedGameGrantAsync(ArmedMatchTransport armed, CancellationToken ct)
    {
        if (armed.Transport.ProcessHasExited)
            return;
        var frame = await ExchangeCheckedAsync(armed.Transport,
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction34Query()), ct).ConfigureAwait(false);
        var grant = CoopNativeFrames.DecodeAction34QueryReply(frame.Payload);
        if (grant.ActiveLeaseId != 0 && grant.ActiveGameId == armed.GameGrant.GameId &&
            grant.ActiveXuid == armed.Xuid && grant.ActiveIdentityRevision == armed.IdentityRevision)
        {
            _ = await ExchangeCheckedAsync(armed.Transport, CoopNativeFrames.ToOp39Frame(
                CoopNativeFrames.EncodeAction34Revoke(armed.Xuid, armed.IdentityRevision, grant.ActiveLeaseId)), ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<(uint? Error, ulong Cursor)> DisarmBridgeEndpointAsync(
        ForgeProbeTransport transport,
        ArmedBridgeEndpoint endpoint,
        ulong afterSequence,
        bool waitForBridge,
        CancellationToken ct)
    {
        var currentSeq = afterSequence;
        try
        {
            var preObs = await transport.ExchangeAsync(
                CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction1Observe(), offset: 0),
                DefaultProbeExchangeTimeout, ct).ConfigureAwait(false);
            if (preObs.Error is CoopNativeFrames.ErrorSuccess or CoopNativeFrames.ErrorMoreData)
            {
                currentSeq = CoopNativeFrames.DecodeAction1Observation(preObs.Payload).Sequence;
            }

            var a3Bytes = CoopNativeFrames.EncodeAction3Disable(
                endpoint.InstanceGeneration, endpoint.CommandGeneration, endpoint.ActivationNonce);
            var a3Reply = await transport.ExchangeAsync(
                CoopNativeFrames.ToOp39Frame(a3Bytes), DefaultProbeExchangeTimeout, ct).ConfigureAwait(false);
            if (a3Reply.Error != CoopNativeFrames.ErrorSuccess || !waitForBridge)
                return (null, currentSeq);

            var ev = await WaitForBridgeEventAsync(
                transport,
                currentSeq,
                CoopNativeFrames.CoopBridgeActionDisable,
                endpoint.InstanceGeneration,
                endpoint.CommandGeneration,
                endpoint.ActivationNonce,
                options.HandoffEventTimeout ?? TimeSpan.FromSeconds(15),
                ct).ConfigureAwait(false);
            return (ev.Error, ev.Sequence);
        }
        catch { }

        return (null, currentSeq);
    }

    private static async Task<CoopBridgeEventRecord?> ObserveBridgeDisarmAsync(
        ForgeProbeTransport transport, ArmedBridgeEndpoint endpoint, ulong afterSequence, CancellationToken ct)
    {
        var frame = await ExchangeCheckedAsync(transport,
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction1Observe(), offset: afterSequence), ct,
            permittedError: CoopNativeFrames.ErrorMoreData).ConfigureAwait(false);
        return Array.Find(CoopNativeFrames.DecodeAction1Observation(frame.Payload).Events, ev =>
            ev.Sequence > afterSequence && ev.Action == CoopNativeFrames.CoopBridgeActionDisable &&
            ev.InstanceGeneration == endpoint.InstanceGeneration && ev.Generation == endpoint.CommandGeneration &&
            ev.ActivationNonce == endpoint.ActivationNonce && ev.Error == CoopNativeFrames.ErrorSuccess);
    }

    private async Task<CoopBridgeEventRecord> WaitForBridgeEventAsync(
        ForgeProbeTransport transport,
        ulong afterSequence,
        uint expectedAction,
        ulong instanceGen,
        ulong generation,
        int activationNonce,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var cursor = afterSequence;
        var started = timeProvider.GetTimestamp();
        while (timeProvider.GetElapsedTime(started) < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var frame = CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction1Observe(), offset: cursor);
            var reply = await ExchangeCheckedAsync(
                transport, frame, ct, permittedError: CoopNativeFrames.ErrorMoreData).ConfigureAwait(false);
            var obs = CoopNativeFrames.DecodeAction1Observation(reply.Payload);
            foreach (var ev in obs.Events)
            {
                if (ev.Sequence > cursor) cursor = ev.Sequence;
                if (ev.Action == expectedAction &&
                    ev.InstanceGeneration == instanceGen &&
                    ev.Generation == generation &&
                    ev.ActivationNonce == activationNonce)
                {
                    return ev;
                }
            }

            if (obs.Sequence > cursor)
            {
                cursor = obs.Sequence;
            }

            await DelayQuietlyAsync(TimeSpan.FromMilliseconds(25), ct).ConfigureAwait(false);
        }

        throw new ForgeOperationException("COOP_BRIDGE_EVENT_TIMEOUT",
            $"Timed out waiting for main-thread CoopBridgeEvent for action={expectedAction}, gen={generation}.");
    }

    private static async Task<ProbeFrame> ExchangeCheckedAsync(
        ForgeProbeTransport transport,
        ProbeFrame frame,
        CancellationToken ct,
        uint permittedError = 0)
    {
        var reply = await transport.ExchangeAsync(frame, DefaultProbeExchangeTimeout, ct).ConfigureAwait(false);
        if (reply.Error != CoopNativeFrames.ErrorSuccess && reply.Error != permittedError)
        {
            throw new ForgeOperationException("CAMPAIGN_BRIDGE_NATIVE",
                $"Forge op {frame.Opcode} failed with Windows error {reply.Error}.");
        }
        return reply;
    }

    private static SubmittedMailboxEntry[] FilterMailboxEntriesForParty(SubmittedMailboxEntry[] entries, Guid targetPartyGuid)
    {
        if (entries.Length == 0 || targetPartyGuid == Guid.Empty)
            return entries;

        List<SubmittedMailboxEntry>? kept = null;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (TryExtractPartyGuidFromPath(entry.Path, out var pathGuid) && pathGuid != targetPartyGuid)
            {
                kept ??= entries.Take(i).ToList();
                continue;
            }
            kept?.Add(entry);
        }

        return kept is null ? entries : kept.ToArray();
    }

    private static bool TryExtractPartyGuidFromPath(string? path, out Guid guid)
    {
        guid = Guid.Empty;
        if (string.IsNullOrEmpty(path))
            return false;

        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Length == 36 && Guid.TryParseExact(segment, "D", out guid))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryParseGameIdGuid(string? raw, out Guid gameId)
    {
        gameId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var trimmed = raw.Trim();
        if (trimmed.Length == 32 && trimmed.All(char.IsAsciiHexDigit))
        {
            gameId = new Guid(Convert.FromHexString(trimmed));
            return gameId != Guid.Empty;
        }
        return Guid.TryParse(trimmed, out gameId) && gameId != Guid.Empty;
    }

    private static Guid ParseGameIdGuid(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ForgeOperationException("HANDOFF_GAME_ID_INVALID", "Handoff GameId16 is empty.");
        if (TryParseGameIdGuid(raw, out var parsed))
            return parsed;
        throw new ForgeOperationException("HANDOFF_GAME_ID_INVALID", $"Invalid handoff GameId16 '{raw}'.");
    }

    private static byte[] GenerateNonZeroHandle16()
    {
        var handle = new byte[16];
        do { RandomNumberGenerator.Fill(handle); }
        while (handle.All(static b => b == 0));
        return handle;
    }

    internal readonly record struct Op12Status(
        bool HasPayload,
        bool Screen,
        bool? ScreenReady,
        uint? Node,
        uint? MenuPhase,
        bool MainMenu,
        uint PostgameUi,
        bool ReturnLatched,
        bool CoopPgcr,
        bool? InCampaignWorld,
        int? LifecycleState);

    private async Task<Op12Status> ReadOp12StatusAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        var op12 = await ExchangeCheckedAsync(transport, new ProbeFrame(12), ct).ConfigureAwait(false);
        if (op12.Returned == 0)
        {
            return default;
        }

        using var doc = JsonDocument.Parse(op12.Bytes.AsMemory(ProbeFrame.DataOffset, checked((int)op12.Returned)));
        var root = doc.RootElement;
        return new Op12Status(
            HasPayload: true,
            Screen: ReadJsonBool(root, "screen") == true,
            ScreenReady: ReadJsonBool(root, "screenReady"),
            Node: ReadJsonUInt(root, "node"),
            MenuPhase: ReadJsonUInt(root, "menuPhase"),
            MainMenu: ReadJsonBool(root, "mainMenu") == true,
            PostgameUi: ReadJsonUInt(root, "postgameUi") ?? 0u,
            ReturnLatched: ReadJsonBool(root, "coopMatchReturnLatched") == true,
            CoopPgcr: ReadJsonBool(root, "coopPgcr") == true,
            InCampaignWorld: ReadJsonBool(root, "inCampaignWorld"),
            LifecycleState: ReadJsonInt(root, "lifecycleState"));
    }

    internal static bool IsOp12FrontendSafeForCoop(Op12Status status) =>
        status.HasPayload &&
        status.MenuPhase is >= 4 &&
        !status.CoopPgcr &&
        status.PostgameUi == 0 &&
        !status.ReturnLatched &&
        status.InCampaignWorld != true &&
        status.LifecycleState is not (2 or 3 or 4 or 5);

    internal bool HasPendingTransportDisarm(ForgeProbeTransport transport) =>
        ReferenceEquals(Volatile.Read(ref pendingTransportDisarm)?.Transport, transport) && !transport.ProcessHasExited;

    internal async Task<bool> HasCoopTransportOrRetiredPartyAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        if (transport.ProcessHasExited)
            return false;
        if (HasPendingTransportDisarm(transport))
            return true;
        if (nativeLoopController?.CurrentTarget?.RetiredRoomPartyGuids is not { Length: > 0 } retired)
            return false;

        var frame = await ExchangeCheckedAsync(transport,
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
        var endpoint = CoopNativeFrames.DecodeAction26Observation(frame.Payload);
        return endpoint.Error == CoopNativeFrames.ErrorSuccess &&
               endpoint.Current.ReadError == CoopNativeFrames.ErrorSuccess &&
               Array.IndexOf(retired, endpoint.Current.LobbyGuid) >= 0;
    }

    private async Task<bool> IsMenuPhaseReadyForCoopDispatchAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        var status = await ReadOp12StatusAsync(transport, ct).ConfigureAwait(false);
        return IsOp12FrontendSafeForCoop(status);
    }

    private async Task<bool> ShouldHoldClearGameAction27Async(ForgeProbeTransport transport, CancellationToken ct)
    {
        var status = await ReadOp12StatusAsync(transport, ct).ConfigureAwait(false);
        return !status.HasPayload || status.PostgameUi != 0 || status.CoopPgcr || status.LifecycleState == 3;
    }

    private async Task<bool> IsClientOnTheaterLobbyAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        try
        {
            var status = await ReadOp12StatusAsync(transport, ct).ConfigureAwait(false);
            return status.HasPayload &&
                   status.Screen &&
                   !status.CoopPgcr &&
                   status.PostgameUi == 0 &&
                   !status.ReturnLatched &&
                   status.Node == CoopNativeFrames.TheaterLobbyNodeHash;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    private static bool SnapshotRequiresCampaignMenuPhase(byte[] snapshotBytes)
    {
        try
        {
            var decoded = ForgeLobbyCodec.DecodeLobbySessionParameters(snapshotBytes);
            return decoded.CurrentActivity == LobbyMenuActivity.Campaign;
        }
        catch
        {
            return false;
        }
    }

    private static bool SnapshotClearsGameSession(byte[] snapshotBytes)
    {
        try
        {
            var decoded = ForgeLobbyCodec.DecodeLobbySessionParameters(snapshotBytes);
            return decoded.GameSessionGrainId is null &&
                   decoded.SessionGameStartStatus is SessionGameStartStatus.Ready or SessionGameStartStatus.Init;
        }
        catch
        {
            return false;
        }
    }

    private static bool? ReadJsonBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop)
            ? prop.ValueKind == JsonValueKind.True ? true : prop.ValueKind == JsonValueKind.False ? false : null
            : null;

    private static uint? ReadJsonUInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt32(out var val)
            ? val
            : null;

    private static int? ReadJsonInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : null;

    private async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken ct)
    {
        await Task.Delay(delay, timeProvider, ct).ConfigureAwait(false);
    }
}
