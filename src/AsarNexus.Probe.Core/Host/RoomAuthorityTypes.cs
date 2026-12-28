using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.Probe.Core.Host;

public sealed record MatchLaunchRequest(
    Guid RoomId,
    ulong RoomGeneration,
    ulong MatchGeneration,
    Guid SharedPartyGuid,
    DsServerSelection DsSelection,
    CampaignLevel TargetLevel,
    CampaignLevel? PreludeLevel,
    string VariantDefinition,
    CampaignVariantOptions VariantOptions,
    byte[] CampaignClientStateBytes,
    ulong StarterXuid,
    IReadOnlyList<LocalLobbyCampaignMember> StartupRoster,
    CoopTmsResumeIntent? VerifiedResume);

public sealed record MatchReadyTicket(
    ulong MatchGeneration,
    ulong SelectionRevision,
    string RunId,
    ulong DsCreation,
    string GameId16,
    string GameSessionGrainId,
    string LobbyActivityId,
    DateTimeOffset ReadySinceUtc,
    byte[] GameSessionStateBytes,
    string? Scid = null,
    string? SessionTemplateName = null,
    string? SessionName = null);

public sealed record MissionAdvanceRequest(
    ulong RoomGeneration,
    ulong MatchGeneration,
    Guid PreviousMatchId,
    Guid MatchId,
    int MissionNonce,
    CampaignLevel TargetLevel,
    byte[] CampaignClientStateBytes,
    IReadOnlyList<LocalLobbyCampaignMember> ActiveRoster);

internal sealed record DsMissionAdvanceRequest(Guid MatchId, int MissionNonce, byte[] CampaignClientStateBytes);

/// <summary>
/// Clean seam between <see cref="RoomAuthorityActor"/> and the LocalDS lifecycle runner
/// (implemented by <c>MatchRunner</c> in Step 04 Wave 3).
/// </summary>
public interface IMatchBackend
{
    Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken cancellationToken);
    Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken cancellationToken);
    Task StopMatchAsync(ulong matchGeneration, CancellationToken cancellationToken);
    Task<byte[]> ApplyMissionAdvanceAsync(MissionAdvanceRequest request, CancellationToken cancellationToken) =>
        throw new ForgeOperationException("DS_MISSION_ADVANCE_UNSUPPORTED", "Mission advance is not supported by this match backend.");

    Task<DsBootAcceptanceResult> RunBootAcceptanceAsync(DsBootAcceptanceRequest request, CancellationToken cancellationToken) =>
        throw new ForgeOperationException("DS_BOOT_ACCEPTANCE_UNSUPPORTED", "Boot acceptance is not supported by this match backend.");
}

internal sealed record RoomAuthorityOptions(
    int? OverrideTcpListenPort = null,
    int? OverrideUdpProbePort = null,
    TimeProvider? TimeProvider = null,
    IMatchBackend? MatchBackend = null,
    TmsStore? TmsStore = null,
    string? TmsRootDirectory = null,
    string? NativeDirectory = null,
    string? DsRunsRootDirectory = null,
    ILocalForgeIdentityVerifier? LocalIdentityVerifier = null,
    Func<DsServerSelection, DsRuntimeInspection>? DsManifestValidator = null,
    TimeSpan? HandoffAckTimeout = null,
    TimeSpan? PeerInactivityTimeout = null,
    TimeSpan? PeerWriteTimeout = null,
    TimeSpan? PeerPingInterval = null,
    TimeSpan? SeatGraceTimeout = null,
    TimeSpan? UdpReceiptMaxAge = null,
    TimeSpan? WatchdogInterval = null,
    int? MaxConcurrentTmsSeats = null,
    Action<HostMailboxObservation>? OnMailboxObserved = null,
    Action<DsReportFrame>? OnDsReportFrame = null,
    TimeSpan? MatchSeatGraceTimeout = null);

/// <summary>
/// Single-writer cancellable background task slot with deterministic disposal and task chaining.
/// </summary>
internal sealed class CancellableTaskSlot
{
    private CancellationTokenSource? activeCts;
    private Task activeTask = Task.CompletedTask;

    internal Task CurrentTask => activeTask;

    internal void Start(Func<CancellationToken, Task> startWork)
    {
        var previous = Cancel();
        var cts = new CancellationTokenSource();
        activeCts = cts;
        var next = startWork(cts.Token);
        activeTask = previous.IsCompleted ? next : WaitBothAsync(previous, next);
    }

    internal Task Cancel()
    {
        var cts = activeCts;
        var running = activeTask;
        activeCts = null;
        if (cts is not null)
        {
            activeTask = DisposeAfterAsync(Task.WhenAll(running, cts.CancelAsync()), cts);
        }

        return activeTask;
    }

