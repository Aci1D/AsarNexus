using System.Runtime.Versioning;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

public enum CoopClientPhase
{
    LocalStandby = 0,
    ConnectingStaging = 1,
    StagedWaiting = 2,
    LaunchingForge = 3,
    SwitchingToRoom = 4,
    InRoomLobby = 5,
    ArmingHandoff = 6,
    InDedicatedMatch = 7,
    LeavingToStandby = 8,
}

internal sealed record CoopLaunchResult(
    WindowsPackages.ForgeProcess Process,
    ForgeProbeTransport Transport,
    string CacheRoot,
    string SnapshotId,
    CampaignBootstrap.Result Bootstrap,
    ForgeAgentActor.ForgeSession? Session = null);

internal sealed record ForgeAgentOptions(
    string? NativeDirectory = null,
    TimeProvider? TimeProvider = null,
    EndpointResolver? EndpointResolver = null,
    string? TmsLocalRoot = null,
    bool? ApplyTmsForgeAcl = null,
    int? RelayLocalPort = null,
    bool? LocalBundleReadyOverride = null,
    TimeSpan? UdpBurstInterval = null,
    TimeSpan? UdpBurstWindow = null,
    TimeSpan? UdpKeepaliveInterval = null,
    int? UdpMaxConsecutiveFailures = null,
    TimeSpan? NativeLoopLobbyInterval = null,
    TimeSpan? NativeLoopMatchInterval = null,
    TimeSpan? LobbyLeaseRenewalInterval = null,
    TimeSpan? TmsPollInterval = null,
    TimeSpan? PostMatchPollInterval = null,
    TimeSpan? HandoffEventTimeout = null,
    TimeSpan? PeerPingInterval = null,
    Func<ForgeLaunchRequest, CancellationToken, Task<CoopLaunchResult>>? ForgeSessionLauncher = null,
    TimeSpan? ReconnectGraceWindow = null,
    TimeSpan? ReconnectRetryInterval = null,
    TimeSpan? PgcrAction27HoldTimeout = null,
    Func<ulong, CancellationToken, Task>? OnHandoffBeforeAdopt = null,
    Func<(ForgeRuntimeState State, int Pid, long Creation)>? ProbeRunningForge = null,
    Func<int, long, bool>? IsForgeProcessAlive = null,
    TimeSpan? MatchReconnectGraceWindow = null,
    Action<LaunchIntentMode>? EnsureForgeLoopback = null);

