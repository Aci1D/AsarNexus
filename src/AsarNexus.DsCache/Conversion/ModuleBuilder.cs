using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AsarNexus.DsCache.Formats;
using AsarNexus.DsCache.Scnr;

namespace AsarNexus.DsCache;

internal static class CacheBuild
{
    private sealed record Entry(
        int SourceIndex,
        byte[] Row,
        byte[] Stored,
        byte[][] Blocks,
        StandaloneReadback.ExpectedTag Expected);

    internal sealed record ConvertedModuleResult(
        string RelativePath,
        string Sha256,
        long Bytes,
        int Tags,
        int Resources,
        int Blocks,
        int Strings,
        long SourceBytes,
        string SourceSha256,
        int RootIndex,
        string OriginalRootPayloadSha256,
        string OutputRootPayloadSha256,
        SingletonTransformReceipt ConversionReceipt,
        ReadbackReceipt ReadbackReceipt);

    internal static ConvertedModuleResult ConvertModuleToFile(
        string mount,
        string relative,
        string expectedSourceSha256,
        string modulePath,
        bool createOutputDirectory)
    {
        var sourcePath = Path.Combine(mount, "deploy", "x1", relative.Replace('/', Path.DirectorySeparatorChar));
        using var source = ModuleDocument.Open(sourcePath); // Tables only; payloads read per selected tag.
        if (source.Header.Version != 23 || source.Header.TableBytes > new FileInfo(sourcePath).Length)
            throw new InvalidDataException("Invalid original X1 module");
        var sourceHash = HashFile(sourcePath);
        if (sourceHash != expectedSourceSha256)
            throw new InvalidDataException("Original X1 hash differs from recipe");
        if (!source.HeaderBytes.AsSpan(8, 8).SequenceEqual(PathHash("x1", relative)))
            throw new InvalidDataException("Source path/header hash mismatch");

        var roots = Enumerable.Range(0, source.CountTags)
            .Where(i => source.Parent(i) == -1 && source.Identity(i).Group == "scnr")
            .ToArray();
        if (roots.Length != 1)
            throw new InvalidDataException("Expected exactly one SCNR root");

        var root = roots[0];
        var indices = Closure(source, root);
        var mapping = indices.Select((old, index) => (old, index)).ToDictionary(x => x.old, x => x.index);
        var original = source.ReadPayload(root);
        var logicalSourceId = $"x1:deploy/x1/{relative}#tag[{root}]";
        var transformed = SourceOnlyScnr.ConvertSingleton(original, logicalSourceId);

        var entries = new List<Entry>();
        var resourceIndex = new List<uint>();
        using var strings = new MemoryStream();
        var stringOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
        var blockCount = 0;
        ulong payloadOffset = 0;

        foreach (var old in indices)
        {
            var row = source.Row(old).ToArray();
            var identity = source.Identity(old);
            var parent = source.Parent(old) == -1 ? -1 : mapping[source.Parent(old)];
            var links = source.ResourceLinks(old).Select(x => mapping[x]).ToArray();
            var name = Name(source, old);
            var nameOffset = -1;
            if (name is not null && !stringOffsets.TryGetValue(name, out nameOffset))
            {
                nameOffset = checked((int)strings.Length);
                stringOffsets.Add(name, nameOffset);
                strings.Write(Encoding.UTF8.GetBytes(name));
                strings.WriteByte(0);
            }

            I32(row, 0, nameOffset);
            I32(row, 4, parent);
            I32(row, 8, links.Length);
            I32(row, 12, resourceIndex.Count);
            resourceIndex.AddRange(links.Select(static x => (uint)x));

            byte[] stored;
            byte[] logical;
            byte[][] blocks;
            string? storedHash;
            if (old == root)
            {
                logical = transformed.Payload;
                stored = logical;
                blocks = PackScnr(logical);
                for (var s = 0; s < 3; s++)
                    U32(row, 68 + s * 4, U32(logical, 60 + s * 4));
                U32(row, 32, (uint)stored.Length);
                U32(row, 36, (uint)logical.Length);
                row[43] = (byte)((row[43] & ~1) | 2); // Explicit block-table mode, uncompressed blocks.
                storedHash = null;
            }
            else
            {
                stored = source.ReadStored(old, out _, out _);
                logical = source.ReadPayload(old);
                var range = source.BlockRange(old);
                if (range.Start < 0 || range.Count < 0 || (long)range.Start + range.Count > source.Header.CountBlocks)
                    throw new InvalidDataException("Resource block range");
                blocks = Enumerable.Range(range.Start, range.Count)
                    .Select(b => source.BlockDescriptor(b).ToArray())
                    .ToArray();
                storedHash = Hash(stored);
            }

            I32(row, 16, blocks.Length);
            I32(row, 20, blockCount);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(24), payloadOffset);
            payloadOffset = checked(payloadOffset + (uint)stored.Length);
            blockCount = checked(blockCount + blocks.Length);
            entries.Add(new Entry(old, row, stored, blocks, new StandaloneReadback.ExpectedTag(
                identity.Group, identity.TagId, identity.AssetId,
                parent, links, name, Hash(logical), storedHash)));
        }

