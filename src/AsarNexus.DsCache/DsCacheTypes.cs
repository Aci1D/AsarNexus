using AsarNexus.Contracts.Coop;

namespace AsarNexus.DsCache;

public static class DsCacheErrorCodes
{
    public const string RuntimeInUse = "DS_RUNTIME_IN_USE";
    public const string OutputReplaceRequired = "DS_OUTPUT_REPLACE_REQUIRED";
    public const string OutputNotManaged = "DS_OUTPUT_NOT_MANAGED";
    public const string ArtifactKindMismatch = "DS_ARTIFACT_KIND_MISMATCH";
    public const string InsufficientDiskSpace = "INSUFFICIENT_DISK_SPACE";
    public const string ManifestInvalid = "DS_RUNTIME_MANIFEST_INVALID";
    public const string AmbiguousManifest = "DS_RUNTIME_AMBIGUOUS_MANIFEST";
    public const string DsSourceEncrypted = "DS_SOURCE_ENCRYPTED";
    public const string ProgramSourceMissing = "DS_PROGRAM_SOURCE_MISSING";
    public const string ReparsePointDetected = "DS_REPARSE_POINT_DETECTED";
    public const string PhysicalIndependenceFailed = "DS_PHYSICAL_INDEPENDENCE_FAILED";
    public const string PlanConflict = "DS_MATERIALIZATION_PLAN_CONFLICT";
}

/// <summary>Typed operational failure with stable error code (inherits <see cref="IOException"/> for I/O callers).</summary>
public sealed class DsCacheException : IOException
{
    public DsCacheException(string errorCode, string message, Exception? innerException = null)
        : base($"{errorCode}: {message}", innerException)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

public sealed record DsBuildProgress(
    string Stage,
    int StageIndex,
    int StageCount,
    long Completed,
    long Total,
    string? CurrentItem = null,
    string? Message = null)
{
    public double Fraction
    {
        get
        {
            if (StageCount <= 0)
                return 0.0;
            var stageFraction = Total > 0 ? Math.Clamp((double)Completed / Total, 0.0, 1.0) : 0.0;
            var overall = ((Math.Clamp(StageIndex, 1, StageCount) - 1) + stageFraction) / StageCount;
            return Math.Clamp(overall, 0.0, 1.0);
        }
    }
}

public sealed record DsBuildOutput(
    string Kind,
    string ArtifactRoot,
    string ManifestPath,
    string PayloadRoot,
    string ManifestSha256,
    int Scenes,
    int Files,
    long TotalBytes,
    long PhysicalWrittenBytes,
    double ElapsedSeconds,
    string[]? Warnings = null,
    string? X1Root = null);

public sealed record RuntimeIntegrityResult(
    string Result,
    string ArtifactRoot,
    string PayloadRoot,
    int Files,
    long Bytes,
    bool FullHash,
    bool PhysicalIndependenceVerified,
    string ManifestSha256);

public sealed record OverlayIntegrityResult(
    string Result,
    string Kind,
    string ArtifactRoot,
    string PayloadRoot,
    int Files,
    int X1AnyFiles,
    long Bytes,
    long X1AnyBytes,
    bool FullHash,
    bool PhysicalIndependenceVerified,
    string ManifestSha256);

public sealed record OfficialDsBaseEntry(string Path, string Sha256, long Bytes);

public sealed record OfficialDsBaseCatalog(
    string Schema,
    string Version,
    string DsExeSha256,
    long TotalBytes,
    OfficialDsBaseEntry[] Records);

public sealed record DsSceneFileReceipt(
    string Path,
    string Action,
    string Source,
    string SourceSha256,
    string Sha256,
    long Bytes,
    int Tags);

public sealed record DsSceneExternalRecord(
    string Route,
    string Path,
    string Sha256,
    long Bytes);

public sealed record DsSceneReceipt(
    string Schema,
    string Result,
    string Scenario,
    string Policy,
    DsSceneFileReceipt[] Files,
    DsSceneExternalRecord[] ExternalBase);

public sealed record DsCacheSelfCheckResult(
    bool Ok,
    int Scenes,
    int ScnrSlots,
    int EmptySlots,
    int SmallAssets,
    long SmallAssetBytes,
    int OfficialBaseFiles,
    long OfficialBaseBytes,
    string ToolSha256);

public enum MaterializationAction
{
    ConvertScnr = 0,
    EmptySlot = 1,
    EmbeddedSmallAsset = 2,
    PhysicalCopy = 3,
    OverlayExternalReference = 4,
}

internal sealed record MaterializationItem(
    string Route,
    MaterializationAction Action,
    string Origin,
    string? LogicalSource,
    string? SourceLeaseKey,
    string? SourceRelativePath,
    string ExpectedSourceSha256,
    long ExpectedSourceBytes,
    long EstimatedOutputBytes,
    IReadOnlyList<string> SceneNames);
