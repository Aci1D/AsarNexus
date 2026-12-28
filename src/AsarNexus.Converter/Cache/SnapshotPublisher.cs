using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public sealed class SnapshotPublisher
{
    public string PublishSource(string root, SnapshotManifest manifest, BaseSnapshot basis, ConverterInput input, CancellationToken ct, Action<string>? progress = null)
    {
        Initialize(root);
        using var publication = new FileStream(Paths.Child(root, "publication.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (manifest.Import?.Kind != "source-generated" || manifest.Format != 2 || !manifest.Complete ||
            basis.InstalledModules?.Length != 6 || basis.Files.Length != 0)
            throw new CoreFailure("CONVERSION_SOURCE_INCOMPLETE", $"Source conversion manifest incomplete; import kind {manifest.Import?.Kind}, format {manifest.Format}, complete {manifest.Complete}, installed modules {basis.InstalledModules?.Length}, base files {basis.Files.Length}.");

        var baseOutput = ContentStore.WriteJson(root, "base/manifests", basis, ConverterJsonContext.Default.BaseSnapshot);
        if (baseOutput.Id != manifest.BaseSnapshotId)
            throw new CoreFailure("CACHE_BASE_MISMATCH", $"Base snapshot digest mismatch; expected {manifest.BaseSnapshotId}.");

        var snapshot = ContentStore.WriteJson(root, "runtime/inputs/playable-manifests", manifest, ConverterJsonContext.Default.SnapshotManifest);
        var resolved = SnapshotRepository.Read(root, snapshot.Id, input, ct, requireCurrent: false);
        _ = CampaignPlanner.Create(resolved, ct: ct);

        var generated = manifest.Import!;
        if (ContentStore.ReadJson(root, generated.ProofPath, ConverterJsonContext.Default.SourceGenerationProof, digest: generated.ProofSha256)
            is { Rules: SourceGenerationProof.Version } proof)
        {
            var audit = SourceSnapshotValidator.Verify(root, manifest, proof, ct, progress);
            ContentStore.WriteJson(root, "runtime/inputs/output-validations",
                new OutputValidationRecord(snapshot.Id, audit, false),
                ConverterJsonContext.Default.OutputValidationRecord);
        }
        else
        {
            foreach (var file in manifest.Files)
                SnapshotRepository.CheckFile(root, file.CachePath, file.Bytes, file.Sha256, true, ct);
        }

        ct.ThrowIfCancellationRequested();
        Paths.AtomicJson(Paths.Child(root, "playable.json"), new PlayablePointerRecord(snapshot.Id), ConverterJsonContext.Default.PlayablePointerRecord);

        try { CleanStaleV2Bundles(root, snapshot.Id); }
        catch (Exception ex)
        { CacheLog.TryWrite(root, "Stale bundle cleanup skipped: " + ex.Message); }
        return snapshot.Id;
    }

    public static void Initialize(string root)
    {
        root = Paths.Absolute(root);
        Directory.CreateDirectory(root);
        var owner = Paths.Child(root, "cache.json");
        if (!File.Exists(owner))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any())
                throw new CoreFailure("CACHE_NOT_EMPTY", $"New cache location must be empty: {root}.");
            Paths.AtomicJson(owner, new CacheOwnerRecord("AsarNexus", 1, Guid.NewGuid().ToString("N")), ConverterJsonContext.Default.CacheOwnerRecord);
            Paths.AtomicJson(Paths.Child(root, "layout-v3.json"), new CacheLayoutRecord(3), ConverterJsonContext.Default.CacheLayoutRecord);
        }
        else
        {
            var identity = ContentStore.ReadJson(root, "cache.json", ConverterJsonContext.Default.CacheOwnerRecord, 16384);
            if (identity.Application != "AsarNexus" || identity.Version != 1)
                throw new CoreFailure("CACHE_WRITE_OWNER", $"Cache is not owned by AsarNexus and is read-only: {root}.");
            var layout = ContentStore.ReadJson(root, "layout-v3.json", ConverterJsonContext.Default.CacheLayoutRecord, 4096);
            if (layout.Version != 3)
                throw new CoreFailure("CACHE_LAYOUT_UNSUPPORTED", $"Output directory layout unsupported; expected version 3: {root}.");
        }
        foreach (var directory in new[] { "campaign", "multiplayer", "base", "runtime", "archive" })
            Directory.CreateDirectory(Paths.Child(root, directory));
    }

    /// <summary>
    /// Removes stale Step 03 CampaignBundleIndex artifacts (runtime/v2-bundle-*.json and
    /// runtime/inputs/v2-prepared/&lt;oldId&gt;) after committing a new snapshot so the launcher
    /// refreshes its prepared bundle cleanly.
    /// </summary>
    internal static void CleanStaleV2Bundles(string root, string activeSnapshotId)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { activeSnapshotId.ToLowerInvariant() };
        try
        {
            foreach (var active in CampaignCacheUsage.ActiveSnapshots(root))
                keep.Add(active.ToLowerInvariant());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CoreFailure)
        {
            CacheLog.TryWrite(root, "Stale v2 bundle cleanup skipped active-usage scan: " + ex.Message);
            return;
        }

        var runtimeDir = Paths.Child(root, "runtime");
        if (Directory.Exists(runtimeDir) && (File.GetAttributes(runtimeDir) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var path in Directory.EnumerateFiles(runtimeDir, "v2-bundle-*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                var stem = name["v2-bundle-".Length..^".json".Length];
                if (keep.Contains(stem)) continue;
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { CacheLog.TryWrite(root, $"Deferred cleanup of stale bundle index {name}: {ex.Message}"); }
            }
        }

        var preparedRoot = Paths.Child(root, "runtime/inputs/v2-prepared");
        if (Directory.Exists(preparedRoot) && (File.GetAttributes(preparedRoot) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var dir in Directory.EnumerateDirectories(preparedRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(dir);
                if (keep.Contains(name)) continue;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { CacheLog.TryWrite(root, $"Deferred cleanup of stale v2-prepared/{name}: {ex.Message}"); }
            }
        }
    }
}
