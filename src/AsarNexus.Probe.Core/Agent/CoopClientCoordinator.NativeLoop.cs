using System.Globalization;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

internal sealed partial class CoopClientCoordinator
{
    private static readonly TimeSpan DefaultEndpointCheckInterval = TimeSpan.FromSeconds(1);
    private static long nextNativeLoopControllerId;

    private sealed record PendingRoomSwitchAction(
        ulong ActionId,
        ulong CoopGen,
        Guid TargetPartyGuid,
        PeerSessionClient Peer,
        string ConnectionInstanceId,
        int TargetActivationNonce,
        long InitialSnapshotRevision,
        byte[]? InitialSnapshotBytes,
        int LocalSourceNonce,
        uint LocalSourceRevision,
        byte[]? LocalSourceSnapshotBytes,
        JoinSquadWork? Join = null,
        JoinNativeSwitch? Native = null,
        bool NeedsIdentityBinding = false)
    {
        internal bool SameRoomBinding(PendingRoomSwitchAction? current) =>
            current is not null &&
            current.CoopGen == CoopGen &&
            (TargetPartyGuid == Guid.Empty || current.TargetPartyGuid == Guid.Empty || current.TargetPartyGuid == TargetPartyGuid) &&
            ReferenceEquals(current.Peer, Peer) &&
            current.ConnectionInstanceId == ConnectionInstanceId;
    }

