using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Preparation;

internal static class InputFiles
{
    public static void CleanWork(string root)
    {
        var work = SafePaths.Child(root, "archive/converter/generated/work");
        if (!Directory.Exists(work)) return;
        foreach (var candidate in Directory.EnumerateFiles(work, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(candidate);
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
                File.Delete(SafePaths.Child(root, "archive/converter/generated/work/" + name));
        }
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string PathFor(string folder, string id, string extension = ".json")
    {
        if (id.Length != 64 || id.Any(x => !Uri.IsHexDigit(x))) throw Damaged();
        return "archive/converter/generated/" + folder + "/" + id.ToLowerInvariant() + extension;
    }

    public static string Digest(Stream stream, CancellationToken cancellation, Action<long, long>? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[256 * 1024];
        int read;
        progress?.Invoke(stream.Position, stream.Length);
        while ((read = stream.Read(buffer)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            progress?.Invoke(stream.Position, stream.Length);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static T Read<T>(string root, string relative, long maximum, JsonTypeInfo<T> typeInfo, string? digest = null)
    {
        using var stream = File.OpenRead(SafePaths.Child(root, relative));
        if (stream.Length > maximum || (digest is not null && Digest(stream, default) != digest)) throw Damaged();
        stream.Position = 0;
        return JsonSerializer.Deserialize(stream, typeInfo) ?? throw Damaged();
    }

    public static string Save<T>(string root, string folder, T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var id = Hash(bytes);
        Write(root, PathFor(folder, id), bytes);
        return id;
    }

    public static void Write(string root, string relative, byte[] bytes)
    {
        var destination = SafePaths.Child(root, relative);
        if (CacheFileReuse.Matches(destination, bytes)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.CreateDirectory(SafePaths.Child(root, "archive/converter/generated/work"));
        var temporary = SafePaths.Child(root, "archive/converter/generated/work/" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static CacheException Damaged() => new("INPUT_CACHE_DAMAGED", "The conversion input cache is incomplete or damaged. Build conversion inputs again to repair it.");
}
