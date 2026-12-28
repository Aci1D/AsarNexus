using System.Text.Json;

namespace AsarNexus.Converter.Generation.Planning;

public static class ContentBundles
{
    public static IReadOnlyList<ContentBundle> All { get; } = Load();

    public static ContentBundle Get(string id) => All.SingleOrDefault(x => x.Id == id)
        ?? throw new CacheException("CONTENT_UNSUPPORTED", "This campaign bundle is not supported by the planner.");

    private static ContentBundle[] Load()
    {
        using var stream = ConverterResources.OpenDecompressed(ConverterResources.Bundles);
        return JsonSerializer.Deserialize(stream, ConverterJsonContext.Default.ContentBundleArray)
            ?? throw new CacheException("COMPATIBILITY_DATA_MISSING", "Embedded campaign bundles are empty.");
    }
}
