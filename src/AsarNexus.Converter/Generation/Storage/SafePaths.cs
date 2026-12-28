using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Storage;

public static class SafePaths
{
    public static string Canonical(string path)
    {
        try
        {
            return Paths.Absolute(path);
        }
        catch (CoreFailure ex)
        {
            throw new CacheException(ex.Code, ex.Code == "LOCAL_PATH_REQUIRED" ? ex.Message : "Choose an absolute folder path.", ex);
        }
    }

    public static bool Within(string parent, string child) => Paths.Contains(parent, child);

    public static string Child(string root, string relative)
    {
        try
        {
            return Paths.Child(root, relative);
        }
        catch (CoreFailure ex)
        {
            throw new CacheException(
                ex.Code == "LOCAL_PATH_REQUIRED" ? ex.Code : "PATH_INVALID",
                ex.Code == "PATH_ESCAPE" ? "An indexed path escaped its source folder." : ex.Message,
                ex);
        }
    }

    public static void Separate(string cache, string source, string? forge)
    {
        cache = Canonical(cache);
        if (!string.IsNullOrWhiteSpace(source))
        {
            var canonicalSource = Canonical(source);
            if (Within(cache, canonicalSource) || Within(canonicalSource, cache))
                throw new CacheException("CACHE_OVERLAPS_SOURCE", "Choose a cache folder outside the campaign dump.");
        }
        if (!string.IsNullOrWhiteSpace(forge))
        {
            var canonicalForge = Canonical(forge);
            if (Within(canonicalForge, cache) || Within(cache, canonicalForge))
                throw new CacheException("CACHE_OVERLAPS_FORGE", "Choose a cache folder outside the Forge installation.");
        }
        for (var cursor = cache; cursor is not null; cursor = Path.GetDirectoryName(cursor))
            if (File.Exists(Path.Combine(cursor, "AppxManifest.xml")))
                throw new CacheException("CACHE_INSIDE_PACKAGE", "Choose a cache folder outside an installed or extracted game package.");
    }
}
