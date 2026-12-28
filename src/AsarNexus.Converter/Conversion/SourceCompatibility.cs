using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

internal static class SourceCompatibility
{
    public static CoreFailure Invalid(string message) => new("CONVERSION_SOURCE_INVALID", message);
}
