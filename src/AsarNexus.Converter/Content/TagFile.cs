using System.Buffers.Binary;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Content;

public sealed record TagDependency(AssetIdentity Identity, string? Name);
public sealed record TagSection(int Size, short Section, ulong Offset);
public sealed record StructureLink(string Guid, int Kind, int Target, int Owner, int Offset);

public sealed class TagFile
{
    private readonly byte[] bytes;
    private readonly int[] positions;
    public ulong Schema { get; }
    public int HeaderBytes { get; }
    public int DataBytes { get; }
    public int ResourceBytes { get; }
    public TagDependency[] Dependencies { get; }
    public TagSection[] Sections { get; }
    public StructureLink[] Structures { get; }
    public byte[] Bytes => (byte[])bytes.Clone();

    public TagFile(byte[] source)
    {
        if (source.Length < 80 || source.Length > 512 * 1024 * 1024 || !source.AsSpan(0, 4).SequenceEqual("ucsh"u8))
            throw Invalid("Tag header identity or size invalid.");
        bytes = (byte[])source.Clone();
        var r = new BinaryCursor(bytes);
        Schema = r.U64(8);
        HeaderBytes = Count(r.U32(60));
        DataBytes = Count(r.U32(64));
        ResourceBytes = Count(r.U32(68));
        if ((long)HeaderBytes + DataBytes + ResourceBytes != bytes.Length)
            throw Invalid("Tag section sizes do not sum to the file length.");
        var counts = Enumerable.Range(0, 6).Select(i => Count(r.U32(28 + i * 4))).ToArray();
        int[] widths = [24, 16, 32, 20, 16, 8];
        long cursor = 80;
        var locations = new long[6];
        for (var i = 0; i < counts.Length; i++)
        {
            locations[i] = cursor;
            cursor += (long)counts[i] * widths[i];
        }
        var namesBytes = r.U32(52);
        if (cursor + namesBytes > HeaderBytes || HeaderBytes < 80)
            throw Invalid("Tag tables or string block extend past the header.");
        var dependencies = new List<TagDependency>();
        for (var i = 0; i < counts[0]; i++)
        {
            var at = locations[0] + 24L * i;
            var id = r.U32(at + 16);
            var name = r.I32(at + 4);
            if (name < -1 || (name >= 0 && name >= namesBytes))
                throw Invalid("Tag dependency name offset invalid.");
            if (id != uint.MaxValue)
                dependencies.Add(new(new(r.Group(at), id, r.U64(at + 8)), name == -1 ? null : r.String(cursor + name, namesBytes - name)));
        }
        Dependencies = dependencies.Distinct().ToArray();
        Sections = new TagSection[counts[1]];
        positions = new int[counts[1]];
        for (var i = 0; i < Sections.Length; i++)
        {
            var at = locations[1] + i * 16L;
            var size = Count(r.U32(at));
            var section = BinaryPrimitives.ReadInt16LittleEndian(r.Slice(at + 6, 2));
            var offset = r.U64(at + 8);
            if (section is not (1 or 2) || offset > int.MaxValue ||
                offset + (ulong)size > (ulong)(section == 1 ? DataBytes : ResourceBytes))
                throw Invalid("Tag data block out of range.");
            Sections[i] = new(size, section, offset);
            positions[i] = checked(HeaderBytes + (section == 2 ? DataBytes : 0) + (int)offset);
        }
        foreach (var group in Sections.Select((x, i) => (Section: x, Position: positions[i])).GroupBy(x => x.Section.Section))
        {
            long end = -1;
            foreach (var item in group.OrderBy(x => x.Position))
            {
                if (item.Position < end) throw Invalid("Tag data blocks overlap.");
                end = item.Position + (long)item.Section.Size;
            }
        }
        Structures = new StructureLink[counts[2]];
        for (var i = 0; i < Structures.Length; i++)
        {
            var at = locations[2] + i * 32L;
            var link = new StructureLink(Convert.ToHexString(r.Slice(at, 16)), r.I32(at + 16), r.I32(at + 20), r.I32(at + 24), r.I32(at + 28));
            if (link.Target < -1 || link.Target >= Sections.Length || link.Owner < -1 || link.Owner >= Sections.Length)
                throw Invalid("Tag struct link invalid.");
            Structures[i] = link;
        }
        for (var i = 0; i < counts[3]; i++)
        {
            var at = locations[3] + i * 20L;
            var target = r.I32(at + 8);
            if (target < -1 || target >= Sections.Length) throw Invalid("Tag resource reference invalid.");
            CheckField(r.I32(at + 12), r.I32(at + 16), 20);
        }
        for (var i = 0; i < counts[4]; i++)
        {
            var at = locations[4] + i * 16L;
            var dependency = r.I32(at + 12);
            if (dependency < -1 || dependency >= counts[0]) throw Invalid("Tag dependency index invalid.");
            CheckField(r.I32(at), r.I32(at + 4), 32);
        }
    }

    public ReadOnlySpan<byte> Block(int index)
    {
        if ((uint)index >= Sections.Length) throw Invalid("Tag data block does not exist.");
        return bytes.AsSpan(positions[index], Sections[index].Size);
    }

    internal int BlockPosition(int index)
    {
        if ((uint)index >= Sections.Length) throw Invalid("Tag data block does not exist.");
        return positions[index];
    }

    public void CheckField(int block, int offset, int width)
    {
        if ((uint)block >= Sections.Length || offset < 0 || width < 0 || offset > Sections[block].Size - width)
            throw Invalid("Tag field extends past its data block.");
    }

    public byte[] Encode(ulong schema)
    {
        var output = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(8), schema);
        return output;
    }

    private static int Count(uint value)
    {
        if (value > 512 * 1024 * 1024) throw Invalid("Tag table count exceeds the limit.");
        return (int)value;
    }

    private static CoreFailure Invalid(string detail) => new("TAG_FORMAT_INVALID", detail);
}