    private sealed record PersistentRoomRestoredEvent(
        int ForgePid, long ForgeCreation, PendingRoomSwitchAction Action) : Control.ControlActor.MailboxEvent
    {
        internal TaskCompletionSource<bool> Applied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal enum LeaveSwitchTerminal { DepartedRoomParty, ProcessExited, Cancelled, Failed, Unconfirmed, NoSwitchRequired }

    internal sealed record LeaveSwitchStamp(ulong ActionId, ulong CoopGen, ulong RoomGeneration, int ForgePid, long ForgeCreation);

    private sealed record PendingLeaveSwitchAction(
        LeaveSwitchStamp Stamp,
        Guid SourceRoomPartyGuid,
        int SourceRoomNonce,
        uint SourceRoomRevision,
        byte[]? SourceRoomSnapshotBytes,
        Guid KnownStandbyPartyGuid,
        Guid DestinationPartyGuid,
        CancellationTokenSource Cancellation,
        TaskCompletionSource<LeaveCompletedResult> Completed)
    {
        internal LeaveCompletedResult Finish(LeaveSwitchTerminal terminal, Guid? standby = null, string? error = null) =>
            new(Stamp.CoopGen, Stamp, terminal, standby, error);
    }

    private sealed record NativeLoopTarget(
        bool InRoomScope,
        bool HasLiveRoomPeer,
        bool WatchRoomDeparture,
        bool NeedsLobbyReport,
        CoopClientPhase Phase,
        bool IsLeader,
        ulong RoomCoopGen,
        Guid SharedPartyGuid,
        Guid ActiveGrantPartyGuid,
        Guid KnownOwnedStandbyPartyGuid,
        bool LocalLeaveObserved,
        CoopNativeFrames.CoopLobbyGrantScope GrantScope,
        int ActivationNonce,
        long SnapshotRevision,
        byte[]? LobbySnapshotBytes,
        PeerSessionClient? Peer,
        string? ConnectionInstanceId,
        TmsClientSync? TmsSync,
        ActiveGameGrantState? ActiveGameGrant,
        PendingRoomSwitchAction? PendingRoomSwitch,
        PendingRoomSwitchAction? PersistentRoomSwitch,
        PendingLeaveSwitchAction? PendingLeaveSwitch,
        Guid[] RetiredRoomPartyGuids,
        Task? WaitBeforeLobbyUpload = null);

    private sealed class NativeLoopController(int forgePid, long forgeCreation, ulong initialMailboxCursor)
    {
        private NativeLoopTarget? target;
        private readonly SemaphoreSlim wakeSignal = new(0, int.MaxValue);
        private long mailboxCursor = unchecked((long)initialMailboxCursor);

        internal long InstanceId { get; } = Interlocked.Increment(ref nextNativeLoopControllerId);
        internal int ForgePid { get; } = forgePid;
        internal long ForgeCreation { get; } = forgeCreation;

        internal ulong MailboxCursor
        {
            get => unchecked((ulong)Volatile.Read(ref mailboxCursor));
            set => Volatile.Write(ref mailboxCursor, unchecked((long)value));
        }

        internal void AdvanceCursorAtLeast(ulong candidate)
        {
            while (true)
            {
                var current = MailboxCursor;
                if (candidate <= current) return;
                if (Interlocked.CompareExchange(ref mailboxCursor, unchecked((long)candidate), unchecked((long)current)) == unchecked((long)current))
                    return;
            }
        }

        internal void UpdateTarget(NativeLoopTarget next)
        {
            Volatile.Write(ref target, next);
            try { wakeSignal.Release(); }
            catch (ObjectDisposedException) { }
            catch (SemaphoreFullException) { }
        }

        internal NativeLoopTarget? CurrentTarget => Volatile.Read(ref target);

        internal async Task WaitWakeOrDelayAsync(TimeSpan delay, CancellationToken ct)
        {
            try
            {
                _ = await wakeSignal.WaitAsync(delay, ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { }
        }

        internal void Dispose() => wakeSignal.Dispose();
    }

    // ------------------------------------------------------------------
    // Single Process-Scoped Persistent Native Probe Executor (CC-05)
    // ------------------------------------------------------------------

    private void StartProcessNativeLoopOnActor(
        int forgePid,
        long forgeCreation,
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        ulong initialMailboxCursor = 0)
    {
        if (forgePid <= 0 || forgeCreation <= 0 || xuid == 0 || idRev == 0 || transport.ProcessHasExited)
        {
            return;
        }

        if (nativeLoopController is null ||
            nativeLoopController.ForgePid != forgePid ||
            nativeLoopController.ForgeCreation != forgeCreation)
        {
            if (nativeLoopWorker.IsRunning || nativeLoopController is not null)
            {
                var drainOld = nativeLoopWorker.DetachAndCancel();
                var oldController = nativeLoopController;
                nativeLoopController = null;
                ChainBackgroundCleanup(async () =>
                {
                    await drainOld().ConfigureAwait(false);
                    oldController?.Dispose();
                });
            }

            nativeLoopController = new NativeLoopController(forgePid, forgeCreation, initialMailboxCursor);
        }
        else if (initialMailboxCursor > 0)
        {
            nativeLoopController.AdvanceCursorAtLeast(initialMailboxCursor);
        }

        var controller = nativeLoopController;
        SignalNativeLoop();

        if (nativeLoopWorker.IsRunning)
        {
            return;
        }

        Interlocked.Increment(ref nativeLoopStartCount);
        StartWorker(nativeLoopWorker, ct => RunPersistentNativeLoopAsync(
            forgePid, forgeCreation, controller, transport, xuid, idRev, ct));
    }

    private void SignalNativeLoop()
    {
        if (nativeLoopController is null)
            return;

        // TLS brief reconnect does NOT retire room scope: retain RoomBound grant facts during reconnect grace.
        var inRoomScope = sharedPartyGuid != Guid.Empty &&
                          phase is CoopClientPhase.SwitchingToRoom or CoopClientPhase.InRoomLobby
                              or CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch;
        var hasLiveRoomPeer = !reconnecting &&
                              peer is { IsClosed: false } &&
                              !string.IsNullOrEmpty(activeConnectionInstanceId);
        var persistentLobby = lastKnownRoomPhase == CoopRoomPhase.OpenLobby &&
                              persistentSquadArmed == (coopSessionGen, nativeLoopController.ForgePid, nativeLoopController.ForgeCreation) &&
                              hasLiveRoomPeer && joiningSquad is null && phase != CoopClientPhase.LeavingToStandby;
        var persistentSwitch = persistentLobby && phase == CoopClientPhase.StagedWaiting &&
                               localBundleReady && (isLocalBootstrap || udpVerified)
            ? new PendingRoomSwitchAction(
                0, coopSessionGen, sharedPartyGuid, peer!, activeConnectionInstanceId!,
                clientActivationNonce, latestNativeLobbySnapshotRevision, latestNativeLobbySnapshotBytes,
                localLobbyState.LocalActivationNonce, Math.Max(1u, localLobbyState.LocalRevision),
                localLobbyState.HasActiveParty ? localLobbyState.ProjectSnapshotBytes() : null,
                NeedsIdentityBinding: boundForge != (nativeLoopController.ForgePid, nativeLoopController.ForgeCreation) ||
                    joinedRoom?.Seats.Any(s => s.Slot == seatSlot && s.ForgeProcessBound) != true)
            : null;

        var tmsBarrier = pendingClearGameTmsBarrier is { IsCompleted: false } activeBarrier ? activeBarrier : null;
        if (tmsBarrier is null) pendingClearGameTmsBarrier = null;

        Guid grantParty;
        CoopNativeFrames.CoopLobbyGrantScope grantScope;
        int activationNonce;
        long snapshotRevision;
        byte[]? snapshotBytes;

        if (inRoomScope)
        {
            grantParty = sharedPartyGuid;
            grantScope = CoopNativeFrames.CoopLobbyGrantScope.RoomBound;
            activationNonce = clientActivationNonce > 0 ? clientActivationNonce : 1;
            snapshotRevision = latestNativeLobbySnapshotRevision;
            snapshotBytes = latestNativeLobbySnapshotBytes;
        }
        else if (localLobbyState.HasActiveParty)
        {
            grantParty = localLobbyState.PartyGuid;
            grantScope = CoopNativeFrames.CoopLobbyGrantScope.LocalStandby;
            activationNonce = localLobbyState.LocalActivationNonce;
            snapshotRevision = localLobbyState.LocalRevision;
            snapshotBytes = localLobbyState.ProjectSnapshotBytes();
        }
        else
        {
            grantParty = Guid.Empty;
            grantScope = CoopNativeFrames.CoopLobbyGrantScope.LocalStandby;
            activationNonce = 1;
            snapshotRevision = 0;
            snapshotBytes = null;
        }

        var retiredSnapshot = retiredRoomPartyGuids.Count == 0 ? Array.Empty<Guid>() : retiredRoomPartyGuids.ToArray();

        nativeLoopController.UpdateTarget(new NativeLoopTarget(
            InRoomScope: inRoomScope,
            HasLiveRoomPeer: hasLiveRoomPeer,
            WatchRoomDeparture: persistentLobby && phase == CoopClientPhase.InRoomLobby,
            NeedsLobbyReport: lastKnownRoomPhase == CoopRoomPhase.OpenLobby &&
                joinedRoom?.Seats.Any(s => s.Slot == seatSlot && s.NativeLobbyReady) != true,
            Phase: phase,
            IsLeader: isLeader,
            RoomCoopGen: coopSessionGen,
            SharedPartyGuid: sharedPartyGuid,
            ActiveGrantPartyGuid: grantParty,
            KnownOwnedStandbyPartyGuid: localLobbyState.HasActiveParty ? localLobbyState.PartyGuid : lastSwitchedLocalStandbyParty,
            LocalLeaveObserved: !inRoomScope && localLobbyState.LeaveObserved,
            GrantScope: grantScope,
            ActivationNonce: activationNonce,
            SnapshotRevision: snapshotRevision,
            LobbySnapshotBytes: snapshotBytes,
            Peer: hasLiveRoomPeer ? peer : null,
            ConnectionInstanceId: hasLiveRoomPeer ? activeConnectionInstanceId : null,
            TmsSync: hasLiveRoomPeer ? tmsSync : null,
            ActiveGameGrant: activeMatchTransport?.GameGrant,
            PendingRoomSwitch: activeRoomSwitch,
            PersistentRoomSwitch: persistentSwitch,
            PendingLeaveSwitch: phase == CoopClientPhase.LeavingToStandby ? activeLeaveSwitch : null,
            RetiredRoomPartyGuids: retiredSnapshot,
            WaitBeforeLobbyUpload: inRoomScope ? tmsBarrier : null));
    }

    private async Task RunPersistentNativeLoopAsync(
        int forgePid,
        long forgeCreation,
        NativeLoopController controller,
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        CancellationToken ct)
    {
        var lobbyIdle = options.NativeLoopLobbyInterval ?? TimeSpan.FromMilliseconds(200);
        var matchIdle = options.NativeLoopMatchInterval ?? TimeSpan.FromMilliseconds(500);
        var postMatchPoll = options.PostMatchPollInterval ?? TimeSpan.FromMilliseconds(150);
        var lobbyLeaseRenewal = options.LobbyLeaseRenewalInterval ?? DefaultLobbyLeaseRenewal;
        var pgcrHoldTimeout = options.PgcrAction27HoldTimeout ?? DefaultPgcrAction27HoldTimeout;
        var tmsPollInterval = options.TmsPollInterval ?? TimeSpan.FromSeconds(2);

        var lastUploadedScope = (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
        var lastUploadedParty = Guid.Empty;
        long lastUploadedRev = -1;
        var lastLobbyUploadTicks = 0L;
        var lastGameRenewTicks = timeProvider.GetTimestamp();
        (ulong Coop, ulong Match, Guid Game) gameGrantScope = default;
        var lastGameMission = 0ul;
        var lastGameRevision = 0u;
        var lastEndpointCheckTicks = 0L;
        (ulong Gen, CoopClientPhase Phase, Guid Party, bool Leave)? lastStandbyEndpointTarget = null;
        var lastTmsPollTicks = 0L;
        long? pgcrHoldStartedTicks = null;
        ulong lastFinishedRoomSwitchId = 0;
        ulong lastFinishedLeaveSwitchId = 0;
        PendingLeaveSwitchAction? retiredLeave = null;
        ulong? retryScope = null;
        long? rejoinFailedAt = null;
        var rejoinBackoff = TimeSpan.Zero;
        var trace = actor.NativeLobbyTrace;
        ulong tracedHistorySequence = 0;
        (ulong Sequence, uint Error, uint ReadError, ulong IdentityRevision)? tracedCurrent = null;
        (ulong Scope, CoopLobbyGrantQueryResult Grant)? tracedGrant = null;

        void TraceEndpoint(NativeLoopTarget target, ProbeFrame reply, CoopLobbyEndpointReply endpoint)
        {
            if (trace is null)
                return;

            if (endpoint.Sequence < tracedHistorySequence)
                tracedHistorySequence = 0;
            var count = (int)Math.Min(endpoint.EventCount, (uint)CoopNativeFrames.LobbyEndpointEventCapacity);
            for (var i = 0; i < count; i++)
            {
                var (sequence, sample) = CoopNativeFrames.ReadAction26Event(reply.Payload, i);
                if (sequence <= tracedHistorySequence)
                    continue;
                WriteEndpointSample("action26.transition", target, endpoint, sequence, sample);
                tracedHistorySequence = sequence;
            }

            var key = (endpoint.Sequence, endpoint.Error, endpoint.Current.ReadError, endpoint.Current.IdentityRevision);
            if (tracedCurrent != key)
            {
                WriteEndpointSample("action26.current", target, endpoint, endpoint.Sequence, endpoint.Current);
                tracedCurrent = key;
            }
        }

        void WriteEndpointSample(string name, NativeLoopTarget target, CoopLobbyEndpointReply endpoint,
            ulong sequence, CoopLobbyCoreSampleRecord sample) => trace?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"{name}\",\"pid\":{forgePid},\"creation\":{forgeCreation}," +
                $"\"phase\":\"{target.Phase}\",\"coopGen\":{target.RoomCoopGen}," +
                $"\"grantParty\":\"{target.ActiveGrantPartyGuid:D}\",\"sharedParty\":\"{target.SharedPartyGuid:D}\"," +
                $"\"sequence\":{sequence},\"observedSequence\":{endpoint.Sequence},\"tick\":{sample.Tick},\"thread\":{endpoint.ThreadId}," +
                $"\"truncated\":{(endpoint.Truncated ? 1 : 0)},\"error\":{endpoint.Error},\"readError\":{sample.ReadError}," +
                $"\"identityRevision\":{sample.IdentityRevision},\"manager\":{sample.ManagerLifecycle},\"provider\":{sample.ProviderKind}," +
                $"\"party\":\"{sample.LobbyGuid:D}\",\"generation\":{sample.Generation},\"connected\":{(sample.Connected ? 1 : 0)}," +
                $"\"connecting\":{(sample.Connecting ? 1 : 0)},\"recovery\":{(sample.Recovery ? 1 : 0)}," +
                $"\"requested\":{(sample.Requested ? 1 : 0)},\"joinPending\":{(sample.JoinPending ? 1 : 0)}," +
                $"\"partyCreationGate\":{(sample.PartyCreationGate ? 1 : 0)},\"attempts\":{sample.Attempts},\"nonce\":{sample.Nonce}}}"));

        try
        {
            // Single process-scoped Action 27/28/35/36 executor: stays alive across room join, TLS reconnect,
            // and room leave until the Forge process exits or the daemon shuts down.
            while (!ct.IsCancellationRequested && !transport.ProcessHasExited)
            {
                var target = controller.CurrentTarget;
                if (target is null)
                {
                    await controller.WaitWakeOrDelayAsync(lobbyIdle, ct).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    if (Volatile.Read(ref pendingTransportDisarm) is { } pending &&
                        ReferenceEquals(pending.Transport, transport))
                    {
                        if (await ObserveBridgeDisarmAsync(transport, pending.Endpoint, pending.BridgeSequence, ct)
                            .ConfigureAwait(false) is not null)
                        {
                            await RevokeArmedGameGrantAsync(pending, ct).ConfigureAwait(false);
                            await DisposeQuietlyAsync(pending.Relay).ConfigureAwait(false);
                            Interlocked.CompareExchange(ref pendingTransportDisarm, null, pending);
                        }
                        else if (timeProvider.GetElapsedTime(lastGameRenewTicks) >= DefaultGameLeaseRenewal)
                        {
                            var game = pending.GameGrant;
                            var revision = checked(Math.Max(lastGameRevision, game.Revision) + 1);
                            _ = await UploadGameSessionGrantAsync(
                                transport, xuid, idRev, game.GameId, revision,
                                game.Scid, game.TemplateName, game.SessionName, game.SnapshotBytes, ct).ConfigureAwait(false);
                            lastGameRevision = revision;
                            lastGameRenewTicks = timeProvider.GetTimestamp();
                        }
                    }

                    // A. Finite room->standby leave switch (runs on this single executor; no dual writer!)
                    if (target.PendingLeaveSwitch is { } leaveSwitch)
                    {
                        if (leaveSwitch.Stamp.ActionId == lastFinishedLeaveSwitchId)
                        {
                            await controller.WaitWakeOrDelayAsync(lobbyIdle, ct).ConfigureAwait(false);
                            continue;
                        }

                        LeaveCompletedResult result;
                        try
                        {
                            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider);
                            using var request = CancellationTokenSource.CreateLinkedTokenSource(
                                deadline.Token, leaveSwitch.Cancellation.Token);
                            var freshStandby = await ExecuteStandbyReturnSwitchAsync(
                                transport, xuid, idRev,
                                leaveSwitch.SourceRoomPartyGuid,
                                leaveSwitch.SourceRoomNonce,
                                leaveSwitch.SourceRoomRevision,
                                leaveSwitch.SourceRoomSnapshotBytes,
                                leaveSwitch.KnownStandbyPartyGuid, target.RetiredRoomPartyGuids,
                                ct, request.Token, leaveSwitch.DestinationPartyGuid).ConfigureAwait(false);
                            result = freshStandby is { } confirmed
                                ? leaveSwitch.Finish(LeaveSwitchTerminal.DepartedRoomParty, confirmed)
                                : leaveSwitch.Finish(LeaveSwitchTerminal.Unconfirmed);
                        }
                        catch (Exception error) when (transport.ProcessHasExited)
                        {
                            result = leaveSwitch.Finish(LeaveSwitchTerminal.ProcessExited, error: error.Message);
                        }
                        catch (OperationCanceledException error)
                        {
                            result = leaveSwitch.Finish(ct.IsCancellationRequested
                                ? LeaveSwitchTerminal.Unconfirmed : LeaveSwitchTerminal.Cancelled, error: error.Message);
                        }
                        catch (Exception error)
                        {
                            result = leaveSwitch.Finish(
                                error is IOException or TimeoutException or ObjectDisposedException ||
                                error is ForgeOperationException { Code: "COOP_LAN_JOIN_TIMEOUT" or "COOP_PARTY_SWITCH_TIMEOUT" }
                                    ? LeaveSwitchTerminal.Unconfirmed : LeaveSwitchTerminal.Failed, error: error.Message);
                        }

                        lastFinishedLeaveSwitchId = leaveSwitch.Stamp.ActionId;
                        retiredLeave = leaveSwitch;
                        lastUploadedScope = (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
                        leaveSwitch.Completed.TrySetResult(result);
                        continue;
                    }

                    // B. Finite LocalStandby->RoomBound party switch + continuous pump until Connected (no dual writer!)
                    if (target.PendingRoomSwitch is { } roomSwitch)
                    {
                        if (roomSwitch.ActionId == lastFinishedRoomSwitchId)
                        {
                            await controller.WaitWakeOrDelayAsync(lobbyIdle, ct).ConfigureAwait(false);
                            continue;
                        }
                        var (completed, uploadedRev) = await ExecuteRoomSwitchActionInLoopAsync(
                            forgePid, forgeCreation, controller, transport, xuid, idRev,
                            roomSwitch, lobbyLeaseRenewal, ct).ConfigureAwait(false);
                        lastFinishedRoomSwitchId = roomSwitch.ActionId;
                        if (completed)
                        {
                            lastUploadedScope = CoopNativeFrames.CoopLobbyGrantScope.RoomBound;
                            lastUploadedParty = roomSwitch.TargetPartyGuid;
                            lastUploadedRev = uploadedRev;
                            lastLobbyUploadTicks = timeProvider.GetTimestamp();
                        }
                        else
                        {
                            lastUploadedScope = (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
                            lastUploadedParty = Guid.Empty;
                            lastUploadedRev = -1;
                            lastLobbyUploadTicks = 0;
                        }

                        continue;
                    }

                    var nowTicks = timeProvider.GetTimestamp();
                    var holdingForPgcr = false;
                    var drainedAny = false;
                    var clearedLocalParty = false;
                    var scope = target.RoomCoopGen;
                    if (retryScope != scope)
                    {
                        retryScope = scope;
                        rejoinFailedAt = null;
                        rejoinBackoff = TimeSpan.Zero;
                    }

                    // 0. In LocalStandby (outside room scope), observe Action 26 to discover/verify process-owned Party_Local.
                    var standbyEndpointTarget = (target.RoomCoopGen, target.Phase, target.ActiveGrantPartyGuid, target.LocalLeaveObserved);
                    if (!target.InRoomScope &&
                        (lastStandbyEndpointTarget != standbyEndpointTarget ||
                         lastEndpointCheckTicks == 0 ||
                         timeProvider.GetElapsedTime(lastEndpointCheckTicks) >= DefaultEndpointCheckInterval))
                    {
                        lastStandbyEndpointTarget = standbyEndpointTarget;
                        lastEndpointCheckTicks = nowTicks;
                        var query = await ExchangeCheckedAsync(transport, CoopNativeFrames.ToOp39Frame(
                            CoopNativeFrames.EncodeAction27Query()), ct).ConfigureAwait(false);
                        var grant = CoopNativeFrames.DecodeAction27QueryReply(query.Payload);
                        if (trace is not null && tracedGrant != (query.Offset, grant))
                        {
                            trace(string.Create(CultureInfo.InvariantCulture,
                                $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"action27.query\",\"pid\":{forgePid},\"creation\":{forgeCreation}," +
                                $"\"phase\":\"{target.Phase}\",\"coopGen\":{target.RoomCoopGen},\"expectedParty\":\"{target.ActiveGrantPartyGuid:D}\"," +
                                $"\"scope\":{query.Offset},\"error\":{grant.Error},\"highestLease\":{grant.HighestLeaseId},\"lease\":{grant.ActiveLeaseId}," +
                                $"\"identityRevision\":{grant.ActiveIdentityRevision},\"party\":\"{grant.ActiveLobbyGuid:D}\"," +
                                $"\"revision\":{grant.ActiveRevision},\"nonce\":{grant.ActiveNonce}}}"));
                            tracedGrant = (query.Offset, grant);
                        }
                        var epReply = await ExchangeCheckedAsync(transport,
                            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe(tracedHistorySequence)), ct)
                            .ConfigureAwait(false);
                        var ep = CoopNativeFrames.DecodeAction26Observation(epReply.Payload);
                        TraceEndpoint(target, epReply, ep);
                        var sampleValid = ep.Error == CoopNativeFrames.ErrorSuccess && ep.Current.ReadError == CoopNativeFrames.ErrorSuccess;
                        var currentCoreParty = sampleValid && ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore
                            ? ep.Current.LobbyGuid : Guid.Empty;
                        var localGrant = query.Offset == CoopNativeFrames.LobbyGrantLocalStandbyFlag;
                        var belongsToForge = grant.ActiveLeaseId != 0 && grant.ActiveXuid == xuid && grant.ActiveIdentityRevision == idRev;
                        var grantCoversCurrentParty = belongsToForge && currentCoreParty != Guid.Empty && grant.ActiveLobbyGuid == currentCoreParty;
                        var keepRoomGrant = target.PersistentRoomSwitch is { } pendingRejoin &&
                            grantCoversCurrentParty && pendingRejoin.TargetPartyGuid == currentCoreParty;
                        if (belongsToForge && (localGrant
                                ? Array.IndexOf(target.RetiredRoomPartyGuids, grant.ActiveLobbyGuid) >= 0 ||
                                  target.ActiveGrantPartyGuid == Guid.Empty && !grantCoversCurrentParty
                                : !keepRoomGrant))
                        {
                            var revoked = await ExchangeCheckedAsync(transport, CoopNativeFrames.ToOp39Frame(
                                CoopNativeFrames.EncodeAction27Revoke(xuid, idRev, grant.ActiveLeaseId)), ct).ConfigureAwait(false);
                            trace?.Invoke(string.Create(CultureInfo.InvariantCulture,
                                $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"action27.revoke\",\"pid\":{forgePid},\"creation\":{forgeCreation}," +
                                $"\"phase\":\"{target.Phase}\",\"coopGen\":{target.RoomCoopGen},\"lease\":{grant.ActiveLeaseId}," +
                                $"\"party\":\"{grant.ActiveLobbyGuid:D}\",\"error\":{revoked.Error}}}"));
                            lastUploadedScope = (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
                            lastLobbyUploadTicks = 0;
                        }

                        if (sampleValid)
                        {
                            if (retiredLeave is { } retired &&
                                ep.Current.LobbyGuid == retired.SourceRoomPartyGuid &&
                                target.PersistentRoomSwitch?.TargetPartyGuid != ep.Current.LobbyGuid &&
                                Array.IndexOf(target.RetiredRoomPartyGuids, ep.Current.LobbyGuid) >= 0 &&
                                await ExecuteStandbyReturnSwitchAsync(
                                    transport, xuid, idRev, retired.SourceRoomPartyGuid, retired.SourceRoomNonce,
                                    retired.SourceRoomRevision, retired.SourceRoomSnapshotBytes, retired.KnownStandbyPartyGuid,
                                    target.RetiredRoomPartyGuids, ct, destinationParty: retired.DestinationPartyGuid)
                                    .ConfigureAwait(false) is { } recovered)
                            {
                                if (recovered != Guid.Empty)
                                    await actor.PostCoopEventAsync(
                                        new LocalPartyObservedEvent(forgePid, forgeCreation, recovered, xuid, idRev), ct)
                                        .ConfigureAwait(false);
                                lastUploadedScope = (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
                                continue;
                            }

                            if (target.PersistentRoomSwitch is { } rejoin &&
                                currentCoreParty != Guid.Empty &&
                                (currentCoreParty == target.SharedPartyGuid ||
                                 Array.IndexOf(target.RetiredRoomPartyGuids, currentCoreParty) < 0 &&
                                 (!ep.Current.Connected || currentCoreParty == target.KnownOwnedStandbyPartyGuid ||
                                  localGrant && grantCoversCurrentParty)) &&
                                (rejoinFailedAt is null || timeProvider.GetElapsedTime(rejoinFailedAt.Value) >= rejoinBackoff) &&
                                await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false))
                            {
                                var rejoinSource = ep.Current.LobbyGuid;
                                if (rejoinSource != target.KnownOwnedStandbyPartyGuid)
                                {
                                    rejoin = rejoin with
                                    {
                                        LocalSourceNonce = 1, LocalSourceRevision = 1, LocalSourceSnapshotBytes = null,
                                    };
                                }

                                var (completed, uploadedRev) = await ExecuteRoomSwitchActionInLoopAsync(
                                    forgePid, forgeCreation, controller, transport, xuid, idRev, rejoin,
                                    lobbyLeaseRenewal, ct, rejoinSource).ConfigureAwait(false);
                                lastUploadedScope = completed ? CoopNativeFrames.CoopLobbyGrantScope.RoomBound :
                                    (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
                                lastUploadedParty = completed ? controller.CurrentTarget?.SharedPartyGuid ?? Guid.Empty : Guid.Empty;
                                lastUploadedRev = uploadedRev;
                                lastLobbyUploadTicks = completed ? timeProvider.GetTimestamp() : 0;
                                rejoinFailedAt = completed ? null : timeProvider.GetTimestamp();
                                rejoinBackoff = completed ? TimeSpan.Zero :
                                    TimeSpan.FromMilliseconds(Math.Clamp(rejoinBackoff.TotalMilliseconds * 2, 500, 2000));
                                continue;
                            }

                            var departedLocalCoreLobby =
                                target.ActiveGrantPartyGuid != Guid.Empty &&
                                (ep.Current.ProviderKind != CoopNativeFrames.LobbyProviderCore ||
                                 ep.Current.LobbyGuid != target.ActiveGrantPartyGuid &&
                                 (target.LocalLeaveObserved || ep.Current.LobbyGuid == Guid.Empty &&
                                  !(ep.Current.Requested || ep.Current.Connecting || ep.Current.JoinPending)));

                            if (departedLocalCoreLobby)
                            {
                                clearedLocalParty = true;
                                WriteEndpointSample("action26.clearing-local", target, ep, ep.Sequence, ep.Current);
                                await RevokeActiveLobbyGrantForPartyQuietlyAsync(
                                    transport, xuid, idRev, target.ActiveGrantPartyGuid, ct).ConfigureAwait(false);
                                lastUploadedScope = (CoopNativeFrames.CoopLobbyGrantScope)uint.MaxValue;
                                lastUploadedParty = Guid.Empty;
                                lastUploadedRev = -1;
                                lastLobbyUploadTicks = 0;
                                await actor.PostCoopEventAsync(
                                    new LocalPartyClearedEvent(forgePid, forgeCreation, target.ActiveGrantPartyGuid),
                                    ct).ConfigureAwait(false);

                                if (ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                                    ep.Current.LobbyGuid != Guid.Empty &&
                                    ep.Current.LobbyGuid != target.SharedPartyGuid &&
                                    !Array.Exists(target.RetiredRoomPartyGuids, g => g == ep.Current.LobbyGuid) &&
                                    !ep.Current.Connected)
                                {
                                    await actor.PostCoopEventAsync(
                                        new LocalPartyObservedEvent(forgePid, forgeCreation, ep.Current.LobbyGuid, xuid, idRev),
                                        ct).ConfigureAwait(false);
                                }
                            }
                            else if (ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                                     ep.Current.LobbyGuid != Guid.Empty &&
                                     ep.Current.LobbyGuid != target.SharedPartyGuid &&
                                     !Array.Exists(target.RetiredRoomPartyGuids, g => g == ep.Current.LobbyGuid))
                            {
                                var ownedCandidate = (target.ActiveGrantPartyGuid == Guid.Empty && !ep.Current.Connected) ||
                                                     ep.Current.LobbyGuid == target.ActiveGrantPartyGuid ||
                                                     ep.Current.LobbyGuid == target.KnownOwnedStandbyPartyGuid;
                                if (ownedCandidate && ep.Current.LobbyGuid != target.ActiveGrantPartyGuid)
                                {
                                    await actor.PostCoopEventAsync(
                                        new LocalPartyObservedEvent(forgePid, forgeCreation, ep.Current.LobbyGuid, xuid, idRev),
                                        ct).ConfigureAwait(false);
                                }
                            }
                        }
                    }

                    // 1. Mission changes and periodic Action 34 renewal consume the current game grant
                    //    BEFORE Action 27 so transient Action 27/op12/TMS waits cannot starve mission advances
                    //    and a rebound mission grant uploads ahead of Action 27 (FT-GS-01).
                    if (controller.CurrentTarget is { InRoomScope: true, Phase: CoopClientPhase.InDedicatedMatch, ActiveGameGrant: { } gameGrant } grantTarget)
                    {
                        var gameScope = (grantTarget.RoomCoopGen, gameGrant.MatchGeneration, gameGrant.GameId);
                        if (gameScope != gameGrantScope)
                        {
                            gameGrantScope = gameScope;
                            lastGameRevision = gameGrant.Revision;
                            // The initial handoff already performed revision 1. A mission push
                            // can win the race with the first iteration for this grant.
                            lastGameMission = gameGrant.NativeHandoffMissionGeneration;
                            lastGameRenewTicks = timeProvider.GetTimestamp();
                        }
                        if (gameGrant.MissionGeneration > lastGameMission ||
                            timeProvider.GetElapsedTime(lastGameRenewTicks) >= DefaultGameLeaseRenewal)
                        {
                            var nextRevision = checked(Math.Max(lastGameRevision, gameGrant.Revision) + 1);
                            var renewedLease = await UploadGameSessionGrantAsync(
                                transport, xuid, idRev, gameGrant.GameId, nextRevision,
                                gameGrant.Scid, gameGrant.TemplateName, gameGrant.SessionName,
                                gameGrant.SnapshotBytes, ct).ConfigureAwait(false);
                            lastGameRevision = nextRevision;
                            lastGameMission = gameGrant.MissionGeneration;
                            lastGameRenewTicks = timeProvider.GetTimestamp();
                            var current = controller.CurrentTarget;
                            if (current?.RoomCoopGen == grantTarget.RoomCoopGen &&
                                current.ActiveGameGrant?.MatchGeneration == gameGrant.MatchGeneration)
                                await actor.PostCoopEventAsync(
                                    new GameGrantLeaseRenewedEvent(grantTarget.RoomCoopGen, gameGrant.MatchGeneration, renewedLease, nextRevision), ct)
                                    .ConfigureAwait(false);
                            // Leave or post-match teardown owns this exact game and will revoke the current
                            // matching lease after Action 3, including a renewal that crossed the transition.
                        }
                    }

                    // 2. Single-writer Action 27 upload + periodic lease renewal (RoomBound — incl. during TLS reconnect — OR LocalStandby)
                    var scopeOrPartyChanged = target.GrantScope != lastUploadedScope ||
                                              target.ActiveGrantPartyGuid != lastUploadedParty;
                    if (!clearedLocalParty && target.Phase != CoopClientPhase.ArmingHandoff &&
                        target.LobbySnapshotBytes is { Length: > 0 } snapBytes &&
                        target.ActiveGrantPartyGuid != Guid.Empty &&
                        (scopeOrPartyChanged ||
                         target.SnapshotRevision > lastUploadedRev ||
                         lastLobbyUploadTicks == 0 ||
                         timeProvider.GetElapsedTime(lastLobbyUploadTicks) >= lobbyLeaseRenewal))
                    {
                        if (target.InRoomScope && target.Phase == CoopClientPhase.InDedicatedMatch && SnapshotClearsGameSession(snapBytes))
                        {
                            if (await ShouldHoldClearGameAction27Async(transport, ct).ConfigureAwait(false))
                            {
                                pgcrHoldStartedTicks ??= nowTicks;
                                if (timeProvider.GetElapsedTime(pgcrHoldStartedTicks.Value) < pgcrHoldTimeout)
                                {
                                    holdingForPgcr = true;
                                }
                            }
                            else
                            {
                                pgcrHoldStartedTicks = null;
                            }
                        }
                        else
                        {
                            pgcrHoldStartedTicks = null;
                        }

                        if (!holdingForPgcr)
                        {
                            // 4P-P1-2 guards cold-boot menuPhase < 4 in InRoomLobby; once InDedicatedMatch,
                            // non-leader guests are in the campaign world (inCampaignWorld=true / lifecycleState=3)
                            // and MUST keep renewing Action 27 so the 60s CoopLobbyGrant never expires into closeHolder.
                            var menuPhaseReady = !target.InRoomScope ||
                                                 target.IsLeader ||
                                                 target.Phase == CoopClientPhase.InDedicatedMatch ||
                                                 !SnapshotRequiresCampaignMenuPhase(snapBytes) ||
                                                 await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false);
                            if (menuPhaseReady)
                            {
                                if (target.WaitBeforeLobbyUpload is { IsCompleted: false } tmsBarrier)
                                {
                                    try
                                    {
                                        await tmsBarrier.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                                    catch (TimeoutException) { }
                                    catch { }
                                }

                                var rev = CoopNativeFrames.RequireValidAction27Revision(Math.Max(1L, target.SnapshotRevision));
                                var uploadedLease = await UploadLobbyGrantAsync(
                                    transport, xuid, idRev, target.ActivationNonce, rev,
                                    target.ActiveGrantPartyGuid, snapBytes, target.GrantScope, ct).ConfigureAwait(false);
                                trace?.Invoke(string.Create(CultureInfo.InvariantCulture,
                                    $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"action27.upload\",\"pid\":{forgePid},\"creation\":{forgeCreation}," +
                                    $"\"phase\":\"{target.Phase}\",\"coopGen\":{target.RoomCoopGen},\"scope\":\"{target.GrantScope}\"," +
                                    $"\"party\":\"{target.ActiveGrantPartyGuid:D}\",\"lease\":{uploadedLease},\"requestedRevision\":{rev}}}"));
                                lastUploadedScope = target.GrantScope;
                                lastUploadedParty = target.ActiveGrantPartyGuid;
                                lastUploadedRev = target.SnapshotRevision;
                                lastLobbyUploadTicks = timeProvider.GetTimestamp();
                            }
                        }
                    }
                    else if (target.Phase != CoopClientPhase.InDedicatedMatch)
                    {
                        pgcrHoldStartedTicks = null;
                    }

                    // 3. Single Action 28 mailbox consumer.
                    //    During brief TLS reconnect while InRoomScope, HOLD Action 28 consumption so SharedParty
                    //    commands are NEVER misrouted to LocalLobbyState and survive cleanly until TLS rebinds!
                    if (!target.InRoomScope || target.HasLiveRoomPeer)
                    {
                        for (var burst = 0; burst < 16 && !ct.IsCancellationRequested; burst++)
                        {
                            var mbReply = await ExchangeCheckedAsync(
                                transport,
                                CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction28ReadMailbox(controller.MailboxCursor)),
                                ct).ConfigureAwait(false);
                            var batch = CoopNativeFrames.DecodeAction28Mailbox(mbReply.Payload);
                            if (batch.Error != CoopNativeFrames.ErrorSuccess || batch.Entries.Length == 0)
                            {
                                break;
                            }

                            drainedAny = true;
                            // Advance cursor BEFORE remote RPC so a lost SubmitMailbox ACK does not auto-replay
                            // (explicit uncertain-submit semantics; Host has no Action 28 sequence dedup).
                            controller.MailboxCursor = batch.NextSequence;

                            if (target.InRoomScope && target.Peer is { IsClosed: false } roomPeer &&
                                !string.IsNullOrEmpty(target.ConnectionInstanceId))
                            {
                                var roomEntries = FilterMailboxEntriesForParty(batch.Entries, target.SharedPartyGuid);
                                var leftRoomLobby = false;
                                if (roomEntries.Length > 0)
                                {
                                    var submitted = await roomPeer.SubmitMailboxAsync(
                                        new SubmitMailboxRequest(target.ConnectionInstanceId, roomEntries), ct).ConfigureAwait(false);
                                    if (submitted.NativeLobbySnapshotBody is { Length: > 0 })
                                    {
                                        await actor.PostCoopEventAsync(
                                            new MailboxSnapshotEvent(target.RoomCoopGen, submitted.RoomRevision, submitted.NativeLobbySnapshotBody), ct)
                                            .ConfigureAwait(false);
                                    }
                                    leftRoomLobby = target.Phase == CoopClientPhase.InRoomLobby &&
                                        submitted.Receipts.Any(static r => r.Applied && r.Subject == "LeaveLobby");
                                    if (leftRoomLobby)
                                    {
                                        await actor.PostCoopEventAsync(
                                            new NativeLobbyDepartedEvent(target.RoomCoopGen, forgePid, forgeCreation, null), ct)
                                            .ConfigureAwait(false);
                                    }
                                }

                                var localOnly = ExcludeMailboxEntriesForParties(batch.Entries, target.SharedPartyGuid, target.RetiredRoomPartyGuids);
                                if (localOnly.Length > 0)
                                {
                                    await actor.PostCoopEventAsync(
                                        new LocalMailboxBatchEvent(forgePid, forgeCreation, localOnly), ct).ConfigureAwait(false);
                                }
                                if (leftRoomLobby) break;
                            }
                            else
                            {
                                var localFiltered = ExcludeMailboxEntriesForParties(batch.Entries, target.SharedPartyGuid, target.RetiredRoomPartyGuids);
                                if (localFiltered.Length > 0)
                                {
                                    await actor.PostCoopEventAsync(
                                        new LocalMailboxBatchEvent(forgePid, forgeCreation, localFiltered), ct).ConfigureAwait(false);
                                }
                            }
                        }
                    }

                    // 3.5. Periodic (~1s) Action 26 health check while InRoomLobby with live peer
                    if (target.HasLiveRoomPeer &&
                        !drainedAny &&
                        target.Phase == CoopClientPhase.InRoomLobby &&
                        target.SharedPartyGuid != Guid.Empty &&
                        target.Peer is { IsClosed: false } healthPeer &&
                        !string.IsNullOrEmpty(target.ConnectionInstanceId) &&
                        timeProvider.GetElapsedTime(lastEndpointCheckTicks) >= DefaultEndpointCheckInterval)
                    {
                        lastEndpointCheckTicks = timeProvider.GetTimestamp();
                        var epReply = await ExchangeCheckedAsync(
                            transport,
                            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe(tracedHistorySequence)),
                            ct).ConfigureAwait(false);
                        var ep = CoopNativeFrames.DecodeAction26Observation(epReply.Payload);
                        TraceEndpoint(target, epReply, ep);

                        var frontendSafe = !target.WatchRoomDeparture ||
                            (ep.Current.ProviderKind != CoopNativeFrames.LobbyProviderOffline &&
                             await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false));
                        var movedParty = ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                            ep.Current.LobbyGuid != Guid.Empty &&
                            ep.Current.LobbyGuid != target.SharedPartyGuid;
                        var departed = movedParty || !frontendSafe;
                        var ready = !departed && ep.Error == 0 && IsConnectedParty(ep.Current, target.SharedPartyGuid);
                        if (!ready || target.NeedsLobbyReport)
                        {
                            _ = await healthPeer.ReportNativeLobbyStateAsync(new ReportNativeLobbyStateRequest(
                                target.ConnectionInstanceId, 1UL, forgePid, forgeCreation, idRev,
                                ep.Current.ProviderKind, ep.Current.LobbyGuid, ep.Current.Generation,
                                ep.Current.Connected, ep.Current.ReadError, ep.Current.Connecting, ep.Current.Recovery,
                                FrontendSafe: frontendSafe, InCoreLobbyReady: ready,
                                Reason: ready ? null : departed ? "PARTY_DEPARTED" : "NATIVE_LOBBY_DEGRADED"), ct).ConfigureAwait(false);
                            if (departed)
                            {
                                await actor.PostCoopEventAsync(
                                    new NativeLobbyDepartedEvent(target.RoomCoopGen, forgePid, forgeCreation,
                                        movedParty && !ep.Current.Connected ? ep.Current.LobbyGuid : null), ct)
                                    .ConfigureAwait(false);
                                continue;
                            }
                        }
                    }

                    // 4. Periodic op 49 Action 6 dirty slot push-back while InRoomLobby
                    if (target.HasLiveRoomPeer &&
                        target.Phase == CoopClientPhase.InRoomLobby &&
                        target.Peer is { IsClosed: false } &&
                        target.TmsSync is { IsConfigured: true } &&
                        (lastTmsPollTicks == 0 || timeProvider.GetElapsedTime(lastTmsPollTicks) >= tmsPollInterval))
                    {
                        lastTmsPollTicks = nowTicks;
                        await actor.PostCoopEventAsync(new TmsPollDue(target.RoomCoopGen, transport), ct).ConfigureAwait(false);
                    }

                    if (drainedAny)
                    {
                        continue;
                    }

                    var delay = holdingForPgcr
                        ? postMatchPoll
                        : target.Phase is CoopClientPhase.InDedicatedMatch or CoopClientPhase.ArmingHandoff
                            ? matchIdle
                            : lobbyIdle;
                    await controller.WaitWakeOrDelayAsync(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ForgeSuspendedException)
                {
                    await DelayQuietlyAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or ForgeOperationException)
                {
                    trace?.Invoke(string.Create(CultureInfo.InvariantCulture,
                        $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"agent.native-lobby-error\",\"pid\":{forgePid},\"creation\":{forgeCreation}," +
                        $"\"phase\":\"{target.Phase}\",\"coopGen\":{target.RoomCoopGen},\"party\":\"{target.ActiveGrantPartyGuid:D}\"," +
                        $"\"error\":\"{JsonEncodedText.Encode(ex is ForgeOperationException operation ? operation.Code : ex.GetType().Name)}\"," +
                        $"\"detail\":\"{JsonEncodedText.Encode(ex.Message)}\"}}"));
                    if (transport.ProcessHasExited || ct.IsCancellationRequested)
                    {
                        break;
                    }
                    await DelayQuietlyAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (controller.CurrentTarget?.PendingLeaveSwitch is { } leave)
                leave.Completed.TrySetResult(leave.Finish(transport.ProcessHasExited
                    ? LeaveSwitchTerminal.ProcessExited : LeaveSwitchTerminal.Unconfirmed));
            if (controller.CurrentTarget?.PendingRoomSwitch?.Native is { } native)
            {
                var failure = new ForgeOperationException("COOP_NATIVE_EXECUTOR_STOPPED",
                    "The Forge native executor stopped before the party switch settled.");
                native.Result.TrySetException(failure);
                if (transport.ProcessHasExited)
                    native.Drained.TrySetResult(null);
                else
                    native.Drained.TrySetException(failure);
            }
        }
    }

    private async Task<(bool Succeeded, long UploadedRevision)> ExecuteRoomSwitchActionInLoopAsync(
        int forgePid,
        long forgeCreation,
        NativeLoopController controller,
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        PendingRoomSwitchAction action,
        TimeSpan lobbyLeaseRenewal,
        CancellationToken ct,
        Guid rejoinSourceParty = default)
    {
        var native = action.Native;
        var requestCancellation = native?.Cancellation ?? CancellationToken.None;
        bool IsStillActive() => !ct.IsCancellationRequested &&
                                !transport.ProcessHasExited &&
                                (native is null
                                    ? action.SameRoomBinding(controller.CurrentTarget?.PersistentRoomSwitch)
                                    : controller.CurrentTarget?.PendingRoomSwitch?.ActionId == action.ActionId);

        var currentRoomBytes = action.InitialSnapshotBytes ?? [];
        var currentRoomRev = 0u;
        var currentRoomLogicalRev = 0L;
        var switchStarted = false;
        var committed = false;
        Exception? unconfirmed = null;

        try
        {
            // Drain pre-switch mailbox entries cleanly before Action 35/36 so historical retired LeaveLobby
            // from an earlier room visit is never replayed, while live local entries stay routed to LocalLobbyState.
            for (var page = 0; page < 16 && IsStillActive() && !requestCancellation.IsCancellationRequested; page++)
            {
                var preMb = await ExchangeCheckedAsync(
                    transport,
                    CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction28ReadMailbox(controller.MailboxCursor)),
                    ct).ConfigureAwait(false);
                var preBatch = CoopNativeFrames.DecodeAction28Mailbox(preMb.Payload);
                if (preBatch.Error != CoopNativeFrames.ErrorSuccess || preBatch.Entries.Length == 0 || preBatch.NextSequence <= controller.MailboxCursor)
                {
                    break;
                }

                controller.MailboxCursor = preBatch.NextSequence;
                var retired = controller.CurrentTarget?.RetiredRoomPartyGuids ?? Array.Empty<Guid>();
                var localPre = ExcludeMailboxEntriesForParties(preBatch.Entries, action.TargetPartyGuid, retired);
                if (localPre.Length > 0)
                {
                    await actor.PostCoopEventAsync(
                        new LocalMailboxBatchEvent(forgePid, forgeCreation, localPre), ct).ConfigureAwait(false);
                }
            }

            if (!IsStillActive())
            {
                return (false, -1);
            }
            requestCancellation.ThrowIfCancellationRequested();

            if (native is null && (action.NeedsIdentityBinding || action.TargetPartyGuid == Guid.Empty ||
                                   action.TargetActivationNonce <= 0 || currentRoomBytes.Length == 0))
            {
                await InitializeLobbyTmsAsync(controller.CurrentTarget?.TmsSync, transport, forgePid, forgeCreation, xuid, ct).ConfigureAwait(false);
                if (!IsStillActive()) return (false, -1);
                _ = await action.Peer.BindForgeIdentityAsync(new BindForgeIdentityRequest(
                    forgePid, forgeCreation, xuid.ToString(CultureInfo.InvariantCulture), idRev, 1UL), ct)
                    .ConfigureAwait(false);
                var room = await action.Peer.RequestRoomStateAsync(new RequestRoomStateRequest(action.ConnectionInstanceId), ct)
                    .ConfigureAwait(false);
                if (!IsStillActive() || room.RoomPhase != CoopRoomPhase.OpenLobby ||
                    room.ConnectionInstanceId != action.ConnectionInstanceId ||
                    room.SharedPartyGuid == Guid.Empty || room.ClientActivationNonce is not > 0 ||
                    room.NativeLobbySnapshotBody is not { Length: > 0 } authoritative ||
                    (action.TargetPartyGuid != Guid.Empty && room.SharedPartyGuid != action.TargetPartyGuid))
                    return (false, -1);

                action = action with { TargetPartyGuid = room.SharedPartyGuid, TargetActivationNonce = room.ClientActivationNonce.Value,
                    InitialSnapshotRevision = room.RoomRevision };
                currentRoomBytes = authoritative;
            }

            currentRoomLogicalRev = Math.Max(1L, action.InitialSnapshotRevision);
            currentRoomRev = CoopNativeFrames.RequireValidAction27Revision(currentRoomLogicalRev);

            // 1. Switch CoreLobby onto targetPartyGuid (Action 26/27/35/36), preserving Action 35 source lease until answered.
            // An explicit join drains a submitted Action 36. A superseded automatic rejoin yields
            // after its current exchange, and the process loop observes any late native departure.
            _ = await SwitchNativePartyAsync(
                transport: transport,
                xuid: xuid,
                idRev: idRev,
                sourceScope: CoopNativeFrames.CoopLobbyGrantScope.LocalStandby,
                sourceNonce: action.LocalSourceNonce,
                sourceRevision: action.LocalSourceRevision,
                sourceSnapshotBytes: action.LocalSourceSnapshotBytes,
                targetScope: CoopNativeFrames.CoopLobbyGrantScope.RoomBound,
                targetNonce: action.TargetActivationNonce,
                targetPartyGuid: action.TargetPartyGuid,
                targetLobbySnapshotBytes: currentRoomBytes,
                targetLobbyRevision: currentRoomRev,
                ct: ct,
                shouldAbort: () => !IsStillActive(),
                requestCancellation: requestCancellation,
                requiredSourceParty: rejoinSourceParty,
                onTargetMutation: () => switchStarted = true).ConfigureAwait(false);

            requestCancellation.ThrowIfCancellationRequested();
            var lastUploadTicks = timeProvider.GetTimestamp();

            // 2. Keep the single Action 28/27 pump running continuously until CoreLobby reaches Connected=true!
            CoopLobbyEndpointReply epCheck = default!;
            var connectDeadline = timeProvider.GetTimestamp();
            var maxConnectWait = TimeSpan.FromSeconds(15);
            while (IsStillActive() && !requestCancellation.IsCancellationRequested)
            {
                // Adopt any fresher room snapshot pushed by Host onto controller target.
                var liveTarget = controller.CurrentTarget;
                var pushedBytes = native is null ? liveTarget?.PersistentRoomSwitch?.InitialSnapshotBytes : liveTarget?.LobbySnapshotBytes;
                var pushedRevision = native is null ? liveTarget?.PersistentRoomSwitch?.InitialSnapshotRevision : liveTarget?.SnapshotRevision;
                if (liveTarget?.SharedPartyGuid == action.TargetPartyGuid &&
                    pushedBytes is { Length: > 0 } && pushedRevision is { } logicalRev && logicalRev > currentRoomLogicalRev)
                {
                    var pushedRev = CoopNativeFrames.RequireValidAction27Revision(logicalRev);
                    _ = await UploadLobbyGrantAsync(
                        transport, xuid, idRev, action.TargetActivationNonce, pushedRev,
                        action.TargetPartyGuid, pushedBytes, CoopNativeFrames.CoopLobbyGrantScope.RoomBound, ct)
                        .ConfigureAwait(false);
                    currentRoomBytes = pushedBytes;
                    currentRoomRev = pushedRev;
                    currentRoomLogicalRev = logicalRev;
                    lastUploadTicks = timeProvider.GetTimestamp();
                }
                else if (timeProvider.GetElapsedTime(lastUploadTicks) >= lobbyLeaseRenewal)
                {
                    _ = await UploadLobbyGrantAsync(
                        transport, xuid, idRev, action.TargetActivationNonce, currentRoomRev,
                        action.TargetPartyGuid, currentRoomBytes, CoopNativeFrames.CoopLobbyGrantScope.RoomBound, ct)
                        .ConfigureAwait(false);
                    lastUploadTicks = timeProvider.GetTimestamp();
                }

                for (var burst = 0; burst < 8 && IsStillActive(); burst++)
                {
                    var mbReply = await ExchangeCheckedAsync(
                        transport,
                        CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction28ReadMailbox(controller.MailboxCursor)),
                        ct).ConfigureAwait(false);
                    var batch = CoopNativeFrames.DecodeAction28Mailbox(mbReply.Payload);
                    if (batch.Error != CoopNativeFrames.ErrorSuccess || batch.Entries.Length == 0)
                    {
                        break;
                    }

                    controller.MailboxCursor = batch.NextSequence;
                    var relevant = FilterMailboxEntriesForParty(batch.Entries, action.TargetPartyGuid);
                    if (relevant.Length > 0)
                    {
                        var submitted = await action.Peer.SubmitMailboxAsync(
                            new SubmitMailboxRequest(action.ConnectionInstanceId, relevant), ct).ConfigureAwait(false);
                        if (submitted.NativeLobbySnapshotBody is { Length: > 0 } updatedBody)
                        {
                            await actor.PostCoopEventAsync(
                                new MailboxSnapshotEvent(action.CoopGen, submitted.RoomRevision, updatedBody), ct)
                                .ConfigureAwait(false);
                            var nextRev = CoopNativeFrames.RequireValidAction27Revision(Math.Max(1L, submitted.RoomRevision));
                            if (nextRev > currentRoomRev)
                            {
                                _ = await UploadLobbyGrantAsync(
                                    transport, xuid, idRev, action.TargetActivationNonce, nextRev,
                                    action.TargetPartyGuid, updatedBody, CoopNativeFrames.CoopLobbyGrantScope.RoomBound, ct)
                                    .ConfigureAwait(false);
                                currentRoomRev = nextRev;
                                currentRoomLogicalRev = Math.Max(currentRoomLogicalRev, submitted.RoomRevision);
                                currentRoomBytes = updatedBody;
                                lastUploadTicks = timeProvider.GetTimestamp();
                            }
                        }
                    }
                }

                if (!IsStillActive())
                {
                    return (false, -1);
                }

                var epCheckFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
                epCheck = CoopNativeFrames.DecodeAction26Observation(epCheckFrame.Payload);

                var connectedNow = epCheck.Error == 0 &&
                                   epCheck.Current.ReadError == 0 &&
                                   epCheck.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                                   epCheck.Current.LobbyGuid == action.TargetPartyGuid &&
                                   epCheck.Current.Connected &&
                                   !epCheck.Current.Connecting &&
                                   !epCheck.Current.Recovery;
                if (connectedNow)
                {
                    break;
                }

                if (epCheck.Error == 0 &&
                    epCheck.Current.ReadError == 0 &&
                    epCheck.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                    epCheck.Current.LobbyGuid != Guid.Empty &&
                    epCheck.Current.LobbyGuid != action.TargetPartyGuid)
                {
                    break;
                }

                if (timeProvider.GetElapsedTime(connectDeadline) >= maxConnectWait)
                {
                    break;
                }

                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }

            if (!IsStillActive())
            {
                return (false, -1);
            }
            requestCancellation.ThrowIfCancellationRequested();

            // 3. Re-verify live op 12 safe frontend and submit authoritative native evidence to Host.
            var frontendSafe = await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false);
            var nativeReady = epCheck.Error == 0 &&
                              epCheck.Current.ReadError == 0 &&
                              epCheck.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                              epCheck.Current.LobbyGuid == action.TargetPartyGuid &&
                              epCheck.Current.Connected &&
                              !epCheck.Current.Connecting &&
                              !epCheck.Current.Recovery &&
                              frontendSafe;

            var evidence = new ReportNativeLobbyStateRequest(
                ConnectionInstanceId: action.ConnectionInstanceId,
                AdmissionGeneration: 1UL,
                ForgePid: forgePid,
                ForgeCreationFileTime: forgeCreation,
                IdentityRevision: idRev,
                ProviderKind: epCheck.Current.ProviderKind,
                PartyGuid: epCheck.Current.LobbyGuid,
                CoreLobbyGeneration: epCheck.Current.Generation,
                Connected: epCheck.Current.Connected,
                ReadError: epCheck.Current.ReadError,
                Connecting: epCheck.Current.Connecting,
                Recovery: epCheck.Current.Recovery,
                FrontendSafe: frontendSafe,
                InCoreLobbyReady: nativeReady);

            if (!IsStillActive())
                return (false, -1);
            requestCancellation.ThrowIfCancellationRequested();
            if (!nativeReady)
            {
                _ = await action.Peer.ReportNativeLobbyStateAsync(evidence, ct).ConfigureAwait(false);
                throw new ForgeOperationException("COOP_NATIVE_LOBBY_NOT_CONNECTED",
                    $"CoreLobby on {action.TargetPartyGuid:D} did not confirm connected safe frontend (connected={epCheck.Current.Connected}, connecting={epCheck.Current.Connecting}, recovery={epCheck.Current.Recovery}, readError={epCheck.Current.ReadError}, frontendSafe={frontendSafe}).");
            }

            if (native is null)
            {
                var restored = new PersistentRoomRestoredEvent(forgePid, forgeCreation, action);
                committed = await actor.TryPostCoopEventAsync(restored, ct).ConfigureAwait(false) &&
                            await restored.Applied.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else if (native.Result.TrySetResult(new JoinSquadResult(action.Join!, action.ActionId, forgePid, forgeCreation, action.TargetPartyGuid)))
                committed = await native.Commit.Task.WaitAsync(ct).ConfigureAwait(false);
            if (committed)
                _ = await action.Peer.ReportNativeLobbyStateAsync(evidence, ct).ConfigureAwait(false);
            return committed ? (true, currentRoomLogicalRev) : (false, -1);
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested || ct.IsCancellationRequested || !IsStillActive())
        {
            return (false, -1);
        }
        catch (Exception ex)
        {
            if (ex is ForgeOperationException { Code: "COOP_LAN_JOIN_TIMEOUT" } || transport.IsFaulted)
                unconfirmed = ex;
            if (!requestCancellation.IsCancellationRequested)
                native?.Result.TrySetException(ex is ForgeOperationException ? ex :
                    new ForgeOperationException("COOP_PARTY_SWITCH_FAILED", ex.Message));
            if (native is null)
                actor.NativeLobbyTrace?.Invoke(string.Create(CultureInfo.InvariantCulture,
                    $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"agent.native-rejoin-error\",\"pid\":{forgePid}," +
                    $"\"creation\":{forgeCreation},\"coopGen\":{action.CoopGen},\"party\":\"{action.TargetPartyGuid:D}\"," +
                    $"\"detail\":\"{JsonEncodedText.Encode(ex.Message)}\"}}"));
            return (false, -1);
        }
        finally
        {
            if (native is not null)
            {
                if (requestCancellation.IsCancellationRequested)
                    native.Result.TrySetCanceled(requestCancellation);
                else if (!native.Result.Task.IsCompleted)
                    native.Result.TrySetException(new ForgeOperationException("COOP_JOIN_SUPERSEDED",
                        "The process or room changed before the native party switch completed."));
                try
                {
                    Guid? standby = null;
                    if (!committed && switchStarted && !transport.ProcessHasExited &&
                        (requestCancellation.IsCancellationRequested || action.Join?.Leave is not null ||
                         Array.IndexOf(controller.CurrentTarget?.RetiredRoomPartyGuids ?? [], action.TargetPartyGuid) >= 0))
                    {
                        if (unconfirmed is not null)
                            throw unconfirmed;
                        standby = await ExecuteStandbyReturnSwitchAsync(
                            transport, xuid, idRev, action.TargetPartyGuid, action.TargetActivationNonce,
                            currentRoomRev, currentRoomBytes, controller.CurrentTarget?.KnownOwnedStandbyPartyGuid ?? Guid.Empty,
                            controller.CurrentTarget?.RetiredRoomPartyGuids ?? [], ct).ConfigureAwait(false);
                        if (standby is null)
                            throw new ForgeOperationException("COOP_JOIN_ROLLBACK_UNCONFIRMED",
                                "Forge did not confirm a local lobby after the co-op party switch.");
                    }
                    native.Drained.TrySetResult(standby);
                }
                catch (Exception ex)
                {
                    if (transport.ProcessHasExited)
                        native.Drained.TrySetResult(null);
                    else
                        native.Drained.TrySetException(ex);
                }
            }
        }
    }

    private async Task<Guid?> ExecuteStandbyReturnSwitchAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        Guid sourceRoomParty,
        int sourceRoomNonce,
        uint sourceRoomRevision,
        byte[]? sourceRoomSnapshotBytes,
        Guid knownStandbyParty,
        Guid[] retiredRoomParties,
        CancellationToken ct,
        CancellationToken requestCancellation = default,
        Guid destinationParty = default)
    {
        if (transport.ProcessHasExited || xuid == 0 || idRev == 0 || sourceRoomParty == Guid.Empty)
        {
            return null;
        }

        var epReply = await ExchangeCheckedAsync(
            transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
        var ep = CoopNativeFrames.DecodeAction26Observation(epReply.Payload);

        if (ep.Error != CoopNativeFrames.ErrorSuccess || ep.Current.ReadError != CoopNativeFrames.ErrorSuccess)
            return null;

        if (HasLeftRoomParty(ep, sourceRoomParty, retiredRoomParties))
        {
            await RevokeActiveLobbyGrantForPartyAsync(transport, xuid, idRev, sourceRoomParty, ct).ConfigureAwait(false);
            // Empty means departure is confirmed without identifying a process-owned standby party.
            return ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore && ep.Current.LobbyGuid == knownStandbyParty
                ? knownStandbyParty : Guid.Empty;
        }

        if (ep.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore && ep.Current.LobbyGuid == sourceRoomParty)
        {
            if (HasPendingTransportDisarm(transport) ||
                !await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false))
                return null;
            var lanReply = await ExchangeCheckedAsync(transport,
                CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction36Observe()), ct,
                permittedError: CoopNativeFrames.ErrorIoPending).ConfigureAwait(false);
            var lan = CoopNativeFrames.DecodeAction36Observation(lanReply.Payload);
            if (lan.Error != CoopNativeFrames.ErrorSuccess || !lan.Latest.SessionReady ||
                lan.Latest.DedicatedGate || lan.Latest.ReadError != CoopNativeFrames.ErrorSuccess ||
                lan.Latest.ProviderKind != CoopNativeFrames.LobbyProviderCore || lan.Latest.LobbyGuid != sourceRoomParty)
                return null;

            var freshStandby = destinationParty;
            while (freshStandby == Guid.Empty || freshStandby == sourceRoomParty ||
                   Array.IndexOf(retiredRoomParties, freshStandby) >= 0)
                freshStandby = Guid.NewGuid();

            var freshLocalState = new LocalLobbyState();
            _ = freshLocalState.BindLocalParty(freshStandby, xuid, idRev);
            var freshLocalBytes = freshLocalState.ProjectSnapshotBytes();

            var confirmed = await SwitchNativePartyAsync(
                transport: transport,
                xuid: xuid,
                idRev: idRev,
                sourceScope: CoopNativeFrames.CoopLobbyGrantScope.RoomBound,
                sourceNonce: sourceRoomNonce,
                sourceRevision: Math.Max(1u, sourceRoomRevision),
                sourceSnapshotBytes: sourceRoomSnapshotBytes,
                targetScope: CoopNativeFrames.CoopLobbyGrantScope.LocalStandby,
                targetNonce: freshLocalState.LocalActivationNonce,
                targetPartyGuid: freshStandby,
                targetLobbySnapshotBytes: freshLocalBytes,
                targetLobbyRevision: 1u,
                ct: ct,
                requireSafeFrontend: false,
                requestCancellation: requestCancellation,
                requiredSourceParty: sourceRoomParty,
                retiredRoomParties: retiredRoomParties).ConfigureAwait(false);
            await RevokeActiveLobbyGrantForPartyAsync(transport, xuid, idRev, sourceRoomParty, ct).ConfigureAwait(false);
            return confirmed.ProviderKind == CoopNativeFrames.LobbyProviderCore && confirmed.LobbyGuid == freshStandby
                ? freshStandby : Guid.Empty;
        }

        return null;
    }