    private static async Task DisposeAfterAsync(Task running, CancellationTokenSource source)
    {
        try { await running.ConfigureAwait(false); }
        catch { }
        finally { source.Dispose(); }
    }

    private static async Task WaitBothAsync(Task first, Task second)
    {
        try { await first.ConfigureAwait(false); }
        catch { }
        await second.ConfigureAwait(false);
    }
}

public sealed partial class RoomAuthorityActor
{
    // Actor mailbox events
    private sealed record PeerFrameReceived(ulong RoomGeneration, PeerFrameEnvelope Envelope) : MailboxEvent;
    private sealed record PeerDisconnected(ulong RoomGeneration, PeerDisconnectNotice Notice) : MailboxEvent;
    private sealed record PeerRttUpdated(ulong RoomGeneration, PeerRttSample Sample) : MailboxEvent;
    private sealed record WatchdogTick(ulong RoomGeneration) : MailboxEvent;

    private sealed record LocalIdentityVerified(
        ulong RoomGeneration,
        Guid ConnectionId,
        string ConnectionInstanceId,
        bool IsLoopback,
        string RequestId,
        BindForgeIdentityRequest Request,
        LocalForgeVerificationResult Verification) : MailboxEvent;

    private sealed record MatchBackendReady(ulong RoomGeneration, ulong MatchGeneration, MatchReadyTicket Ticket) : MailboxEvent;
    private sealed record MatchBackendFailed(ulong RoomGeneration, ulong MatchGeneration, string Code, string Message) : MailboxEvent;
    private sealed record HandoffAckTimedOut(ulong RoomGeneration, ulong MatchGeneration) : MailboxEvent;
    private sealed record MatchInGameObserved(ulong RoomGeneration, ulong MatchGeneration) : MailboxEvent;
    private sealed record MatchEndRequested(
        ulong RoomGeneration, ulong MatchGeneration, bool Completed, CampaignLevel? PlayedLevel, string? Reason,
        ControlError? DsOutcome = null) : MailboxEvent
    {
        internal ControlError? DsFailure =>
            DsOutcome is { Code: not ("MATCH_COMPLETED" or "MATCH_ENDED_UNCOMPLETED") } ? DsOutcome : null;
    }
    private sealed record MissionAdvanceObserved(ulong RoomGeneration, ulong MatchGeneration, DsMissionAdvanceRequest Advance) : MailboxEvent;
    private sealed record MissionAdvanceApplied(MissionAdvanceRequest Request, byte[] GameSessionStateBytes) : MailboxEvent;
    private sealed record MatchCleanupCompleted(MatchEndRequested End, bool ProbeReopened, string? ErrorCode) : MailboxEvent;
    private sealed record MatchCleanupUnconfirmed(MatchEndRequested End, string ErrorCode, string ErrorMessage) : MailboxEvent;
    private sealed record VerifiedResumeUpdate(CoopTmsResumeIntent? Intent, TaskCompletionSource<(bool Ok, string ErrorCode)> Reply) : MailboxEvent;
    private sealed record HostTmsCommitted(ulong RoomGeneration, ulong MatchGeneration, CoopTmsBlobMetadata Metadata) : MailboxEvent;
    private sealed record TmsPeerCommitted(ulong RoomGeneration, ulong CommittedByXuid, CoopTmsBlobMetadata Metadata, string TransferId) : MailboxEvent;
    private sealed record AbortSeatConnectionRequest(int Slot, TaskCompletionSource<bool> Reply) : MailboxEvent;

    private sealed record StartedHostResult(ActiveRoomState State, string? LocalBootstrapSecret, Action MarkAdopted);
    private sealed record StoppedHostResult;
    private sealed record CurrentMission(
        ulong MissionGeneration, Guid MatchId, CampaignLevel TargetLevel,
        byte[] CampaignClientStateBytes, byte[] GameSessionStateBytes, int LastAppliedMissionNonce = 0);
    private sealed record ActiveMatchStart(
        ulong StarterXuid, string VariantDefinition, CampaignVariantOptions VariantOptions, CampaignLevel? PreludeLevel);

