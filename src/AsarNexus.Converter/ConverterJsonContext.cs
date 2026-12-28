using System.Text.Json.Serialization;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Runtime;
using AsarNexus.Converter.Planning;

namespace AsarNexus.Converter;

// ============================================================================
// 11 Named Checkpoint Key Records (Zero SHA-256 Drift vs. V1 Anonymous Types)
// ============================================================================

/// <summary>1. Source catalog fingerprint checkpoint key.</summary>
public sealed record CatalogFingerprintKey(string Identity, PlanInput[] Files);

/// <summary>2. Forge global module catalog identifier key.</summary>
public sealed record ForgeCatalogIdKey(string Rules, string PackageFullName, List<ForgeModule> Modules);

/// <summary>3. Cached native module checkpoint key.</summary>
public sealed record NativeModuleCacheKey(string Rules, string PackageFullName, string Path, string Digest, long Length, long LastWriteFileTime);

/// <summary>4a. Item entry inside InputBatchKey.</summary>
public sealed record InputBatchKeyItem(string Hash, long Length);

/// <summary>4. Input cache batch checkpoint key.</summary>
public sealed record InputBatchKey(string Rules, InputBatchKeyItem[] Records);

/// <summary>5. Converted campaign asset batch checkpoint key.</summary>
public sealed record ConvertedAssetBatchKey(string Rules, string Plan, string File, string Digest, bool StreamAssets);

/// <summary>6. Chief animation compatibility re-keying wrapper.</summary>
public sealed record ChiefAnimationAssetKey(string InputKey, string AnimationRules);

/// <summary>7. Assembled campaign module deterministic key.</summary>
public sealed record ModuleAssemblyKey(
    string Rules,
    string Plan,
    string Assets,
    string Shaders,
    string Original,
    byte[] Header,
    byte[][] Entries,
    byte[] Strings,
    int[] Resources,
    int ResourceBoundary);

/// <summary>8. Prepared campaign audio package deterministic key.</summary>
public sealed record AudioPreparationKey(
    string Rules,
    string Converter,
    string Meter,
    string Mix,
    string EffectivePlanId,
    string AssetsId,
    string PackageFullName,
    string Language,
    uint[] Required,
    uint[] Dialogue,
    uint[] Events,
    uint[] MissingEvents,
    List<AudioPackageProof> Native,
    List<AudioPackageProof> Source,
    SourceAudioGap[] SourceGaps,
    string GapRules);

/// <summary>9a. Tag entry inside MenuArtworkKey.</summary>
public sealed record MenuArtworkTagKey(string File, int Item, string Checksum);

/// <summary>9. Campaign menu artwork module deterministic key.</summary>
public sealed record MenuArtworkKey(
    string Rules,
    string CompressionRecipe,
    string EffectivePlanId,
    MenuArtworkTagKey[] Tags,
    string?[] Payloads);

/// <summary>10. Fast menu-only cache update context key.</summary>
public sealed record MenuUpdateContextKey(string Rules, MenuBuildContext Context);

/// <summary>11. Storm Rifle scorch gradient supplement module key (preserves exact lowercase "original" property).</summary>
public sealed record ScorchGradientKey(
    string Rules,
    string Sha256,
    string Resource,
    AssetIdentity Identity,
    string Name,
    [property: JsonPropertyName("original")] string Original,
    string Schema,
    string Compression);

// ============================================================================
// Operational Persistence Records (Cache Ownership, Layout, Publication)
// ============================================================================

public sealed record OutputValidationRecord(string SnapshotId, SourceSnapshotAudit Audit, bool NativeRuntimeVerified);
public sealed record PlayablePointerRecord(string Id);
public sealed record CacheOwnerRecord(string Application, int Version, string Id);
public sealed record CacheLayoutRecord(int Version);

// ============================================================================
// NativeAOT Source-Generated JSON Context (STRICT Default PascalCase Options)
// ============================================================================
// CRITICAL: Never set PropertyNamingPolicy = CamelCase, WriteIndented = true,
// or DefaultIgnoreCondition = WhenWritingNull on this context. Content-addressed
// SHA-256 digests across playable manifests, proofs, and all 11 checkpoint keys
// MUST match System.Text.Json default PascalCase serialization byte-for-byte.

