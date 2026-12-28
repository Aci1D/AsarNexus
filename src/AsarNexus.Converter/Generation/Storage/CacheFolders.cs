using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Storage;

public static class CacheFolders
{
    public static CacheLocation Select(string selected, string source, string? forge)
    {
        SnapshotPublisher.Initialize(selected);
        return Open(selected, source, forge);
    }

    public static CacheLocation Open(string root, string source, string? forge = null)
    {
        root = Paths.Absolute(root);
        SafePaths.Separate(root, source, forge);
        var owner = ContentStore.ReadJson(root, "cache.json", ConverterJsonContext.Default.CacheOwnerRecord, 4096);
        return new(root, owner.Id, new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace);
    }
}
