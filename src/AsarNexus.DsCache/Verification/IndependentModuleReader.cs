using System.Buffers.Binary;
using System.IO.Compression;

namespace AsarNexus.DsCache;

internal static class IndependentModuleReader
{
    public static ModuleView Parse(byte[] bytes, string path)
    {
        if (bytes.Length < 48 ||
            !bytes.AsSpan(0, 4).SequenceEqual("mohd"u8))
        {
            throw new InvalidDataException($"{path}: not a mohd module");
        }
        var version = ReadInt32(bytes, 4);
        if (version != 23)
        {
            throw new InvalidDataException($"{path}: version {version} is not v23");
        }
        var countTags = ReadInt32(bytes, 16);
        var rootBoundary = ReadInt32(bytes, 24);
        var stringBytes = ReadInt32(bytes, 28);
        var countResources = ReadInt32(bytes, 32);
        var countBlocks = ReadInt32(bytes, 36);
        if (countTags < 0 || stringBytes < 0 || countResources < 0 || countBlocks < 0)
        {
            throw new InvalidDataException($"{path}: negative module count");
        }
        if (rootBoundary < 0 || rootBoundary > countTags)
        {
            throw new InvalidDataException($"{path}: invalid root boundary");
        }
        long rowsStart = 48;
        long stringsStart = CheckedEnd(rowsStart, countTags, 88, bytes.Length, "rows");
        long resourcesStart = CheckedEnd(stringsStart, stringBytes, 1, bytes.Length, "strings");
        long blocksStart = CheckedEnd(resourcesStart, countResources, 4, bytes.Length, "resources");
        long payloadBase = CheckedEnd(blocksStart, countBlocks, 20, bytes.Length, "blocks");

        var rows = new byte[countTags][];
        var tags = new TagRecord[countTags];
        for (var index = 0; index < countTags; index++)
        {
            var raw = bytes.AsSpan(checked((int)rowsStart + index * 88), 88).ToArray();
            rows[index] = raw;
            var resourceCount = ReadInt32(raw, 8);
            var resourceStart = ReadInt32(raw, 12);
            var blockCount = ReadInt32(raw, 16);
            var blockStart = ReadInt32(raw, 20);
            if (resourceCount < 0 || resourceStart < 0 || (long)resourceStart + resourceCount > countResources)
            {
                throw new InvalidDataException($"{path}: resource range out of bounds at tag {index}");
            }
            if (blockCount < 0 || blockStart < 0 || (long)blockStart + blockCount > countBlocks)
            {
                throw new InvalidDataException($"{path}: block range out of bounds at tag {index}");
            }
            tags[index] = new TagRecord(
                index,
                raw,
                ReadInt32(raw, 4),
                resourceCount,
                resourceStart,
                blockCount,
                blockStart,
                checked((ulong)ReadInt64(raw, 24)),
                ReadUInt32(raw, 32),
                ReadUInt32(raw, 36),
                ReverseGroup(raw.AsSpan(64, 4)),
                ReadUInt32(raw, 44),
                ReadUInt64(raw, 48));
        }

        var resourceBytes = bytes.AsSpan(checked((int)resourcesStart), countResources * 4).ToArray();
        var resources = new uint[countResources];
        for (var index = 0; index < resources.Length; index++)
        {
            resources[index] = ReadUInt32(resourceBytes, index * 4);
            if (resources[index] >= countTags)
            {
                throw new InvalidDataException($"{path}: resource link out of bounds at {index}");
            }
        }
        var blockBytes = bytes.AsSpan(checked((int)blocksStart), countBlocks * 20).ToArray();
        var descriptors = new byte[countBlocks][];
        for (var index = 0; index < countBlocks; index++)
        {
            descriptors[index] = blockBytes.AsSpan(index * 20, 20).ToArray();
            var storedOffset = ReadUInt32(descriptors[index], 0);
            var storedLength = ReadUInt32(descriptors[index], 4);
            var logicalOffset = ReadUInt32(descriptors[index], 8);
            var logicalLength = ReadUInt32(descriptors[index], 12);
            var compression = ReadUInt32(descriptors[index], 16);
            if (compression > 1)
            {
                throw new InvalidDataException($"{path}: unsupported compression at block {index}");
            }
            if ((ulong)storedOffset + storedLength > (ulong)(bytes.Length - payloadBase))
            {
                throw new InvalidDataException($"{path}: stored block range out of bounds at {index}");
            }
            if ((ulong)logicalOffset + logicalLength > uint.MaxValue)
            {
                throw new InvalidDataException($"{path}: logical block range overflow at {index}");
            }
        }
        foreach (var tag in tags)
        {
            ValidateTagRanges(bytes, payloadBase, tag, tags.Length, descriptors, path);
        }
        var strings = bytes.AsSpan(checked((int)stringsStart), stringBytes).ToArray();
        return new ModuleView(
            version,
            rootBoundary,
            bytes.AsSpan(0, 48).ToArray(),
            tags,
            descriptors,
            resources,
            strings,
            resourceBytes,
            payloadBase,
            bytes);
    }

