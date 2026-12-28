using System.Text;
using System.Text.Json;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Runtime;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public sealed record PcConversionOptions(
    string SourceRoot,
    string CacheRoot,
    string? ForgeRoot = null,
    string? PackageFullName = null,
    string Language = "English(US)",
    bool KeepRebuildData = false,
    string? JobId = null,
    bool AllowReplace = false);

public sealed record CacheVerificationOptions(
    string CacheRoot,
    bool Full = true,
    string? PackageFullName = null,
    string? ForgeRoot = null,
    string? PreparedId = null);

public sealed record CacheVerificationResult(
    string CacheRoot,
    string SnapshotId,
    string PackageFullName,
    int Resources,
    int Routes,
    bool FullCheck,
    SourceSnapshotAudit? Audit);

public sealed record ConverterSelfCheckResult(
    int EmbeddedResourceCount,
    string SqliteVersion,
    string ScorchKeyJsonSample,
    ShaderSelfCheckResult? ShaderCheck);

/// <summary>
/// Top-level NativeAOT-clean facade for PC 68 GiB campaign conversion,
/// menu-only cache updates, read-only cache verification, and AOT self-checks.
/// </summary>
public sealed class CampaignConversionEngine
{
    private readonly SourceCacheConverter converter = new();
    private readonly CacheRepository cacheRepository = new();

    public Task<SourceConversionResult> ConvertPcAsync(
        PcConversionOptions options,
        IForgePreparationGateway gateway,
        IShaderValidationHost shaderValidator,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(shaderValidator);

        var input = new ConverterInput(
            SourceRoot: options.SourceRoot,
            CacheRoot: options.CacheRoot,
            ForgeRoot: options.ForgeRoot,
            PackageFullName: options.PackageFullName,
            Mode: "campaign",
            Language: options.Language,
            KeepRebuildData: options.KeepRebuildData,
            AllowReplace: options.AllowReplace);
        var jobId = string.IsNullOrWhiteSpace(options.JobId) ? Guid.NewGuid().ToString("N") : options.JobId;
        return converter.RunAsync(input, gateway, shaderValidator, jobId, value => progress?.Report(value), ct, menuOnlyUpdate: false);
    }

    public Task<SourceConversionResult> UpdateMenuCacheAsync(
        PcConversionOptions options,
        IForgePreparationGateway gateway,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(gateway);

        var input = new ConverterInput(
            SourceRoot: options.SourceRoot,
            CacheRoot: options.CacheRoot,
            ForgeRoot: options.ForgeRoot,
            PackageFullName: options.PackageFullName,
            Mode: "campaign",
            Language: options.Language,
            KeepRebuildData: options.KeepRebuildData);
        var jobId = string.IsNullOrWhiteSpace(options.JobId) ? Guid.NewGuid().ToString("N") : options.JobId;
        return converter.RunAsync(input, gateway, shaderValidator: null, jobId, value => progress?.Report(value), ct, menuOnlyUpdate: true);
    }

    public CacheVerificationResult VerifyCompletedCache(
        CacheVerificationOptions options,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var input = new ConverterInput(
            CacheRoot: options.CacheRoot,
            ForgeRoot: options.ForgeRoot,
            PackageFullName: options.PackageFullName,
            Mode: "campaign",
            PreparedId: options.PreparedId);
        var (cache, audit) = cacheRepository.Validate(input, options.Full, ct, onProgress);
        return new CacheVerificationResult(
            CacheRoot: cache.Info.Root,
            SnapshotId: cache.Info.Id,
            PackageFullName: cache.PackageFullName,
            Resources: cache.Resources.Length,
            Routes: cache.Routes.Length,
            FullCheck: options.Full,
            Audit: audit);
    }

    public Task<CacheVerificationResult> VerifyCompletedCacheAsync(
        CacheVerificationOptions options,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null) =>
        Task.Run(() => VerifyCompletedCache(options, ct, onProgress), ct);

