using System.Net;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.Probe.Core.Host;

/// <summary>
/// Single-writer Host room authority Actor directly replacing the Step 01 <c>HostControlActor</c> stub.
/// Owns the complete decoupled room lifecycle (<c>Stopped -&gt; OpenLobby -&gt; PreparingMatch -&gt;
/// HandingOff -&gt; InGame -&gt; Stopping</c>), single-turn startup roster freeze,
/// real <c>1343/udp</c> connectivity probe + port handoff, TLS 1.3 peer control plane, cross-process
/// local privilege verification, and zero-leak two-phase game session handoff.
/// </summary>
public sealed partial class RoomAuthorityActor : ControlActor
{
    public static readonly TimeSpan DefaultHandoffAckTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultUdpReceiptMaxAge = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan DefaultWatchdogInterval = TimeSpan.FromSeconds(1);

    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;

    private readonly int? overrideTcpListenPort;
    private readonly int? overrideUdpProbePort;
    private readonly TmsStore tmsStore;
    private readonly IAsyncDisposable? ownedMatchBackend;
    private readonly IMatchBackend matchBackend;
    private readonly ILocalForgeIdentityVerifier localIdentityVerifier;
    private readonly Func<DsServerSelection, DsRuntimeInspection> dsManifestValidator;
    private readonly TimeSpan handoffAckTimeout;
    private readonly TimeSpan peerInactivityTimeout;
    private readonly TimeSpan peerWriteTimeout;
    private readonly TimeSpan peerPingInterval;
    private readonly TimeSpan seatGraceTimeout;
    private readonly TimeSpan matchSeatGraceTimeout;
    private readonly TimeSpan udpReceiptMaxAge;
    private readonly TimeSpan watchdogInterval;
    private readonly int maxConcurrentTmsSeats;
    private readonly Action<HostMailboxObservation>? onMailboxObserved;
    public event Action<string>? MailboxTrace;
    public event Action<string>? MatchTrace;
    private readonly CancellableTaskSlot watchdogSlot = new();

    private CoopRoomPhase roomPhase = CoopRoomPhase.Stopped;
    private ulong roomGeneration;
    private ulong matchGeneration;
    private ActiveRoomState? room;
    private DsBootAcceptanceResult? lastBootAcceptance;
    private string? activeSuccessEvent;
    private int watchdogTickPending;

    public RoomAuthorityActor() : this(options: null)
    {
    }