/// <summary>
/// Declarative single-writer co-op client coordinator owned exclusively by <see cref="ForgeAgentActor"/>.
/// All mutable state transitions run strictly on <see cref="ForgeAgentActor"/>'s single-writer mailbox;
/// all TLS, UDP probe, UDP relay, Forge bootstrap, native op 39/49, and TMS sync I/O run off-actor
/// with generation-stamped <c>MailboxEvent</c> callbacks.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class CoopClientCoordinator
{
    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;
    private static readonly TimeSpan DefaultLobbyLeaseRenewal = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultLobbyGrantLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultGameLeaseRenewal = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DefaultGameGrantLifetime = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan DefaultProbeExchangeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultReconnectGraceWindow = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan DefaultMatchReconnectGraceWindow = TimeSpan.FromSeconds(105);
    private static readonly TimeSpan DefaultReconnectRetryInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultPgcrAction27HoldTimeout = TimeSpan.FromMinutes(10);

    private readonly ForgeAgentActor actor;
    private readonly ForgeAgentOptions options;
    private readonly TimeProvider timeProvider;
    private readonly EndpointResolver endpointResolver;

    private readonly TrackedWorker udpKeepaliveWorker = new();
    private readonly TrackedWorker nativeLoopWorker = new();
    private readonly TrackedWorker handoffWorker = new();
    private readonly TrackedWorker returnBarrierWorker = new();
    private readonly TrackedWorker tmsWorker = new();
    private readonly TrackedWorker reconnectWorker = new();

    private readonly LocalLobbyState localLobbyState = new();
    private readonly List<SubmittedMailboxEntry> pendingBootstrapMailboxEntries = [];
    private readonly HashSet<Guid> retiredRoomPartyGuids = [];
    private Guid lastSwitchedLocalStandbyParty;
    private ulong nextNativeSwitchActionId;
    private PendingRoomSwitchAction? activeRoomSwitch;
    private PendingLeaveSwitchAction? activeLeaveSwitch;
    private int nativeLoopStartCount;

    private CoopClientPhase phase = CoopClientPhase.LocalStandby;
    private ulong coopSessionGen;
    private ulong activeLeavingGen;
    private bool cleanupInProgress;
    private bool pendingPostMatchLobbyReport;
    private Guid? activePartyGuid;
    private CoopRoomView? joinedRoom;

    // Active room & peer state (strictly actor-owned)
    private PeerSessionClient? peer;
    private UdpProbeClient? udpProbeClient;
    private TmsClientSync? tmsSync;

    private string? activeClientConnectionId;
    private string? activeConnectionInstanceId;
    private (int Pid, long Creation)? boundForge;
    private ForgeDetach? pendingForgeDetach;
    private Guid activeRoomId;
    private ulong activeRoomGeneration;
    private long lastAppliedRoomRevision;
    private CoopRoomPhase lastKnownRoomPhase = CoopRoomPhase.Stopped;
    private string activeAdvertisedTcp = string.Empty;
    private string activeAdvertisedUdp = string.Empty;
    private string? activeInviteUri;
    private string activeFingerprintHex = string.Empty;
    private string activeRebindSecret = string.Empty;
    private bool reconnecting;

    private int seatSlot = -1;
    private bool isLeader;
    private bool isLocalBootstrap;
    private UdpProbeTicket? activeUdpTicket;
    private bool udpVerified;
    private int? udpRttMs;
    private bool? hostConfirmedUdpVerified;
    private int? hostConfirmedUdpRttMs;
    private long lastUdpStageReportTicks;
    private bool udpStageReportInFlight;
    private bool localBundleReady;

    private CoopJoinRequest? joinRequest;
    private int clientActivationNonce;
    private Guid sharedPartyGuid;
    private (ulong CoopGen, int Pid, long Creation)? persistentSquadArmed;
    private byte[]? latestNativeLobbySnapshotBytes;
    private long latestNativeLobbySnapshotRevision;

    private ulong activeMatchGeneration;
    private ulong lastDisarmedMatchGeneration;
    private ArmedMatchTransport? activeMatchTransport;
    private ArmedMatchTransport? pendingTransportDisarm;
    private ulong lastBridgeSequence;
    private ulong lastCommandGeneration;
    private int attachedForgePid;
    private long attachedForgeCreation;

    private readonly Dictionary<(string Scid, string SlotPath), CoopTmsPeerManifest> pendingTmsManifests = new();
    private Task? pendingClearGameTmsBarrier;
    private NativeLoopController? nativeLoopController;
    private Task backgroundDrain = Task.CompletedTask;

    internal CoopClientCoordinator(ForgeAgentActor actor, ForgeAgentOptions? options)
    {
        this.actor = actor;
        this.options = options ?? new ForgeAgentOptions();
        timeProvider = this.options.TimeProvider ?? TimeProvider.System;
        endpointResolver = this.options.EndpointResolver ?? EndpointResolver.Shared;
    }

    internal CoopClientPhase Phase => phase;
    internal bool CleanupInProgress => cleanupInProgress;
    internal bool IsActiveSession => phase != CoopClientPhase.LocalStandby;
    internal Guid? ActivePartyGuid => activePartyGuid;
    internal CoopRoomView? JoinedRoom => joinedRoom;
    internal int? LocalSeatSlot => seatSlot >= 0 ? seatSlot : null;
    internal TmsClientSync? ActiveTmsSync => tmsSync;
    internal int? ActiveRelayLocalPort => activeMatchTransport?.Relay?.LocalPort;
    internal void ForceCloseActiveRelayRemoteSocketForTesting() => activeMatchTransport?.Relay?.ForceCloseRemoteSocketForTesting();
    internal bool IsReconnecting => reconnecting;
    internal Task WaitForBackgroundCleanupAsync() => backgroundDrain;
    internal bool LocalServiceReady => nativeLoopWorker.IsRunning && attachedForgePid > 0 && localLobbyState.HasActiveParty;
    internal LocalLobbyState LocalLobby => localLobbyState;
    internal long NativeLoopControllerInstanceId => nativeLoopController?.InstanceId ?? 0;
    internal ulong NativeLoopMailboxCursor => nativeLoopController?.MailboxCursor ?? 0;
    internal int NativeLoopStartCount => Volatile.Read(ref nativeLoopStartCount);
    internal Action<LaunchIntentMode>? CustomForgeLoopbackCheck => options.EnsureForgeLoopback;

    internal Func<ForgeLaunchRequest, CancellationToken, Task<CoopLaunchResult>>? TryGetCustomForgeLauncher() =>
        options.ForgeSessionLauncher;

    // ------------------------------------------------------------------
    // Actor Mailbox Events (generation-stamped)
    // ------------------------------------------------------------------

    internal sealed record PeerPushReceivedEvent(ulong CoopGen, string ClientConnectionId, CoopPeerFrame Frame)
        : Control.ControlActor.MailboxEvent;

    internal sealed record PeerDisconnectedEvent(ulong CoopGen, string ClientConnectionId, string Reason)
        : Control.ControlActor.MailboxEvent;

    internal sealed record ForgeDetach(int Pid, long Creation);
    internal sealed record ForgeDetachAcknowledged(ulong CoopGen, ForgeDetach Process)
        : Control.ControlActor.MailboxEvent;

    internal sealed record PeerReboundEvent(
        ulong CoopGen,
        PeerSessionClient Peer,
        StageSeatResult Stage,
        RoomStatePush InitialPush,
        ForgeDetach? AcknowledgedDetach,
        int Attempts,
        long ElapsedMs,
        string InitialReason,
        CancellationToken AttemptToken,
        Func<IReadOnlyList<CoopPeerFrame>> AdoptBufferedPushes) : Control.ControlActor.MailboxEvent
    {
        internal TaskCompletionSource<bool?> Adopted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed record PeerReconnectFailedEvent(ulong CoopGen, string Code, string Message, string InitialReason)
        : Control.ControlActor.MailboxEvent;

    internal sealed record UdpKeepaliveUpdatedEvent(ulong CoopGen, string ClientConnectionId, UdpKeepaliveUpdate Update, CancellationToken WorkerToken)
        : Control.ControlActor.MailboxEvent;

    internal sealed record UdpStageReportCompletedEvent(ulong CoopGen, string ClientConnectionId, bool Verified, int? RttMs, bool Succeeded)
        : Control.ControlActor.MailboxEvent;

    internal sealed record LocalPartyObservedEvent(
        int ForgePid,
        long ForgeCreation,
        Guid LocalPartyGuid,
        ulong Xuid,
        ulong IdentityRevision)
        : Control.ControlActor.MailboxEvent;

    internal sealed record LocalPartyClearedEvent(
        int ForgePid,
        long ForgeCreation,
        Guid DepartedPartyGuid)
        : Control.ControlActor.MailboxEvent;

    internal sealed record LocalMailboxBatchEvent(
        int ForgePid,
        long ForgeCreation,
        SubmittedMailboxEntry[] Entries)
        : Control.ControlActor.MailboxEvent;

    internal sealed record NativeLobbyDepartedEvent(ulong CoopGen, int ForgePid, long ForgeCreation, Guid? SoloPartyGuid)
        : Control.ControlActor.MailboxEvent;

    internal sealed record StandbySoloPartyObservedEvent(ulong CoopGen, Guid? SoloPartyGuid)
        : Control.ControlActor.MailboxEvent;

    internal sealed record MailboxSnapshotEvent(ulong CoopGen, long RoomRevision, byte[] SnapshotBytes)
        : Control.ControlActor.MailboxEvent;

    internal sealed record GameGrantLeaseRenewedEvent(ulong CoopGen, ulong MatchGeneration, ulong NewLeaseId, uint NewRevision)
        : Control.ControlActor.MailboxEvent;

    internal sealed record HandoffArmedEvent(
        ulong CoopGen,
        ulong MatchGeneration,
        ArmedMatchTransport Resources,
        ulong CommandGeneration) : Control.ControlActor.MailboxEvent
    {
        internal TaskCompletionSource<bool> Adopted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed record HandoffFailedEvent(
        ulong CoopGen,
        ulong MatchGeneration,
        string Code,
        string Message,
        ulong BridgeSequence,
        ulong CommandGeneration)
        : Control.ControlActor.MailboxEvent;

    internal sealed record PostMatchReturnedEvent(
        ulong CoopGen,
        ulong MatchGeneration,
        bool UdpVerified,
        int? UdpRttMs,
        ulong BridgeSequence,
        ControlError? Error,
        bool ReportedToHost)
        : Control.ControlActor.MailboxEvent;

    internal sealed record LeaveFinishedEvent(LeaveCompletedResult Result, TaskCompletionSource<ControlError?>? Completion = null)
        : Control.ControlActor.MailboxEvent;

    internal sealed record TmsSyncFailedEvent(
        ulong CoopGen,
        string SlotPath,
        string Code,
        string Message)
        : Control.ControlActor.MailboxEvent;

    internal sealed record TmsPollDue(ulong CoopGen, ForgeProbeTransport Transport) : Control.ControlActor.MailboxEvent;

    internal sealed record TmsBatchCompletedEvent(
        ulong CoopGen, PeerSessionClient Peer, ForgeProbeTransport Transport,
        CoopTmsPeerManifest[] Attempted, IReadOnlyList<CoopTmsPeerManifest> Settled, CancellationToken WorkerToken)
        : Control.ControlActor.MailboxEvent;

    internal sealed record JoinStagedResult(
        ulong CoopGen,
        CoopJoinRequest Request,
        bool IsLocalBootstrap,
        Guid RoomId,
        ulong RoomGeneration,
        string AdvertisedTcp,
        string FingerprintHex,
        string? InviteUri,
        PeerSessionClient Peer,
        StageSeatResult Stage,
        UdpProbeClient? UdpClient,
        UdpProbeBurstResult InitialBurst,
        bool StageReported,
        bool LocalBundleReady,
        RoomStatePush InitialPush);

    internal sealed record UdpRetestResult(ulong CoopGen, bool UdpVerified, int? UdpRttMs, RoomStatePush? Push);
    internal sealed record LeaveCompletedResult(ulong CoopGen, LeaveSwitchStamp? Stamp, LeaveSwitchTerminal Terminal,
        Guid? StandbyPartyGuid = null, string? Error = null);

    internal sealed record ActiveGameGrantState(
        ulong MatchGeneration,
        ulong LeaseId,
        Guid GameId,
        uint Revision,
        string Scid,
        string TemplateName,
        string SessionName,
        byte[] SnapshotBytes,
        ulong MissionGeneration = 1,
        ulong NativeHandoffMissionGeneration = 1);

    internal sealed record ArmedBridgeEndpoint(
        ulong MatchGeneration,
        ulong InstanceGeneration,
        ulong CommandGeneration,
        int ActivationNonce);

    internal sealed record ArmedMatchTransport(
        ForgeProbeTransport Transport,
        ulong Xuid,
        ulong IdentityRevision,
        ActiveGameGrantState GameGrant,
        ArmedBridgeEndpoint Endpoint,
        ClientUdpRelay? Relay,
        ulong BridgeSequence);

    // ------------------------------------------------------------------
    // Command preparation & actor-thread application
    // ------------------------------------------------------------------
    internal Func<CancellationToken, Task<LeaveCompletedResult>> BeginLeaveOnActor(bool voluntary, string? reason = null)
    {
        var leavingGen = coopSessionGen;
        ++coopSessionGen; // Immediately invalidate all in-flight events from the departing session.
        activeLeavingGen = leavingGen;
        ClearLeaveSwitch();
        phase = CoopClientPhase.LeavingToStandby;
        cleanupInProgress = true;

        var priorDrain = backgroundDrain;
        var snapshot = CaptureTeardownSnapshot(voluntary);
        return async ct =>
        {
            if (!priorDrain.IsCompleted)
            {
                try { await priorDrain.ConfigureAwait(false); }
                catch { }
            }

            return await ExecuteLeaveOrKickTeardownAsync(snapshot, ct).ConfigureAwait(false);
        };
    }

    private void ClearLeaveSwitch(LeaveSwitchTerminal terminal = LeaveSwitchTerminal.Cancelled)
    {
        if (activeLeaveSwitch is not { } leave)
            return;
        if (!leave.Completed.Task.IsCompleted)
        {
            try { leave.Cancellation.Cancel(); }
            catch (ObjectDisposedException) when (leave.Completed.Task.IsCompleted) { }
            leave.Completed.TrySetResult(leave.Finish(terminal));
        }
        activeLeaveSwitch = null;
    }

    internal ControlError? ApplyLeaveResult(LeaveCompletedResult result)
    {
        if (result.CoopGen != activeLeavingGen || phase != CoopClientPhase.LeavingToStandby ||
            result.Stamp != activeLeaveSwitch?.Stamp)
            return new("COOP_LEAVE_CLEANUP_FAILED", "The leave result no longer belongs to the current cleanup.");

        var sameLiveProcess = actor.HasLiveForgeSession && result.Stamp is { } stamp &&
            stamp.ForgePid == attachedForgePid && stamp.ForgeCreation == attachedForgeCreation;
        ApplyLeaveCompleted(
            sameLiveProcess && result.Terminal == LeaveSwitchTerminal.DepartedRoomParty ? result.StandbyPartyGuid : null,
            retainNativeLeave: sameLiveProcess &&
                result.Terminal is LeaveSwitchTerminal.Unconfirmed or LeaveSwitchTerminal.Failed or LeaveSwitchTerminal.Cancelled);
        return null;
    }

    internal void ApplyLeaveCompleted(Guid? standbyPartyGuid, bool restartLocalStandbyLoop = true, bool retainNativeLeave = false)
    {
        if (!retainNativeLeave)
            ClearLeaveSwitch();
        if (standbyPartyGuid is { } guid && guid != Guid.Empty)
        {
            activePartyGuid = guid;
            lastSwitchedLocalStandbyParty = guid;
        }
        else if (!actor.HasLiveForgeSession || !restartLocalStandbyLoop ||
                 activePartyGuid is { } previousParty && retiredRoomPartyGuids.Contains(previousParty))
        {
            activePartyGuid = null;
            localLobbyState.ResetAll();
        }

        joinedRoom = null;
        cleanupInProgress = false;
        phase = CoopClientPhase.LocalStandby;
        activeRoomSwitch = null;

        // Keep the single process-scoped native bridge running in LocalStandby scope (0x100) for Party_Local.
        if (restartLocalStandbyLoop &&
            actor.TryGetActiveForge(out var transport, out var xuid, out var idRev) &&
            attachedForgePid > 0 && attachedForgeCreation > 0)
        {
            if (activePartyGuid is { } localGuid && localGuid != Guid.Empty)
            {
                _ = localLobbyState.BindLocalParty(localGuid, xuid, idRev);
            }

            StartProcessNativeLoopOnActor(attachedForgePid, attachedForgeCreation, transport, xuid, idRev);
        }
        else
        {
            SignalNativeLoop();
        }
    }

    internal Func<Task>? CreateShutdownCleanup()
    {
        if (activeLeaveSwitch is { } leave && actor.HasLiveForgeSession &&
            (phase == CoopClientPhase.LeavingToStandby || !IsActiveSession))
        {
            var priorDrain = backgroundDrain;
            var reconcile = CaptureLeaveReconciliation();
            return async () =>
            {
                await priorDrain.WaitAsync(TimeSpan.FromSeconds(55), timeProvider).ConfigureAwait(false);
                var result = await leave.Completed.Task.ConfigureAwait(false);
                ConfirmShutdownLeave(await reconcile(result).ConfigureAwait(false));
            };
        }

        if (!IsActiveSession && !cleanupInProgress && peer is null && activeMatchTransport is null &&
            Volatile.Read(ref pendingTransportDisarm) is null &&
            udpProbeClient is null && !nativeLoopWorker.IsRunning && backgroundDrain.IsCompleted)
        {
            return null;
        }

        if (!IsActiveSession && !cleanupInProgress && peer is null)
        {
            if (Volatile.Read(ref pendingTransportDisarm) is { } pending && !pending.Transport.ProcessHasExited)
            {
                return async () =>
                {
                    var started = timeProvider.GetTimestamp();
                    while (ReferenceEquals(Volatile.Read(ref pendingTransportDisarm), pending) && !pending.Transport.ProcessHasExited)
                    {
                        if (timeProvider.GetElapsedTime(started) >= (options.HandoffEventTimeout ?? TimeSpan.FromSeconds(15)))
                            throw new ForgeOperationException("COOP_LEAVE_CLEANUP_FAILED", "Forge has not applied the transport release.");
                        await Task.Delay(options.NativeLoopLobbyInterval ?? TimeSpan.FromMilliseconds(200), timeProvider)
                            .ConfigureAwait(false);
                    }
                };
            }

            var drainNative = nativeLoopWorker.DetachAndCancel();
            var priorDrain = backgroundDrain;
            backgroundDrain = Task.CompletedTask;
            var controller = nativeLoopController;
            nativeLoopController = null;
            ClearLeaveSwitch();
            activeRoomSwitch = null;
            localLobbyState.ResetAll();
            retiredRoomPartyGuids.Clear();
            return async () =>
            {
                await drainNative().ConfigureAwait(false);
                if (!priorDrain.IsCompleted)
                {
                    try { await priorDrain.ConfigureAwait(false); }
                    catch { }
                }
                controller?.Dispose();
            };
        }

        var work = BeginLeaveOnActor(voluntary: true, reason: "AGENT_SHUTDOWN");
        var reconcileShutdown = CaptureLeaveReconciliation();
        // Shutdown retries recheck the original result. The teardown must run only once.
        var teardown = new Lazy<Task<LeaveCompletedResult>>(() => work(CancellationToken.None));
        backgroundDrain = Task.CompletedTask;
        return async () =>
        {
            var result = await teardown.Value.ConfigureAwait(false);
            ConfirmShutdownLeave(await reconcileShutdown(result).ConfigureAwait(false));
        };

        static void ConfirmShutdownLeave(LeaveCompletedResult result)
        {
            if (result.Terminal is not (LeaveSwitchTerminal.DepartedRoomParty or LeaveSwitchTerminal.ProcessExited or
                LeaveSwitchTerminal.NoSwitchRequired))
                throw new ForgeOperationException("COOP_LEAVE_CLEANUP_FAILED",
                    $"Native shutdown leave cleanup is {result.Terminal}. {result.Error}".TrimEnd());
        }
    }

    internal void OnForgeSessionAdoptedOnActor(
        int pid,
        long creation,
        ForgeProbeTransport transport,
        CampaignBootstrap.Result bootstrap)
    {
        var processChanged = attachedForgePid != pid || attachedForgeCreation != creation ||
                             nativeLoopController is null ||
                             nativeLoopController.ForgePid != pid ||
                             nativeLoopController.ForgeCreation != creation;
        if (processChanged && (nativeLoopWorker.IsRunning || nativeLoopController is not null))
        {
            var drainOldNative = nativeLoopWorker.DetachAndCancel();
            var oldController = nativeLoopController;
            nativeLoopController = null;
            activeRoomSwitch = null;
            ChainBackgroundCleanup(async () =>
            {
                await drainOldNative().ConfigureAwait(false);
                oldController?.Dispose();
            });
        }

        AdoptForgeBridgeCounters(pid, creation, bootstrap.BridgeSequence, bootstrap.CommandGeneration);
        if (processChanged)
        {
            tmsSync?.NotifyForgeDetached();
            localLobbyState.ResetAll();
            pendingBootstrapMailboxEntries.Clear();
            retiredRoomPartyGuids.Clear();
            lastSwitchedLocalStandbyParty = Guid.Empty;
        }

        if (bootstrap.InitialMailboxEntries is { Length: > 0 } earlyEntries)
        {
            if (localLobbyState.HasActiveParty)
            {
                HandleLocalMailboxBatchOnActor(new LocalMailboxBatchEvent(pid, creation, earlyEntries));
            }
            else
            {
                pendingBootstrapMailboxEntries.AddRange(earlyEntries);
            }
        }

        if (bootstrap.Xuid != 0 && bootstrap.IdentityRevision != 0)
        {
            StartProcessNativeLoopOnActor(pid, creation, transport, bootstrap.Xuid, bootstrap.IdentityRevision, bootstrap.MailboxCursor);
        }
    }

    internal void OnForgeExited(int exitedPid = 0, long exitedCreation = 0)
    {
        var departingPid = exitedPid != 0 ? exitedPid : attachedForgePid;
        var departingCreation = exitedCreation != 0 ? exitedCreation : attachedForgeCreation;
        var departingBinding = (departingPid, departingCreation);
        var couldHaveBound = boundForge == departingBinding || joiningSquad?.Binding == departingBinding;
        tmsSync?.NotifyForgeDetached();
        boundForge = null;

        lastBridgeSequence = 0;
        lastCommandGeneration = 0;
        attachedForgePid = 0;
        attachedForgeCreation = 0;
        persistentSquadArmed = null;
        localLobbyState.ResetAll();
        pendingBootstrapMailboxEntries.Clear();
        retiredRoomPartyGuids.Clear();
        lastSwitchedLocalStandbyParty = Guid.Empty;
        activeRoomSwitch = null;

        var drainNative = nativeLoopWorker.DetachAndCancel();
        var drainHandoff = handoffWorker.DetachAndCancel();
        var drainReturn = returnBarrierWorker.DetachAndCancel();
        var drainTms = tmsWorker.DetachAndCancel();
        var oldController = nativeLoopController;
        var exitingMatchTransport = activeMatchTransport;
        var exitingPendingTransport = Interlocked.Exchange(ref pendingTransportDisarm, null);
        activeMatchTransport = null;
        nativeLoopController = null;
        activePartyGuid = null;
        pendingPostMatchLobbyReport = false;
        pendingClearGameTmsBarrier = null;

        ChainBackgroundCleanup(async () =>
        {
            await drainNative().ConfigureAwait(false);
            await drainHandoff().ConfigureAwait(false);
            await drainReturn().ConfigureAwait(false);
            await drainTms().ConfigureAwait(false);
            oldController?.Dispose();
            await DisposeQuietlyAsync(exitingMatchTransport?.Relay).ConfigureAwait(false);
            await DisposeQuietlyAsync(exitingPendingTransport?.Relay).ConfigureAwait(false);
        });

        if (phase != CoopClientPhase.LeavingToStandby)
            ClearLeaveSwitch(LeaveSwitchTerminal.ProcessExited);
        else if (activeLeaveSwitch is { } leave)
            leave.Completed.TrySetResult(leave.Finish(LeaveSwitchTerminal.ProcessExited));

        if (!IsActiveSession || phase == CoopClientPhase.LeavingToStandby)
        {
            return;
        }

        // E-02/E-03 decoupling: Forge process exit invalidates local process binding & native lobby
        // membership WITHOUT leaving the room! TLS peer, seat slot, rebind secret, and stable nonce survive.
        if (phase is CoopClientPhase.LaunchingForge or CoopClientPhase.SwitchingToRoom or CoopClientPhase.InRoomLobby
            or CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch)
        {
            phase = CoopClientPhase.StagedWaiting;
        }

        if (departingPid > 0 && departingCreation > 0)
        {
            var process = Volatile.Read(ref pendingForgeDetach);
            if (process is null || couldHaveBound)
            {
                process = new ForgeDetach(departingPid, departingCreation);
                Volatile.Write(ref pendingForgeDetach, process);
            }

            if (peer is { IsClosed: false } activePeer && !string.IsNullOrEmpty(activeConnectionInstanceId))
            {
                var connInst = activeConnectionInstanceId;
                var gen = coopSessionGen;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var detachCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await SendForgeDetachAsync(activePeer, connInst, process, detachCts.Token).ConfigureAwait(false);
                        await actor.PostCoopEventAsync(new ForgeDetachAcknowledged(gen, process)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is ForgeOperationException or OperationCanceledException or IOException)
                    {
                        Console.Error.WriteLine($"[Coop] Forge detach is still pending for PID {process.Pid}: {ex.Message}");
                    }
                });
            }
        }

        if (lastKnownRoomPhase == CoopRoomPhase.OpenLobby &&
            !isLocalBootstrap &&
            activeUdpTicket is not null &&
            !udpKeepaliveWorker.IsRunning)
        {
            StartUdpKeepaliveOnActor(immediateProbe: true);
        }
    }

    internal async ValueTask DisposeAsync()
    {
        ClearLeaveSwitch();
        if (IsActiveSession || peer is not null || udpProbeClient is not null || activeMatchTransport is not null || tmsSync is not null || nativeLoopWorker.IsRunning)
        {
            var snap = CaptureTeardownSnapshot(voluntary: false, stopProcessNativeLoop: true);
            await ExecuteLeaveOrKickTeardownAsync(snap).ConfigureAwait(false);
        }

        try { await backgroundDrain.ConfigureAwait(false); }
        catch { }
    }

    internal void HandleDiscardedEvent(Control.ControlActor.MailboxEvent item)
    {
        switch (item)
        {
            case JoinIdentityBound bound:
                bound.Dispatched.TrySetException(new ForgeOperationException("ACTOR_STOPPED",
                    "The Forge agent stopped before the co-op party switch."));
                break;
            case PersistentRoomRestoredEvent restored:
                restored.Applied.TrySetResult(false);
                break;
            case HandoffArmedEvent armed:
                armed.Adopted.TrySetResult(false);
                break;
            case PeerReboundEvent rebound:
                rebound.Adopted.TrySetResult(null);
                break;
        }
    }

    // ------------------------------------------------------------------
    // Actor Mailbox Event Dispatch
    // ------------------------------------------------------------------

    internal void HandleEvent(Control.ControlActor.MailboxEvent item)
    {
        switch (item)
        {
            case PeerPushReceivedEvent push:
                HandlePeerPushOnActor(push);
                break;
            case PeerDisconnectedEvent disc:
                HandlePeerDisconnectedOnActor(disc);
                break;
            case ForgeDetachAcknowledged detached:
                if (detached.CoopGen == coopSessionGen && ReferenceEquals(detached.Process, pendingForgeDetach))
                    Volatile.Write(ref pendingForgeDetach, null);
                break;
            case PeerReboundEvent rebound:
                HandlePeerReboundOnActor(rebound);
                break;
            case PeerReconnectFailedEvent reconnectFailed:
                HandlePeerReconnectFailedOnActor(reconnectFailed);
                break;
            case UdpKeepaliveUpdatedEvent ka:
                HandleUdpKeepaliveOnActor(ka);
                break;
            case UdpStageReportCompletedEvent udpStage:
                HandleUdpStageReportCompletedOnActor(udpStage);
                break;
            case JoinIdentityBound bound:
                HandleJoinIdentityBoundOnActor(bound);
                break;
            case LocalPartyObservedEvent localObserved:
                HandleLocalPartyObservedOnActor(localObserved);
                break;
            case LocalPartyClearedEvent localCleared:
                HandleLocalPartyClearedOnActor(localCleared);
                break;
            case LocalMailboxBatchEvent localBatch:
                HandleLocalMailboxBatchOnActor(localBatch);
                break;
            case NativeLobbyDepartedEvent departed:
                HandleNativeLobbyDepartedEventOnActor(departed);
                break;
            case PersistentRoomRestoredEvent restored:
                var applied = attachedForgePid == restored.ForgePid &&
                              attachedForgeCreation == restored.ForgeCreation &&
                              restored.Action.SameRoomBinding(nativeLoopController?.CurrentTarget?.PersistentRoomSwitch);
                if (applied)
                {
                    boundForge = (restored.ForgePid, restored.ForgeCreation);
                    retiredRoomPartyGuids.Remove(restored.Action.TargetPartyGuid);
                    activePartyGuid = restored.Action.TargetPartyGuid;
                    phase = CoopClientPhase.InRoomLobby;
                    SignalNativeLoop();
                    actor.PublishCoop("CoopRoomUpdated");
                    DrainPendingTmsManifestsOnActor();
                }
                restored.Applied.TrySetResult(applied);
                break;
            case StandbySoloPartyObservedEvent soloObserved:
                HandleStandbySoloPartyObservedOnActor(soloObserved);
                break;
            case MailboxSnapshotEvent snap:
                HandleMailboxSnapshotOnActor(snap);
                break;
            case GameGrantLeaseRenewedEvent renewed:
                if (renewed.CoopGen == coopSessionGen &&
                    activeMatchTransport is { GameGrant: { } g } currentTransport &&
                    g.MatchGeneration == renewed.MatchGeneration && renewed.NewRevision > g.Revision)
                {
                    activeMatchTransport = currentTransport with
                    {
                        GameGrant = g with { LeaseId = renewed.NewLeaseId, Revision = renewed.NewRevision }
                    };
                    SignalNativeLoop();
                }
                break;
            case HandoffArmedEvent armed:
                HandleHandoffArmedOnActor(armed);
                break;
            case HandoffFailedEvent failed:
                HandleHandoffFailedOnActor(failed);
                break;
            case PostMatchReturnedEvent returned:
                HandlePostMatchReturnedOnActor(returned);
                break;
            case LeaveFinishedEvent left:
                var error = left.Completion is not null && left.Result.CoopGen == activeLeavingGen &&
                    phase == CoopClientPhase.LocalStandby ? null : ApplyLeaveResult(left.Result);
                if (left.Completion is { } completion)
                {
                    completion.TrySetResult(error);
                }
                else if (error is not null)
                {
                    actor.ReportCoopFailure(error.Code, error.Message);
                    actor.PublishCoop("CleanupFailed");
                }
                else
                    actor.PublishCoop("CleanupCompleted");
                break;
            case TmsSyncFailedEvent tmsFailed:
                if (tmsFailed.CoopGen == coopSessionGen &&
                    phase is not (CoopClientPhase.LocalStandby or CoopClientPhase.LeavingToStandby))
                {
                    actor.ReportCoopFailure(tmsFailed.Code, $"{tmsFailed.SlotPath}: {tmsFailed.Message}");
                }
                break;
            case TmsPollDue due when due.CoopGen == coopSessionGen && phase == CoopClientPhase.InRoomLobby &&
                                     actor.IsActiveTransport(due.Transport):
                DrainPendingTmsManifestsOnActor(pollDirty: true);
                break;
            case TmsBatchCompletedEvent tmsBatch:
                CompleteTmsBatchOnActor(tmsBatch);
                break;
        }
    }


    private UdpProbeClient CreateUdpProbeClient(UdpProbeTicket ticket, byte slot) => new(
        ticket,
        slot,
        resolver: endpointResolver,
        timeProvider: timeProvider,
        burstInterval: options.UdpBurstInterval,
        burstWindow: options.UdpBurstWindow,
        keepaliveInterval: options.UdpKeepaliveInterval,
        maxConsecutiveFailures: options.UdpMaxConsecutiveFailures ?? UdpProbeClient.DefaultMaxConsecutiveFailures);

    private bool EvaluateLocalBundleReady(string? cacheRoot, bool actorHasLiveBundle, CancellationToken ct)
    {
        if (options.LocalBundleReadyOverride is { } configured)
            return configured;
        if (string.IsNullOrWhiteSpace(cacheRoot))
            return actorHasLiveBundle;
        try
        {
            return CampaignBundleIndex.LoadOrMaterializeBundle(cacheRoot, ct).Status.Ready;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    private void StartWorker(TrackedWorker worker, Func<CancellationToken, Task> factory)
    {
        ChainBackgroundCleanup(worker.DetachAndCancel()());
        // Transport workers already own the previous match tuple when scheduled, even if cancelled before entry.
        worker.Start(factory, ownsTransport: worker == handoffWorker || worker == returnBarrierWorker);
    }

    private void ChainBackgroundCleanup(Func<Task> factory) => ChainBackgroundCleanup(Task.Run(factory));

    private void ChainBackgroundCleanup(Task next)
    {
        var previous = backgroundDrain;
        backgroundDrain = previous.IsCompleted ? next : AwaitBothAsync(previous, next);

        static async Task AwaitBothAsync(Task first, Task second)
        {
            try { await first.ConfigureAwait(false); } catch { }
            try { await second.ConfigureAwait(false); } catch { }
        }
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable? resource)
    {
        if (resource is null)
        {
            return;
        }

        try { await resource.DisposeAsync().ConfigureAwait(false); }
        catch { }
    }

    private static ControlError ToControlError(Exception ex, string fallbackCode) =>
        ex is ForgeOperationException fex
            ? new ControlError(fex.Code, fex.Message)
            : new ControlError(fallbackCode, ex.Message);

    internal static bool ShouldIgnoreRoomStatePushRevision(long incomingRevision, long lastAppliedRevision) =>
        incomingRevision < lastAppliedRevision;

    internal sealed record ResolvedJoinTarget(
        CoopJoinRequest Request,
        bool IsLocalBootstrap,
        Guid RoomId,
        ulong RoomGeneration,
        string ConnectEndpoint,
        string FingerprintHex,
        string? InviteToken,
        string? LocalBootstrapSecret,
        string? InviteUri);

    private sealed class TrackedWorker
    {
        private CancellationTokenSource? cts;
        private Task task = Task.CompletedTask;
        private Task pendingDrain = Task.CompletedTask;

        internal bool IsAssigned => cts is not null;
        internal bool IsRunning => !task.IsCompleted;
        internal Task CurrentTask => task;

        internal void Start(Func<CancellationToken, Task> factory, bool ownsTransport = false)
        {
            var priorDrain = pendingDrain;
            var nextCts = new CancellationTokenSource();
            var token = nextCts.Token;
            cts = nextCts;
            task = Task.Run(async () =>
            {
                if (!priorDrain.IsCompleted)
                {
                    try { await priorDrain.ConfigureAwait(false); }
                    catch { }
                }

                if (ownsTransport || !token.IsCancellationRequested)
                    await factory(token).ConfigureAwait(false);
            });
        }

        internal Func<Task> DetachAndCancel()
        {
            var oldCts = cts;
            var oldTask = task;
            var priorDrain = pendingDrain;
            cts = null;
            task = Task.CompletedTask;
            if (oldCts is null)
            {
                return priorDrain.IsCompleted
                    ? static () => Task.CompletedTask
                    : () => priorDrain;
            }

            try { oldCts.Cancel(); }
            catch (ObjectDisposedException) { }

            var drain = DrainAsync(oldTask, oldCts);
            pendingDrain = drain;
            return () => drain;

            static async Task DrainAsync(Task toAwait, CancellationTokenSource toDispose)
            {
                try { await toAwait.ConfigureAwait(false); }
                catch { }
                finally { toDispose.Dispose(); }
            }
        }
    }
}
