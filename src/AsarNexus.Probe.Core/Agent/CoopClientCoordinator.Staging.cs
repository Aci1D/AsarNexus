using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Agent;

internal sealed partial class CoopClientCoordinator
{

    internal (string? ErrorCode, string? ErrorMessage, ResolvedJoinTarget? Target) ValidateJoinRequest(ControlRequest request)
    {
        if (phase != CoopClientPhase.LocalStandby || cleanupInProgress)
        {
            return ("COOP_SESSION_ACTIVE", "Leave the current co-op room before joining another room.", null);
        }

        var join = request.CoopJoin is { } provided
            ? provided with
            {
                InviteUri = string.IsNullOrWhiteSpace(provided.InviteUri) ? request.InviteUri : provided.InviteUri,
                LocalBootstrapSecret = string.IsNullOrWhiteSpace(provided.LocalBootstrapSecret)
                    ? request.LocalBootstrapSecret
                    : provided.LocalBootstrapSecret,
            }
            : new CoopJoinRequest(
                DisplayName: "Player",
                InviteUri: request.InviteUri,
                LocalBootstrapSecret: request.LocalBootstrapSecret);

        if (string.IsNullOrWhiteSpace(join.DisplayName) || join.DisplayName.Trim().Length > 64)
        {
            return ("COOP_DISPLAY_NAME_INVALID", "A non-empty display name (<= 64 chars) is required.", null);
        }

        var displayName = join.DisplayName.Trim();
        var hasSecret = !string.IsNullOrWhiteSpace(join.LocalBootstrapSecret);
        var hasInvite = !string.IsNullOrWhiteSpace(join.InviteUri);
        if (!hasSecret && !hasInvite)
        {
            return ("COOP_JOIN_TARGET_REQUIRED", "Supply either an InviteUri or a LocalBootstrapSecret.", null);
        }

        CoopInvite? parsedInvite = null;
        if (hasInvite)
        {
            try
            {
                parsedInvite = CoopInviteWire.ParseInviteUri(join.InviteUri, timeProvider.GetUtcNow());
            }
            catch (CoopInviteWireException ex)
            {
                return (ex.Code, $"Invalid invitation URI ({ex.Code}).", null);
            }
        }

        if (hasSecret)
        {
            var roomId = join.RoomId ?? parsedInvite?.RoomId ?? Guid.Empty;
            var roomGen = join.RoomGeneration ?? parsedInvite?.Generation ?? 0;
            var fp = !string.IsNullOrWhiteSpace(join.LocalHostFingerprint)
                ? join.LocalHostFingerprint.Trim()
                : parsedInvite?.Fingerprint;
            var endpoint = !string.IsNullOrWhiteSpace(join.LocalHostEndpoint)
                ? join.LocalHostEndpoint.Trim()
                : parsedInvite is not null && EndpointTarget.TryParse(parsedInvite.AdvertisedTcpEndpoint, out var parsedEp, out _)
                    ? $"127.0.0.1:{parsedEp.Port}"
                    : null;

            if (roomId == Guid.Empty || roomGen == 0 || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(fp))
            {
                return ("COOP_LOCAL_BOOTSTRAP_INCOMPLETE",
                    "Local bootstrap requires RoomId, RoomGeneration, LocalHostEndpoint, and 64-hex fingerprint (or InviteUri).", null);
            }

            try { _ = PeerSessionClient.ParseFingerprint256(fp); }
            catch (ForgeOperationException ex) { return (ex.Code, ex.Message, null); }

            return (null, null, new ResolvedJoinTarget(
                join with { DisplayName = displayName },
                IsLocalBootstrap: true,
                RoomId: roomId,
                RoomGeneration: roomGen,
                ConnectEndpoint: endpoint,
                FingerprintHex: fp.ToLowerInvariant(),
                InviteToken: null,
                LocalBootstrapSecret: join.LocalBootstrapSecret!.Trim(),
                InviteUri: join.InviteUri));
        }

        return (null, null, new ResolvedJoinTarget(
            join with { DisplayName = displayName },
            IsLocalBootstrap: false,
            RoomId: parsedInvite!.RoomId,
            RoomGeneration: parsedInvite.Generation,
            ConnectEndpoint: parsedInvite.AdvertisedTcpEndpoint,
            FingerprintHex: parsedInvite.Fingerprint,
            InviteToken: parsedInvite.InviteToken,
            LocalBootstrapSecret: null,
            InviteUri: join.InviteUri));
    }