[JsonSourceGenerationOptions]
// 11 Checkpoint Key Records (+ nested items)
[JsonSerializable(typeof(CatalogFingerprintKey))]
[JsonSerializable(typeof(ForgeCatalogIdKey))]
[JsonSerializable(typeof(NativeModuleCacheKey))]
[JsonSerializable(typeof(InputBatchKeyItem))]
[JsonSerializable(typeof(InputBatchKey))]
[JsonSerializable(typeof(ConvertedAssetBatchKey))]
[JsonSerializable(typeof(ChiefAnimationAssetKey))]
[JsonSerializable(typeof(ModuleAssemblyKey))]
[JsonSerializable(typeof(AudioPreparationKey))]
[JsonSerializable(typeof(MenuArtworkTagKey))]
[JsonSerializable(typeof(MenuArtworkKey))]
[JsonSerializable(typeof(MenuUpdateContextKey))]
[JsonSerializable(typeof(ScorchGradientKey))]
// Operational Persistence Records
[JsonSerializable(typeof(OutputValidationRecord))]
[JsonSerializable(typeof(PlayablePointerRecord))]
[JsonSerializable(typeof(CacheOwnerRecord))]
[JsonSerializable(typeof(CacheLayoutRecord))]
[JsonSerializable(typeof(CampaignCacheUsageRecord))]
// Cache & Snapshot Manifests
[JsonSerializable(typeof(SnapshotManifest))]
[JsonSerializable(typeof(BaseSnapshot))]
[JsonSerializable(typeof(SourceGenerationProof))]
[JsonSerializable(typeof(ForgePreparationSnapshot))]
// Planning & Source Catalog
[JsonSerializable(typeof(List<IndexedFile>))]
[JsonSerializable(typeof(ContentBundle[]))]
[JsonSerializable(typeof(SourceBuildPlan))]
[JsonSerializable(typeof(SavedPlanSummary))]
[JsonSerializable(typeof(IndexSummary))]
[JsonSerializable(typeof(AssetReference[]))]
// Preparation & Forge Stage Artifacts
[JsonSerializable(typeof(InputBatch))]
[JsonSerializable(typeof(InputBatchReference))]
[JsonSerializable(typeof(InputManifest))]
[JsonSerializable(typeof(SavedInputSummary))]
[JsonSerializable(typeof(EffectivePlan))]
[JsonSerializable(typeof(ForgeReport))]
[JsonSerializable(typeof(SavedForgeSummary))]
[JsonSerializable(typeof(CachedNativeModule))]
[JsonSerializable(typeof(NativeModuleManifest))]
[JsonSerializable(typeof(NativeSchemaSnapshot))]
// Conversion Stage Artifacts & Embedded Profiles
[JsonSerializable(typeof(LayoutProfile[]))]
[JsonSerializable(typeof(MaterialLayoutProfile))]
[JsonSerializable(typeof(SourceAudioBanksData))]
[JsonSerializable(typeof(SourceAudioGapProfile))]
[JsonSerializable(typeof(ConvertedAsset[]))]
[JsonSerializable(typeof(ConvertedAssetBatch))]
[JsonSerializable(typeof(ConvertedAssetManifest))]
[JsonSerializable(typeof(ShaderManifest))]
[JsonSerializable(typeof(AssembledModule))]
[JsonSerializable(typeof(AssembledCampaign))]
[JsonSerializable(typeof(PreparedAudio))]
// Runtime / Menu Stage Artifacts
[JsonSerializable(typeof(MenuSourceManifest))]
[JsonSerializable(typeof(MenuArtworkManifest))]
[JsonSerializable(typeof(CampaignCatalogue))]
[JsonSerializable(typeof(UiScriptRecipe))]
public sealed partial class ConverterJsonContext : JsonSerializerContext;