    private static bool HasLeftRoomParty(CoopLobbyEndpointReply endpoint, Guid party, Guid[] retired) =>
        endpoint.Error == CoopNativeFrames.ErrorSuccess && endpoint.Current.ReadError == CoopNativeFrames.ErrorSuccess &&
        (endpoint.Current.ProviderKind is CoopNativeFrames.LobbyProviderOffline or CoopNativeFrames.LobbyProviderNone ||
         endpoint.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore && endpoint.Current.LobbyGuid != Guid.Empty &&
         endpoint.Current.LobbyGuid != party && Array.IndexOf(retired, endpoint.Current.LobbyGuid) < 0);

    private static bool IsConnectedParty(CoopLobbyCoreSampleRecord state, Guid party) =>
        state.ReadError == CoopNativeFrames.ErrorSuccess && state.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
        state.LobbyGuid == party && state.Connected && !state.Connecting && !state.Recovery;

    private static SubmittedMailboxEntry[] ExcludeMailboxEntriesForParties(
        SubmittedMailboxEntry[] entries,
        Guid excludedPrimary,
        Guid[] excludedRetired)
    {
        if (entries.Length == 0 || (excludedPrimary == Guid.Empty && excludedRetired.Length == 0))
            return entries;

        List<SubmittedMailboxEntry>? kept = null;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (TryExtractPartyGuidFromPath(entry.Path, out var pathGuid) &&
                ((excludedPrimary != Guid.Empty && pathGuid == excludedPrimary) ||
                 Array.Exists(excludedRetired, g => g == pathGuid)))
            {
                kept ??= entries.Take(i).ToList();
                continue;
            }

            kept?.Add(entry);
        }

