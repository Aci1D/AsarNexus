namespace AsarNexus.Converter.Generation;

internal static class EmbeddedData
{
    public static Stream Open(string resourceName)
    {
        try
        {
            return ConverterResources.OpenDecompressed(resourceName);
        }
        catch (InvalidOperationException ex)
        {
            throw new CacheException("COMPATIBILITY_DATA_MISSING", resourceName, ex);
        }
    }
}