        // Fresh header and tables. Unknown build words are explicitly inherited from the original X1 input.
        var header = new byte[48];
        "mohd"u8.CopyTo(header);
        I32(header, 4, 23);
        PathHash("ds", relative).CopyTo(header, 8);
        I32(header, 16, entries.Count);
        I32(header, 20, 0);
        I32(header, 24, 1);
        I32(header, 28, checked((int)strings.Length));
        I32(header, 32, resourceIndex.Count);
        I32(header, 36, blockCount);
        source.HeaderBytes.AsSpan(40, 8).CopyTo(header.AsSpan(40));

        // All conversion/shape failures happen before any output files are created.
        Directory.CreateDirectory(Path.GetDirectoryName(modulePath)!);
        var mode = createOutputDirectory ? FileMode.CreateNew : FileMode.Create;
        using (var file = new FileStream(modulePath, mode, FileAccess.Write, FileShare.None))
        {
            file.Write(header);
            foreach (var entry in entries)
                file.Write(entry.Row);
            file.Write(strings.ToArray());
            var word = new byte[4];
            foreach (var resource in resourceIndex)
            {
                U32(word, 0, resource);
                file.Write(word);
            }
            foreach (var entry in entries)
            {
                foreach (var block in entry.Blocks)
                    file.Write(block);
            }
            foreach (var entry in entries)
                file.Write(entry.Stored);
            file.Flush(true);
        }

        var readback = StandaloneReadback.Verify(modulePath, entries.Select(static e => e.Expected).ToArray());
        return new ConvertedModuleResult(
            "deploy/ds/" + relative,
            HashFile(modulePath),
            new FileInfo(modulePath).Length,
            entries.Count,
            resourceIndex.Count,
            blockCount,
            checked((int)strings.Length),
            new FileInfo(sourcePath).Length,
            sourceHash,
            root,
            Hash(original),
            Hash(transformed.Payload),
            transformed.ConversionReceipt,
            readback);
    }

    private static List<int> Closure(ModuleDocument source, int root)
    {
        var ordered = new List<int>();
        var seen = new HashSet<int>();
        void Visit(int index)
        {
            if (index < 0 || index >= source.CountTags || !seen.Add(index))
                throw new InvalidDataException("Resource cycle/duplicate/out-of-range");
            ordered.Add(index);
            foreach (var child in source.ResourceLinks(index).Order())
            {
                if (child < 0 || child >= source.CountTags || source.Parent(child) != index)
                    throw new InvalidDataException("Resource owner mismatch");
                Visit(child);
            }
        }
        Visit(root);
        // Do not silently drop a child omitted from the source resource index.
        for (var i = 0; i < source.CountTags; i++)
        {
            if (seen.Contains(source.Parent(i)) && !seen.Contains(i))
                throw new InvalidDataException("Unindexed owned resource");
        }
        return ordered;
    }

    private static byte[][] PackScnr(byte[] payload)
    {
        if (payload.Length < 80 || !payload.AsSpan(0, 4).SequenceEqual("ucsh"u8) || U32(payload, 4) != 27)
            throw new InvalidDataException("Expected ucsh v27");
        var result = new List<byte[]>();
        uint cursor = 0;
        for (var s = 0; s < 3; s++)
        {
            var segment = U32(payload, 60 + s * 4);
            for (uint within = 0; within < segment;)
            {
                var length = Math.Min(4u * 1024 * 1024, segment - within);
                var descriptor = new byte[20];
                U32(descriptor, 0, cursor);
                U32(descriptor, 4, length);
                U32(descriptor, 8, cursor);
                U32(descriptor, 12, length);
                result.Add(descriptor);
                cursor = checked(cursor + length);
                within += length;
            }
        }
        if (cursor != payload.Length)
            throw new InvalidDataException("ucsh three-segment lengths do not cover payload");
        return result.ToArray();
    }

    private static string? Name(ModuleDocument source, int index)
    {
        var offset = BinaryPrimitives.ReadInt32LittleEndian(source.Row(index));
        if (offset == -1) return null;
        if (offset < 0 || offset >= source.Strings.Length) throw new InvalidDataException("Source name offset");
        var end = Array.IndexOf(source.Strings, (byte)0, offset);
        if (end < 0) throw new InvalidDataException("Source name terminator");
        return new UTF8Encoding(false, true).GetString(source.Strings, offset, end - offset);
    }

    private static byte[] PathHash(string platform, string relative)
    {
        var hash = MD5.HashData(Encoding.ASCII.GetBytes("deploy\\" + platform + "\\" + relative.Replace('/', '\\')));
        return hash.AsSpan(8, 8).ToArray().Reverse().ToArray();
    }

    private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
    private static void U32(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
    private static void I32(byte[] bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static string HashFile(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
}