    internal ulong BeginConnectingStaging()
    {
        var nextGen = ++coopSessionGen;
        phase = CoopClientPhase.ConnectingStaging;
        joinedRoom = null;
        return nextGen;
    }

    internal void AbortConnectingStaging(ulong gen)
    {
        if (gen == coopSessionGen && phase == CoopClientPhase.ConnectingStaging)
        {
            phase = CoopClientPhase.LocalStandby;
            joinedRoom = null;
        }
    }

    internal async Task<JoinStagedResult> ExecuteConnectAndStageAsync(
        ulong gen,
        ResolvedJoinTarget target,
        bool actorHasLiveBundle,
        CancellationToken ct)
    {
        var bundleReady = EvaluateLocalBundleReady(target.Request.CacheRoot, actorHasLiveBundle, ct);
        PeerSessionClient? connectedPeer = null;
        UdpProbeClient? probeClient = null;
        try
        {
            connectedPeer = await PeerSessionClient.ConnectAsync(
                rawEndpoint: target.ConnectEndpoint,
                expectedFingerprintHex: target.FingerprintHex,
                roomGeneration: target.RoomGeneration,
                onPushFrame: (connId, frame) => HandleInboundPushOffActorAsync(gen, connId, frame),
                onDisconnected: (connId, reason) =>
                {
                    _ = actor.PostCoopEventAsync(new PeerDisconnectedEvent(gen, connId, reason));
                },
                resolver: endpointResolver,
                timeProvider: timeProvider,
                pingInterval: options.PeerPingInterval,
                cancellationToken: ct).ConfigureAwait(false);

            StageSeatResult stage;
            if (target.IsLocalBootstrap)
            {
                stage = await connectedPeer.RedeemLocalBootstrapAsync(
                    new RedeemLocalBootstrapRequest(
                        target.RoomId.ToString("D", CultureInfo.InvariantCulture),
                        target.RoomGeneration,
                        target.LocalBootstrapSecret!,
                        target.Request.DisplayName,
                        bundleReady),
                    ct).ConfigureAwait(false);
            }
            else
            {
                stage = await connectedPeer.RedeemInviteAsync(
                    new RedeemInviteRequest(
                        target.RoomId.ToString("D", CultureInfo.InvariantCulture),
                        target.RoomGeneration,
                        target.InviteToken!,
                        target.Request.DisplayName,
                        bundleReady),
                    ct).ConfigureAwait(false);
            }

            UdpProbeBurstResult burst;
            if (target.IsLocalBootstrap)
            {
                burst = new UdpProbeBurstResult(Succeeded: true, RttMs: null, MatchedSequence: null);
            }
            else
            {
                probeClient = CreateUdpProbeClient(stage.UdpTicket, (byte)stage.Slot);
                burst = await probeClient.BurstProbeAsync(ct).ConfigureAwait(false);
            }

            var stageReported = false;
            try
            {
                var ack = await connectedPeer.ReportClientStageAsync(
                    new ReportClientStageRequest(
                        UdpEchoObserved: burst.Succeeded,
                        UdpRttMs: burst.RttMs,
                        LocalBundleReady: bundleReady),
                    ct).ConfigureAwait(false);
                stageReported = ack.Ok;
            }
            catch (ForgeOperationException) when (!burst.Succeeded)
            {
                // Keep staged connection even when UDP echo did not arrive yet.
            }

            var initialPush = await connectedPeer.RequestRoomStateAsync(
                new RequestRoomStateRequest(stage.ConnectionInstanceId), ct).ConfigureAwait(false);

            var result = new JoinStagedResult(
                gen, target.Request, target.IsLocalBootstrap, target.RoomId, target.RoomGeneration,
                target.ConnectEndpoint, target.FingerprintHex, target.InviteUri,
                connectedPeer, stage, probeClient, burst, stageReported, bundleReady, initialPush);
            connectedPeer = null;
            probeClient = null;
            return result;
        }
        finally
        {
            await DisposeQuietlyAsync(probeClient).ConfigureAwait(false);
            await DisposeQuietlyAsync(connectedPeer).ConfigureAwait(false);
        }
    }

