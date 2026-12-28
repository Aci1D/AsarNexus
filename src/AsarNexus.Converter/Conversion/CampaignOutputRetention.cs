using System.Text.Json;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

// Runs after a successful commit, with preparation.lock and publication.lock
// held. Failed/cancelled builds never sweep outputs of the previous snapshot.
internal static class CampaignOutputRetention
{
    internal static long Collect(string root, string selectedId, SnapshotManifest selected)
    {
        var owner = ContentStore.ReadJson(root, "cache.json", ConverterJsonContext.Default.CacheOwnerRecord, 4096);
        if (owner.Application != "AsarNexus" || owner.Version != 1)
            throw new CoreFailure("CACHE_WRITE_OWNER", "Only launcher-owned caches may be cleaned.");

        var snapshots = CampaignCacheUsage.ActiveSnapshots(root);
        snapshots.Add(selectedId);
        HashSet<string> keep = new(StringComparer.OrdinalIgnoreCase);
        foreach (var id in snapshots)
        {
            var manifest = id.Equals(selectedId, StringComparison.OrdinalIgnoreCase)
                ? selected
                : ContentStore.ReadJson(root, "runtime/inputs/playable-manifests/" + id.ToLowerInvariant() + ".json",
                    ConverterJsonContext.Default.SnapshotManifest, digest: id);
            if (!manifest.Complete || manifest.Files is null || manifest.Maps is null || manifest.Configurations is null)
                throw new CoreFailure("CACHE_RETENTION_INCOMPLETE", "Active cache snapshot is incomplete; old versions were not removed.");
            foreach (var file in manifest.Files)
            {
                var path = Paths.Child(root, file.CachePath);
                if (!File.Exists(path) || new FileInfo(path).Length != file.Bytes)
                    throw new CoreFailure("CACHE_RETENTION_INCOMPLETE", "Active cache file is missing or its length changed; old versions were not removed.");
                keep.Add(file.CachePath);
            }
            foreach (var map in manifest.Maps) keep.Add(map.MetadataPath);
            foreach (var config in manifest.Configurations) keep.Add(config.CachePath);
        }

        List<(string Relative, string Path, long Bytes)> candidates = [];
        foreach (var category in new[] { "modules", "menu-artwork", "audio", "movies", "variants", "metadata", "audio-dialogue" })
        {
            var folder = Paths.Child(root, "campaign/" + category);
            if (!Directory.Exists(folder)) continue;
            // Never follow junctions, symlinks, unknown directory layouts, or source paths.
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new CoreFailure("CACHE_REPARSE_POINT", $"Refusing to traverse reparse point in campaign cache: {folder}");
            Scan(folder);
            void Scan(string directory)
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                    var safe = Paths.Child(root, relative);
                    var flags = File.GetAttributes(safe);
                    if ((flags & FileAttributes.ReparsePoint) != 0)
                        throw new CoreFailure("CACHE_REPARSE_POINT", $"Refusing to traverse or delete reparse point: {relative}");
                    if ((flags & FileAttributes.Directory) != 0) Scan(safe);
                    else if (!keep.Contains(relative) && IsOutput(relative))
                        candidates.Add((relative, safe, new FileInfo(safe).Length));
                }
            }
        }

        long freed = 0;
        foreach (var candidate in candidates)
        {
            try
            {
                File.Delete(Paths.Child(root, candidate.Relative));
                freed = checked(freed + candidate.Bytes);
                var parent = Path.GetDirectoryName(candidate.Path)!;
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) == 0 &&
                    !Directory.EnumerateFileSystemEntries(parent).Any())
                    Directory.Delete(parent);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { CacheLog.TryWrite(root, "Unused output cleanup deferred: " + candidate.Relative + ": " + error.Message); }
        }

        var receipts = Paths.Child(root, "conversion-checkpoints/module-outputs");
        if (Directory.Exists(receipts) && (File.GetAttributes(receipts) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var path in Directory.EnumerateFiles(receipts, "*.json"))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                try
                {
                    var receipt = ContentStore.ReadJson(root, relative, ConverterJsonContext.Default.AssembledModule, 32768);
                    if (IsOutput(receipt.RelativePath) && !keep.Contains(receipt.RelativePath) && !File.Exists(Paths.Child(root, receipt.RelativePath)))
                        File.Delete(Paths.Child(root, relative));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                { CacheLog.TryWrite(root, "Old module receipt cleanup deferred: " + error.Message); }
            }
        }
        return freed;
    }

    private static bool Digest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static bool IsOutput(string? relative)
    {
        if (string.IsNullOrEmpty(relative)) return false;
        var parts = relative.Split('/');
        if (parts.Length < 3 || parts[0] != "campaign") return false;
        if (parts.Length == 3)
            return (parts[1] == "metadata" && parts[2].EndsWith(".mapinfo", StringComparison.Ordinal) && Digest(parts[2][..^8])) ||
                (parts[1] == "audio-dialogue" && parts[2].EndsWith(".bin", StringComparison.Ordinal) && Digest(parts[2][..^4]));
        if (parts.Length != 4 || !Digest(parts[2])) return false;
        return parts[1] switch
        {
            "modules" => parts[3].EndsWith(".module", StringComparison.Ordinal),
            "menu-artwork" => parts[3] == "h5solo-menu.module",
            "audio" => parts[3] == "campaign.pck",
            "movies" => CampaignMoviePlan.SourcePaths.Any(x => Path.GetFileName(x) == parts[3]),
            "variants" => CampaignVariantPlan.SourcePaths.Any(x => Path.GetFileName(x) == parts[3]),
            _ => false
        };
    }
}
