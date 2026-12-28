using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AsarNexus.DsCache;

internal sealed record CachedToolBinary(
    string FullPath,
    string FileName,
    long Bytes,
    string Sha256,
    string LastWriteUtc);

/// <summary>
/// NativeAOT-safe tool identity resolved purely from <see cref="Environment.ProcessPath"/>
/// with a deterministic fallback sentinel when unavailable.
/// </summary>
internal static class ToolBinaryIdentity
{
    private const string UnknownProcessSentinelName = "asarnexus-dscache-process-unknown";
    private static readonly string UnknownProcessSentinelSha256 =
        Convert.ToHexString(SHA256.HashData("asarnexus-dscache-process-unknown/1"u8));

    private static readonly CachedToolBinary FallbackIdentity = new(
        UnknownProcessSentinelName,
        UnknownProcessSentinelName,
        0,
        UnknownProcessSentinelSha256,
        DateTimeOffset.UnixEpoch.ToString("O"));

    private static readonly ConcurrentDictionary<string, CachedToolBinary> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static CachedToolBinary GetCurrent()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath))
            return FallbackIdentity;

        var fullPath = Path.GetFullPath(processPath);
        return Cache.GetOrAdd(fullPath, static path => Compute(path));
    }

    internal static string CurrentSha256() => GetCurrent().Sha256;

    private static CachedToolBinary Compute(string fullPath)
    {
        var info = new FileInfo(fullPath);
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var sha256 = Convert.ToHexString(SHA256.HashData(stream));
        return new CachedToolBinary(
            fullPath,
            info.Name,
            info.Length,
            sha256,
            info.LastWriteTimeUtc.ToString("O"));
    }
}
