using System.Text.Json.Serialization;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.Contracts.Control;

public enum CommandOutcomeKind
{
    Applied = 0,
    AcceptedPending = 1,
    CancelAccepted = 2,
    Failed = 3,
}

public enum DaemonRole { Agent, Host }

public static class ControlCommands
{
    public const string QueryStatus = "query-status";
    public const string Subscribe = "subscribe";
    public const string Ping = "ping";
    public const string Shutdown = "shutdown";
    public const string ValidateRoomOptions = "validate-room-options";
    public const string QueryEnvironment = "query-env";
    public const string LaunchCampaign = "launch-campaign";
    public const string ApplyLiveOptions = "apply-live-options";
    public const string ReadForgeSlice = "read-forge-slice";
    public const string CaptureForgeConversionInputs = "capture-forge-conversion-inputs";
    public const string ReleaseConversionForge = "release-conversion-forge";

    public const string StartHost = "start-host";
    public const string StopHost = "stop-host";
    public const string RotateInvite = "rotate-invite";
    public const string KickMember = "kick-member";
    public const string RunDsBootAcceptance = "run-ds-boot-acceptance";

    public const string JoinCoopRoom = "join-coop-room";
    public const string JoinLeaderSquad = "join-leader-squad";
    public const string RetestCoopUdp = "retest-coop-udp";
    public const string LeaveCoopRoom = "leave-coop-room";
}

public sealed record DsBootAcceptanceRequest(
    DsServerSelection Selection,
    string Scenario = "levels/campaignworld030/w3_halsey/w3_halsey",
    int StartupTimeoutSeconds = 120,
    int HoldSeconds = 5,
    int GracefulStopSeconds = 30);

public sealed record DsImmutabilitySummary(
    bool Verified,
    bool ImmutabilityVerificationIncomplete,
    int VerifiedCount,
    int EnumeratedUninspectedStoreEntries,
    int UnhashedExistingEntries,
    int ChangedEntries,
    string[] ChangedRoutes,
    string[] CoveredScopes,
    string[] UnknownScopes,
    string? IncompleteReason = null);

