using System.IO.Compression;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Content;

public sealed record AssetIdentity(string Group, uint TagId, ulong AssetId)
{
    public override string ToString() => $"{Group}:{TagId:x8}:{AssetId:x16}";
}

public sealed record ModuleItem(int Index, string Name, AssetIdentity Identity, int Parent,
    int[] Children, int BlockStart, int BlockCount, long Offset, uint StoredBytes, uint LogicalBytes, byte Flags, byte[] Descriptor);

public sealed record PayloadBlock(uint StoredOffset, uint StoredBytes, uint LogicalOffset, uint LogicalBytes, bool Compressed);

public sealed class ModuleFile
{
    private readonly byte[] table;
    public int Revision { get; }
    public int TableBytes => table.Length;
    public long Length { get; }
    public ModuleItem[] Items { get; }
    public PayloadBlock[] Blocks { get; }
    public byte[] Tables => (byte[])table.Clone();

    private ModuleFile(byte[] table, long length)
    {
        this.table = table;
        Length = length;
        var r = new BinaryCursor(table);
        Revision = r.I32(4);
        var count = r.I32(16);
        var strings = r.I32(28);
        var resourceCount = r.I32(32);
        var blockCount = r.I32(36);
        var header = Revision == 27 ? 56 : 48;
        var names = header + 88L * count;
        var resources = names + strings;
        var blocks = resources + 4L * resourceCount;
        Blocks = new PayloadBlock[blockCount];
        for (var i = 0; i < blockCount; i++)
        {
            var at = blocks + i * (Revision == 27 ? 32L : 20L) + (Revision == 27 ? 8 : 0);
            var compression = r.U32(at + 16);
            if (compression > 1) throw Invalid("Module compression method unknown.");
            Blocks[i] = new(r.U32(at), r.U32(at + 4), r.U32(at + 8), r.U32(at + 12), compression == 1);
        }
        Items = new ModuleItem[count];
        for (var i = 0; i < count; i++)
        {
            var at = header + 88L * i;
            var name = r.I32(at);
            var parent = r.I32(at + 4);
            var childrenCount = r.I32(at + 8);
            var childrenStart = r.I32(at + 12);
            var nb = r.I32(at + 16);
            var first = r.I32(at + 20);
            if (name < 0 || name >= strings || parent < -1 || parent >= count || parent == i ||
                childrenCount < 0 || childrenStart < 0 || childrenStart + (long)childrenCount > resourceCount ||
                nb < 0 || first < 0 || first + (long)nb > blockCount)
                throw Invalid("Module entry link invalid.");
            var children = new int[childrenCount];
            for (var j = 0; j < children.Length; j++)
            {
                children[j] = r.I32(resources + 4L * (childrenStart + j));
                if (children[j] < 0 || children[j] >= count || children[j] == i)
                    throw Invalid("Module resource entry index invalid.");
            }
            var offset = r.U64(at + 24);
            var stored = r.U32(at + 32);
            if (offset > long.MaxValue || (stored > 0 && (offset > (ulong)(length - table.Length) ||
                stored > (ulong)(length - table.Length) - offset)))
                throw Invalid("Module payload out of range.");
            Items[i] = new(i, r.String(names + name, strings - name), new(r.Group(at + 64), r.U32(at + 44), r.U64(at + 48)),
                parent, children, first, nb, (long)offset, stored, r.U32(at + 36), r.Slice(at + 43, 1)[0], r.Slice(at, 88).ToArray());
        }
        foreach (var item in Items)
            if (item.Children.Any(child => Items[child].Parent != item.Index))
                throw Invalid("Module resource parent/child relation inconsistent.");
    }