    internal void ApplyJoinStaged(JoinStagedResult staged)
    {
        if (staged.CoopGen != coopSessionGen || phase != CoopClientPhase.ConnectingStaging)
        {
            ChainBackgroundCleanup(async () =>
            {
                await DisposeQuietlyAsync(staged.UdpClient).ConfigureAwait(false);
                await DisposeQuietlyAsync(staged.Peer).ConfigureAwait(false);
            });
            return;
        }

        ResetRoomSessionState();
        joinRequest = staged.Request;
        peer = staged.Peer;
        activeClientConnectionId = staged.Peer.ClientConnectionId;
        activeConnectionInstanceId = staged.Stage.ConnectionInstanceId;
        activeRoomId = staged.RoomId;
        activeRoomGeneration = staged.RoomGeneration;
        activeAdvertisedTcp = staged.AdvertisedTcp;
        activeAdvertisedUdp = staged.Stage.UdpTicket.TargetEndpoint;
        activeInviteUri = staged.InviteUri;
        activeFingerprintHex = staged.FingerprintHex;
        activeRebindSecret = staged.Stage.RebindSecret;
        seatSlot = staged.Stage.Slot;
        isLeader = staged.Stage.IsLeader;
        isLocalBootstrap = staged.IsLocalBootstrap;
        activeUdpTicket = staged.Stage.UdpTicket;
        udpProbeClient = staged.UdpClient;
        udpVerified = staged.IsLocalBootstrap || staged.InitialBurst.Succeeded;
        udpRttMs = staged.IsLocalBootstrap ? null : staged.InitialBurst.RttMs;
        if (staged.StageReported)
            ConfirmUdpStage(udpVerified, udpRttMs);
        localBundleReady = staged.LocalBundleReady;
        tmsSync = new TmsClientSync(
            localRoot: options.TmsLocalRoot,
            applyForgeAcl: options.ApplyTmsForgeAcl ?? (options.ForgeSessionLauncher is null),
            timeProvider: timeProvider);

        phase = CoopClientPhase.StagedWaiting;
        ApplyRoomStatePushOnActor(staged.InitialPush, allowKeepaliveRestart: false);

        if (lastKnownRoomPhase == CoopRoomPhase.OpenLobby)
        {
            StartUdpKeepaliveOnActor();
        }

        SignalNativeLoop();

        if (peer is { IsClosed: true } closedPeer)
        {
            HandlePeerDisconnectedOnActor(new PeerDisconnectedEvent(coopSessionGen, closedPeer.ClientConnectionId, "PEER_CLOSED_BEFORE_ADOPT"));
        }
    }

    internal (string? ErrorCode, string? ErrorMessage, Func<CancellationToken, Task<UdpRetestResult>>? Work)
        PrepareRetestCoopUdp()
    {
        if (phase is CoopClientPhase.LocalStandby or CoopClientPhase.ConnectingStaging or CoopClientPhase.LeavingToStandby ||
            peer is null || activeUdpTicket is null)
        {
            return ("COOP_NOT_STAGED", "Join a co-op room before retesting UDP connectivity.", null);
        }

        if (lastKnownRoomPhase != CoopRoomPhase.OpenLobby)
        {
            return ("UDP_PROBE_INACTIVE", "Cannot retest UDP connectivity while a match is in progress.", null);
        }

        var gen = coopSessionGen;
        var currentPeer = peer;
        var connInst = activeConnectionInstanceId!;
        var ticket = activeUdpTicket;
        var slot = (byte)seatSlot;
        var bundleReady = localBundleReady;
        var localHost = isLocalBootstrap;

        return (null, null, async ct =>
        {
            var verified = localHost;
            int? rtt = null;
            if (!localHost)
            {
                await using var probe = CreateUdpProbeClient(ticket, slot);
                var burst = await probe.BurstProbeAsync(ct).ConfigureAwait(false);
                verified = burst.Succeeded;
                rtt = burst.RttMs;
            }

            _ = await currentPeer.ReportClientStageAsync(
                new ReportClientStageRequest(verified, rtt, bundleReady), ct).ConfigureAwait(false);
            var push = await currentPeer.RequestRoomStateAsync(new RequestRoomStateRequest(connInst), ct).ConfigureAwait(false);
            return new UdpRetestResult(gen, verified, rtt, push);
        });
    }

