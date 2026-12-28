using System.Text.Json;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Generation;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

internal sealed record CompletedCampaignCache(string Id, SnapshotManifest Manifest, SourceGenerationProof Proof, BaseSnapshot Basis)
{
    internal static CompletedCampaignCache? Find(ConverterInput input, CancellationToken ct)
    {
        var root = input.CacheRoot!;
        if (!File.Exists(Paths.Child(root, "playable.json"))) return null;
        ct.ThrowIfCancellationRequested();
        try
        {
            var pointer = ContentStore.ReadJson(root, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096);
            var id = ContentStore.Digest(pointer.Id);
            var manifest = ContentStore.ReadJson(root,
                "runtime/inputs/playable-manifests/" + id.ToLowerInvariant() + ".json",
                ConverterJsonContext.Default.SnapshotManifest, digest: id);
            if (manifest.Import?.Kind != "source-generated" || !manifest.Complete)
                return null;
            if (!string.IsNullOrEmpty(input.PackageFullName) && manifest.PackageFullName != input.PackageFullName)
                return null;
            _ = SnapshotRepository.Read(root, id, input, ct);
            var proof = ContentStore.ReadJson(root, manifest.Import.ProofPath, ConverterJsonContext.Default.SourceGenerationProof, digest: manifest.Import.ProofSha256);
            if (proof.Rules != SourceGenerationProof.Version || !proof.FullConversionPerformed) return null;
            SourceSnapshotValidator.ValidateContract(manifest, proof);
            var basis = ContentStore.ReadJson(root,
                "base/manifests/" + manifest.BaseSnapshotId.ToLowerInvariant() + ".json",
                ConverterJsonContext.Default.BaseSnapshot, digest: manifest.BaseSnapshotId);
            if (basis.InstalledModules?.Length != 6) return null;
            return new(id, manifest, proof, basis);
        }
        catch (Exception error) when (error is CoreFailure or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            CacheLog.TryWrite(root, "UI-only reuse unavailable: " + error.Message);
            return null;
        }
    }

    internal static PlanSummary? RestorePlan(ConverterInput input, string planId, CancellationToken ct)
    {
        var root = input.CacheRoot!;
        var source = SourceDiscovery.Describe(input.SourceRoot!);
        var cache = CacheFolders.Open(root, source.Root, input.ForgeRoot);
        using var lease = new FileStream(Paths.Child(root, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var catalog = new CatalogSnapshot(cache, source);
        try
        {
            if (BuildPlanStore.ReadSummary(cache, catalog.Fingerprint) is { } summary && summary.PlanId == planId)
            {
                _ = BuildPlanStore.ReadVerified(cache, catalog, planId);
                return summary;
            }
            var path = "runtime/inputs/ui-plans/" + ContentStore.Digest(planId).ToLowerInvariant() + ".json";
            if (!File.Exists(Paths.Child(root, path))) return null;
            ct.ThrowIfCancellationRequested();
            var plan = ContentStore.ReadJson(root, path, ConverterJsonContext.Default.SourceBuildPlan, 256L * 1024 * 1024, planId);
            if (plan.Format != 1 || plan.Rules != BuildPlanner.Rules || plan.InputFingerprint != catalog.Fingerprint ||
                !plan.Inputs.SequenceEqual(catalog.Files)) return null;
            using var store = new BuildPlanStore(cache);
            return store.Publish(plan, 0, ct);
        }
        catch (Exception error) when (error is IOException or JsonException or CoreFailure or CacheException or InvalidDataException)
        {
            CacheLog.TryWrite(root, "Saved UI source plan unavailable: " + error.Message);
            return null;
        }
    }

    internal bool Matches(string sourceFingerprint, ForgePreparationSnapshot captured) =>
        Manifest.SourceFingerprint == sourceFingerprint && Proof.ExecutableSha256 == captured.ExecutableSha256 &&
        Manifest.PackageFullName == captured.PackageFullName && captured.Modules is { Length: 6 } &&
        Basis.InstalledModules!.All(x => captured.Modules.Any(y => y.Path == x.OriginalPath && y.Length == x.Bytes && y.TableDigest == x.Sha256));

    internal static void Mark(string root, string id)
    {
        var selected = ContentStore.ReadJson(root, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096);
        if (selected.Id != id)
            throw new CoreFailure("CONVERSION_ARCHIVE_NOT_COMMITTED", "Only the published snapshot can supply a UI plan.");
        var manifest = ContentStore.ReadJson(root,
            "runtime/inputs/playable-manifests/" + id.ToLowerInvariant() + ".json",
            ConverterJsonContext.Default.SnapshotManifest, digest: id);
        var proof = ContentStore.ReadJson(root, manifest.Import!.ProofPath, ConverterJsonContext.Default.SourceGenerationProof, digest: manifest.Import.ProofSha256);
        if (!manifest.Complete || !proof.FullConversionPerformed)
            throw new CoreFailure("CONVERSION_SOURCE_INCOMPLETE", "Cache has not completed a full conversion.");
        SourceSnapshotValidator.ValidateContract(manifest, proof);
        var planPath = InputFiles.PathFor("plans", proof.PlanId);
        if (File.Exists(Paths.Child(root, planPath)))
        {
            var bytes = ContentStore.Read(root, planPath, 256L * 1024 * 1024);
            if (ContentStore.Hash(bytes) != proof.PlanId) throw new CoreFailure("CACHE_HASH_MISMATCH", "UI dependency plan hash does not match.");
            ContentStore.Write(root, "runtime/inputs/ui-plans", bytes, ".json");
        }
    }
}
