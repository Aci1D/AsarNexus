using System.Text.Json.Serialization;
using AsarNexus.Contracts.Coop;
using AsarNexus.DsCache.Scnr;

namespace AsarNexus.DsCache;

/// <summary>
/// Source-generated indented JSON context for all DsCache manifests, embedded catalogs,
/// scene receipts, integrity reports, and SCNR conversion receipts (100% NativeAOT, zero reflection).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DsOverlayManifestDto))]
[JsonSerializable(typeof(DsStandaloneManifestDto))]
[JsonSerializable(typeof(DsManifestRecordDto))]
[JsonSerializable(typeof(DsOverlayX1AnyRecordDto))]
[JsonSerializable(typeof(DsOverlaySceneDto))]
[JsonSerializable(typeof(DsStandaloneSceneDto))]
[JsonSerializable(typeof(DsCampaignCatalog.Profile))]
[JsonSerializable(typeof(OfficialDsBaseCatalog))]
[JsonSerializable(typeof(DsSceneReceipt))]
[JsonSerializable(typeof(RuntimeIntegrityResult))]
[JsonSerializable(typeof(OverlayIntegrityResult))]
[JsonSerializable(typeof(ReadbackReceipt))]
[JsonSerializable(typeof(SingletonTransformReceipt))]
[JsonSerializable(typeof(DsBuildOutput))]
[JsonSerializable(typeof(DsBuildProgress))]
[JsonSerializable(typeof(DsCacheSelfCheckResult))]
public sealed partial class DsCacheJsonContext : JsonSerializerContext;