    internal void ApplyUdpRetestResult(UdpRetestResult result)
    {
        if (result.CoopGen != coopSessionGen || phase == CoopClientPhase.LocalStandby)
            return;
        udpVerified = result.UdpVerified;
        udpRttMs = result.UdpRttMs;
        if (result.Push is not null)
        {
            ApplyRoomStatePushOnActor(result.Push);
        }
    }

    internal (string? ErrorCode, string? ErrorMessage, bool AlreadyInLobby)
        ValidateJoinLeaderSquadOnActor()
    {
        if (cleanupInProgress)
        {
            return ("CLEANUP_IN_PROGRESS", "Co-op cleanup is in progress.", false);
        }

        if (phase is CoopClientPhase.LocalStandby or CoopClientPhase.ConnectingStaging or CoopClientPhase.LeavingToStandby ||
            peer is null)
        {
            return ("COOP_NOT_STAGED", "Join a co-op room before joining the leader squad.", false);
        }

        if (phase == CoopClientPhase.InRoomLobby)
        {
            return (null, null, true);
        }

        if (phase is CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch ||
            lastKnownRoomPhase != CoopRoomPhase.OpenLobby)
        {
            return ("MATCH_IN_PROGRESS_NO_DROP_IN",
                "A match is currently in progress; remain in the room and join after the match finishes.", false);
        }

        if (!localBundleReady)
        {
            return ("SEAT_BUNDLE_NOT_READY",
                "Campaign assets must be ready before joining the leader squad.", false);
        }

        if (!isLocalBootstrap && !udpVerified)
        {
            return ("SEAT_UDP_NOT_VERIFIED",
                "Verify UDP 1343 connectivity before joining the leader squad.", false);
        }

        return (null, null, false);
    }


    private void StartUdpKeepaliveOnActor(bool immediateProbe = false)
    {
        if (isLocalBootstrap || activeUdpTicket is null || seatSlot < 0 ||
            peer is null || string.IsNullOrEmpty(activeClientConnectionId))
            return;

        if (udpKeepaliveWorker.IsAssigned)
            StopUdpKeepaliveOnActor();
        var gen = coopSessionGen;
        var connectionId = activeClientConnectionId!;
        var client = udpProbeClient ?? CreateUdpProbeClient(activeUdpTicket, (byte)seatSlot);
        udpProbeClient = client;

        StartWorker(udpKeepaliveWorker, async ct =>
        {
            if (immediateProbe)
            {
                var burst = await client.BurstProbeAsync(ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                {
                    _ = actor.PostCoopEventAsync(new UdpKeepaliveUpdatedEvent(
                        gen, connectionId, new UdpKeepaliveUpdate(burst.Succeeded, burst.RttMs, burst.Succeeded ? 0 : 1), ct));
                }
            }

            await client.RunKeepaliveAsync(update =>
            {
                _ = actor.PostCoopEventAsync(new UdpKeepaliveUpdatedEvent(gen, connectionId, update, ct));
            }, ct).ConfigureAwait(false);
        });
    }

    private void StopUdpKeepaliveOnActor()
    {
        var drain = udpKeepaliveWorker.DetachAndCancel();
        var client = udpProbeClient;
        udpProbeClient = null;
        ChainBackgroundCleanup(async () =>
        {
            await drain().ConfigureAwait(false);
            await DisposeQuietlyAsync(client).ConfigureAwait(false);
        });
    }

}
