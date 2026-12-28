using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation;

public sealed record SourceDescriptor(string Root, string PackageVersion, string Identity);
public sealed record CacheLocation(string Root, string Id, long FreeBytes);
public sealed record IndexRequest(string SourceRoot, string CacheRoot, string? ForgeRoot = null);
public sealed record IndexProgress(string Stage, int Completed, int Total, string? File = null, int Reused = 0,
    int? OverallCompleted = null, int? OverallTotal = null);
public sealed record IndexSummary(string State, string SourceRoot, string PackageVersion,
    int Files, int Modules, long Entries, long Blocks, long AudioEntries, long SourceBytes,
    long MetadataBytes, string? CompletedUtc = null, long UnresolvedPayloads = 0);
public sealed record IndexResult(string State, IndexSummary? Summary = null, string? Code = null,
    string? Message = null, string? Details = null);

public sealed class CacheException(string code, string message, Exception? inner = null)
    : Exception(message, inner), ICodedConverterError
{
    public string Code { get; } = code;
}
