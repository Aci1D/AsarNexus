using System.Text.Json;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

/// <summary>
/// Reclaims converter intermediates, then retires unreferenced generated outputs
/// after commit. Current and live-game snapshots, base and runtime data are kept.
/// </summary>
public static class ConversionArchiveCleanup
{
    public static long ReleaseSourcePacks(string root) =>
        DeleteTree(Paths.Absolute(root), "archive/converter/generated/packs");

    public static long ReleaseConvertedPacks(string root) =>
        DeleteTree(Paths.Absolute(root), "archive/converter/generated/asset-packs");

    public static long AfterPublication(string root, string snapshotId)
    {
        try { return CollectCommitted(root, snapshotId); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        { throw new CoreFailure("CONVERSION_RETENTION_METADATA", "Cache cleanup record is invalid; unverifiable old files were kept.", error); }
    }

    private static long CollectCommitted(string root, string snapshotId)
    {
        root = Paths.Absolute(root);
        snapshotId = ContentStore.Digest(snapshotId);
        using var publication = new FileStream(Paths.Child(root, "publication.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!File.Exists(Paths.Child(root, "playable.json")))
            throw new CoreFailure("CONVERSION_ARCHIVE_NOT_COMMITTED", "Conversion intermediates can be cleaned only for a successfully published campaign cache.");

        var selected = ContentStore.ReadJson(root, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096);
        if (selected.Id != snapshotId)
            throw new CoreFailure("CONVERSION_ARCHIVE_NOT_COMMITTED", "Conversion intermediates can be cleaned only for a successfully published campaign cache.");

        var manifest = ContentStore.ReadJson(root,
            "runtime/inputs/playable-manifests/" + snapshotId.ToLowerInvariant() + ".json",
            ConverterJsonContext.Default.SnapshotManifest, digest: snapshotId);
        if (!manifest.Complete || manifest.Import?.Kind != "source-generated" ||
            manifest.Files.Any(x => IsArchive(x.CachePath)) ||
            manifest.Configurations.Any(x => IsArchive(x.CachePath)) ||
            manifest.Maps.Any(x => IsArchive(x.MetadataPath)) ||
            IsArchive(manifest.Import.ProofPath))
            throw new CoreFailure("CONVERSION_ARCHIVE_REFERENCED", "The published cache still references conversion intermediates; cleanup skipped.");

        var bytes = CampaignOutputRetention.Collect(root, snapshotId, manifest);
        bytes = checked(bytes + DeleteTree(root, "archive/converter"));
        var archive = Paths.Child(root, "archive");
        if (Directory.Exists(archive) && (File.GetAttributes(archive) & FileAttributes.ReparsePoint) == 0 &&
            !Directory.EnumerateFileSystemEntries(archive).Any())
            Directory.Delete(archive);
        return bytes;
    }

    private static bool IsArchive(string? path) =>
        path is not null && path.StartsWith("archive/", StringComparison.OrdinalIgnoreCase);

    private static long DeleteTree(string root, string relative)
    {
        var directory = Paths.Child(root, relative);
        if (!Directory.Exists(directory)) return 0;
        long removed = 0;
        void Delete(string path)
        {
            var flags = File.GetAttributes(path);
            if ((flags & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(path, recursive: false);
                return;
            }
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                var childFlags = File.GetAttributes(child);
                if ((childFlags & FileAttributes.Directory) != 0) Delete(child);
                else
                {
                    if ((childFlags & FileAttributes.ReparsePoint) == 0) removed = checked(removed + new FileInfo(child).Length);
                    File.Delete(child);
                }
            }
            Directory.Delete(path);
        }
        Delete(directory);
        return removed;
    }
}
