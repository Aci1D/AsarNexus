using AsarNexus.Converter.Planning;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public static class CampaignVariantPlan
{
    public static readonly string[] SourcePaths = ["__cms__/campaign/campaignnormal.bin", "__cms__/campaign/campaignarcade.bin"];

    public static SnapshotFile[] Stage(string sourceRoot, string cacheRoot, IEnumerable<IndexedFile> index, CancellationToken ct)
    {
        var entries = index.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
        List<SnapshotFile> files = [];
        foreach (var original in SourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(original, out var source) || source.Bytes is <= 0 or > 1024 * 1024)
                throw new CoreFailure("CAMPAIGN_VARIANT_INVALID", $"Source file lacks a valid native campaign option file: {original}.");
            var path = "campaign/variants/" + ContentStore.Digest(source.Sha256).ToLowerInvariant() + "/" + Path.GetFileName(original);
            CacheFileReuse.CopyVerified(Paths.Child(sourceRoot, original), Paths.Child(cacheRoot, path), source.Bytes, source.Sha256, ct);
            files.Add(new(original, path, source.Bytes, source.Sha256, "Variant", "campaign"));
        }
        return files.ToArray();
    }

    public static void Validate(IEnumerable<SnapshotFile> files)
    {
        var entries = files.ToDictionary(x => x.OriginalPath, StringComparer.OrdinalIgnoreCase);
        foreach (var original in SourcePaths)
            if (!entries.TryGetValue(original, out var file) || file.Bytes is <= 0 or > 1024 * 1024 ||
                file.Kind != "Variant" || file.Owner != "campaign" || !file.CachePath.StartsWith("campaign/variants/", StringComparison.Ordinal))
                throw new CoreFailure("CACHE_VARIANT_INCOMPLETE", $"Source-generated snapshot lacks the native campaign option file: {original}.");
    }
}