    private sealed class RoomTeardownSnapshot(
        ActiveRoomState target,
        ulong activeMatchGeneration,
        bool hasActiveMatch,
        bool cleanupAlreadyRunning,
        Task matchPrepTask,
        Task handoffTimeoutTask,
        Task cleanupTask,
        Task tmsWorkTask)
    {
        internal ActiveRoomState Target { get; } = target;
        internal ulong ActiveMatchGeneration { get; } = activeMatchGeneration;
        internal bool HasActiveMatch { get; } = hasActiveMatch;
        internal bool CleanupAlreadyRunning { get; } = cleanupAlreadyRunning;
        internal Task MatchPrepTask { get; } = matchPrepTask;
        internal Task HandoffTimeoutTask { get; } = handoffTimeoutTask;
        internal Task CleanupTask { get; } = cleanupTask;
        internal Task TmsWorkTask { get; } = tmsWorkTask;
    }

    private sealed class ActiveRoomState(
        CoopRoomOptions RoomOptions,
        DsServerSelection ResolvedSelection,
        SeatLedger Ledger,
        LobbyProjector Projector,
        UdpConnectivityProbe UdpProbe,
        TlsPeerServer TlsServer,
        LocalBootstrapGrant? BootstrapGrant,
        int MaxConcurrentTmsSeats)
    {
        private int tearingDown;
        private int udpProbePort = UdpProbe.EffectivePort;
        private readonly CancellableTaskSlot matchPrepSlot = new();
        private readonly CancellableTaskSlot handoffTimeoutSlot = new();
        private readonly SeatTmsScheduler tmsScheduler = new(MaxConcurrentTmsSeats);

        internal CoopRoomOptions RoomOptions { get; } = RoomOptions;
        internal DsServerSelection ResolvedSelection { get; } = ResolvedSelection;
        internal SeatLedger Ledger { get; } = Ledger;
        internal LobbyProjector Projector { get; } = Projector;
        internal UdpConnectivityProbe UdpProbe { get; } = UdpProbe;
        internal TlsPeerServer TlsServer { get; } = TlsServer;
        internal LocalBootstrapGrant? BootstrapGrant { get; } = BootstrapGrant;

        internal int ResolveLocalUdpProbePort()
        {
            var live = UdpProbe.BoundPort;
            if (live > 0)
            {
                Volatile.Write(ref udpProbePort, live);
                return live;
            }

            var persisted = Volatile.Read(ref udpProbePort);
            return persisted > 0 ? persisted : UdpProbe.EffectivePort;
        }

        internal void RecordUdpProbePort(int port)
        {
            if (port > 0)
            {
                Volatile.Write(ref udpProbePort, port);
            }
        }

        internal string? ActiveInviteUri { get; set; }
        internal ActiveMatchStart? ActiveTrigger { get; set; }
        internal MatchReadyTicket? ActiveTicket { get; set; }
        internal CurrentMission? Mission { get; set; }
        internal MissionAdvanceRequest? PendingMissionAdvance { get; set; }
        internal int StartupRosterCount { get; set; }
        internal bool MatchCleanupRunning { get; set; }
        internal Task MatchCleanupTask { get; set; } = Task.CompletedTask;
        internal MatchEndRequested? PendingMatchCleanupRetry { get; set; }
        internal Dictionary<(string Xuid, string Scid, string SlotPath), (CoopTmsBlobMetadata Metadata, string TransferId)> DeferredTmsSyncs { get; } = new();
        internal bool IsTearingDown => Volatile.Read(ref tearingDown) != 0;

        internal void EnqueueTmsWork(ulong seatXuid, Func<CancellationToken, Task> work)
        {
            if (!IsTearingDown)
            {
                tmsScheduler.Enqueue(seatXuid, work);
            }
        }

        internal void StartMatchPrep(Func<CancellationToken, Task> startWork) => matchPrepSlot.Start(startWork);
        internal Task CancelMatchPrep() => matchPrepSlot.Cancel();

        internal void StartHandoffTimeout(Func<CancellationToken, Task> startWork) => handoffTimeoutSlot.Start(startWork);
        internal Task CancelHandoffTimeout() => handoffTimeoutSlot.Cancel();

        internal (Task PrepTask, Task HandoffTask, Task CleanupTask, Task TmsTask) BeginTeardown()
        {
            Interlocked.Exchange(ref tearingDown, 1);
            DeferredTmsSyncs.Clear();
            return (matchPrepSlot.Cancel(), handoffTimeoutSlot.Cancel(), MatchCleanupTask, tmsScheduler.BeginTeardown());
        }
    }

    private sealed class UnimplementedMatchBackend : IMatchBackend
    {
        internal static readonly UnimplementedMatchBackend Instance = new();

        public Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken cancellationToken) =>
            Task.FromException<MatchReadyTicket>(new ForgeOperationException(
                "DS_MATCH_BACKEND_NOT_IMPLEMENTED",
                "LocalDS MatchRunner is scheduled for Step 04 Wave 3 (S4-3)."));

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
