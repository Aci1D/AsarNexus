using System.Text.Json.Serialization;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;

namespace AsarNexus.Contracts.Control;

public static class WorkerCommands
{
    public const string ConvertPc = "convert-pc";
    public const string BuildDsOverlay = "build-ds-overlay";
    public const string BuildDsStandalone = "build-ds-standalone";
    public const string VerifyCache = "verify-cache";
    public const string WgsSaves = "wgs-saves";
}

public enum WorkerVerifyKind
{
    PcCampaign = 0,
    DsOverlay = 1,
    DsStandalone = 2,
}

public sealed record WorkerConvertPcRequest(
    string SourceRoot,
    string CacheRoot,
    string? ForgeRoot = null,
    string? PackageFullName = null,
    string Language = "English(US)",
    bool KeepRebuildData = false,
    string? AgentPipeName = null,
    string? InjectorDirectory = null,
    bool AllowReplace = false);

public sealed record WorkerBuildDsRequest(
    string X1Root,
    string OutputRoot,
    bool AllowReplace = false,
    string? DsRoot = null);

public sealed record WorkerVerifyCacheRequest(
    WorkerVerifyKind Kind,
    string TargetPath,
    bool Full = true,
    string? X1SourceRoot = null);

public sealed record WorkerJobRequest(
    string JobId,
    string Command,
    int ProtocolVersion = DuplexControlProtocol.Version,
    WorkerConvertPcRequest? ConvertPc = null,
    WorkerBuildDsRequest? BuildDs = null,
    WorkerVerifyCacheRequest? VerifyCache = null,
    WgsSaveRequest? WgsSave = null);

public sealed record WorkerConvertPcResult(
    string CacheRoot,
    string SnapshotId,
    string PackageFullName,
    int Routes,
    int OutputFiles,
    bool MenuOnlyUpdate = false);

public sealed record WorkerDsBuildResult(
    DsRuntimeKind Kind,
    string OutputRoot,
    string ManifestPath,
    string PayloadRoot,
    string ManifestSha256,
    int SceneCount,
    int RecordCount,
    long TotalBytes,
    long PhysicalWrittenBytes,
    string[]? Warnings = null,
    string? X1Root = null);

public sealed record WorkerVerifyCacheResult(
    WorkerVerifyKind Kind,
    string TargetPath,
    bool Verified,
    bool FullCheck,
    int CheckedCount,
    string? SnapshotId = null,
    string? Summary = null);

public sealed record WorkerJobReply(
    string JobId,
    bool Ok,
    bool Cancelled = false,
    int ProtocolVersion = DuplexControlProtocol.Version,
    ControlError? Error = null,
    string? Message = null,
    WorkerConvertPcResult? ConvertPc = null,
    WorkerDsBuildResult? DsBuild = null,
    WorkerVerifyCacheResult? VerifyCache = null,
    WgsSaveResult? WgsSave = null);

public sealed record ConversionProgressFrame(
    string JobId,
    string Stage,
    int StageIndex,
    int StageCount,
    long Completed,
    long Total,
    double? Fraction = null,
    string? CurrentItem = null,
    string? Message = null,
    bool IsIndeterminate = false);

public sealed record WorkerCancelFrame(
    string JobId,
    string? Reason = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkerJobRequest))]
[JsonSerializable(typeof(WorkerJobReply))]
[JsonSerializable(typeof(ConversionProgressFrame))]
[JsonSerializable(typeof(WorkerCancelFrame))]
[JsonSerializable(typeof(WorkerConvertPcRequest))]
[JsonSerializable(typeof(WorkerBuildDsRequest))]
[JsonSerializable(typeof(WorkerVerifyCacheRequest))]
[JsonSerializable(typeof(WorkerConvertPcResult))]
[JsonSerializable(typeof(WorkerDsBuildResult))]
[JsonSerializable(typeof(WorkerVerifyCacheResult))]
[JsonSerializable(typeof(SaveLocation))]
[JsonSerializable(typeof(BackupSummary))]
[JsonSerializable(typeof(SaveRecovery))]
[JsonSerializable(typeof(SaveStatus))]
[JsonSerializable(typeof(ForgeControlWriteSummary))]
[JsonSerializable(typeof(WgsSaveRequest))]
[JsonSerializable(typeof(WgsSaveResult))]
public sealed partial class WorkerJsonContext : JsonSerializerContext;
