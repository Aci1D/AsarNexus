using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public sealed record CacheResource(string OriginalPath, string CachePath, long Bytes, string Sha256);
public sealed record CacheRoute(uint MapId, string Scenario, int Mission, int Sublevel, uint NextMapId,
    string MetadataPath, string MetadataSha256, string[] ModulePaths, string[] EngineModules, bool Available,
    byte[]? SourceModules = null);
public sealed record ResolvedCache(CacheInfo Info, CacheResource[] Resources, string[] Configurations, int AvailableRoutes,
    string PackageFullName, CacheRoute[] Routes, int Format = 2, InstalledModule[]? InstalledModules = null);

public sealed class CacheRepository
{
    public (ResolvedCache Cache, SourceSnapshotAudit? Audit) Validate(
        ConverterInput input,
        bool fullCheck = true,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null)
    {
        var result = Inspect(input, ct);
        _ = CampaignPlanner.Create(result, ct: ct);
        SourceSnapshotAudit? audit = null;
        if (fullCheck)
        {
            var manifest = ContentStore.ReadJson(result.Info.Root,
                "runtime/inputs/playable-manifests/" + result.Info.Id.ToLowerInvariant() + ".json",
                ConverterJsonContext.Default.SnapshotManifest, digest: result.Info.Id);
            if (manifest.Import is { Kind: "source-generated" } generated &&
                ContentStore.ReadJson(result.Info.Root, generated.ProofPath, ConverterJsonContext.Default.SourceGenerationProof, digest: generated.ProofSha256)
                    is { Rules: SourceGenerationProof.Version } proof)
                SourceSnapshotValidator.ValidateContract(manifest, proof);

            var orderedLargestFirst = result.Resources.OrderByDescending(static r => r.Bytes).ToArray();
            var total = orderedLargestFirst.Length;
            var completed = 0;
            var progressGate = new Lock();
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8),
                CancellationToken = ct,
            };
            try
            {
                Parallel.ForEach(Partitioner.Create(orderedLargestFirst, loadBalance: true), options, file =>
                {
                    ct.ThrowIfCancellationRequested();
                    SnapshotRepository.CheckFile(result.Info.Root, file.CachePath, file.Bytes, file.Sha256, true, ct);
                    if (onProgress is not null)
                    {
                        lock (progressGate)
                            onProgress(++completed, total, file.CachePath);
                    }
                });
            }
            catch (AggregateException ex)
            {
                var flat = ex.Flatten();
                if (ct.IsCancellationRequested && flat.InnerExceptions.OfType<OperationCanceledException>().FirstOrDefault() is { } canceled)
                    ExceptionDispatchInfo.Capture(canceled).Throw();
                var first = flat.InnerExceptions.FirstOrDefault(static e => e is not OperationCanceledException)
                    ?? flat.InnerExceptions.FirstOrDefault();
                if (first is not null)
                    ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
        }
        var current = Inspect(input with { PreparedId = result.Info.Id }, ct);
        return (current, audit);
    }

    public ResolvedCache Inspect(ConverterInput input, CancellationToken ct = default)
    {
        try { return InspectPublished(input, ct); }
        catch (CoreFailure) { throw; }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new CoreFailure("CACHE_FORMAT_INVALID", $"Cache metadata parse failed: {input.CacheRoot}.", e); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new CoreFailure("CACHE_READ_FAILED", $"Cache read failed: {input.CacheRoot}.", e); }
    }

    private static ResolvedCache InspectPublished(ConverterInput input, CancellationToken ct)
    {
        if (input.Mode != "campaign")
            throw new CoreFailure("CACHE_MODE_NOT_PREPARED", $"Cache mode not prepared: only campaign cache exists; got mode {input.Mode}.");
        var root = Paths.Absolute(input.CacheRoot ?? throw new CoreFailure("CACHE_PATH_MISSING", "Cache directory not specified."));
        if (!File.Exists(Paths.Child(root, "cache.json")))
            throw new CoreFailure("CACHE_OWNER_MISSING", $"Directory is not a published campaign cache: {root}.");

        var owner = ContentStore.ReadJson(root, "cache.json", ConverterJsonContext.Default.CacheOwnerRecord, 16384);
        if (owner.Version != 1 || !Guid.TryParseExact(owner.Id, "N", out _) || owner.Application != "AsarNexus")
            throw new CoreFailure("CACHE_OWNER_INVALID", $"Cache owner record unrecognized or invalid: {root}.");

        if (!File.Exists(Paths.Child(root, "layout-v3.json")))
            throw new CoreFailure("CACHE_LAYOUT_UNSUPPORTED", $"Cache layout-v3.json missing in {root}.");
        var layout = ContentStore.ReadJson(root, "layout-v3.json", ConverterJsonContext.Default.CacheLayoutRecord, 4096);
        if (layout.Version != 3)
            throw new CoreFailure("CACHE_LAYOUT_UNSUPPORTED", $"Cache layout version unsupported; expected 3: {root}.");

        if (!File.Exists(Paths.Child(root, "playable.json")))
            throw new CoreFailure("CACHE_MIGRATION_REQUIRED", $"Cache migration required: playable.json missing in {root}.");

        var pointerBytes = Read(root, "playable.json", 4096);
        var pointer = JsonSerializer.Deserialize(pointerBytes, ConverterJsonContext.Default.PlayablePointerRecord)
            ?? throw new CoreFailure("CACHE_FORMAT_INVALID", "Playable snapshot pointer is empty.");
        var id = Digest(pointer.Id);
        if (input.PreparedId is not null && !id.Equals(input.PreparedId, StringComparison.OrdinalIgnoreCase))
            throw new CoreFailure("CACHE_SELECTION_CHANGED", $"Cache snapshot changed; expected {input.PreparedId}, got {id}.");

        var bytes = Read(root, "runtime/inputs/playable-manifests/" + id.ToLowerInvariant() + ".json", 16 * 1024 * 1024);
        VerifyHash(bytes, id);
        using (var document = JsonDocument.Parse(bytes))
        {
            if (document.RootElement.GetProperty("Format").GetInt32() != 2)
                throw new CoreFailure("CACHE_UPDATE_REQUIRED", $"Cache manifest format is not supported; expected format 2 (root: {root}).");
        }

        var result = SnapshotRepository.Read(root, id, input, ct);
        if (!pointerBytes.AsSpan().SequenceEqual(Read(root, "playable.json", 4096)))
            throw new CoreFailure("CACHE_SELECTION_CHANGED", "Cache snapshot pointer playable.json changed during inspection.");
        return result;
    }

    private static string Digest(string? text)
    {
        if (text is null || text.Length != 64 || text.Any(c => !Uri.IsHexDigit(c)))
            throw new CoreFailure("CACHE_HASH_INVALID", "Cache digest invalid; expected 64 hexadecimal characters.");
        return text.ToUpperInvariant();
    }

    private static byte[] Read(string root, string relative, long max)
    {
        using var input = new FileStream(Paths.Child(root, relative), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > max)
            throw new CoreFailure("CACHE_METADATA_LIMIT", $"Cache metadata file too large: {relative}; limit {max}, got {input.Length}.");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static void VerifyHash(byte[] bytes, string hash)
    {
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new CoreFailure("CACHE_HASH_MISMATCH", $"Cache metadata or configuration hash mismatch; expected {hash}.");
    }
}