    public static byte[] ReadStoredTag(ModuleView view, int index)
    {
        var tag = view.Tags[index];
        if (tag.BlockCount == 0)
        {
            return view.Bytes.AsSpan(
                checked((int)(view.PayloadBase + (long)tag.PayloadOffset)),
                checked((int)tag.StoredBytes)).ToArray();
        }
        var length = checked((int)tag.StoredBytes);
        var result = new byte[length];
        var cursor = 0;
        foreach (var descriptor in view.BlockDescriptors.Skip(tag.BlockStart).Take(tag.BlockCount))
        {
            var storedOffset = ReadUInt32(descriptor, 0);
            var storedLength = checked((int)ReadUInt32(descriptor, 4));
            if (storedLength < 0 || storedLength > result.Length - cursor)
            {
                throw new InvalidDataException($"stored block total exceeds tag length at tag {index}");
            }
            view.Bytes.AsSpan(
                    checked((int)(view.PayloadBase + (long)tag.PayloadOffset + storedOffset)),
                    storedLength)
                .CopyTo(result.AsSpan(cursor));
            cursor += storedLength;
        }
        if (cursor != result.Length)
        {
            throw new InvalidDataException($"stored byte total mismatch at tag {index}");
        }
        return result;
    }

    public static byte[] ReadLogical(ModuleView view, int index)
    {
        var tag = view.Tags[index];
        if (tag.LogicalBytes == 0)
        {
            return [];
        }
        var output = new byte[tag.LogicalBytes];
        if (tag.BlockCount == 0)
        {
            var compressed = (tag.Raw[43] & 1) != 0 && tag.StoredBytes < tag.LogicalBytes;
            var stored = view.Bytes.AsSpan(
                checked((int)(view.PayloadBase + (long)tag.PayloadOffset)),
                checked((int)tag.StoredBytes));
            if (compressed)
            {
                using var input = new MemoryStream(stored.ToArray(), writable: false);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                zlib.ReadExactly(output);
                if (zlib.ReadByte() != -1)
                {
                    throw new InvalidDataException("compressed tag expanded beyond its logical size");
                }
            }
            else
            {
                if (stored.Length < output.Length)
                {
                    throw new InvalidDataException("uncompressed tag is shorter than its logical size");
                }
                stored[..output.Length].CopyTo(output);
            }
            return output;
        }

        var cursor = 0;
        foreach (var descriptor in view.BlockDescriptors.Skip(tag.BlockStart).Take(tag.BlockCount))
        {
            var storedOffset = ReadUInt32(descriptor, 0);
            var storedLength = checked((int)ReadUInt32(descriptor, 4));
            var logicalOffset = checked((int)ReadUInt32(descriptor, 8));
            var logicalLength = checked((int)ReadUInt32(descriptor, 12));
            var compression = ReadUInt32(descriptor, 16);
            if (logicalOffset != cursor || logicalLength < 0 || logicalLength > output.Length - cursor)
            {
                throw new InvalidDataException("logical block coverage is invalid");
            }
            var stored = view.Bytes.AsSpan(
                checked((int)(view.PayloadBase + (long)tag.PayloadOffset + storedOffset)),
                storedLength);
            var destination = output.AsSpan(logicalOffset, logicalLength);
            if (compression == 0)
            {
                if (storedLength < logicalLength)
                {
                    throw new InvalidDataException("uncompressed block is shorter than its logical size");
                }
                stored[..logicalLength].CopyTo(destination);
            }
            else
            {
                using var input = new MemoryStream(stored.ToArray(), writable: false);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                zlib.ReadExactly(destination);
                if (zlib.ReadByte() != -1)
                {
                    throw new InvalidDataException("compressed block expanded beyond its logical size");
                }
            }
            cursor += logicalLength;
        }
        if (cursor != output.Length)
        {
            throw new InvalidDataException("block logical coverage does not equal tag length");
        }
        return output;
    }

