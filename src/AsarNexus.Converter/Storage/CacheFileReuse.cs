using System.Security.Cryptography;

namespace AsarNexus.Converter.Storage;

/// <summary>Compare cache outputs before publishing, without trusting only filename or length.</summary>
internal static class CacheFileReuse
{
    public static bool Matches(string path, ReadOnlySpan<byte> bytes)
    {
        if (!File.Exists(path)) return false;
        using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.SequentialScan);
        if (existing.Length != bytes.Length) return false;
        var buffer = new byte[Math.Min(256 * 1024, bytes.Length)];
        while (!bytes.IsEmpty)
        {
            var count = Math.Min(buffer.Length, bytes.Length);
            existing.ReadExactly(buffer.AsSpan(0, count));
            if (!buffer.AsSpan(0, count).SequenceEqual(bytes[..count])) return false;
            bytes = bytes[count..];
        }
        return true;
    }

    // For large, already-generated files whose SHA-256 and length are known.
    // Never skip a replacement just because a hash-shaped filename exists.
    public static bool MatchesDigest(string path, long bytes, string sha256, CancellationToken cancellation)
    {
        if (!File.Exists(path)) return false;
        using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.SequentialScan);
        if (existing.Length != bytes) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[256 * 1024];
        int count;
        while ((count = existing.Read(buffer)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static void CopyVerified(string source, string destination, long length, string digest, CancellationToken ct)
    {
        digest = ContentStore.Digest(digest);
        // Verified reuse does not read or copy the source when the destination is intact.
        // If the stored file is incomplete or corrupted, replace it atomically below.
        if (MatchesDigest(destination, length, digest, ct)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
            {
                if (input.Length != length) throw new CoreFailure("CONVERSION_SOURCE_CHANGED", "Source file size changed.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1024 * 1024];
                int count;
                while ((count = input.Read(buffer)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, count);
                    output.Write(buffer, 0, count);
                }
                if (Convert.ToHexString(hash.GetHashAndReset()) != digest)
                    throw new CoreFailure("CACHE_HASH_MISMATCH", "Source file hash mismatch: " + source);
                output.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