    public static ConverterSelfCheckResult SelfCheckAot(string? shaderToolsDirectory = null, bool requireHardwareGpu = false)
    {
        var resources = ConverterResources.VerifyAllPresent();
        WinSqliteDatabase.SelfCheckAot();
        string sqliteVersion;
        using (var db = WinSqliteDatabase.OpenInMemory())
            sqliteVersion = db.ExecuteScalarString("SELECT sqlite_version();") ?? "unknown";

        // Verify ConverterJsonContext preserves exact V1 PascalCase defaults and lowercase "original" on ScorchGradientKey.
        var scorchSample = new ScorchGradientKey(
            ScorchGradientCache.Rules,
            new string('A', 64),
            new string('B', 64),
            new AssetIdentity("bitm", 0x6baf, 13971975917830605747ul),
            "fx/bitmaps/gradient/grad_assault_carbine_scorch",
            "deploy/pc/levels/globals-rtx-12720-1.module",
            "forge-1.194.6192.2",
            ModuleAssembly.Rules);
        var scorchJson = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(scorchSample, ConverterJsonContext.Default.ScorchGradientKey));
        if (!scorchJson.Contains("\"Rules\":", StringComparison.Ordinal) ||
            !scorchJson.Contains("\"original\":", StringComparison.Ordinal) ||
            scorchJson.Contains("\"Original\":", StringComparison.Ordinal) ||
            scorchJson.Contains('\n'))
            throw new InvalidOperationException("ConverterJsonContext ScorchGradientKey serialization drifted from V1 wire format: " + scorchJson);

        // Smoke-check remaining checkpoint key serializers for zero AOT reflection fallback.
        _ = JsonSerializer.SerializeToUtf8Bytes(new CatalogFingerprintKey("id", []), ConverterJsonContext.Default.CatalogFingerprintKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new ForgeCatalogIdKey("r", "p", []), ConverterJsonContext.Default.ForgeCatalogIdKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new NativeModuleCacheKey("r", "p", "a", "d", 1, 2), ConverterJsonContext.Default.NativeModuleCacheKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new InputBatchKey("r", [new InputBatchKeyItem("h", 1)]), ConverterJsonContext.Default.InputBatchKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new ConvertedAssetBatchKey("r", "p", "f", "d", true), ConverterJsonContext.Default.ConvertedAssetBatchKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new ChiefAnimationAssetKey("k", "a"), ConverterJsonContext.Default.ChiefAnimationAssetKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new ModuleAssemblyKey("r", "p", "a", "s", "o", [], [], [], [], 0), ConverterJsonContext.Default.ModuleAssemblyKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new AudioPreparationKey("r", "c", "m", "x", "e", "a", "p", "l", [], [], [], [], [], [], [], "g"), ConverterJsonContext.Default.AudioPreparationKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new MenuArtworkKey("r", "c", "e", [new MenuArtworkTagKey("f", 0, "c")], [null]), ConverterJsonContext.Default.MenuArtworkKey);
        _ = JsonSerializer.SerializeToUtf8Bytes(new MenuUpdateContextKey("r", new MenuBuildContext("s", "f", "n", "c")), ConverterJsonContext.Default.MenuUpdateContextKey);

        // Verify built-in material layout & texture address tables deserialize cleanly under AOT.
        _ = MaterialLayoutConversion.Profile;
        if (SourceTextureAddresses.Count != 776)
            throw new InvalidOperationException($"Expected 776 built-in texture address profiles, got {SourceTextureAddresses.Count}.");

        ShaderSelfCheckResult? shaderCheck = null;
        if (!string.IsNullOrWhiteSpace(shaderToolsDirectory))
            shaderCheck = NativeShaderValidator.SelfCheckAot(shaderToolsDirectory, requireHardwareGpu);

        return new ConverterSelfCheckResult(resources.Count, sqliteVersion, scorchJson, shaderCheck);
    }
}