    private static void ValidateTagRanges(
        byte[] bytes,
        long payloadBase,
        TagRecord tag,
        int tagCount,
        byte[][] descriptors,
        string path)
    {
        if (tag.Parent < -1 || tag.Parent >= tagCount)
        {
            throw new InvalidDataException($"{path}: invalid parent at tag {tag.Index}");
        }
        if (tag.BlockCount == 0)
        {
            if ((ulong)tag.PayloadOffset + tag.StoredBytes > (ulong)(bytes.Length - payloadBase))
            {
                throw new InvalidDataException($"{path}: stored tag range out of bounds at {tag.Index}");
            }
            return;
        }
        ulong logicalCursor = 0;
        foreach (var descriptor in descriptors.Skip(tag.BlockStart).Take(tag.BlockCount))
        {
            var storedOffset = ReadUInt32(descriptor, 0);
            var storedLength = ReadUInt32(descriptor, 4);
            var logicalOffset = ReadUInt32(descriptor, 8);
            var logicalLength = ReadUInt32(descriptor, 12);
            if (logicalOffset != logicalCursor ||
                (ulong)logicalOffset + logicalLength > tag.LogicalBytes)
            {
                throw new InvalidDataException($"{path}: logical coverage out of bounds at tag {tag.Index}");
            }
            if ((ulong)tag.PayloadOffset + storedOffset + storedLength >
                (ulong)(bytes.Length - payloadBase))
            {
                throw new InvalidDataException($"{path}: stored block range out of bounds at tag {tag.Index}");
            }
            logicalCursor += logicalLength;
        }
        if (logicalCursor != tag.LogicalBytes)
        {
            throw new InvalidDataException($"{path}: block coverage mismatch at tag {tag.Index}");
        }
    }

    private static long CheckedEnd(long start, int count, int width, int fileLength, string name)
    {
        long bytes;
        long end;
        try
        {
            bytes = checked((long)count * width);
            end = checked(start + bytes);
        }
        catch (OverflowException)
        {
            throw new InvalidDataException($"{name} table overflows");
        }
        if (end < start || end > fileLength)
        {
            throw new InvalidDataException($"{name} table exceeds the file");
        }
        return end;
    }

    private static string ReverseGroup(ReadOnlySpan<byte> raw) =>
        new([(char)raw[3], (char)raw[2], (char)raw[1], (char)raw[0]]);

    private static int ReadInt32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static long ReadInt64(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);

    private static ulong ReadUInt64(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]);
}

internal sealed record TagIdentity(int Index, string Group, uint TagId, ulong AssetId);

internal sealed record TagRecord(
    int Index,
    byte[] Raw,
    int Parent,
    int ResourceCount,
    int ResourceStart,
    int BlockCount,
    int BlockStart,
    ulong PayloadOffset,
    uint StoredBytes,
    uint LogicalBytes,
    string Group,
    uint TagId,
    ulong AssetId);

internal sealed record ModuleView(
    int Version,
    int RootBoundary,
    byte[] Header,
    TagRecord[] Tags,
    byte[][] BlockDescriptors,
    uint[] Resources,
    byte[] Strings,
    byte[] ResourceBytes,
    long PayloadBase,
    byte[] Bytes);
