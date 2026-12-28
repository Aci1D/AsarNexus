using AsarNexus.Contracts.Coop;

namespace AsarNexus.Contracts.Environment;

public enum PackageAvailability { Missing, Ready, Inaccessible, Unsupported }

public enum ForgeRuntimeState
{
    NotRunning = 0,
    RunningExternal = 1,
    AttachingOrBootstrapping = 2,
    BridgeRetained = 3,
    Ready = 4,
    AmbiguousMultiple = 5
}

public sealed record GamePackageStatus(
    PackageAvailability Availability,
    string Family,
    string? FullName = null,
    string? InstallDirectory = null,
    string? LocalState = null,
    string? AppUserModelId = null,
    string? Error = null);

public sealed record ForgeCrashSummaryDto(
    DateTimeOffset WrittenUtc,
    string? HaltKind,
    string? HaltAddress,
    string? Map,
    string? Scenario);

public sealed record CampaignBundleStatus(
    bool Ready,
    string? Root,
    string? SnapshotId = null,
    string? PackageFullName = null,
    int RouteCount = 0,
    bool Materialized = false,
    double ElapsedMilliseconds = 0,
    string? Error = null);

public enum DsRuntimeKind { Overlay, Standalone }

public sealed record DsRuntimeQuery(
    string? Root,
    DsRuntimeKind? Kind,
    OverlayProgramSource ProgramSource,
    string? UnpackedProgramRoot,
    string? X1Root,
    long Sequence);

/// <summary>Result of bounded LocalDS unpacked/package source resolution.</summary>
public sealed record DsProgramSourceDiscovery(
    bool Found,
    OverlayProgramSource SourceKind,
    string? RequestedPath = null,
    string? ResolvedRoot = null,
    string? ExecutablePath = null,
    string? ExecutableSha256 = null,
    string? PackageFullName = null,
    string[]? Candidates = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record DsRuntimeQuickStatus(
    bool Ready,
    string? Root,
    DsRuntimeKind? Kind = null,
    string? Schema = null,
    string? PayloadRoot = null,
    string? ManifestSha256 = null,
    string? ResolvedX1Root = null,
    DsProgramSourceDiscovery? ProgramSource = null,
    DsLaunchTransport? PlannedTransport = null,
    string? ErrorCode = null,
    string? Error = null);

public sealed record ForgeEnvironmentStatus(
    GamePackageStatus Forge,
    GamePackageStatus LocalDs,
    CampaignBundleStatus Campaign,
    DsRuntimeQuickStatus LocalDsRuntime,
    ForgeCrashSummaryDto? LatestCrash,
    DsRuntimeQuery? DsQuery = null);