public sealed record DsBootAcceptanceResult(
    string RunId,
    bool Passed,
    DsRuntimeKind RuntimeKind,
    DsLaunchTransport ActualTransport,
    string ArtifactRoot,
    string PayloadRoot,
    string ManifestSha256,
    string ExpectedProgramExecutablePath,
    string? ObservedProgramExecutablePath,
    int HostedPid,
    ulong HostedCreation,
    string? StorePackageFullName,
    string TargetScenario,
    string? LoadedScenario,
    int DsrFrameCount,
    uint LastDsrSequence,
    uint FinalFullMask,
    bool NativeBootPassed,
    bool IdentityVerified,
    bool CleanExitVerified,
    int? StopExitCode,
    bool ForcedKill,
    DsImmutabilitySummary Immutability,
    string AcceptanceReportPath,
    string DsrLogPath,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record CoopJoinRequest(
    string DisplayName,
    string? InviteUri = null,
    string? LocalBootstrapSecret = null,
    string? LocalHostEndpoint = null,
    string? LocalHostFingerprint = null,
    Guid? RoomId = null,
    ulong? RoomGeneration = null,
    string? CacheRoot = null,
    ForgeDisplayOptions? Display = null,
    ForgeSpartanOptions? Spartans = null);

public sealed record ControlRequest(
    string RequestId,
    string Command,
    int ProtocolVersion = DuplexControlProtocol.Version,
    CoopRoomOptions? RoomOptions = null,
    string? InviteUri = null,
    string? LocalBootstrapSecret = null,
    string? TargetXuid = null,
    bool ForceLeaveActiveGame = false,
    ForgeEnvironmentRequest? Environment = null,
    ForgeLaunchRequest? LaunchCampaign = null,
    ForgeLiveOptions? LiveOptions = null,
    ForgeSliceRequest? ForgeSlice = null,
    int? TargetSlot = null,
    CoopJoinRequest? CoopJoin = null,
    ForgeConversionCaptureRequest? ConversionCapture = null,
    ForgeReleaseCaptureRequest? ReleaseConversionForge = null,
    DsBootAcceptanceRequest? DsBootAcceptance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WaitForJoinCompletion = false)
{
    public override string ToString() => $"ControlRequest {RequestId} ({Command})";
}

public sealed record ControlCancel(string TargetRequestId);

public sealed record ControlError(string Code, string Message, string? Detail = null);

public enum CoopRoomPhase
{
    Stopped = 0,
    OpenLobby = 1,
    PreparingMatch = 2,
    HandingOff = 3,
    InGame = 4,
    Stopping = 5,
}

public enum CoopSeatLifecycle
{
    Empty = 0,
    Staged = 1,
    LaunchingForge = 2,
    IdentityBound = 3,
    InCoreLobby = 4,
    ArmingHandoff = 5,
    InMatch = 6,
    DisconnectedGrace = 7,
}

public sealed record CoopSeatView(
    int Slot,
    bool IsLeader,
    string DisplayName,
    ulong? VerifiedXuid,
    PeerOriginKind Origin,
    CoopSeatLifecycle Lifecycle,
    bool TcpConnected,
    int? TcpRttMs,
    bool UdpVerified,
    int? UdpRttMs,
    bool LocalBundleReady,
    bool ForgeProcessBound = false,
    bool NativeLobbyReady = false,
    bool InActiveMatch = false);

public sealed record CoopRoomView(
    Guid RoomId,
    ulong RoomGeneration,
    long RoomRevision,
    CoopRoomPhase Phase,
    string AdvertisedTcpEndpoint,
    string AdvertisedUdpEndpoint,
    string? ActiveInviteUri,
    bool LeaderLobbyReady,
    string? LeaderLobbyBlockReason,
    IReadOnlyList<CoopSeatView> Seats,
    ulong AdmissionGeneration = 1);

public sealed record AgentSnapshot(
    string InstanceId,
    ulong SessionEpoch,
    ulong Revision,
    int DaemonPid,
    string Phase,
    bool CleanupInProgress,
    int AttachedForgePid,
    long AttachedForgeCreation,
    ulong SignedInXuid,
    Guid? ActivePartyGuid,
    string? LastStage,
    ControlError? LastError,
    DateTimeOffset TimestampUtc,
    CoopRoomView? JoinedRoom = null,
    ForgeEnvironmentStatus? Environment = null,
    bool OperationActive = false,
    int? LocalSeatSlot = null,
    bool LocalServiceReady = false,
    ForgeRuntimeState ForgeState = ForgeRuntimeState.NotRunning);

public sealed record HostSnapshot(
    string InstanceId,
    ulong RoomGeneration,
    ulong Revision,
    long RoomRevision,
    int DaemonPid,
    string Phase,
    bool CleanupInProgress,
    CoopNetworkOptions? Network,
    string? ActiveInviteUri,
    int OccupiedSeats,
    int PendingSeatHolds,
    ControlError? LastError,
    DateTimeOffset TimestampUtc,
    CoopRoomView? Room = null,
    bool OperationActive = false,
    DsBootAcceptanceResult? LastBootAcceptance = null);

public sealed record ControlReply(
    string RequestId,
    bool Ok,
    CommandOutcomeKind Outcome = CommandOutcomeKind.Applied,
    int ProtocolVersion = DuplexControlProtocol.Version,
    string? LocalBootstrapSecret = null,
    AgentSnapshot? Agent = null,
    HostSnapshot? Host = null,
    ControlError? Error = null,
    ForgeSliceResult? ForgeSlice = null,
    ForgeConversionCaptureResult? ConversionCapture = null,
    DsBootAcceptanceResult? DsBootAcceptance = null)
{
    public override string ToString() => $"ControlReply {RequestId} ({Outcome})";
}

public sealed record ControlPush(
    string EventKind,
    string InstanceId,
    ulong Revision,
    AgentSnapshot? Agent = null,
    HostSnapshot? Host = null,
    string? ProgressStage = null,
    double? ProgressFraction = null,
    string? Message = null,
    string? OperationRequestId = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlReply))]
[JsonSerializable(typeof(ControlCancel))]
[JsonSerializable(typeof(ControlPush))]
[JsonSerializable(typeof(CoopJoinRequest))]
[JsonSerializable(typeof(ForgeStagedMapInfo))]
[JsonSerializable(typeof(ForgeConversionCaptureRequest))]
[JsonSerializable(typeof(ForgeSourceRegistrySlot))]
[JsonSerializable(typeof(ForgeAudioHeaderSnapshot))]
[JsonSerializable(typeof(ForgeConversionCaptureResult))]
[JsonSerializable(typeof(ForgeReleaseCaptureRequest))]
[JsonSerializable(typeof(ForgePerfOverlayMode))]
[JsonSerializable(typeof(ForgeRuntimeState))]
[JsonSerializable(typeof(ForgePerfOverlayOptions))]
[JsonSerializable(typeof(DsBootAcceptanceRequest))]
[JsonSerializable(typeof(DsImmutabilitySummary))]
[JsonSerializable(typeof(DsBootAcceptanceResult))]
public sealed partial class ControlJsonContext : JsonSerializerContext;
