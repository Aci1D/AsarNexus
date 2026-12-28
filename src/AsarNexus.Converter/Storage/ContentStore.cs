using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace AsarNexus.Converter.Storage;

public static class ContentStore
{
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string HashFile(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[131072];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string Digest(string? value)
    {
        if (value is null || value.Length != 64 || value.Any(c => !Uri.IsHexDigit(c)))
            throw new CoreFailure("CACHE_HASH_INVALID", "Content digest invalid.");
        return value.ToUpperInvariant();
    }

    public static byte[] Read(string root, string relative, long maximum)
    {
        using var stream = File.OpenRead(Paths.Child(root, relative));
        if (stream.Length > maximum) throw new CoreFailure("CONTENT_LIMIT", "Metadata exceeds the read limit: " + relative);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static T ReadJson<T>(string root, string relative, JsonTypeInfo<T> typeInfo, long maximum = 16 * 1024 * 1024, string? digest = null)
    {
        var bytes = Read(root, relative, maximum);
        if (digest is not null && Hash(bytes) != Digest(digest))
            throw new CoreFailure("CACHE_HASH_MISMATCH", "Manifest digest mismatch: " + relative);
        return JsonSerializer.Deserialize(bytes, typeInfo)
            ?? throw new CoreFailure("CACHE_FORMAT_INVALID", "Manifest is empty: " + relative);
    }

    public static string Write(string root, string category, ReadOnlySpan<byte> bytes, string extension)
    {
        var hash = Hash(bytes);
        var relative = category + "/" + hash.ToLowerInvariant() + extension;
        var target = Paths.Child(root, relative);
        var targetDirectory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(targetDirectory);
        // A filename alone is not proof of contents. Keep byte-identical output untouched;
        // repair a corrupt content-addressed output only after the new bytes are staged.
        if (CacheFileReuse.Matches(target, bytes)) return relative;
        var temp = Path.Combine(targetDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(temp, target, overwrite: true);
            return relative;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static (string Id, string Path) WriteJson<T>(string root, string category, T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return (Hash(bytes), Write(root, category, bytes, ".json"));
    }
}