    internal RoomAuthorityActor(RoomAuthorityOptions? options) : base(DaemonRole.Host, options?.TimeProvider)
    {
        overrideTcpListenPort = options?.OverrideTcpListenPort;
        overrideUdpProbePort = options?.OverrideUdpProbePort;
        tmsStore = options?.TmsStore ?? new TmsStore(options?.TmsRootDirectory ?? TmsStore.DefaultRootDirectory, TimeProvider);
        if (options?.MatchBackend is { } configuredBackend)
        {
            matchBackend = configuredBackend;
        }
        else if (OperatingSystem.IsWindows())
        {
            var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                NativeDirectory: options?.NativeDirectory,
                RunsRootDirectory: options?.DsRunsRootDirectory,
                TimeProvider: TimeProvider,
                OnMatchInGame: NotifyMatchInGameAsync,
                OnMatchEnded: NotifyLocalDsMatchEndedAsync,
                OnMissionAdvance: NotifyMissionAdvanceAsync,
                OnHostTmsCommitted: (rGen, mGen, meta) => { _ = PostActorEventAsync(new HostTmsCommitted(rGen, mGen, meta)); },
                OnReportFrame: options?.OnDsReportFrame));
            ownedMatchBackend = runner;
            matchBackend = runner;
        }
        else
        {
            matchBackend = UnimplementedMatchBackend.Instance;
        }

        localIdentityVerifier = options?.LocalIdentityVerifier ?? new WindowsLocalForgeIdentityVerifier();
        dsManifestValidator = options?.DsManifestValidator
            ?? (static sel => DsRuntimeReader.Inspect(sel, checkProgramSource: true));
        handoffAckTimeout = options?.HandoffAckTimeout ?? DefaultHandoffAckTimeout;
        peerInactivityTimeout = options?.PeerInactivityTimeout ?? TlsPeerServer.DefaultInactivityTimeout;
        peerWriteTimeout = options?.PeerWriteTimeout ?? TlsPeerServer.DefaultWriteTimeout;
        peerPingInterval = options?.PeerPingInterval ?? TlsPeerServer.DefaultPingInterval;
        seatGraceTimeout = options?.SeatGraceTimeout ?? SeatLedger.DefaultGraceTimeout;
        matchSeatGraceTimeout = options?.MatchSeatGraceTimeout ?? options?.SeatGraceTimeout ?? SeatLedger.DefaultMatchGraceTimeout;
        udpReceiptMaxAge = options?.UdpReceiptMaxAge ?? DefaultUdpReceiptMaxAge;
        watchdogInterval = options?.WatchdogInterval ?? DefaultWatchdogInterval;
        maxConcurrentTmsSeats = options?.MaxConcurrentTmsSeats ?? SeatTmsScheduler.DefaultMaxConcurrentSeats;
        onMailboxObserved = options?.OnMailboxObserved;
    }

    internal TmsStore TmsStore => tmsStore;
    internal MatchRunner? OwnedMatchRunner => ownedMatchBackend as MatchRunner;
    internal int ActiveTcpPort => room?.TlsServer.BoundPort ?? 0;
    internal int ActiveUdpProbePort => room?.UdpProbe.BoundPort ?? 0;
    internal bool IsUdpProbeRunning => room?.UdpProbe.IsRunning ?? false;
    internal string? ActiveTlsFingerprintHex => room?.TlsServer.FingerprintHex;
    internal Guid ActiveSharedPartyGuid => room?.Ledger.SharedPartyGuid ?? Guid.Empty;
    internal CoopRoomPhase CurrentRoomPhase => roomPhase;
    internal bool CurrentLeaderLobbyReady => room is { } r &&
        r.Ledger.EvaluateLeaderLobbyReady(roomPhase, r.Projector.LobbyInitialized, r.Projector.PartyJoinObserved).Ready;
    internal bool ActiveLobbyInitialized => room?.Projector.LobbyInitialized ?? false;
    internal bool ActivePartyJoinObserved => room?.Projector.PartyJoinObserved ?? false;
    internal LobbyMenuActivity ActiveCurrentActivity => room?.Projector.CurrentActivity ?? LobbyMenuActivity.None;
    internal int? ActiveFocusActivity => room?.Projector.FocusActivity;
    internal int ActiveCampaignSelectionBytes => room?.Projector.CampaignSelectionBytes?.Length ?? 0;
    internal bool ActiveDsManifestReady => room?.Ledger.DsManifestReady ?? false;
    internal int ActiveDeferredTmsSyncCount => room?.DeferredTmsSyncs.Count ?? 0;
    internal CoopTmsResumeIntent? ActiveVerifiedResume => room?.Projector.VerifiedResume;
    internal TimeSpan LeaderPostMatchTmsSyncTimeout { get; set; } = DefaultLeaderPostMatchTmsSyncTimeout;

    private bool IsRunning => room is not null && roomPhase is not (CoopRoomPhase.Stopped or CoopRoomPhase.Stopping);
    private bool IsActiveRoom(ulong targetRoomGen) => IsRunning && targetRoomGen == roomGeneration;

    internal Task<bool> AbortSeatConnectionAsync(int slot, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = PostActorEventAsync(new AbortSeatConnectionRequest(slot, tcs), ct);
        return tcs.Task;
    }

    internal Task<(bool Ok, string ErrorCode)> SetVerifiedResumeAsync(CoopTmsResumeIntent? intent, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = PostActorEventAsync(new VerifiedResumeUpdate(intent, tcs), ct);
        return tcs.Task;
    }

    public ValueTask NotifyMatchInGameAsync(
        ulong targetRoomGeneration,
        ulong targetMatchGeneration,
        CancellationToken ct = default) =>
        PostActorEventAsync(new MatchInGameObserved(targetRoomGeneration, targetMatchGeneration), ct);

    public ValueTask NotifyMatchEndedAsync(
        ulong targetRoomGeneration,
        ulong targetMatchGeneration,
        bool completed,
        CampaignLevel? playedLevel = null,
        string? reason = null,
        CancellationToken ct = default) =>
        PostActorEventAsync(new MatchEndRequested(targetRoomGeneration, targetMatchGeneration, completed, playedLevel, reason,
            reason is not null && reason.StartsWith("DS_", StringComparison.Ordinal)
                ? new ControlError(reason, $"LocalDS ended the match ({reason}).")
                : null), ct);

    internal ValueTask NotifyLocalDsMatchEndedAsync(
        ulong targetRoomGeneration, ulong targetMatchGeneration, bool completed, CampaignLevel? playedLevel,
        ControlError outcome, CancellationToken ct) =>
        PostActorEventAsync(new MatchEndRequested(targetRoomGeneration, targetMatchGeneration, completed, playedLevel, outcome.Code, outcome), ct);

    internal ValueTask NotifyHostTmsCommittedAsync(
        ulong targetRoomGeneration,
        ulong targetMatchGeneration,
        CoopTmsBlobMetadata metadata,
        CancellationToken ct = default) =>
        PostActorEventAsync(new HostTmsCommitted(targetRoomGeneration, targetMatchGeneration, metadata), ct);

    internal ValueTask NotifyMissionAdvanceAsync(
        ulong targetRoomGeneration, ulong targetMatchGeneration, DsMissionAdvanceRequest advance, CancellationToken ct = default) =>
        PostActorEventAsync(new MissionAdvanceObserved(targetRoomGeneration, targetMatchGeneration, advance), ct);

    protected override string OperationSuccessEvent => activeSuccessEvent ?? "OperationApplied";

    protected override ControlReply HandleCommand(Guid connection, ControlRequest request) => request.Command switch
    {
        ControlCommands.ValidateRoomOptions => ValidateRoomOptions(request),
        ControlCommands.StartHost => HandleStartHost(connection, request),
        ControlCommands.StopHost => HandleStopHost(connection, request),
        ControlCommands.RotateInvite => HandleRotateInvite(request),
        ControlCommands.KickMember => HandleKickMember(request),
        ControlCommands.RunDsBootAcceptance => HandleRunDsBootAcceptance(connection, request),
        _ => base.HandleCommand(connection, request),
    };

    private ControlReply ValidateRoomOptions(ControlRequest request) =>
        CoopNetworkValidator.Validate(request.RoomOptions?.Network, out var field, out var code)
            ? Reply(request.RequestId, CommandOutcomeKind.Applied)
            : Reply(request.RequestId, CommandOutcomeKind.Failed,
                new ControlError(code, "Invalid explicit room network configuration.", field));

    private ControlReply HandleStartHost(Guid owner, ControlRequest request)
    {
        if (room is not null || roomPhase != CoopRoomPhase.Stopped)
        {
            return Fail(request.RequestId, "HOST_ALREADY_RUNNING", "A co-op host room is already running.");
        }

        var options = request.RoomOptions;
        if (!CoopNetworkValidator.Validate(options?.Network, out var field, out var netCode))
        {
            return Reply(request.RequestId, CommandOutcomeKind.Failed,
                new ControlError(netCode, "Invalid explicit room network configuration.", field));
        }

        var validatedOptions = options!;
        var bindAddress = IPAddress.Parse(validatedOptions.Network.ListenAddress);
        var udpPort = overrideUdpProbePort ?? UdpConnectivityProbe.DefaultPort;
        var nextGen = roomGeneration + 1;
        var topology = validatedOptions.LocalLeaderHosted ? RoomTopologyMode.LocalLeaderHosted : RoomTopologyMode.DedicatedUnattended;

        UdpConnectivityProbe? createdProbe = null;
        TlsPeerServer? createdServer = null;

        activeSuccessEvent = "OperationApplied";
        return StartOperation(owner, request.RequestId, "StartingHost", async (stamp, ct) =>
        {
            _ = stamp;
            ct.ThrowIfCancellationRequested();
            var requestedSelection = new DsServerSelection(
                RuntimeRoot: validatedOptions.DsRuntimeRoot,
                OverlayProgramSource: validatedOptions.OverlayProgramSource,
                OverlayUnpackedProgramRoot: validatedOptions.OverlayUnpackedProgramRoot,
                OverlayX1SourceRoot: validatedOptions.OverlayX1SourceRoot);
            var manifest = dsManifestValidator(requestedSelection);
            if (!manifest.Ready || string.IsNullOrWhiteSpace(manifest.ManifestPath))
            {
                throw new ForgeOperationException(
                    manifest.ErrorCode ?? "DS_RUNTIME_MANIFEST_INVALID",
                    manifest.ErrorMessage ?? "A valid LocalDS runtime manifest is required to start the host.");
            }

            var resolvedSelection = requestedSelection with
            {
                RuntimeRoot = manifest.ManifestPath,
                OverlayX1SourceRoot = manifest.Kind == DsRuntimeKind.Overlay ? manifest.X1Root : null,
            };

            var probe = new UdpConnectivityProbe(bindAddress, udpPort, TimeProvider);
            probe.Start();
            createdProbe = probe;

            EndpointTarget.TryParse(validatedOptions.Network.AdvertisedTcpEndpoint, out var advTcp, out _);
            var server = new TlsPeerServer(
                bindAddress,
                overrideTcpListenPort ?? validatedOptions.Network.ListenPort,
                nextGen,
                advTcp.Host,
                onFrame: (envelope, token) => PostActorEventAsync(new PeerFrameReceived(nextGen, envelope), token),
                onDisconnected: notice => { _ = PostActorEventAsync(new PeerDisconnected(nextGen, notice)); },
                onRttSample: sample => { _ = TryPostActorEvent(new PeerRttUpdated(nextGen, sample)); },
                timeProvider: TimeProvider,
                writeTimeout: peerWriteTimeout,
                inactivityTimeout: peerInactivityTimeout,
                pingInterval: peerPingInterval);
            server.Start();
            createdServer = server;

            var nowUtc = TimeProvider.GetUtcNow();
            var roomId = Guid.NewGuid();
            var sharedParty = Guid.NewGuid();
            var ledger = new SeatLedger(
                roomId, nextGen, sharedParty, topology, validatedOptions.ReusableInvite,
                dsManifestReady: true, nowUtc: nowUtc, graceTimeout: seatGraceTimeout, matchGraceTimeout: matchSeatGraceTimeout);
            var projector = new LobbyProjector();
            projector.NextRoomRevision();

            var inviteUri = CreateInviteUri(validatedOptions.Network, ledger, server, nowUtc);

            LocalBootstrapGrant? bootstrapGrant = null;
            string? bootstrapSecret = null;
            if (validatedOptions.LocalLeaderHosted)
            {
                bootstrapGrant = new LocalBootstrapGrant();
                bootstrapSecret = bootstrapGrant.ExportForLocalControl();
            }

            var state = new ActiveRoomState(
                RoomOptions: validatedOptions,
                ResolvedSelection: resolvedSelection,
                Ledger: ledger,
                Projector: projector,
                UdpProbe: probe,
                TlsServer: server,
                BootstrapGrant: bootstrapGrant,
                MaxConcurrentTmsSeats: maxConcurrentTmsSeats)
            {
                ActiveInviteUri = inviteUri,
            };

            return new StartedHostResult(state, bootstrapSecret, () =>
            {
                Interlocked.Exchange(ref createdServer, null);
                Interlocked.Exchange(ref createdProbe, null);
            });
        }, async () =>
        {
            if (Interlocked.Exchange(ref createdServer, null) is { } serverToStop)
            {
                await serverToStop.StopAsync().ConfigureAwait(false);
            }

            if (Interlocked.Exchange(ref createdProbe, null) is { } probeToStop)
            {
                await probeToStop.StopAsync().ConfigureAwait(false);
            }
        }, cleanUpOnFailure: true, replyOnCompletion: true);
    }

    private ControlReply HandleStopHost(Guid owner, ControlRequest request)
    {
        if (room is null || roomPhase == CoopRoomPhase.Stopped)
        {
            return Reply(request.RequestId, CommandOutcomeKind.Applied);
        }

        if (roomPhase == CoopRoomPhase.Stopping && !CanStartOperation)
        {
            return Fail(request.RequestId, "CLEANUP_IN_PROGRESS", "The host room is already stopping.");
        }

        if (!CanStartOperation)
        {
            return StartOperation(owner, request.RequestId, "Stopping",
                static (_, _) => Task.FromResult<object?>(null),
                static () => Task.CompletedTask);
        }

        var teardown = BeginRoomTeardownOnActor(room);
        Publish("HostStopping");

        activeSuccessEvent = "CleanupCompleted";
        return StartOperation(owner, request.RequestId, "Stopping", async (_, _) =>
        {
            await TearDownRoomAsync(teardown, "HOST_STOPPED").ConfigureAwait(false);
            return new StoppedHostResult();
        }, () => TearDownRoomAsync(teardown, "HOST_STOPPED"), cleanUpOnFailure: false, replyOnCompletion: true);
    }

    private ControlReply HandleRotateInvite(ControlRequest request)
    {
        if (!IsRunning)
        {
            return Fail(request.RequestId, "HOST_NOT_RUNNING", "Start the host room before rotating the invitation.");
        }

        var current = room!;
        var nowUtc = TimeProvider.GetUtcNow();
        current.Ledger.RotateInvite(nowUtc);
        current.ActiveInviteUri = CreateInviteUri(current.RoomOptions.Network, current.Ledger, current.TlsServer, nowUtc);
        AdvanceAndBroadcast(current, "InviteRotated");
        return Reply(request.RequestId, CommandOutcomeKind.Applied);
    }

    private ControlReply HandleKickMember(ControlRequest request)
    {
        if (!IsRunning)
        {
            return Fail(request.RequestId, "HOST_NOT_RUNNING", "Start the host room before kicking a member.");
        }

        var current = room!;
        RemovedSeatInfo? removed = null;
        if (request.TargetSlot is { } slot)
        {
            if (!current.Ledger.TryKickBySlot(slot, out var info, out var code))
            {
                return Fail(request.RequestId, code, $"Unable to kick seat slot {slot}.");
            }

            removed = info;
        }
        else if (!string.IsNullOrWhiteSpace(request.TargetXuid))
        {
            if (!CoopTmsConstants.TryValidateXuid(request.TargetXuid, out var parsedXuid, out _))
            {
                return Fail(request.RequestId, "KICK_XUID_INVALID", "TargetXuid must be a valid non-zero decimal XUID.");
            }

            if (!current.Ledger.TryKickByXuid(parsedXuid, out removed, out var code))
            {
                return Fail(request.RequestId, code, $"Unable to kick XUID {parsedXuid}.");
            }
        }
        else
        {
            return Fail(request.RequestId, "KICK_TARGET_REQUIRED", "Specify TargetSlot or TargetXuid to kick a member.");
        }

        ApplyMemberRemovalSideEffects(removed, kickReason: "KICKED_BY_HOST");
        AdvanceAndBroadcast(current, "MemberKicked");
        return Reply(request.RequestId, CommandOutcomeKind.Applied);
    }

    private ControlReply HandleRunDsBootAcceptance(Guid owner, ControlRequest request)
    {
        if (request.DsBootAcceptance is not { } bootRequest)
        {
            return Fail(request.RequestId, "DS_BOOT_ACCEPTANCE_INVALID", "DsBootAcceptance request payload is required.");
        }

        if (room is not null || roomPhase != CoopRoomPhase.Stopped || !CanStartOperation)
        {
            return Fail(
                request.RequestId,
                "DS_BOOT_ACCEPTANCE_BUSY",
                "Close any active room and finish pending operations before running LocalDS boot acceptance.");
        }

        activeSuccessEvent = "OperationApplied";
        return StartOperation(
            owner,
            request.RequestId,
            "RunningBootAcceptance",
            async (_, ct) => await matchBackend.RunBootAcceptanceAsync(bootRequest, ct).ConfigureAwait(false),
            () => matchBackend.StopMatchAsync(0, CancellationToken.None),
            cleanUpOnFailure: true,
            replyOnCompletion: true);
    }

    protected override ForgeSliceResult? ApplyOperationResult(object? result)
    {
        switch (result)
        {
            case StartedHostResult started:
                started.MarkAdopted();
                ResetPostMatchTmsTracking();
                room = started.State;
                roomGeneration = started.State.Ledger.RoomGeneration;
                roomPhase = CoopRoomPhase.OpenLobby;
                StartWatchdog(roomGeneration);
                break;

            case StoppedHostResult:
                StopWatchdog();
                ResetPostMatchTmsTracking();
                room = null;
                roomPhase = CoopRoomPhase.Stopped;
                break;

            case DsBootAcceptanceResult acceptance:
                lastBootAcceptance = acceptance;
                break;
        }

        return null;
    }

    protected override ControlReply BuildOperationReply(string requestId, object? result, ForgeSliceResult? slice)
    {
        var baseReply = base.BuildOperationReply(requestId, result, slice);
        if (result is StartedHostResult { LocalBootstrapSecret: { Length: > 0 } secret })
        {
            // Return one-time LocalBootstrapSecret exclusively in ControlReply; never expose in HostSnapshot.
            return baseReply with { LocalBootstrapSecret = secret };
        }

        if (result is DsBootAcceptanceResult acceptance)
        {
            return baseReply with { DsBootAcceptance = acceptance };
        }

        return baseReply;
    }

    protected override void OperationSettled() => activeSuccessEvent = null;

    protected override Func<Task>? CreateShutdownCleanup()
    {
        if (room is null || roomPhase == CoopRoomPhase.Stopped)
        {
            return null;
        }

        var teardown = BeginRoomTeardownOnActor(room);
        return () => TearDownRoomAsync(teardown, "HOST_SHUTDOWN");
    }

    protected override void OnCleanupCompleted(bool shutdownCleanup)
    {
        if (shutdownCleanup || roomPhase == CoopRoomPhase.Stopping)
        {
            StopWatchdog();
            ResetPostMatchTmsTracking();
            room = null;
            roomPhase = CoopRoomPhase.Stopped;
        }
    }

    protected override async ValueTask DisposeActorStateAsync()
    {
        StopWatchdog();
        try { await watchdogSlot.CurrentTask.ConfigureAwait(false); }
        catch { }

        try
        {
            if (room is { } remaining)
            {
                var teardown = BeginRoomTeardownOnActor(remaining);
                await TearDownRoomAsync(teardown, "HOST_DISPOSED").ConfigureAwait(false);
                room = null;
                roomPhase = CoopRoomPhase.Stopped;
            }
        }
        finally
        {
            if (ownedMatchBackend is not null)
                await ownedMatchBackend.DisposeAsync().ConfigureAwait(false);
        }
    }

    protected override ControlPush BuildSnapshot(string eventKind, string phase, bool cleanupInProgress, bool operationActive)
    {
        var currentRoom = room;
        var effectiveCleanup = cleanupInProgress || roomPhase == CoopRoomPhase.Stopping;
        var resolvedPhase = phase switch
        {
            "Stopped" => "Stopped",
            "Cancelling" => "Cancelling",
            _ when operationActive => phase,
            _ when currentRoom is not null => roomPhase.ToString(),
            _ => "LocalStandby",
        };

        var roomView = currentRoom?.Projector.BuildRoomView(
            currentRoom.Ledger,
            roomPhase,
            currentRoom.RoomOptions.Network,
            currentRoom.ActiveInviteUri);

        return new ControlPush(
            eventKind,
            InstanceId,
            Revision,
            Host: new HostSnapshot(
                InstanceId: InstanceId,
                RoomGeneration: roomGeneration,
                Revision: Revision,
                RoomRevision: currentRoom?.Projector.RoomRevision ?? 0,
                DaemonPid: System.Environment.ProcessId,
                Phase: resolvedPhase,
                CleanupInProgress: effectiveCleanup,
                Network: currentRoom?.RoomOptions.Network,
                ActiveInviteUri: currentRoom?.ActiveInviteUri,
                OccupiedSeats: currentRoom?.Ledger.OccupiedCount ?? 0,
                PendingSeatHolds: currentRoom?.Ledger.DisconnectedGraceCount ?? 0,
                LastError: LastError,
                TimestampUtc: TimeProvider.GetUtcNow(),
                Room: roomView,
                OperationActive: operationActive,
                LastBootAcceptance: lastBootAcceptance));
    }

    private protected override void HandleActorEvent(MailboxEvent item)
    {
        switch (item)
        {
            case PeerFrameReceived received:
                HandlePeerFrame(received);
                break;
            case PeerDisconnected disconnected:
                HandlePeerDisconnected(disconnected);
                break;
            case PeerRttUpdated rtt:
                HandlePeerRttUpdated(rtt);
                break;
            case WatchdogTick tick:
                Interlocked.Exchange(ref watchdogTickPending, 0);
                HandleWatchdogTick(tick);
                break;
            case LocalIdentityVerified verified:
                HandleLocalIdentityVerified(verified);
                break;
            case MatchBackendReady ready:
                HandleMatchBackendReady(ready);
                break;
            case MatchBackendFailed failed:
                HandleMatchBackendFailed(failed);
                break;
            case HandoffAckTimedOut timedOut:
                HandleHandoffAckTimedOut(timedOut);
                break;
            case MatchInGameObserved inGame:
                HandleMatchInGameObserved(inGame);
                break;
            case MatchEndRequested endReq:
                HandleMatchEndRequested(endReq);
                break;
            case MissionAdvanceObserved advance:
                HandleMissionAdvanceObserved(advance);
                break;
            case MissionAdvanceApplied advance:
                HandleMissionAdvanceApplied(advance);
                break;
            case MatchCleanupCompleted cleanup:
                HandleMatchCleanupCompleted(cleanup);
                break;
            case MatchCleanupUnconfirmed cleanupFailed:
                HandleMatchCleanupUnconfirmed(cleanupFailed);
                break;
            case VerifiedResumeUpdate resumeUpdate:
                HandleVerifiedResumeUpdate(resumeUpdate);
                break;
            case HostTmsCommitted hostTms:
                HandleHostTmsCommitted(hostTms);
                break;
            case TmsPeerCommitted peerTms:
                HandleTmsPeerCommitted(peerTms);
                break;
            case LeaderTmsSlotPullFinished pullDone:
                HandleLeaderTmsSlotPullFinished(pullDone);
                break;
            case TmsSeatWorkFinished seatWorkDone:
                HandleTmsSeatWorkFinished(seatWorkDone);
                break;
            case PostMatchLeaderTmsWaitTimedOut leaderTmsTimedOut:
                HandlePostMatchLeaderTmsWaitTimedOut(leaderTmsTimedOut);
                break;
            case AbortSeatConnectionRequest abortSeat:
                var aborted = room is not null &&
                              abortSeat.Slot is >= 0 and < SeatLedger.MaxSeats &&
                              room.Ledger.GetSlot(abortSeat.Slot).ConnectionId is var targetConn &&
                              targetConn != Guid.Empty &&
                              room.TlsServer.AbortConnection(targetConn);
                abortSeat.Reply.TrySetResult(aborted);
                break;
        }
    }

    private void HandleWatchdogTick(WatchdogTick tick)
    {
        if (!IsActiveRoom(tick.RoomGeneration))
        {
            return;
        }

        var current = room!;
        var changed = false;
        var expired = current.Ledger.ExpireDisconnectedGrace(TimeProvider.GetUtcNow());
        foreach (var removed in expired)
        {
            ApplyMemberRemovalSideEffects(removed, kickReason: null);
            changed = true;
        }

        if (roomPhase == CoopRoomPhase.OpenLobby && current.UdpProbe.IsRunning)
        {
            foreach (var seat in current.Ledger.Seats)
            {
                if (!seat.IsOnline || !seat.UdpVerified || seat.IsLocalHostSeat)
                {
                    continue;
                }

                if (!current.UdpProbe.HasRecentServerReceipt(seat.ProbeSessionId, udpReceiptMaxAge))
                {
                    seat.UdpVerified = false;
                    seat.UdpRttMs = null;
                    changed = true;
                }
            }
        }

        if (current.PendingMatchCleanupRetry is { } pendingRetry && !current.MatchCleanupRunning && !current.IsTearingDown)
        {
            BeginMatchCleanup(current, pendingRetry.Completed, pendingRetry.PlayedLevel, pendingRetry.Reason);
        }

        if (changed)
        {
            AdvanceAndBroadcast(current);
        }
    }

    private void AdvanceAndBroadcast(
        ActiveRoomState current,
        string eventKind = "RoomUpdated",
        bool clearGame = false,
        HashSet<int>? clearGameSlots = null)
    {
        current.Projector.NextRoomRevision();
        BroadcastRoomState(clearGame, clearGameSlots);
        Publish(eventKind);
    }

    private void BroadcastRoomState(bool clearGame = false, HashSet<int>? clearGameSlots = null)
    {
        if (room is null)
        {
            return;
        }

        var current = room;
        var rev = current.Projector.RoomRevision;
        foreach (var seat in current.Ledger.Seats)
        {
            if (!seat.IsOnline || seat.ConnectionId == Guid.Empty)
            {
                continue;
            }

            var seatClearGame = clearGame && (clearGameSlots is null || clearGameSlots.Contains(seat.Slot));
            var push = current.Projector.BuildRoomStatePush(
                current.Ledger, seat, roomPhase, seatClearGame, matchGeneration,
                current.Mission?.MissionGeneration ?? 0);
            if (current.TlsServer.TrySendPayload(
                seat.ConnectionId,
                $"push-{rev}-{seat.Slot}",
                CoopPeerMessageTypes.RoomStatePush,
                push,
                PeerJson.RoomStatePush,
                rev) && push.ClearGame)
                seat.PendingClearGameNotification = false;
        }
    }

    private void SendPeerError(Guid connectionId, string requestId, string code, string message)
    {
        if (room is null || connectionId == Guid.Empty)
        {
            return;
        }

        room.TlsServer.TrySendPayload(
            connectionId,
            requestId,
            CoopPeerMessageTypes.Error,
            new PeerErrorPayload(code, message),
            PeerJson.PeerErrorPayload,
            room.Projector.RoomRevision);
    }

    private static string CreateInviteUri(
        CoopNetworkOptions network,
        SeatLedger ledger,
        TlsPeerServer server,
        DateTimeOffset nowUtc) =>
        CoopInviteWire.CreateInviteUri(
            network,
            ledger.RoomId,
            ledger.RoomGeneration,
            ledger.ActiveInviteToken,
            server.FingerprintBytes,
            ledger.InviteExpiresAtUtc,
            nowUtc);

    private void StartWatchdog(ulong targetRoomGen)
    {
        StopWatchdog();
        if (watchdogInterval <= TimeSpan.Zero || watchdogInterval == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        watchdogSlot.Start(token => Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(watchdogInterval, TimeProvider, token).ConfigureAwait(false);
                    if (Interlocked.Exchange(ref watchdogTickPending, 1) == 0 &&
                        !TryPostActorEvent(new WatchdogTick(targetRoomGen)))
                    {
                        Interlocked.Exchange(ref watchdogTickPending, 0);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }));
    }

    private void StopWatchdog()
    {
        Interlocked.Exchange(ref watchdogTickPending, 0);
        _ = watchdogSlot.Cancel();
    }

    private RoomTeardownSnapshot BeginRoomTeardownOnActor(ActiveRoomState target)
    {
        roomPhase = CoopRoomPhase.Stopping;
        StopWatchdog();
        ResetPostMatchTmsTracking();
        var (prepTask, handoffTask, cleanupTask, tmsTask) = target.BeginTeardown();
        var activeMatchGen = matchGeneration;
        var hasActiveMatch = target.ActiveTrigger is not null || target.MatchCleanupRunning || target.PendingMatchCleanupRetry is not null;
        var cleanupAlreadyRunning = target.MatchCleanupRunning;
        return new RoomTeardownSnapshot(
            target, activeMatchGen, hasActiveMatch, cleanupAlreadyRunning, prepTask, handoffTask, cleanupTask, tmsTask);
    }

    private async Task TearDownRoomAsync(RoomTeardownSnapshot teardown, string kickReason)
    {
        var networkTasks = new Task[]
        {
            ObserveSafelyAsync(teardown.Target.UdpProbe.StopAsync()),
            ObserveSafelyAsync(teardown.Target.TlsServer.StopAsync(kickReason)),
        };
        await Task.WhenAll(networkTasks).ConfigureAwait(false);

        if (teardown.CleanupAlreadyRunning)
        {
            await ObserveSafelyAsync(teardown.CleanupTask).ConfigureAwait(false);
        }

        try
        {
            if (teardown.ActiveMatchGeneration > 0 && teardown.HasActiveMatch)
                await matchBackend.StopMatchAsync(teardown.ActiveMatchGeneration, CancellationToken.None).ConfigureAwait(false);

            await Task.WhenAll(ObserveSafelyAsync(teardown.MatchPrepTask), ObserveSafelyAsync(teardown.HandoffTimeoutTask),
                ObserveSafelyAsync(teardown.TmsWorkTask)).ConfigureAwait(false);
        }
        finally
        {
            // Match cleanup may have raced with teardown and reopened the room probe.
            await ObserveSafelyAsync(teardown.Target.UdpProbe.StopAsync()).ConfigureAwait(false);
        }

        static async Task ObserveSafelyAsync(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch { }
        }
    }
}
