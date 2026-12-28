using AsarNexus.Contracts.Coop;

namespace AsarNexus.Probe.Core.Agent;

public sealed record CoopBridgeEventRecord(
    ulong Sequence,
    ulong InstanceGeneration,
    ulong Generation,
    int ActivationNonce,
    uint Action,
    uint Error,
    uint ThreadId,
    bool Enabled,
    string Address);

public sealed record CoopBridgeObservationReply(
    uint Pid,
    uint ThreadId,
    ulong CreationFileTime,
    ulong Sequence,
    ulong Tick,
    ulong Xuid,
    bool SignedIn,
    bool StorageReady,
    uint IdentityError,
    ulong CommandGeneration,
    ulong IdentityRevision,
    CoopBridgeEventRecord[] Events);

public sealed record CoopLobbyCoreSampleRecord(
    ulong Tick,
    ulong Xuid,
    ulong IdentityRevision,
    ulong LobbyPointer,
    int ManagerLifecycle,
    uint ProviderKind,
    bool Connecting,
    bool ConnectedMirror,
    bool Requested,
    bool Connected,
    byte Mode,
    bool JoinPending,
    bool Recovery,
    bool PartyCreationGate,
    byte Manager336,
    uint Generation,
    uint Nonce,
    uint Attempts,
    uint ReadError,
    Guid LobbyGuid,
    ulong Gate1208);

public sealed record CoopLobbyEndpointReply(
    uint Error,
    uint ThreadId,
    ulong Sequence,
    ulong Samples,
    CoopLobbyCoreSampleRecord Current,
    uint EventCount,
    bool Truncated);

public sealed record CoopLobbyGrantUploadResult(
    uint Error,
    uint ThreadId,
    ulong Xuid,
    ulong IdentityRevision,
    ulong LeaseId,
    int Nonce,
    uint Revision);

public sealed record CoopLobbyGrantQueryResult(
    uint Error,
    uint ThreadId,
    ulong HighestLeaseId,
    ulong ActiveLeaseId,
    ulong ActiveXuid,
    ulong ActiveIdentityRevision,
    int ActiveNonce,
    uint ActiveRevision,
    Guid ActiveLobbyGuid);

public sealed record CoopLobbyMailboxBatch(
    uint Error,
    uint ThreadId,
    ulong NextSequence,
    bool Truncated,
    SubmittedMailboxEntry[] Entries);

public sealed record CoopLobbyHookStatus(
    uint Error,
    uint ThreadId,
    ulong Sequence,
    uint InstalledMask,
    uint Pending,
    uint EventCount,
    bool Truncated,
    ulong SendHits,
    ulong ListenHits,
    ulong StopHits);

public sealed record CoopUpdateLeaseReply(
    uint Error,
    uint UpdateThread,
    uint Mode,
    ulong Updates,
    ulong Tick);

public sealed record CoopGameSessionGrantActionReply(
    uint Error,
    uint ThreadId,
    ulong Xuid,
    ulong IdentityRevision,
    ulong LeaseId,
    uint Flags,
    uint Revision);

public sealed record CoopGameSessionGrantQueryResult(
    uint Error,
    uint ThreadId,
    ulong HighestLeaseId,
    ulong ActiveLeaseId,
    ulong ActiveXuid,
    ulong ActiveIdentityRevision,
    Guid ActiveGameId);

public sealed record CoopJoinHandleGrantReplyRecord(
    uint Error,
    uint ThreadId,
    ulong Xuid,
    ulong IdentityRevision,
    ulong LeaseId,
    Guid LobbyGuid,
    byte[] Handle,
    uint Flags,
    uint State,
    uint AnswerStatus,
    uint Answers,
    ulong IssuedTick,
    ulong MonotonicDeadline,
    ulong AnsweredTick,
    Guid TargetLobbyGuid);

public sealed record CoopLanJoinSampleRecord(
    ulong Tick,
    uint ReadError,
    uint ProviderKind,
    ulong LobbyPointer,
    Guid LobbyGuid,
    uint Generation,
    uint PlayerCount,
    bool Connected,
    bool Lan,
    bool SessionReady,
    bool DedicatedGate);

public sealed record CoopLanJoinObservationReply(
    uint Error,
    uint ThreadId,
    ulong Attempts,
    uint State,
    uint FailedCheck,
    uint CheckError,
    uint HandleState,
    uint HandleAnswerStatus,
    uint HandleAnswers,
    ulong Xuid,
    ulong IdentityRevision,
    ulong LeaseId,
    Guid LobbyGuid,
    ulong StagedTick,
    ulong ExecutedTick,
    ulong ObserveUntilTick,
    ulong LatestSamples,
    CoopLanJoinSampleRecord Before,
    CoopLanJoinSampleRecord AfterCall,
    CoopLanJoinSampleRecord Latest);

public sealed record CoopSessionDocumentBoundaryReply(
    uint Error,
    uint ServiceThread,
    uint Pending,
    uint InstalledMask,
    uint RouteInitializingGate,
    uint EventCount,
    ulong Sequence,
    ulong LocalJoinCompleted,
    ulong LocalLeaveCompleted,
    ulong LocalCorrelationCompleted,
    ulong DedicatedJoinEnter,
    ulong CoreEndpointEnter,
    ulong EndpointResult,
    ulong UdpJoinStarted,
    uint LastEndpointSessionByte,
    uint LastEndpointResultAl);