        return kept is null ? entries : kept.ToArray();
    }

    // ------------------------------------------------------------------
    // Native CoreLobby Party Switch (Action 26 / 27 / 35 / 36)
    // ------------------------------------------------------------------

    internal async Task<CoopLobbyCoreSampleRecord> SwitchNativePartyAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        CoopNativeFrames.CoopLobbyGrantScope sourceScope,
        int sourceNonce,
        uint sourceRevision,
        byte[]? sourceSnapshotBytes,
        CoopNativeFrames.CoopLobbyGrantScope targetScope,
        int targetNonce,
        Guid targetPartyGuid,
        byte[] targetLobbySnapshotBytes,
        uint targetLobbyRevision,
        CancellationToken ct,
        bool requireSafeFrontend = true,
        Func<bool>? shouldAbort = null,
        CancellationToken requestCancellation = default,
        Guid requiredSourceParty = default,
        Action? onTargetMutation = null,
        Guid[]? retiredRoomParties = null)
    {
        if (targetPartyGuid == Guid.Empty)
            throw new ArgumentException("Target party GUID must be non-empty.", nameof(targetPartyGuid));
        if (targetLobbySnapshotBytes is not { Length: > 0 })
            throw new ArgumentException("An authoritative target lobby snapshot is required.", nameof(targetLobbySnapshotBytes));

        void ThrowIfAborted()
        {
            ct.ThrowIfCancellationRequested();
            if (shouldAbort is not null && shouldAbort())
            {
                throw new OperationCanceledException("Native party switch action superseded or cancelled.");
            }
        }

        ThrowIfAborted();
        requestCancellation.ThrowIfCancellationRequested();
        if (requireSafeFrontend && !await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false))
        {
            throw new ForgeOperationException("FRONTEND_NOT_READY_FOR_COOP",
                "Forge frontend is not in a safe main-menu/lobby state for CoreLobby party switching.");
        }

        var deadline = timeProvider.GetTimestamp();
        var maxWait = TimeSpan.FromSeconds(45);
        var failedRejections = 0;
        const int maxRejections = 5;
        var seededParty = Guid.Empty;
        var seededAtTicks = 0L;
        var isPersistentRejoin = requiredSourceParty != Guid.Empty &&
                                 targetScope == CoopNativeFrames.CoopLobbyGrantScope.RoomBound;
        if (isPersistentRejoin)
        {
            var observed = await ExchangeCheckedAsync(
                transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction36Observe()), ct).ConfigureAwait(false);
            if (CoopNativeFrames.DecodeAction36Observation(observed.Payload).Error == CoopNativeFrames.ErrorIoPending)
                throw new ForgeOperationException("COOP_PARTY_SWITCH_PENDING", "Forge is still settling the previous native party switch.");
        }

        while (timeProvider.GetElapsedTime(deadline) < maxWait)
        {
            ThrowIfAborted();
            requestCancellation.ThrowIfCancellationRequested();

            var epReply = await ExchangeCheckedAsync(
                transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
            var ep = CoopNativeFrames.DecodeAction26Observation(epReply.Payload);
            if (retiredRoomParties is not null && HasLeftRoomParty(ep, requiredSourceParty, retiredRoomParties))
                return ep.Current;

            // OfflineLobby / uninitialized CoreLobby: wait cleanly without burning retry budget!
            if (ep.Current.ProviderKind != CoopNativeFrames.LobbyProviderCore ||
                ep.Current.LobbyGuid == Guid.Empty)
            {
                if (isPersistentRejoin)
                    throw new ForgeOperationException("FRONTEND_NOT_READY_FOR_COOP", "CoreLobby was unmounted during the automatic rejoin.");
                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
                continue;
            }

            var currentParty = ep.Current.LobbyGuid;
            if (IsConnectedParty(ep.Current, targetPartyGuid))
            {
                onTargetMutation?.Invoke();
                var qAlreadyFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction27Query()), ct).ConfigureAwait(false);
                var qAlready = CoopNativeFrames.DecodeAction27QueryReply(qAlreadyFrame.Payload);
                var effectiveTargetRev = Math.Max(1u, targetLobbyRevision);
                if (targetScope == CoopNativeFrames.CoopLobbyGrantScope.LocalStandby ||
                    !(qAlready.Error == CoopNativeFrames.ErrorSuccess &&
                      qAlreadyFrame.Offset != CoopNativeFrames.LobbyGrantLocalStandbyFlag &&
                      qAlready.ActiveLeaseId != 0 &&
                      qAlready.ActiveLobbyGuid == targetPartyGuid &&
                      qAlready.ActiveXuid == xuid &&
                      qAlready.ActiveIdentityRevision == idRev &&
                      qAlready.ActiveRevision > effectiveTargetRev))
                {
                    _ = await UploadLobbyGrantAsync(
                        transport, xuid, idRev, targetNonce, effectiveTargetRev,
                        targetPartyGuid, targetLobbySnapshotBytes, targetScope, ct).ConfigureAwait(false);
                }
                var confirmedFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
                return CoopNativeFrames.DecodeAction26Observation(confirmedFrame.Payload).Current;
            }

            if (currentParty == targetPartyGuid)
            {
                if (seededParty != currentParty)
                {
                    requestCancellation.ThrowIfCancellationRequested();
                    onTargetMutation?.Invoke();
                    _ = await UploadLobbyGrantAsync(transport, xuid, idRev, targetNonce, targetLobbyRevision,
                        targetPartyGuid, targetLobbySnapshotBytes, targetScope, ct).ConfigureAwait(false);
                    seededParty = currentParty;
                }
                if (isPersistentRejoin)
                    return ep.Current; // The caller pumps Action 28 while the target becomes connected.
                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
                continue;
            }

            if (requiredSourceParty != Guid.Empty && currentParty != requiredSourceParty)
                throw new ForgeOperationException("COOP_LEAVE_CLEANUP_FAILED", "The native source party changed during the leave switch.");

            byte[] ResolveSourceBytes(Guid partyForLocal)
            {
                if (sourceSnapshotBytes is { Length: > 0 })
                    return sourceSnapshotBytes;
                if (retiredRoomParties is not null)
                    throw new ForgeOperationException("COOP_LEAVE_CLEANUP_FAILED", "The retired room party has no authoritative snapshot.");
                var local = new LocalLobbyState();
                _ = local.BindLocalParty(partyForLocal, xuid, idRev);
                return local.ProjectSnapshotBytes();
            }

            if (!ep.Current.Connected)
            {
                if (seededParty != currentParty || timeProvider.GetElapsedTime(seededAtTicks) >= TimeSpan.FromSeconds(5))
                {
                    _ = await UploadLobbyGrantAsync(
                        transport, xuid, idRev, sourceNonce, Math.Max(1u, sourceRevision),
                        currentParty, ResolveSourceBytes(currentParty), sourceScope, ct).ConfigureAwait(false);
                    seededParty = currentParty;
                    seededAtTicks = timeProvider.GetTimestamp();
                }

                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
                continue;
            }

            // 1. Obtain active Action 27 lease covering currentParty WITHOUT downgrading logical revision
            //    or overwriting an authoritative RoomBound SharedParty snapshot.
            var queryReply = await ExchangeCheckedAsync(
                transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction27Query()), ct).ConfigureAwait(false);
            var activeGrant = CoopNativeFrames.DecodeAction27QueryReply(queryReply.Payload);
            ulong sourceLeaseId;
            if (activeGrant.Error == CoopNativeFrames.ErrorSuccess &&
                activeGrant.ActiveLeaseId != 0 &&
                activeGrant.ActiveLobbyGuid == currentParty &&
                activeGrant.ActiveXuid == xuid &&
                activeGrant.ActiveIdentityRevision == idRev)
            {
                sourceLeaseId = activeGrant.ActiveLeaseId;
            }
            else
            {
                sourceLeaseId = await UploadLobbyGrantAsync(
                    transport, xuid, idRev, sourceNonce, Math.Max(1u, sourceRevision),
                    currentParty, ResolveSourceBytes(currentParty), sourceScope, ct).ConfigureAwait(false);
            }

            // 2. Issue Action 35 v2 with compile-time anti-swap (source = currentParty, target = targetPartyGuid).
            //    Keep sourceLeaseId alive until Action 35 has a clear outcome (Answered / target observed / failure).
            if (isPersistentRejoin && !await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false))
                throw new ForgeOperationException("FRONTEND_NOT_READY_FOR_COOP", "Forge left the safe frontend during the automatic rejoin.");
            ThrowIfAborted();
            requestCancellation.ThrowIfCancellationRequested();
            var handle16 = GenerateNonZeroHandle16();
            var handleExpiresMs = timeProvider.GetUtcNow().AddSeconds(30).ToUnixTimeMilliseconds();
            var a35Bytes = CoopNativeFrames.EncodeAction35Issue(
                xuid: xuid,
                idRev: idRev,
                leaseId: sourceLeaseId,
                currentNativePartyGuid: currentParty,
                targetRoomPartyGuid: targetPartyGuid,
                handle16: handle16,
                expiresUnixMs: handleExpiresMs);
            var a35Reply = await ExchangeCheckedAsync(
                transport, CoopNativeFrames.ToOp39Frame(a35Bytes), ct).ConfigureAwait(false);
            var handleIssued = CoopNativeFrames.DecodeAction35Reply(a35Reply.Payload);
            if (handleIssued.Error != CoopNativeFrames.ErrorSuccess)
            {
                throw new ForgeOperationException("COOP_JOIN_HANDLE_ISSUE_FAILED",
                    $"Action 35 issue failed with Win32 error {handleIssued.Error}.");
            }

            if (requestCancellation.IsCancellationRequested || shouldAbort?.Invoke() == true)
            {
                _ = await ExchangeCheckedAsync(transport, CoopNativeFrames.ToOp39Frame(
                    CoopNativeFrames.EncodeAction35Revoke(xuid, idRev, sourceLeaseId, currentParty, handle16)),
                    ct).ConfigureAwait(false);
                ThrowIfAborted();
                requestCancellation.ThrowIfCancellationRequested();
            }

            // 3. Submit non-blocking Action 36 Join (lobbyGuid = currentParty, address zeroed; returns ERROR_IO_PENDING)
            var a36JoinBytes = CoopNativeFrames.EncodeAction36Join(
                xuid: xuid,
                idRev: idRev,
                leaseId: sourceLeaseId,
                currentNativePartyGuid: currentParty,
                handle16: handle16);
            onTargetMutation?.Invoke();
            var a36Reply = await ExchangeCheckedAsync(
                transport,
                CoopNativeFrames.ToOp39Frame(a36JoinBytes),
                ct,
                permittedError: CoopNativeFrames.ErrorIoPending).ConfigureAwait(false);
            var stagedObs = CoopNativeFrames.DecodeAction36Observation(a36Reply.Payload);
            var stagedAttempt = stagedObs.Attempts;

            // 4. Poll Action 36 FlagObserve until main thread finishes staging
            var lanObs = stagedObs;
            var joinPollStart = timeProvider.GetTimestamp();
            while (lanObs.Attempts < stagedAttempt || lanObs.Error == CoopNativeFrames.ErrorIoPending ||
                   lanObs.State == CoopNativeFrames.LanJoinStateIdle)
            {
                ThrowIfAborted();
                if (requiredSourceParty != Guid.Empty
                    ? timeProvider.GetElapsedTime(deadline) >= maxWait
                    : timeProvider.GetElapsedTime(joinPollStart) > TimeSpan.FromSeconds(10))
                {
                    throw new ForgeOperationException("COOP_LAN_JOIN_TIMEOUT", "Action 36 did not complete on Forge update thread.");
                }
                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(40), ct).ConfigureAwait(false);
                var obsFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction36Observe()), ct).ConfigureAwait(false);
                lanObs = CoopNativeFrames.DecodeAction36Observation(obsFrame.Payload);
            }
            ThrowIfAborted();

            if (lanObs.State == CoopNativeFrames.LanJoinStateRejected)
            {
                if (lanObs.Latest.LobbyGuid == targetPartyGuid)
                {
                    continue;
                }

                if (++failedRejections >= maxRejections)
                {
                    throw new ForgeOperationException("COOP_LAN_JOIN_REJECTED",
                        $"Action 36 rejected at check={lanObs.FailedCheck} error={lanObs.CheckError}.");
                }

                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
                continue;
            }

            if (lanObs.State == CoopNativeFrames.LanJoinStateFaulted)
            {
                throw new ForgeOperationException("COOP_LAN_JOIN_FAULTED",
                    $"Action 36 faulted with error {lanObs.Error}.");
            }

            // 5. Hold Action 35 source lease until Action 35 join-handle consumption (State == Answered)
            //    OR CoreLobby already moved onto targetPartyGuid BEFORE replacing Action 27!
            var handleWaitStart = timeProvider.GetTimestamp();
            var handleConsumed = false;
            while (timeProvider.GetElapsedTime(handleWaitStart) < TimeSpan.FromSeconds(5))
            {
                ThrowIfAborted();
                var readHandleFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction35Read()), ct).ConfigureAwait(false);
                var readHandle = CoopNativeFrames.DecodeAction35Reply(readHandleFrame.Payload);
                if (readHandle.State == CoopNativeFrames.JoinHandleStateAnswered || readHandle.Answers > 0)
                {
                    handleConsumed = true;
                    break;
                }

                var checkEpFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
                var checkEp = CoopNativeFrames.DecodeAction26Observation(checkEpFrame.Payload);
                if (checkEp.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore &&
                    checkEp.Current.LobbyGuid == targetPartyGuid)
                {
                    handleConsumed = true;
                    break;
                }

                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(40), ct).ConfigureAwait(false);
            }

            if (!handleConsumed && requiredSourceParty != Guid.Empty)
                throw new ForgeOperationException("COOP_PARTY_SWITCH_TIMEOUT", "Forge did not confirm consumption of the leave join handle.");

            // 6. Upload Action 27 grant for targetPartyGuid with exact targetScope & authoritative snapshot
            ThrowIfAborted();
            _ = await UploadLobbyGrantAsync(
                transport, xuid, idRev, targetNonce, Math.Max(1u, targetLobbyRevision),
                targetPartyGuid, targetLobbySnapshotBytes, targetScope, ct).ConfigureAwait(false);

            // 7. Confirm Action 26.Current.LobbyGuid == targetPartyGuid
            var convergeStart = timeProvider.GetTimestamp();
            while (requiredSourceParty != Guid.Empty
                ? timeProvider.GetElapsedTime(deadline) < maxWait
                : timeProvider.GetElapsedTime(convergeStart) < TimeSpan.FromSeconds(10))
            {
                ThrowIfAborted();
                var checkFrame = await ExchangeCheckedAsync(
                    transport, CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()), ct).ConfigureAwait(false);
                var check = CoopNativeFrames.DecodeAction26Observation(checkFrame.Payload);
                if (retiredRoomParties is not null ? HasLeftRoomParty(check, requiredSourceParty, retiredRoomParties) :
                    check.Error == CoopNativeFrames.ErrorSuccess && check.Current.ReadError == CoopNativeFrames.ErrorSuccess &&
                    check.Current.ProviderKind == CoopNativeFrames.LobbyProviderCore && check.Current.LobbyGuid == targetPartyGuid)
                {
                    return check.Current;
                }

                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(60), ct).ConfigureAwait(false);
            }

            if (requiredSourceParty != Guid.Empty)
                break;
        }

        throw new ForgeOperationException("COOP_PARTY_SWITCH_TIMEOUT",
            $"CoreLobby did not converge to target party {targetPartyGuid:D}.");
    }
}
