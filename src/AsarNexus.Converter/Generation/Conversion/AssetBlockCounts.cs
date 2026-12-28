using System.Buffers.Binary;
using System.Security.Cryptography;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Conversion;

/// <summary>Optional binary hint storing exact per-asset ModuleWriter block counts per converted batch.</summary>
internal static class AssetBlockCounts
{
    internal const string Folder = "asset-block-counts";
    private static ReadOnlySpan<byte> Magic => "H5BC\x01\0\0\0"u8;
    private const int HeaderBytes = 12;
    private const int TrailerBytes = 32;
    private const int MaximumFileBytes = 32 * 1024 * 1024;

    internal static int CountBlocks(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return 0;
        if (payload.Length >= 80 && payload[..4].SequenceEqual("ucsh"u8))
        {
            long headerSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[60..]);
            long dataSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[64..]);
            long resourceSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[68..]);
            if (headerSize >= 80 && headerSize + dataSize + resourceSize == payload.Length)
            {
                long dataBlocks = dataSize == 0 ? 0 : (dataSize + ModuleWriter.PieceBytes - 1) / ModuleWriter.PieceBytes;
                long resourceBlocks = resourceSize == 0 ? 0 : (resourceSize + ModuleWriter.PieceBytes - 1) / ModuleWriter.PieceBytes;
                return checked((int)(1 + dataBlocks + resourceBlocks));
            }
        }
        return checked((int)(((long)payload.Length + ModuleWriter.PieceBytes - 1) / ModuleWriter.PieceBytes));
    }

    internal static void Write(string cacheRoot, string batchKey, IReadOnlyList<(int Item, int BlockCount)> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        ArgumentNullException.ThrowIfNull(entries);
        var destination = SafePaths.Child(cacheRoot, InputFiles.PathFor(Folder, batchKey, ".bin"));
        var count = entries.Count;
        var payloadLength = checked(HeaderBytes + count * 8);
        var buffer = new byte[checked(payloadLength + TrailerBytes)];
        Magic.CopyTo(buffer);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), count);
        var cursor = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            var (item, blockCount) = entries[i];
            if (item < 0 || blockCount < 0)
                throw new ArgumentOutOfRangeException(nameof(entries), "Block count entry indices and counts must be non-negative.");
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(cursor, 4), item);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(cursor + 4, 4), blockCount);
            cursor += 8;
        }
        SHA256.HashData(buffer.AsSpan(0, payloadLength), buffer.AsSpan(payloadLength, TrailerBytes));
        if (CacheFileReuse.Matches(destination, buffer)) return;
        var destinationDir = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(destinationDir);
        var temporary = Path.Combine(destinationDir, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(buffer);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static IReadOnlyDictionary<int, int>? TryRead(string cacheRoot, string batchKey)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot) || string.IsNullOrEmpty(batchKey) ||
            batchKey.Length != 64 || batchKey.Any(static c => !Uri.IsHexDigit(c)))
            return null;
        try
        {
            var path = SafePaths.Child(cacheRoot, InputFiles.PathFor(Folder, batchKey, ".bin"));
            if (!File.Exists(path)) return null;
            byte[] bytes;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length < HeaderBytes + TrailerBytes || stream.Length > MaximumFileBytes) return null;
                bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
            }
            if (!bytes.AsSpan(0, 8).SequenceEqual(Magic)) return null;
            var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
            if (count < 0 || (long)HeaderBytes + count * 8L + TrailerBytes != bytes.Length) return null;
            Span<byte> actualHash = stackalloc byte[TrailerBytes];
            SHA256.HashData(bytes.AsSpan(0, bytes.Length - TrailerBytes), actualHash);
            if (!actualHash.SequenceEqual(bytes.AsSpan(bytes.Length - TrailerBytes, TrailerBytes))) return null;
            var result = new Dictionary<int, int>(count);
            var cursor = HeaderBytes;
            for (var i = 0; i < count; i++)
            {
                var item = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(cursor, 4));
                var blockCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(cursor + 4, 4));
                if (item < 0 || blockCount < 0 || !result.TryAdd(item, blockCount)) return null;
                cursor += 8;
            }
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CacheException or CoreFailure)
        {
            return null;
        }
    }
}
