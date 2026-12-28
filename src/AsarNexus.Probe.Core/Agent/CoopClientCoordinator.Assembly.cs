using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using static AsarNexus.Probe.Core.Control.ControlActor;

namespace AsarNexus.Probe.Core.Agent;

internal sealed partial class CoopClientCoordinator
{
    private ValueTask HandleInboundPushOffActorAsync(ulong gen, string clientConnId, CoopPeerFrame frame)
    {
        // Route high-volume 32 KiB TMS chunks directly into TmsClientSync's transfer channel
        // so large saves (e.g. 9.5 MiB = 304 chunks) never overflow the 256-slot Actor mailbox.
        if (frame.Type == CoopPeerMessageTypes.TmsChunkFrame)
        {
            try
            {
                var chunk = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.CoopTmsPeerChunkFrame);
                Volatile.Read(ref tmsSync)?.OnChunkFrameReceived(chunk);
            }
            catch (InvalidDataException) { }
            return ValueTask.CompletedTask;
        }

        return actor.PostCoopEventAsync(new PeerPushReceivedEvent(gen, clientConnId, frame));
    }

    private void HandlePeerPushOnActor(PeerPushReceivedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen ||
            !string.Equals(ev.ClientConnectionId, activeClientConnectionId, StringComparison.Ordinal) ||
            phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby)
        {
            return;
        }

        var frame = ev.Frame;
        if (frame.RoomGeneration != 0 && frame.RoomGeneration != activeRoomGeneration)
        {
            return;
        }

        try
        {
            switch (frame.Type)
            {
                case CoopPeerMessageTypes.RoomStatePush:
                    ApplyRoomStatePushOnActor(CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.RoomStatePush));
                    break;
                case CoopPeerMessageTypes.PrepareHandoff:
                    HandlePrepareHandoffOnActor(CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PrepareHandoffPayload));
                    break;
                case CoopPeerMessageTypes.AdvanceMission:
                    HandleAdvanceMissionOnActor(CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.AdvanceMissionPayload));
                    break;
                case CoopPeerMessageTypes.Kicked:
                    var kicked = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerKickedPayload);
                    if (kicked.Reason is not ("HOST_STOPPED" or "HOST_SHUTDOWN" or "HOST_DISPOSED"))
                        actor.ReportCoopFailure("COOP_KICKED", $"Removed from co-op room ({kicked.Reason}).");
                    TriggerAutoLeaveOnActor(kicked.Reason, voluntary: false);
                    break;
                case CoopPeerMessageTypes.TmsManifestSync:
                    var manifest = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.CoopTmsPeerManifest);
                    EnqueueTmsManifestSyncOnActor(manifest);
                    break;
            }
        }
        catch (InvalidDataException)
        {
            // Drop malformed push payloads without destabilizing the single-writer loop.
        }
    }

    private void HandlePeerDisconnectedOnActor(PeerDisconnectedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen ||
            !string.Equals(ev.ClientConnectionId, activeClientConnectionId, StringComparison.Ordinal) ||
            phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby or CoopClientPhase.ConnectingStaging ||
            reconnecting)
        {
            return;
        }

        var graceWindow = phase is CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch
            ? options.MatchReconnectGraceWindow ?? options.ReconnectGraceWindow ?? DefaultMatchReconnectGraceWindow
            : options.ReconnectGraceWindow ?? DefaultReconnectGraceWindow;
        var canRebind = graceWindow > TimeSpan.Zero &&
                        phase is CoopClientPhase.StagedWaiting or CoopClientPhase.LaunchingForge or CoopClientPhase.SwitchingToRoom or
                                 CoopClientPhase.InRoomLobby or CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch &&
                        seatSlot >= 0 &&
                        !string.IsNullOrEmpty(activeRebindSecret) &&
                        !string.IsNullOrEmpty(activeFingerprintHex) &&
                        !string.IsNullOrEmpty(activeAdvertisedTcp) &&
                        activeRoomId != Guid.Empty &&
                        activeRoomGeneration > 0;
        if (canRebind)
        {
            if (phase is CoopClientPhase.LaunchingForge or CoopClientPhase.SwitchingToRoom && joiningSquad is not null)
                actor.CancelJoinOperation();
            BeginPeerReconnectOnActor(ev.Reason, graceWindow);
            return;
        }

        Console.Error.WriteLine($"[CoopReconnect] Failed slot={seatSlot} phase={phase} code=PEER_DISCONNECTED initialReason={ev.Reason}");
        actor.ReportCoopFailure("PEER_DISCONNECTED", $"Disconnected from co-op host. initialReason={ev.Reason}");
        TriggerAutoLeaveOnActor(ev.Reason, voluntary: false);
    }

    private void BeginPeerReconnectOnActor(string disconnectReason, TimeSpan graceWindow)
    {
        Console.Error.WriteLine($"[CoopReconnect] Started slot={seatSlot} phase={phase} reason={disconnectReason} graceSec={graceWindow.TotalSeconds:F0}");
        reconnecting = true;
        var deadPeer = peer;
        peer = null;
        activeClientConnectionId = null;
        ResetUdpStageConfirmation();

        // Pause peer-dependent TMS worker while keeping the process-scoped native bridge, Forge,
        // ClientUdpRelay, Action 34, and Action 2 alive so live gameplay and LocalStandby survive TLS blips.
        var drainTms = tmsWorker.DetachAndCancel();
        StopUdpKeepaliveOnActor();
        SignalNativeLoop();
        ChainBackgroundCleanup(async () =>
        {
            await drainTms().ConfigureAwait(false);
            await DisposeQuietlyAsync(deadPeer).ConfigureAwait(false);
        });

        actor.PublishCoop("CoopPeerReconnecting");

        var gen = coopSessionGen;
        var endpoint = activeAdvertisedTcp;
        var fingerprint = activeFingerprintHex;
        var roomIdStr = activeRoomId.ToString("D", CultureInfo.InvariantCulture);
        var roomGen = activeRoomGeneration;
        var slot = seatSlot;
        var secret = activeRebindSecret;
        var knownXuid = actor.TryGetActiveForge(out _, out var liveXuid, out _) && liveXuid != 0
            ? liveXuid.ToString(CultureInfo.InvariantCulture)
            : null;
        var baseDelay = options.ReconnectRetryInterval ?? DefaultReconnectRetryInterval;

        StartWorker(reconnectWorker, async ct =>
        {
            var started = timeProvider.GetTimestamp();
            var attempt = 0;
            var timeoutMessage = $"Could not rebind seat within {graceWindow.TotalSeconds:F0}s.";
            var lastCode = "PEER_RECONNECT_TIMEOUT";
            var lastMessage = timeoutMessage;

            while (!ct.IsCancellationRequested)
            {
                var remaining = graceWindow - timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    break;

                using var budgetCts = new CancellationTokenSource(remaining, timeProvider);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
                var attemptToken = attemptCts.Token;
                attempt++;
                PeerSessionClient? candidate = null;
                var adoptionGate = new object();
                var bufferedPushes = new Queue<CoopPeerFrame>();
                var adopted = false;
                try
                {
                    candidate = await PeerSessionClient.ConnectAsync(
                        rawEndpoint: endpoint,
                        expectedFingerprintHex: fingerprint,
                        roomGeneration: roomGen,
                        onPushFrame: (connId, frame) =>
                        {
                            if (frame.Type != CoopPeerMessageTypes.TmsChunkFrame)
                            {
                                lock (adoptionGate)
                                {
                                    if (!adopted)
                                    {
                                        bufferedPushes.Enqueue(frame);
                                        return ValueTask.CompletedTask;
                                    }
                                }
                            }

                            return HandleInboundPushOffActorAsync(gen, connId, frame);
                        },
                        onDisconnected: (connId, reason) =>
                        {
                            _ = actor.PostCoopEventAsync(new PeerDisconnectedEvent(gen, connId, reason));
                        },
                        resolver: endpointResolver,
                        timeProvider: timeProvider,
                        pingInterval: options.PeerPingInterval,
                        cancellationToken: attemptToken).ConfigureAwait(false);

                    var stage = await candidate.RebindSeatAsync(
                        new RebindSeatRequest(roomIdStr, roomGen, slot, secret, knownXuid),
                        attemptToken).ConfigureAwait(false);

                    // A process can exit during dial or while the fresh snapshot is in flight.
                    // Only the Actor can accept the peer against the latest exit it observed.
                    ForgeDetach? acknowledgedDetach = null;
                    do
                    {
                        attemptToken.ThrowIfCancellationRequested();
                        var departing = Volatile.Read(ref pendingForgeDetach);
                        if (departing is not null && !ReferenceEquals(departing, acknowledgedDetach))
                        {
                            await SendForgeDetachAsync(candidate, stage.ConnectionInstanceId, departing, attemptToken).ConfigureAwait(false);
                            acknowledgedDetach = departing;
                        }

                        var initialPush = await candidate.RequestRoomStateAsync(
                            new RequestRoomStateRequest(stage.ConnectionInstanceId), attemptToken).ConfigureAwait(false);
                        var rebound = new PeerReboundEvent(gen, candidate, stage, initialPush, acknowledgedDetach,
                            attempt, (long)timeProvider.GetElapsedTime(started).TotalMilliseconds, disconnectReason, attemptToken, () =>
                        {
                            lock (adoptionGate)
                            {
                                adopted = true;
                                var snapshot = bufferedPushes.ToArray();
                                bufferedPushes.Clear();
                                return snapshot;
                            }
                        });
                        if (!await actor.TryPostCoopEventAsync(rebound, attemptToken).ConfigureAwait(false))
                        {
                            attemptToken.ThrowIfCancellationRequested();
                            return;
                        }

                        // Once queued, wait for the Actor's ownership decision before disposing the candidate.
                        var accepted = await rebound.Adopted.Task.ConfigureAwait(false);
                        if (accepted == false)
                            continue;
                        if (accepted == true)
                            candidate = null; // Actor owns the connection.
                        return;
                    }
                    while (true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (budgetCts.IsCancellationRequested)
                {
                    lastCode = "PEER_RECONNECT_TIMEOUT";
                    lastMessage = timeoutMessage;
                    break;
                }
                catch (ForgeOperationException ex) when (IsTerminalRebindError(ex.Code))
                {
                    await actor.PostCoopEventAsync(
                        new PeerReconnectFailedEvent(gen, ex.Code, ex.Message, disconnectReason),
                        CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                catch (ForgeOperationException ex)
                {
                    lastCode = ex.Code;
                    lastMessage = ex.Message;
                }
                catch (Exception ex)
                {
                    lastCode = "PEER_RECONNECT_FAILED";
                    lastMessage = ex.Message;
                }
                finally
                {
                    await DisposeQuietlyAsync(candidate).ConfigureAwait(false);
                }

                var backoffMs = Math.Min(2000.0, baseDelay.TotalMilliseconds * Math.Min(attempt, 4));
                remaining = graceWindow - timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                var delay = TimeSpan.FromMilliseconds(Math.Min(backoffMs, remaining.TotalMilliseconds));
                try { await DelayQuietlyAsync(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            }

            if (!ct.IsCancellationRequested)
            {
                await actor.PostCoopEventAsync(
                    new PeerReconnectFailedEvent(gen, "PEER_RECONNECT_TIMEOUT",
                        lastCode == "PEER_RECONNECT_TIMEOUT" ? lastMessage : $"{timeoutMessage} Last attempt: {lastCode} {lastMessage}",
                        disconnectReason),
                    CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    private static async Task SendForgeDetachAsync(
        PeerSessionClient peer, string connectionInstanceId, ForgeDetach process, CancellationToken ct)
    {
        var ack = await peer.DetachForgeProcessAsync(
            new DetachForgeProcessRequest(connectionInstanceId, process.Pid, process.Creation, "FORGE_EXITED"), ct)
            .ConfigureAwait(false);
        if (!ack.Ok)
            throw new ForgeOperationException(ack.ErrorCode ?? "FORGE_DETACH_REJECTED", "Host rejected Forge exit reconciliation.");
    }

    private void HandlePeerReboundOnActor(PeerReboundEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || !reconnecting ||
            phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby)
        {
            ev.Adopted.TrySetResult(null);
            return;
        }

        if (ev.AttemptToken.IsCancellationRequested ||
            (pendingForgeDetach is { } pending && !ReferenceEquals(pending, ev.AcknowledgedDetach)))
        {
            ev.Adopted.TrySetResult(false);
            return;
        }

        Volatile.Write(ref pendingForgeDetach, null);
        peer = ev.Peer;
        ev.Adopted.TrySetResult(true);
        activeClientConnectionId = ev.Peer.ClientConnectionId;
        activeConnectionInstanceId = ev.Stage.ConnectionInstanceId;
        activeRebindSecret = ev.Stage.RebindSecret;
        seatSlot = ev.Stage.Slot;
        isLeader = ev.Stage.IsLeader;
        activeUdpTicket = ev.Stage.UdpTicket;
        reconnecting = false;

        if (ev.AcknowledgedDetach is not null)
            ApplyRoomStatePushOnActor(ev.InitialPush, allowKeepaliveRestart: false);

        // Atomically adopt and drain buffered pushes so wire order (PrepareHandoff -> RoomStatePush) is preserved without race.
        foreach (var buffered in ev.AdoptBufferedPushes())
        {
            HandlePeerPushOnActor(new PeerPushReceivedEvent(ev.CoopGen, ev.Peer.ClientConnectionId, buffered));
        }

        ApplyRoomStatePushOnActor(ev.InitialPush);

        SignalNativeLoop();

        if (lastKnownRoomPhase == CoopRoomPhase.OpenLobby &&
            activeUdpTicket is not null)
        {
            StartUdpKeepaliveOnActor(immediateProbe: true);
        }

        DrainPendingTmsManifestsOnActor();
        Console.Error.WriteLine($"[CoopReconnect] Rebound slot={seatSlot} attempts={ev.Attempts} elapsedMs={ev.ElapsedMs} initialReason={ev.InitialReason}");
        actor.PublishCoop("CoopPeerRebound");

        if (peer is { IsClosed: true } closedPeer)
        {
            HandlePeerDisconnectedOnActor(new PeerDisconnectedEvent(coopSessionGen, closedPeer.ClientConnectionId, "PEER_CLOSED_BEFORE_ADOPT"));
        }
    }

    private void HandlePeerReconnectFailedOnActor(PeerReconnectFailedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || !reconnecting ||
            phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby)
        {
            return;
        }

        reconnecting = false;
        Console.Error.WriteLine($"[CoopReconnect] Failed slot={seatSlot} phase={phase} code={ev.Code} initialReason={ev.InitialReason}");
        actor.ReportCoopFailure(ev.Code, $"{ev.Message} initialReason={ev.InitialReason}");
        TriggerAutoLeaveOnActor(ev.Code, voluntary: false);
    }

    private static bool IsTerminalRebindError(string code) => code is
        "SEAT_GRACE_EXPIRED" or
        "MEMBER_KICKED_BLACKLISTED" or
        "REBIND_SECRET_INVALID" or
        "REBIND_XUID_MISMATCH" or
        "ROOM_IDENTITY_MISMATCH" or
        "ROOM_GENERATION_MISMATCH" or
        "ROOM_NOT_ACCEPTING_PEERS" or
        "MATCH_IN_PROGRESS_NO_DROP_IN" or
        "TLS_FINGERPRINT_MISMATCH";

    private void HandleUdpKeepaliveOnActor(UdpKeepaliveUpdatedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || ev.ClientConnectionId != activeClientConnectionId ||
            ev.WorkerToken.IsCancellationRequested || peer is null || lastKnownRoomPhase != CoopRoomPhase.OpenLobby ||
            phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby or CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch)
        {
            return;
        }

        udpVerified = ev.Update.Verified;
        udpRttMs = ev.Update.RttMs;

        var stateDiverged = hostConfirmedUdpVerified != udpVerified;
        var rttRefreshDue = udpVerified && udpRttMs is { } currentRtt &&
            (hostConfirmedUdpRttMs is not { } previousRtt || Math.Abs(currentRtt - previousRtt) >= 15 ||
             timeProvider.GetElapsedTime(lastUdpStageReportTicks) >= TimeSpan.FromSeconds(30));
        if ((stateDiverged || rttRefreshDue) && !udpStageReportInFlight)
        {
            udpStageReportInFlight = true;
            var currentPeer = peer;
            var verified = udpVerified;
            var rtt = udpRttMs;
            var bundleReady = localBundleReady;
            _ = Task.Run(async () =>
            {
                var succeeded = false;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), timeProvider);
                    var ack = await currentPeer.ReportClientStageAsync(
                        new ReportClientStageRequest(verified, rtt, bundleReady),
                        timeout.Token).ConfigureAwait(false);
                    succeeded = ack.Ok;
                    if (!succeeded)
                        Console.Error.WriteLine($"[CoopUdp] Stage report rejected conn={ev.ClientConnectionId} code={ack.ErrorCode}");
                }
                catch (Exception ex)
                {
                    var reason = (ex as ForgeOperationException)?.Code ?? ex.GetType().Name;
                    Console.Error.WriteLine($"[CoopUdp] Stage report failed conn={ev.ClientConnectionId} reason={reason}");
                }

                finally
                {
                    await actor.TryPostCoopEventAsync(new UdpStageReportCompletedEvent(
                        ev.CoopGen, ev.ClientConnectionId, verified, rtt, succeeded)).ConfigureAwait(false);
                }
            });
        }

        actor.PublishCoop("CoopRoomUpdated");
    }

    private void HandleUdpStageReportCompletedOnActor(UdpStageReportCompletedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || ev.ClientConnectionId != activeClientConnectionId)
            return;

        udpStageReportInFlight = false;
        if (ev.Succeeded)
            ConfirmUdpStage(ev.Verified, ev.RttMs);
    }

    private void ConfirmUdpStage(bool verified, int? rttMs)
    {
        hostConfirmedUdpVerified = verified;
        hostConfirmedUdpRttMs = rttMs;
        lastUdpStageReportTicks = timeProvider.GetTimestamp();
    }

    private void ResetUdpStageConfirmation()
    {
        hostConfirmedUdpVerified = null;
        hostConfirmedUdpRttMs = null;
        lastUdpStageReportTicks = 0;
        udpStageReportInFlight = false;
    }

    private void ApplyRoomStatePushOnActor(RoomStatePush push, bool allowKeepaliveRestart = true)
    {
        // Strict scoped RoomId + RoomGeneration + unconditional monotonic RoomRevision fence (E-04 / E-C13).
        if (!Guid.TryParse(push.RoomId, out var pushRoomId) ||
            pushRoomId != activeRoomId ||
            push.RoomGeneration != activeRoomGeneration)
        {
            return;
        }

        if (!string.IsNullOrEmpty(push.ConnectionInstanceId) &&
            !string.IsNullOrEmpty(activeConnectionInstanceId) &&
            !string.Equals(push.ConnectionInstanceId, activeConnectionInstanceId, StringComparison.Ordinal))
        {
            return;
        }

        // E-04 §3.2: No ClearGame revision bypass! Stale or duplicate RoomRevision is strictly rejected.
        if (ShouldIgnoreRoomStatePushRevision(push.RoomRevision, lastAppliedRoomRevision))
        {
            return;
        }

        if (joinedRoom?.RoomRevision == push.RoomRevision)
        {
            return;
        }

        if ((push.ClearGame || push.RoomPhase == CoopRoomPhase.OpenLobby) && push.MatchGeneration != 0 &&
            (push.MatchGeneration < activeMatchGeneration ||
             (push.MatchGeneration == activeMatchGeneration && push.MissionGeneration != 0 &&
              push.MissionGeneration < Math.Max(activeMatchTransport?.GameGrant.MissionGeneration ?? 0, deferredMissionAdvance?.MissionGeneration ?? 0))))
            return;

        lastAppliedRoomRevision = push.RoomRevision;
        lastKnownRoomPhase = push.RoomPhase;

        if (push.SharedPartyGuid != Guid.Empty)
        {
            sharedPartyGuid = push.SharedPartyGuid;
        }

        if (push.ClientActivationNonce is { } nonce && nonce != 0)
        {
            clientActivationNonce = nonce;
        }

        if (push.ClearGame)
        {
            DrainPendingTmsManifestsOnActor();
            pendingClearGameTmsBarrier = tmsWorker.IsRunning ? tmsWorker.CurrentTask : null;
        }

        var mySeat = push.Seats.FirstOrDefault(s => s.Slot == seatSlot);
        if (mySeat is not null)
        {
            if (isLeader != mySeat.IsLeader)
            {
                isLeader = mySeat.IsLeader;
            }

            if (!isLocalBootstrap && !mySeat.UdpVerified)
            {
                udpVerified = false;
                hostConfirmedUdpVerified = false;
            }
            else if (!isLocalBootstrap && hostConfirmedUdpVerified is null)
                ConfirmUdpStage(true, mySeat.UdpRttMs);
        }

        if (push.NativeLobbySnapshotBody is { Length: > 0 } body)
        {
            latestNativeLobbySnapshotBytes = body;
            latestNativeLobbySnapshotRevision = push.RoomRevision;
        }

        joinedRoom = new CoopRoomView(
            RoomId: activeRoomId,
            RoomGeneration: activeRoomGeneration,
            RoomRevision: push.RoomRevision,
            Phase: push.RoomPhase,
            AdvertisedTcpEndpoint: activeAdvertisedTcp,
            AdvertisedUdpEndpoint: activeAdvertisedUdp,
            ActiveInviteUri: activeInviteUri,
            LeaderLobbyReady: push.LeaderLobbyReady,
            LeaderLobbyBlockReason: push.LeaderLobbyBlockReason,
            Seats: push.Seats,
            AdmissionGeneration: 1UL);

        ApplyMatchHandoffOnActor(push);

        // Immediately stop UDP probe when Host enters PreparingMatch / HandingOff / InGame.
        if (push.RoomPhase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            StopUdpKeepaliveOnActor();
        }

        // E-03: No remote-triggered auto-launch! Each device launches Forge independently and joins explicitly.
        if (phase == CoopClientPhase.InRoomLobby && mySeat?.Lifecycle == CoopSeatLifecycle.Staged)
        {
            HandleNativeLobbyDepartedOnActor(observedSoloParty: null, publish: false);
        }

        // Check post-match ClearGame disarm & PGCR return barrier (ONLY for participants who armed/played a match).
        if ((push.ClearGame || push.RoomPhase == CoopRoomPhase.OpenLobby) &&
            !returnBarrierWorker.IsRunning &&
            (phase is CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch ||
             pendingPostMatchLobbyReport ||
             activeMatchTransport is not null))
        {
            BeginPostMatchReturnBarrierOnActor();
        }

        // Restart remote guest UDP keepalive when Host returns to OpenLobby.
        if (allowKeepaliveRestart &&
            push.RoomPhase == CoopRoomPhase.OpenLobby &&
            !isLocalBootstrap &&
            activeUdpTicket is not null &&
            !udpKeepaliveWorker.IsRunning &&
            !returnBarrierWorker.IsRunning &&
            phase is not (CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch))
        {
            StartUdpKeepaliveOnActor(immediateProbe: true);
        }

        SignalNativeLoop();
        actor.PublishCoop("CoopRoomUpdated");
    }

    internal sealed class JoinSquadWork(
        string requestId, ulong coopGen, ulong roomGen, ForgeLaunchRequest launch, PeerSessionClient peer,
        string connectionInstanceId, TmsClientSync? tms)
    {
        internal string RequestId { get; } = requestId;
        internal ulong CoopGen { get; } = coopGen;
        internal ulong RoomGen { get; } = roomGen;
        internal ForgeLaunchRequest Launch { get; } = launch;
        internal PeerSessionClient Peer { get; } = peer;
        internal string ConnectionInstanceId { get; } = connectionInstanceId;
        internal TmsClientSync? Tms { get; } = tms;
        internal CancellationToken Cancellation { get; set; }
        internal (int Pid, long Creation)? Binding { get; set; }
        internal JoinNativeSwitch? Native { get; set; }
        internal (string Reason, bool Voluntary)? Leave { get; set; }
    }

    internal sealed class JoinNativeSwitch(ForgeProbeTransport transport, CancellationToken cancellation)
    {
        internal CancellationToken Cancellation { get; } = cancellation;
        internal TaskCompletionSource<JoinSquadResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Commit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ForgeProbeTransport Transport { get; } = transport;
        internal TaskCompletionSource<Guid?> Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed record JoinSquadResult(JoinSquadWork Join, ulong ActionId, int Pid, long Creation, Guid PartyGuid);

    private sealed record JoinIdentityBound(
        JoinSquadWork Join, JobStamp Stamp, int Pid, long Creation, BindForgeIdentityResult Identity,
        RoomStatePush Room, JoinNativeSwitch Native) : MailboxEvent
    {
        internal TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private JoinSquadWork? joiningSquad;
    internal string? JoinSquadRequestId => joiningSquad?.RequestId;

    internal bool IsCurrentJoin(JoinSquadWork join) =>
        ReferenceEquals(join, joiningSquad) && join.CoopGen == coopSessionGen &&
        join.RoomGen == activeRoomGeneration && ReferenceEquals(join.Peer, peer) &&
        join.ConnectionInstanceId == activeConnectionInstanceId &&
        phase is CoopClientPhase.LaunchingForge or CoopClientPhase.SwitchingToRoom;

    internal JoinSquadWork BeginJoinSquadOnActor(string requestId)
    {
        var req = joinRequest ?? new CoopJoinRequest("Player");
        var launch = new ForgeLaunchRequest(
            CacheRoot: req.CacheRoot ?? actor.CurrentCacheRoot ?? string.Empty,
            Intent: LaunchIntentMode.StandbyLocal,
            Display: req.Display, Spartans: req.Spartans);

        phase = CoopClientPhase.LaunchingForge;
        joiningSquad = new JoinSquadWork(requestId, coopSessionGen, activeRoomGeneration, launch,
            peer!, activeConnectionInstanceId!, tmsSync);
        ArmPersistentSquadOnActor();
        SignalNativeLoop();
        return joiningSquad;
    }

    internal void ArmPersistentSquadOnActor()
    {
        if (attachedForgePid > 0 && attachedForgeCreation > 0 && actor.TryGetActiveForge(out _, out _, out _))
            persistentSquadArmed = (coopSessionGen, attachedForgePid, attachedForgeCreation);
    }

    internal async Task<JoinSquadResult> ExecuteJoinSquadAsync(JoinSquadWork join, JobStamp stamp,
        int pid, long creation, CampaignBootstrap.Result bootstrap, ForgeProbeTransport transport, CancellationToken ct)
    {
        var xuid = bootstrap.Xuid;
        var identityRevision = bootstrap.IdentityRevision;
        if (xuid == 0 || identityRevision == 0)
            throw new ForgeOperationException("FORGE_IDENTITY_NOT_SIGNED_IN",
                "Signed-in Xbox Live UserFacade Slot 0 XUID is required for co-op.");

        if (!await IsMenuPhaseReadyForCoopDispatchAsync(transport, ct).ConfigureAwait(false))
            throw new ForgeOperationException("FRONTEND_NOT_READY_FOR_COOP",
                "Return to the Forge main menu or safe lobby frontend before joining the squad.");

        ct.ThrowIfCancellationRequested();
        await InitializeLobbyTmsAsync(join.Tms, transport, pid, creation, xuid, ct).ConfigureAwait(false);

        // The Host can apply the Bind before its reply arrives. Cleanup owns this exact tuple once sent.
        join.Binding = (pid, creation);
        var bound = await join.Peer.BindForgeIdentityAsync(
            new BindForgeIdentityRequest(pid, creation, xuid.ToString(CultureInfo.InvariantCulture),
                identityRevision, 1UL), ct).ConfigureAwait(false);
        var room = await join.Peer.RequestRoomStateAsync(
            new RequestRoomStateRequest(join.ConnectionInstanceId), ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        var native = new JoinNativeSwitch(transport, ct);
        var ev = new JoinIdentityBound(join, stamp, pid, creation, bound, room, native);
        if (!await actor.TryPostCoopEventAsync(ev).ConfigureAwait(false))
            throw new ForgeOperationException("ACTOR_STOPPED", "The Forge agent stopped before the co-op party switch.");
        await ev.Dispatched.Task.ConfigureAwait(false);
        join.Native = native;
        return await native.Result.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task InitializeLobbyTmsAsync(
        TmsClientSync? tms, ForgeProbeTransport transport, int pid, long creation, ulong xuid, CancellationToken ct)
    {
        if (tms is null) return;
        try { _ = await tms.InitializeAsync(transport, xuid, ct, pid, creation).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Console.Error.WriteLine($"[Coop] Optional TMS initialization failed: {ex.Message}"); }
    }

    private void HandleJoinIdentityBoundOnActor(JoinIdentityBound ev)
    {
        try
        {
            if (!actor.CanApplyJoin(ev.Join, ev.Stamp) ||
                attachedForgePid != ev.Pid || attachedForgeCreation != ev.Creation ||
                !actor.TryGetActiveForge(out var transport, out var xuid, out var idRev))
                throw new ForgeOperationException("COOP_JOIN_SUPERSEDED",
                    "The room or Forge process changed before the native party switch.");

            boundForge = (ev.Pid, ev.Creation);
            seatSlot = ev.Identity.Slot;
            isLeader = ev.Identity.IsLeader || (joinedRoom?.Seats.FirstOrDefault(s => s.Slot == ev.Identity.Slot)?.IsLeader ?? false);
            clientActivationNonce = ev.Identity.ClientActivationNonce;
            sharedPartyGuid = ev.Identity.SharedPartyGuid;
            ApplyRoomStatePushOnActor(ev.Room, allowKeepaliveRestart: false);
            if (!actor.CanApplyJoin(ev.Join, ev.Stamp))
                throw new ForgeOperationException("COOP_JOIN_SUPERSEDED", "The room changed before the native party switch.");
            if (sharedPartyGuid == Guid.Empty || latestNativeLobbySnapshotBytes is not { Length: > 0 } roomBytes)
                throw new ForgeOperationException("COOP_ROOM_SNAPSHOT_MISSING",
                    "Host has not published an authoritative SharedParty lobby snapshot yet.");

            phase = CoopClientPhase.SwitchingToRoom;
            retiredRoomPartyGuids.Remove(sharedPartyGuid);
            activeRoomSwitch = new PendingRoomSwitchAction(
                ++nextNativeSwitchActionId, ev.Join.CoopGen, sharedPartyGuid,
                ev.Join.Peer, ev.Join.ConnectionInstanceId, Math.Max(1, clientActivationNonce),
                Math.Max(1L, latestNativeLobbySnapshotRevision), roomBytes,
                localLobbyState.LocalActivationNonce,
                localLobbyState.HasActiveParty ? Math.Max(1u, localLobbyState.LocalRevision) : 1u,
                localLobbyState.HasActiveParty ? localLobbyState.ProjectSnapshotBytes() : null,
                ev.Join, ev.Native);

            StartProcessNativeLoopOnActor(ev.Pid, ev.Creation, transport, xuid, idRev);
            if (!ReferenceEquals(nativeLoopController?.CurrentTarget?.PendingRoomSwitch, activeRoomSwitch))
            {
                activeRoomSwitch = null;
                throw new ForgeOperationException("FORGE_EXITED", "Forge exited before the native party switch was dispatched.");
            }
            ev.Dispatched.TrySetResult();
            actor.PublishJoinProgress(ev.Stamp, "SwitchingToRoom", 0.94);
        }
        catch (Exception ex) { ev.Dispatched.TrySetException(ex); }
    }

    internal ControlError? ValidateJoinSquadResult(JoinSquadResult result) =>
        IsCurrentJoin(result.Join) && attachedForgePid == result.Pid && attachedForgeCreation == result.Creation &&
        activeRoomSwitch?.ActionId == result.ActionId && actor.TryGetActiveForge(out _, out _, out _)
            ? null
            : new("COOP_JOIN_SUPERSEDED", "The room or Forge process changed before the native lobby result was applied.");

    internal void ApplyJoinSquadResult(JoinSquadResult result)
    {
        activeRoomSwitch = null;
        activePartyGuid = result.PartyGuid;
        phase = CoopClientPhase.InRoomLobby;
        SignalNativeLoop();
        result.Join.Native!.Commit.TrySetResult(true);
        DrainPendingTmsManifestsOnActor();
    }

    internal async Task CleanupJoinSquadAsync(JoinSquadWork join)
    {
        if (join.Native is { } native)
        {
            native.Commit.TrySetResult(false);
            try { _ = await native.Drained.Task.ConfigureAwait(false); }
            catch (Exception) when (native.Transport.ProcessHasExited) { }
        }

        if (join.Binding is { } binding && !join.Peer.IsClosed)
        {
            if (join.Leave is null && !join.Cancellation.IsCancellationRequested && IsCurrentJoin(join) &&
                actor.HasLiveForgeSession && attachedForgePid == binding.Pid && attachedForgeCreation == binding.Creation)
                return;

            try
            {
                _ = await join.Peer.DetachForgeProcessAsync(
                    new DetachForgeProcessRequest(join.ConnectionInstanceId, binding.Pid, binding.Creation, "JOIN_NOT_APPLIED"),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (ForgeOperationException ex) when (ex.Code == "SEAT_NOT_STAGED")
            {
                // The Host already retired this connection's seat.
            }
        }
    }

    internal void SettleJoinSquadOnActor()
    {
        if (joiningSquad is not { } join)
            return;
        joiningSquad = null;
        if (join.Cancellation.IsCancellationRequested && join.Leave is null)
            persistentSquadArmed = null;

        if (activeRoomSwitch?.Join == join)
            activeRoomSwitch = null;
        if (phase is CoopClientPhase.LaunchingForge or CoopClientPhase.SwitchingToRoom)
        {
            phase = CoopClientPhase.StagedWaiting;
            if (join.Native?.Drained.Task is { IsCompletedSuccessfully: true } drained &&
                drained.Result is { } solo && attachedForgePid > 0 && attachedForgeCreation > 0)
                HandleStandbySoloPartyObservedOnActor(new StandbySoloPartyObservedEvent(join.CoopGen, solo));
        }
        SignalNativeLoop();

        if (join.Leave is { } leave)
            TriggerAutoLeaveOnActor(leave.Reason, leave.Voluntary);
    }

    internal bool TryLeaveDuringJoin(string reason, bool voluntary)
    {
        if (joiningSquad is not { } join)
            return false;
        join.Leave = (reason, voluntary);
        actor.CancelJoinOperation();
        return true;
    }

    private void AdoptForgeBridgeCounters(int pid, long creation, ulong bridgeSequence, ulong commandGeneration)
    {
        if (attachedForgePid != pid || attachedForgeCreation != creation)
        {
            attachedForgePid = pid;
            attachedForgeCreation = creation;
            lastBridgeSequence = bridgeSequence;
            lastCommandGeneration = commandGeneration;
        }
        else
        {
            lastBridgeSequence = Math.Max(lastBridgeSequence, bridgeSequence);
            lastCommandGeneration = Math.Max(lastCommandGeneration, commandGeneration);
        }
    }

    private void HandleLocalPartyObservedOnActor(LocalPartyObservedEvent ev)
    {
        if (ev.ForgePid != attachedForgePid || ev.ForgeCreation != attachedForgeCreation ||
            ev.LocalPartyGuid == Guid.Empty || ev.LocalPartyGuid == sharedPartyGuid)
        {
            return;
        }

        var changed = localLobbyState.BindLocalParty(ev.LocalPartyGuid, ev.Xuid, ev.IdentityRevision);
        if (phase is CoopClientPhase.LocalStandby or CoopClientPhase.StagedWaiting)
        {
            activePartyGuid = ev.LocalPartyGuid;
        }

        // E-02 §4.2: Replay any buffered early bootstrap Action 28 entries that arrived before Party_Local was observed!
        if (pendingBootstrapMailboxEntries.Count > 0)
        {
            var replayed = pendingBootstrapMailboxEntries.ToArray();
            pendingBootstrapMailboxEntries.Clear();
            foreach (var entry in replayed)
            {
                if (!TryExtractPartyGuidFromPath(entry.Path, out var pathGuid) || pathGuid == ev.LocalPartyGuid)
                {
                    var (mutated, rejected) = localLobbyState.ProcessMailboxEntry(entry);
                    TraceLocalMailbox(entry, pathGuid, "processed", rejected);
                    changed |= mutated;
                }
            }
        }

        if (changed)
        {
            SignalNativeLoop();
            actor.PublishCoop("LocalLobbyReady");
        }
    }

    private void HandleLocalPartyClearedOnActor(LocalPartyClearedEvent ev)
    {
        if (ev.ForgePid != attachedForgePid || ev.ForgeCreation != attachedForgeCreation)
            return;

        if (!localLobbyState.HasActiveParty || localLobbyState.PartyGuid != ev.DepartedPartyGuid)
            return;

        localLobbyState.ResetAll();
        if (activePartyGuid == ev.DepartedPartyGuid)
        {
            activePartyGuid = null;
        }
        if (lastSwitchedLocalStandbyParty == ev.DepartedPartyGuid)
        {
            lastSwitchedLocalStandbyParty = Guid.Empty;
        }
        SignalNativeLoop();
        actor.PublishCoop("LocalLobbyCleared");
    }

    private void HandleLocalMailboxBatchOnActor(LocalMailboxBatchEvent ev)
    {
        if (ev.ForgePid != attachedForgePid || ev.ForgeCreation != attachedForgeCreation || ev.Entries.Length == 0)
            return;

        var changed = false;
        var processRoom = (coopSessionGen, attachedForgePid, attachedForgeCreation);
        var armOnCampaignInput = phase == CoopClientPhase.StagedWaiting && lastKnownRoomPhase == CoopRoomPhase.OpenLobby &&
            joiningSquad is null && localBundleReady && (isLocalBootstrap || udpVerified) &&
            attachedForgePid > 0 && attachedForgeCreation > 0 && persistentSquadArmed != processRoom;
        foreach (var entry in ev.Entries)
        {
            var hasParty = TryExtractPartyGuidFromPath(entry.Path, out var pathGuid);
            if (hasParty &&
                ((sharedPartyGuid != Guid.Empty && pathGuid == sharedPartyGuid) ||
                 retiredRoomPartyGuids.Contains(pathGuid)))
            {
                TraceLocalMailbox(entry, pathGuid, "shared-or-retired");
                continue;
            }

            var command = LocalLobbyState.ResolveCommandName(entry);
            if (armOnCampaignInput && hasParty && (!localLobbyState.HasActiveParty || pathGuid == localLobbyState.PartyGuid) &&
                (command is "UpdateCampaignUi" or "StartCampaign" ||
                 command == "LobbyMenuActivityFocus" && LocalLobbyState.IsCampaignFocus(entry.Body)))
            {
                persistentSquadArmed = processRoom;
                armOnCampaignInput = false;
                changed = true;
            }

            if (!localLobbyState.HasActiveParty)
            {
                if (command is not ("JoinLobbyRequest" or "InitializeLobby" or "LocalPlayerInfo"))
                {
                    TraceLocalMailbox(entry, pathGuid, "no-local-party");
                    continue;
                }

                if (hasParty && pathGuid != Guid.Empty &&
                    actor.TryGetActiveForge(out _, out var xuid, out var idRev))
                {
                    changed |= localLobbyState.BindLocalParty(pathGuid, xuid, idRev);
                    if (phase is CoopClientPhase.LocalStandby or CoopClientPhase.StagedWaiting)
                    {
                        activePartyGuid = pathGuid;
                    }
                }
                else
                {
                    pendingBootstrapMailboxEntries.Add(entry);
                    TraceLocalMailbox(entry, pathGuid, "awaiting-local-party");
                    continue;
                }
            }

            if (hasParty && pathGuid != localLobbyState.PartyGuid)
            {
                TraceLocalMailbox(entry, pathGuid, "different-party");
                continue;
            }

            var (mutated, rejected) = localLobbyState.ProcessMailboxEntry(entry);
            TraceLocalMailbox(entry, pathGuid, "processed", rejected);
            changed |= mutated;
        }

        if (changed)
        {
            SignalNativeLoop();
        }
    }

    private void TraceLocalMailbox(SubmittedMailboxEntry entry, Guid party, string outcome, string? rejection = null) =>
        actor.NativeLobbyTrace?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"{{\"utc\":\"{timeProvider.GetUtcNow():O}\",\"event\":\"action28.local\",\"pid\":{attachedForgePid},\"creation\":{attachedForgeCreation}," +
            $"\"phase\":\"{phase}\",\"coopGen\":{coopSessionGen},\"party\":\"{party:D}\",\"localParty\":\"{localLobbyState.PartyGuid:D}\"," +
            $"\"seq\":{entry.Sequence},\"command\":\"{JsonEncodedText.Encode(entry.TypeName)}\",\"outcome\":\"{outcome}\"," +
            $"\"rejection\":\"{rejection ?? string.Empty}\"}}"));

    private void HandleNativeLobbyDepartedEventOnActor(NativeLobbyDepartedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || ev.ForgePid != attachedForgePid ||
            ev.ForgeCreation != attachedForgeCreation || phase != CoopClientPhase.InRoomLobby)
            return;

        HandleNativeLobbyDepartedOnActor(ev.SoloPartyGuid, publish: true);
    }

    private void HandleStandbySoloPartyObservedOnActor(StandbySoloPartyObservedEvent ev)
    {
        if (ev.CoopGen != coopSessionGen ||
            phase != CoopClientPhase.StagedWaiting ||
            ev.SoloPartyGuid is not { } solo ||
            solo == Guid.Empty ||
            solo == sharedPartyGuid)
        {
            return;
        }

        if (actor.TryGetActiveForge(out _, out var xuid, out var idRev))
        {
            _ = localLobbyState.BindLocalParty(solo, xuid, idRev);
        }

        activePartyGuid = solo;
        SignalNativeLoop();
        actor.PublishCoop("CoopRoomUpdated");
    }

    private void HandleNativeLobbyDepartedOnActor(Guid? observedSoloParty, bool publish)
    {
        if (phase != CoopClientPhase.InRoomLobby)
            return;

        phase = CoopClientPhase.StagedWaiting;
        if (observedSoloParty is { } solo && solo != Guid.Empty && solo != sharedPartyGuid)
        {
            activePartyGuid = solo;
            lastSwitchedLocalStandbyParty = solo;
            if (actor.TryGetActiveForge(out _, out var xuid, out var idRev))
            {
                _ = localLobbyState.BindLocalParty(solo, xuid, idRev);
            }
        }
        else
        {
            localLobbyState.ResetAll();
            activePartyGuid = null;
        }

        // Keep the single process-scoped nativeLoopWorker alive and immediately transition it to LocalStandby (0x100)!
        SignalNativeLoop();

        if (!isLocalBootstrap &&
            activeUdpTicket is not null &&
            !udpKeepaliveWorker.IsRunning &&
            lastKnownRoomPhase == CoopRoomPhase.OpenLobby)
        {
            StartUdpKeepaliveOnActor(immediateProbe: true);
        }

        if (publish)
        {
            actor.PublishCoop("CoopRoomUpdated");
        }
    }

    private void HandleMailboxSnapshotOnActor(MailboxSnapshotEvent ev)
    {
        if (ev.CoopGen != coopSessionGen || phase is CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby)
            return;

        if (ev.RoomRevision < lastAppliedRoomRevision)
            return;

        lastAppliedRoomRevision = Math.Max(lastAppliedRoomRevision, ev.RoomRevision);
        latestNativeLobbySnapshotBytes = ev.SnapshotBytes;
        latestNativeLobbySnapshotRevision = ev.RoomRevision;
        SignalNativeLoop();
    }


    private void EnqueueTmsManifestSyncOnActor(CoopTmsPeerManifest manifest)
    {
        var key = (manifest.Scid, manifest.SlotPath);
        if (!pendingTmsManifests.TryGetValue(key, out var previous) || manifest.SaveRevision >= previous.SaveRevision)
            pendingTmsManifests[key] = manifest;
        DrainPendingTmsManifestsOnActor();
    }

    private void DrainPendingTmsManifestsOnActor(bool pollDirty = false)
    {
        if (reconnecting ||
            phase is not (CoopClientPhase.InRoomLobby or CoopClientPhase.InDedicatedMatch) ||
            (!pollDirty && pendingTmsManifests.Count == 0) || tmsWorker.IsAssigned ||
            tmsSync is not { IsConfigured: true } ||
            peer is null ||
            !actor.TryGetActiveForge(out var transport, out _, out _))
        {
            return;
        }

        var batch = pollDirty ? Array.Empty<CoopTmsPeerManifest>() : pendingTmsManifests.Values.ToArray();
        var settled = new List<CoopTmsPeerManifest>(batch.Length);
        var currentGen = coopSessionGen;
        var currentSync = tmsSync;
        var currentPeer = peer;
        tmsWorker.Start(async ct =>
        {
            if (pollDirty)
            {
                try { await currentSync.PollDirtyAndPushAsync(currentPeer, transport, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    await actor.TryPostCoopEventAsync(new TmsSyncFailedEvent(currentGen, "dirty slots",
                        (ex as ForgeOperationException)?.Code ?? "TMS_DIRTY_PUSH_FAILED", ex.Message), ct).ConfigureAwait(false);
                }
            }
            else
            {
                foreach (var manifest in batch)
                {
                    if (ct.IsCancellationRequested || currentPeer.IsClosed)
                        break;

                    try
                    {
                        var result = await currentSync.HandleManifestSyncAsync(
                            manifest, currentPeer, transport,
                            shouldRemountIfOnTheater: token => IsClientOnTheaterLobbyAsync(transport, token),
                            ct).ConfigureAwait(false);
                        if (result != ManifestSyncResult.Pending && !ct.IsCancellationRequested)
                            settled.Add(manifest);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        var code = ex is ForgeOperationException opEx ? opEx.Code : "TMS_MANIFEST_SYNC_FAILED";
                        await actor.TryPostCoopEventAsync(new TmsSyncFailedEvent(currentGen, manifest.SlotPath, code, ex.Message), ct)
                            .ConfigureAwait(false);
                    }
                }
            }
            await actor.TryPostCoopEventAsync(
                new TmsBatchCompletedEvent(currentGen, currentPeer, transport, batch, settled, ct), ct).ConfigureAwait(false);
        });
    }

    private void CompleteTmsBatchOnActor(TmsBatchCompletedEvent completed)
    {
        if (completed.WorkerToken.IsCancellationRequested)
            return;
        _ = tmsWorker.DetachAndCancel()();
        if (completed.CoopGen != coopSessionGen || !ReferenceEquals(peer, completed.Peer) ||
            !actor.IsActiveTransport(completed.Transport))
            return;

        foreach (var manifest in completed.Settled)
        {
            var key = (manifest.Scid, manifest.SlotPath);
            if (pendingTmsManifests.TryGetValue(key, out var latest) && ReferenceEquals(latest, manifest))
                pendingTmsManifests.Remove(key);
        }

        // A failed slot waits for the next push, rebind or lobby transition.
        if (pendingTmsManifests.Values.Any(latest => !completed.Attempted.Any(item => ReferenceEquals(item, latest))))
            DrainPendingTmsManifestsOnActor();
    }
}
