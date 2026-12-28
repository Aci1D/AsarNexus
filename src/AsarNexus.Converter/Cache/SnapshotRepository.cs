using AsarNexus.Converter.Content;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public static class SnapshotRepository
{
    public const string Rules = "asar-conversion-2";

    public static ResolvedCache Read(string root, string id, ConverterInput input, CancellationToken ct, bool requireCurrent = true)
    {
        var manifest = ContentStore.ReadJson(root, "runtime/inputs/playable-manifests/" + id.ToLowerInvariant() + ".json",
            ConverterJsonContext.Default.SnapshotManifest, digest: id);
        if (manifest.Format != 2 || manifest.Rules != Rules || manifest.Mode != "campaign" || !manifest.Complete ||
            manifest.Language != "English(US)")
            throw new CoreFailure("CACHE_FORMAT_UNSUPPORTED", $"Snapshot manifest unsupported; format {manifest.Format}, rules {manifest.Rules}, mode {manifest.Mode}, complete {manifest.Complete}, language {manifest.Language}.");

        if (string.IsNullOrWhiteSpace(manifest.PackageFullName))
            throw new CoreFailure("CACHE_PACKAGE_MISMATCH", "Snapshot manifest has no Forge package identity.");
        if (!string.IsNullOrEmpty(input.PackageFullName) && manifest.PackageFullName != input.PackageFullName)
            throw new CoreFailure("CACHE_PACKAGE_MISMATCH", $"Snapshot Forge identity mismatch; expected package {input.PackageFullName}, got {manifest.PackageFullName}.");
        if (!string.IsNullOrEmpty(input.ForgeRoot) && !Directory.Exists(input.ForgeRoot))
            throw new CoreFailure("CACHE_PACKAGE_MISMATCH", $"Snapshot Forge root does not exist: {input.ForgeRoot}.");
        try { ForgePaths.ValidatePackage(manifest.PackageFullName); }
        catch (Generation.CacheException ex) { throw new CoreFailure("CACHE_PACKAGE_MISMATCH", ex.Message, ex); }

        ContentStore.Digest(manifest.SourceFingerprint);
        ContentStore.Digest(manifest.ForgeProfileId);
        var baseId = ContentStore.Digest(manifest.BaseSnapshotId);
        var shared = ContentStore.ReadJson(root, "base/manifests/" + baseId.ToLowerInvariant() + ".json",
            ConverterJsonContext.Default.BaseSnapshot, digest: baseId);
        if (shared.Format != 1 || shared.PackageFullName != manifest.PackageFullName || shared.Provider != "installed-forge")
            throw new CoreFailure("CACHE_BASE_MISMATCH", $"Base snapshot mismatch; format {shared.Format}, package {shared.PackageFullName}, provider {shared.Provider}.");
        if (manifest.Files is null || shared.Files is null || manifest.Maps is null || manifest.Configurations is null)
            throw new CoreFailure("CACHE_FORMAT_INVALID", "Snapshot manifest lacks required file, map or configuration lists.");

        var installed = shared.InstalledModules ?? [];
        if (installed.Length > 6 || installed.Select(x => x.OriginalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != installed.Length)
            throw new CoreFailure("CACHE_BASE_MISMATCH", $"Base snapshot installed module list invalid; got {installed.Length} modules.");
        foreach (var module in installed)
        {
            if (!CampaignPlanner.InstalledGlobal(module.OriginalPath) || !module.TablesPath.StartsWith("base/native-tables/", StringComparison.Ordinal))
                throw new CoreFailure("CACHE_BASE_MISMATCH", $"Base snapshot references an unsupported installed module: {module.OriginalPath}; tables {module.TablesPath}.");
            ContentStore.Digest(module.Sha256);
            var table = ContentStore.Read(root, module.TablesPath, 128 * 1024 * 1024);
            if (ContentStore.Hash(table) != ContentStore.Digest(module.TablesSha256) || ModuleFile.ReadTables(table, module.Bytes).Revision != 27)
                throw new CoreFailure("CACHE_BASE_MISMATCH", $"Base snapshot native table hash or revision mismatch: {module.OriginalPath}.");
        }

        if (manifest.Import is { Kind: "source-generated" } generated)
        {
            if (!generated.ProofPath.StartsWith("runtime/inputs/conversion-proofs/", StringComparison.Ordinal))
                throw new CoreFailure("CACHE_CONVERSION_INVALID", $"Source generation proof path invalid: {generated.ProofPath}.");
            var proof = ContentStore.ReadJson(root, generated.ProofPath, ConverterJsonContext.Default.SourceGenerationProof, digest: generated.ProofSha256);
            if (proof.Format != 1 || !SourceGenerationProof.Supports(proof.Rules) || proof.PackageFullName != manifest.PackageFullName ||
                proof.SourceFingerprint != manifest.SourceFingerprint || proof.Resources != manifest.Files.Length ||
                proof.Routes != manifest.Maps.Length || proof.ModuleRevision != 27 || !proof.FullConversionPerformed || proof.NativeRuntimeVerified ||
                ContentStore.Digest(generated.ProofSha256) != manifest.ForgeProfileId || proof.NativeBaseSnapshotId != baseId)
                throw new CoreFailure("CACHE_CONVERSION_INVALID", $"Source generation proof does not match the snapshot; proof rules {proof.Rules}, resources {proof.Resources}, routes {proof.Routes}.");
            if (proof.Rules == SourceGenerationProof.Version) SourceSnapshotValidator.ValidateContract(manifest, proof);
            if (proof.MaterialShaderClones is not { Length: <= 4096 } ||
                proof.MaterialShaderClones.Any(x => x is null || x.Group != "mats" || x.TagId is 0 or uint.MaxValue || (x.AssetId & uint.MaxValue) != x.TagId) ||
                proof.MaterialShaderClones.Select(x => x.TagId).Distinct().Count() != proof.MaterialShaderClones.Length ||
                proof.MaterialShaderClones.Select(x => x.AssetId).Distinct().Count() != proof.MaterialShaderClones.Length)
                throw new CoreFailure("CACHE_CONVERSION_INVALID", "Source generation proof material shader clone identities are invalid.");
            foreach (var digest in new[] { proof.CollectionId, proof.ExecutableSha256, proof.NativeManifestId, proof.SchemaId,
                proof.PlanId, proof.EffectivePlanId, proof.AssetsId, proof.ShadersId, proof.ModulesId, proof.AudioId, proof.CatalogueId })
                ContentStore.Digest(digest);
        }
        else if (manifest.Import is { } unsupported)
        {
            throw new CoreFailure("CACHE_IMPORT_UNSUPPORTED", $"Snapshot import kind is not supported: {unsupported.Kind}.");
        }

        var files = manifest.Files.Concat(shared.Files).ToArray();
        if (files.Length is 0 or > 10000 || files.Select(x => x.OriginalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            files.Select(x => x.CachePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw new CoreFailure("CACHE_MAPPING_INVALID", $"Resource mapping invalid: empty, over 10000 entries, or duplicate paths; got {files.Length} entries.");

        var manifestFileSet = manifest.Files.ToHashSet();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Relative(file.OriginalPath);
            var allowedOwner = manifestFileSet.Contains(file) ? "campaign" : "base";
            if (file.Owner != allowedOwner || !file.CachePath.StartsWith(allowedOwner + "/", StringComparison.Ordinal) ||
                file.CachePath.StartsWith(allowedOwner + "/manifests/", StringComparison.Ordinal))
                throw new CoreFailure("CACHE_MODE_ESCAPE", $"Snapshot file has an unsupported owner or cache path: {file.CachePath}; owner {file.Owner}, expected {allowedOwner}.");
            CheckFile(root, file.CachePath, file.Bytes, file.Sha256, false, ct);
        }
        if (manifest.Import?.Kind == "source-generated") CampaignVariantPlan.Validate(manifest.Files);

        string[] required = ["menu", "ui", "movie", "completion", "display"];
        if (manifest.Configurations.Length != required.Length || !manifest.Configurations.Select(x => x.Kind).ToHashSet().SetEquals(required))
            throw new CoreFailure("CACHE_CONFIG_INCOMPLETE", $"Snapshot configuration set incomplete; expected kinds menu, ui, movie, completion, display; got {manifest.Configurations.Length} entries.");
        foreach (var config in manifest.Configurations)
        {
            if (!config.CachePath.StartsWith("runtime/inputs/", StringComparison.Ordinal))
                throw new CoreFailure("CACHE_MODE_ESCAPE", $"Runtime configuration path is outside runtime/inputs: {config.CachePath}.");
            if (config.Bytes is <= 0 or > 16 * 1024 * 1024)
                throw new CoreFailure("CACHE_METADATA_LIMIT", $"Runtime configuration size invalid: {config.CachePath}; got {config.Bytes}.");
            CheckFile(root, config.CachePath, config.Bytes, config.Sha256, true, ct);
        }

        if (manifest.Maps.Length != 19 || manifest.Maps.Select(x => x.Mission).Distinct().Count() != 15 ||
            manifest.Maps.Any(x => x.Mission is < 0 or >= 15 || x.Sublevel is < 0 or > 2) ||
            manifest.Maps.Select(x => (x.Mission, x.Sublevel)).Distinct().Count() != 19 ||
            manifest.Maps.Select(x => x.MapId).Distinct().Count() != manifest.Maps.Length ||
            manifest.Maps.Select(x => x.Scenario).Distinct(StringComparer.Ordinal).Count() != manifest.Maps.Length)
            throw new CoreFailure("CACHE_MAP_DUPLICATE", $"Map routes invalid: expected 19 distinct routes over 15 missions; got {manifest.Maps.Length} routes.");

        var names = files.Select(x => x.OriginalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (installed.Any(x => names.Contains(x.OriginalPath)))
            throw new CoreFailure("CACHE_BASE_MISMATCH", "Snapshot files duplicate installed game modules.");
        var nativeNames = installed.Select(x => x.OriginalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var map in manifest.Maps)
        {
            Paths.Relative(map.Scenario);
            if (map.ModulePaths is null || map.ModulePaths.Length == 0 || !map.Available || map.ModulePaths.Any(x => !names.Contains(x)))
                throw new CoreFailure("CACHE_MAP_INCOMPLETE", $"Map route has no complete module set: {map.Scenario}.");
            if (map.SourceModules is not null) _ = ModuleRoutes.Decode(map.SourceModules);
            var engine = map.TargetModules is null ? map.ModulePaths : ModuleRoutes.Decode(map.TargetModules);
            if (map.ModulePaths.Any(x => !engine.Contains(x, StringComparer.OrdinalIgnoreCase)) || engine.Any(x => !names.Contains(x) && !nativeNames.Contains(x)))
                throw new CoreFailure("CACHE_MAP_INCOMPLETE", $"Map engine modules are missing from the snapshot: {map.Scenario}.");
            if (!map.MetadataPath.StartsWith("campaign/metadata/", StringComparison.Ordinal))
                throw new CoreFailure("CACHE_MODE_ESCAPE", $"Map metadata path is outside campaign/metadata: {map.MetadataPath}.");
            var bytes = ContentStore.Read(root, map.MetadataPath, 16 * 1024 * 1024);
            if (ContentStore.Hash(bytes) != ContentStore.Digest(map.MetadataSha256))
                throw new CoreFailure("CACHE_HASH_MISMATCH", $"Map metadata digest mismatch: {map.MetadataPath}.");
            if (map.NextMapId != uint.MaxValue && !manifest.Maps.Any(x => x.MapId == map.NextMapId))
                throw new CoreFailure("CACHE_MAP_INCOMPLETE", $"Map next-map link points to an unknown map: {map.Scenario}; next map {map.NextMapId}.");
        }

        if (requireCurrent)
        {
            var pointer = ContentStore.ReadJson(root, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096);
            if (!ContentStore.Digest(pointer.Id).Equals(ContentStore.Digest(id), StringComparison.OrdinalIgnoreCase))
                throw new CoreFailure("CACHE_SELECTION_CHANGED", $"Snapshot changed during inspection; expected {id}, got {pointer.Id}.");
        }

        return new(new(root, id, files.Length, manifest.Language),
            files.Select(x => new CacheResource(x.OriginalPath, x.CachePath, x.Bytes, x.Sha256)).ToArray(),
            manifest.Configurations.Select(x => x.CachePath).ToArray(), manifest.Maps.Length, manifest.PackageFullName,
            manifest.Maps.Select(x => new CacheRoute(x.MapId, x.Scenario, x.Mission, x.Sublevel, x.NextMapId,
                x.MetadataPath, x.MetadataSha256, x.ModulePaths, x.TargetModules is null ? x.ModulePaths : ModuleRoutes.Decode(x.TargetModules), x.Available, x.SourceModules)).ToArray(), 2, installed);
    }

    internal static void CheckFile(string root, string relative, long size, string digest, bool deep, CancellationToken ct)
    {
        var path = Paths.Child(root, relative);
        var hash = ContentStore.Digest(digest);
        if (size <= 0 || !File.Exists(path) || new FileInfo(path).Length != size)
            throw new CoreFailure("CACHE_PAYLOAD_MISSING", $"Payload missing or size mismatch: {relative}; expected {size}.");
        if (deep && ContentStore.HashFile(path, ct) != hash)
            throw new CoreFailure("CACHE_HASH_MISMATCH", $"Payload digest mismatch: {relative}; expected {hash}.");
    }
}
