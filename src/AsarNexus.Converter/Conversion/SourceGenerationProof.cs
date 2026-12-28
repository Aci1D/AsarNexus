using AsarNexus.Converter.Content;

namespace AsarNexus.Converter.Conversion;

public sealed record SourceGenerationProof(
    int Format,
    string Rules,
    string PackageFullName,
    string SourceFingerprint,
    string CollectionId,
    string ExecutableSha256,
    string NativeManifestId,
    string SchemaId,
    string NativeBaseSnapshotId,
    string PlanId,
    string EffectivePlanId,
    string AssetsId,
    string ShadersId,
    string ModulesId,
    string AudioId,
    string CatalogueId,
    int Resources,
    int Routes,
    int ModuleRevision,
    bool FullConversionPerformed,
    bool NativeRuntimeVerified)
{
    public const string Version = "asar-source-generation-3";
    public static bool Supports(string rules) => rules == Version;
    public AssetIdentity[] MaterialShaderClones { get; init; } = [];
    public SourceCompatibilityProof? Compatibility { get; init; }
    public MenuUpdateProof? MenuUpdate { get; init; }
    public ScorchGradientProof? ScorchGradient { get; init; }
}

public sealed record MenuUpdateProof(string Rules, string PreviousSnapshotId, string ContextId);

// Published with the snapshot: validation and playback do not need source files,
// generated-stage checkpoints, a reference installation or an external worker.
public sealed record SourceCompatibilityProof(
    string Rules,
    string PlanRules,
    string AssetRules,
    string ModuleRules,
    string AudioRules,
    string AudioConverterRules,
    string MeterRules,
    string CinematicRules,
    string[] TaskModules,
    CampaignAudioCounts Audio)
{
    public const string Version = "asar-source-compatibility-1";
    public DialogueAudioProof? Dialogue { get; init; }
}

public sealed record DialogueAudioProof(uint[] Banks, int Events, uint[] SourceMissingEvents);