    public static ModuleFile Read(Stream source)
    {
        if (!source.CanSeek) throw Invalid("Module reading requires a seekable stream.");
        source.Position = 0;
        var header = new byte[48];
        source.ReadExactly(header);
        var r = new BinaryCursor(header);
        if (!header.AsSpan(0, 4).SequenceEqual("mohd"u8) || r.I32(4) is not (23 or 27))
            throw Invalid("Module identity or version unsupported.");
        var counts = new[] { r.I32(16), r.I32(28), r.I32(32), r.I32(36) };
        if (counts.Any(x => x < 0)) throw Invalid("Module table count invalid.");
        var revision = r.I32(4);
        var size = (revision == 27 ? 56L : 48L) + counts[0] * 88L + counts[1] + counts[2] * 4L + counts[3] * (revision == 27 ? 32L : 20L);
        if (size > source.Length || size > 128 * 1024 * 1024)
            throw Invalid("Module table exceeds the file bounds or size limit.");
        var tables = new byte[(int)size];
        source.Position = 0;
        source.ReadExactly(tables);
        return new(tables, source.Length);
    }

    public static ModuleFile ReadTables(byte[] tables, long moduleBytes)
    {
        if (tables.Length < 48 || tables.Length > 128 * 1024 * 1024 || moduleBytes < tables.Length)
            throw Invalid("Module directory table size invalid.");
        var r = new BinaryCursor(tables);
        if (!tables.AsSpan(0, 4).SequenceEqual("mohd"u8) || r.I32(4) is not (23 or 27))
            throw Invalid("Module directory version invalid.");
        var counts = new[] { r.I32(16), r.I32(28), r.I32(32), r.I32(36) };
        if (counts.Any(x => x < 0)) throw Invalid("Module directory count invalid.");
        var size = (r.I32(4) == 27 ? 56L : 48L) + counts[0] * 88L + counts[1] + counts[2] * 4L + counts[3] * (r.I32(4) == 27 ? 32L : 20L);
        if (size != tables.Length) throw Invalid("Module directory table truncated or has trailing data.");
        return new((byte[])tables.Clone(), moduleBytes);
    }

    public byte[] Decode(Stream source, int itemIndex, CancellationToken ct = default)
    {
        if ((uint)itemIndex >= Items.Length) throw Invalid("Module entry does not exist.");
        var item = Items[itemIndex];
        if (item.LogicalBytes is 0 or > 512 * 1024 * 1024 || item.StoredBytes is 0 or > 512 * 1024 * 1024)
            throw Invalid("Module payload empty or over the size limit.");
        var pieces = item.BlockCount == 0
            ? [new PayloadBlock(0, item.StoredBytes, 0, item.LogicalBytes, (item.Flags & 1) != 0 && item.StoredBytes < item.LogicalBytes)]
            : Blocks.AsSpan(item.BlockStart, item.BlockCount).ToArray();
        var result = new byte[item.LogicalBytes];
        long position = 0;
        foreach (var piece in pieces.OrderBy(x => x.LogicalOffset))
        {
            ct.ThrowIfCancellationRequested();
            if (piece.LogicalBytes == 0 || piece.LogicalOffset != position || piece.LogicalBytes > result.LongLength - position ||
                piece.StoredOffset > item.StoredBytes || piece.StoredBytes > item.StoredBytes - piece.StoredOffset)
                throw Invalid("Module block coverage or stored range invalid.");
            source.Position = checked(TableBytes + item.Offset + piece.StoredOffset);
            var stored = new byte[piece.StoredBytes];
            source.ReadExactly(stored);
            if (piece.Compressed)
            {
                using var compressed = new ZLibStream(new MemoryStream(stored, false), CompressionMode.Decompress);
                compressed.ReadExactly(result.AsSpan((int)position, (int)piece.LogicalBytes));
                if (compressed.ReadByte() != -1) throw Invalid("Decompressed data exceeds the declared size.");
            }
            else
            {
                if (piece.StoredBytes != piece.LogicalBytes) throw Invalid("Uncompressed block sizes differ.");
                stored.CopyTo(result, (int)position);
            }
            position += piece.LogicalBytes;
        }
        if (position != result.Length) throw Invalid("Module payload coverage incomplete.");
        return result;
    }

    private static CoreFailure Invalid(string detail) => new("MODULE_FORMAT_INVALID", detail);
}
