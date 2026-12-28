using System.Buffers.Binary;
using System.Text;

namespace AsarNexus.DsCache.Scnr.Metadata;

public sealed record DataPatch(int SourceBlock, int Offset, byte[] Bytes, string Reason);
public sealed record MetadataResult(
    byte[] Dependencies, byte[] References, byte[] Names, byte[] Strings, byte[] Tail,
    IReadOnlyDictionary<int, int> DependencyMap,
    IReadOnlyDictionary<int, int> StringOffsetMap,
    IReadOnlySet<uint> RemovedTagIds,
    IReadOnlyList<DataPatch> DataPatches,
    int RemovedReferences, int RemovedNames, int RemovedTailKeys,
    string StringOrdering, string NativeAcceptance);

/// <summary>
/// Source-only metadata normalization. This does not assemble a payload or authorize native loading.
/// Callers supply a separately justified block map; no target payload is accepted.
/// </summary>
public static class MetadataRebuilder
{
    private static readonly HashSet<string> RemovedDependencyGroups = ["strl", "LigS", "blvo"];
    private static readonly HashSet<string> ClearedReferenceGroups = ["strl", "stlm", "LigS", "blvo"];

    public static MetadataResult Rebuild(
        byte[] input,
        IReadOnlyDictionary<int, int> oldToNewBlock,
        IReadOnlySet<uint> additionalRemovedTagIds,
        bool dropRenderGeoName,
        IReadOnlyDictionary<int, uint> targetBlockSizes,
        IReadOnlySet<uint> removedTailRootKeys,
        IReadOnlySet<uint> liveTailRootKeys)
    {
        var layout = Layout.Read(input);
        ValidateBlockMap(layout, oldToNewBlock);
        var removedTags = new HashSet<uint>(additionalRemovedTagIds);
        var dependencyMap = new Dictionary<int, int>();
        var dependencyRows = new List<byte[]>();
        var oldStrings = ReadStrings(input, layout);
        int RequireString(uint offset)
        {
            if (offset > int.MaxValue || !oldStrings.ContainsKey((int)offset))
                throw new InvalidDataException($"String offset {offset} does not identify a NUL-terminated string boundary.");
            return (int)offset;
        }
        var usedStrings = new HashSet<int>();
        var dependencyStringOffsets = new List<int>();
        for (var index = 0; index < layout.Dependencies; index++)
        {
            var row = input.AsSpan(layout.DependencyStart + index * 24, 24).ToArray();
            // All currently verified inputs use -1 here. Reordering rows while preserving
            // a possible index would silently corrupt an unproved dependency relation.
            if (I32(row, 20) != -1)
                throw new InvalidDataException($"Dependency {index} has unsupported +20 value; no remap semantics are proven.");
            var nameOffset = RequireString(U32(row, 4));
            if (RemovedDependencyGroups.Contains(Group(row, 0)))
            {
                dependencyMap.Add(index, -1);
                var tagId = U32(row, 16);
                if (tagId != uint.MaxValue) removedTags.Add(tagId);
                continue;
            }
            dependencyMap.Add(index, dependencyRows.Count);
            dependencyRows.Add(row);
            dependencyStringOffsets.Add(nameOffset);
            usedStrings.Add(nameOffset);
        }

        var empty = oldStrings.FirstOrDefault(item => item.Value.Length == 1).Key;
        if (!oldStrings.TryGetValue(empty, out var emptyBytes) || emptyBytes.Length != 1)
            throw new InvalidDataException("No existing empty string; refusing to invent a missing metadata producer.");
        var referenceRows = new List<byte[]>();
        var referenceStringOffsets = new List<int>();
        var dataPatches = new List<DataPatch>();
        var droppedReferences = 0;
        for (var index = 0; index < layout.References; index++)
        {
            var row = input.AsSpan(layout.ReferenceStart + index * 16, 16).ToArray();
            var sourceBlock = I32(row, 0);
            var fieldOffset = U32(row, 4);
            var nameOffset = RequireString(U32(row, 8));
            var dependency = I32(row, 12);
            if (sourceBlock < 0 || sourceBlock >= layout.Blocks)
                throw new InvalidDataException($"Reference {index} block index is invalid.");
            if (dependency < -1 || dependency >= layout.Dependencies)
                throw new InvalidDataException($"Reference {index} dependency index is invalid.");
            var block = layout.ReadBlock(input, sourceBlock);
            if (fieldOffset > int.MaxValue || (long)fieldOffset + 28 > block.Size)
                throw new InvalidDataException($"Reference {index} field span exceeds its source block.");
            if (!oldToNewBlock.TryGetValue(sourceBlock, out var targetBlock))
            {
                droppedReferences++;
                var tagId = U32(input, block.Start + (int)fieldOffset + 12);
                if (tagId != uint.MaxValue) removedTags.Add(tagId);
                continue;
            }
            if (targetBlockSizes.TryGetValue(sourceBlock, out var targetSize) &&
                (long)fieldOffset + 28 > targetSize)
            {
                // The retained block loses a suffix (dropped lighting element); references
                // inside that suffix cannot be expressed against the rebuilt block size.
                droppedReferences++;
                var tagId = U32(input, block.Start + (int)fieldOffset + 12);
                if (tagId != uint.MaxValue) removedTags.Add(tagId);
                continue;
            }
            W32(row, 0, targetBlock);
            var group = Group(input, block.Start + (int)fieldOffset + 24);
            var clear = ClearedReferenceGroups.Contains(group) ||
                (dependency >= 0 && dependencyMap[dependency] == -1);
            if (clear)
            {
                var tagId = U32(input, block.Start + (int)fieldOffset + 12);
                if (tagId != uint.MaxValue) removedTags.Add(tagId);
                W32(row, 12, -1);
                nameOffset = empty;
                // Actual null tagref: length zero, id/asset/group invalid. Pointer bytes are preserved.
                var patch = new byte[20];
                patch.AsSpan(4).Fill(0xff);
                dataPatches.Add(new DataPatch(sourceBlock, checked((int)fieldOffset + 8), patch, "NULL_CLIENT_LIGHTING_REFERENCE"));
            }
            else if (dependency >= 0)
                W32(row, 12, dependencyMap[dependency]);
            referenceRows.Add(row);
            referenceStringOffsets.Add(nameOffset);
            usedStrings.Add(nameOffset);
        }

        var nameRows = new List<byte[]>();
        var nameStringOffsets = new List<int>();
        var droppedNames = 0;
        for (var index = 0; index < layout.Names; index++)
        {
            var row = input.AsSpan(layout.NameStart + index * 8, 8).ToArray();
            var nameOffset = RequireString(U32(row, 4));
            var bytes = oldStrings[nameOffset];
            // Explicit caller policy, not inferred from flags or promoted to a general scenario rule.
            if (dropRenderGeoName && U32(row, 0) == 129 && bytes.AsSpan().SequenceEqual("render_geo\0"u8))
            {
                droppedNames++;
                continue;
            }
            nameRows.Add(row);
            nameStringOffsets.Add(nameOffset);
            usedStrings.Add(nameOffset);
        }

        var stringMap = new Dictionary<int, int>();
        using var stringStream = new MemoryStream();
        foreach (var item in oldStrings.OrderBy(item => item.Key))
        {
            if (!usedStrings.Contains(item.Key)) continue;
            stringMap.Add(item.Key, checked((int)stringStream.Length));
            stringStream.Write(item.Value);
        }
        for (var index = 0; index < dependencyRows.Count; index++)
            W32(dependencyRows[index], 4, stringMap[dependencyStringOffsets[index]]);
        for (var index = 0; index < referenceRows.Count; index++)
            W32(referenceRows[index], 8, stringMap[referenceStringOffsets[index]]);
        for (var index = 0; index < nameRows.Count; index++)
            W32(nameRows[index], 4, stringMap[nameStringOffsets[index]]);

        if (removedTailRootKeys.Overlaps(liveTailRootKeys))
            throw new InvalidDataException("Removed tail roots overlap retained structure-list keys.");
        var tail = RewriteTail(input.AsSpan(layout.TailStart, layout.TailBytes), removedTags, out var removedTailKeys, removedTailRootKeys);
        return new MetadataResult(
            Join(dependencyRows), Join(referenceRows), Join(nameRows), stringStream.ToArray(), tail,
            dependencyMap, stringMap, removedTags, dataPatches,
            droppedReferences, droppedNames, removedTailKeys,
            "SOURCE_ORDER_LIVE_STRING_BOUNDARIES_NOT_FACTORY_ORDER", "NOT_EVALUATED");
    }

    private static byte[] RewriteTail(ReadOnlySpan<byte> original, HashSet<uint> removedTags, out int removed,
        IReadOnlySet<uint> removedRoots)
    {
        removed = 0;
        if (original.Length == 0) return [];
        if (original.Length < 16) throw new InvalidDataException("Tail root truncated.");
        var count = CheckedInt(U64(original, 0));
        var start = CheckedInt(U64(original, 8));
        if (start != 16 || count > (original.Length - start) / 40)
            throw new InvalidDataException("Unsupported tail graph root; no opaque fallback.");
        var tableEnd = checked(start + count * 40);
        var spans = new List<(int Start, int End)> { (0, tableEnd) };
        var entries = new List<(byte[] Row, byte[] A, byte[] B)>();
        // Validate every original array, including those belonging to dropped roots.
        for (var index = 0; index < count; index++)
        {
            var at = start + index * 40;
            var rootKey = U64(original, at);
            if (rootKey > uint.MaxValue)
                throw new InvalidDataException("Tail root key exceeds supported 32-bit domain.");
            var arrays = new List<byte[]>();
            foreach (var field in new[] { 8, 24 })
            {
                var n = CheckedInt(U64(original, at + field));
                var off = CheckedInt(U64(original, at + field + 8));
                var width = field == 8 ? 4 : 8;
                if (n == 0)
                {
                    if (off != 0) throw new InvalidDataException("Unsupported empty-tail pointer.");
                    arrays.Add([]); continue;
                }
                if (off < tableEnd || off > original.Length || n > (original.Length - off) / width)
                    throw new InvalidDataException("Tail key array out of bounds.");
                spans.Add((off, checked(off + n * width)));
                using var kept = new MemoryStream();
                for (var keyIndex = 0; keyIndex < n; keyIndex++)
                {
                    var value = original.Slice(off + keyIndex * width, width);
                    if (field == 24 && removedTags.Contains(U32(value, 0))) { removed++; continue; }
                    kept.Write(value);
                }
                arrays.Add(kept.ToArray());
            }
            if (!removedRoots.Contains((uint)rootKey))
                entries.Add((original.Slice(at, 40).ToArray(), arrays[0], arrays[1]));
        }
        var end = 0;
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            if (span.Start != end) throw new InvalidDataException("Tail graph overlaps or contains opaque gaps.");
            end = span.End;
        }
        if (end != original.Length) throw new InvalidDataException("Tail graph does not cover all bytes.");
        var head = new byte[16 + entries.Count * 40];
        W64(head, 0, (ulong)entries.Count); W64(head, 8, 16);
        using var data = new MemoryStream(); data.Write(head);
        for (var i = 0; i < entries.Count; i++)
        {
            var at = 16 + i * 40; var entry = entries[i]; entry.Row.CopyTo(head, at);
            W64(head, at + 8, (ulong)(entry.A.Length / 4));
            W64(head, at + 16, entry.A.Length == 0 ? 0 : (ulong)data.Length); data.Write(entry.A);
            W64(head, at + 24, (ulong)(entry.B.Length / 8));
            W64(head, at + 32, entry.B.Length == 0 ? 0 : (ulong)data.Length); data.Write(entry.B);
        }
        data.Position = 0; data.Write(head); return data.ToArray();
    }
    private static Dictionary<int, byte[]> ReadStrings(byte[] input, Layout layout)
    {
        var result = new Dictionary<int, byte[]>();
        for (var offset = 0; offset < layout.StringBytes;)
        {
            var end = Array.IndexOf(input, (byte)0, layout.StringStart + offset, layout.StringBytes - offset);
            if (end < 0) throw new InvalidDataException("String table is not NUL terminated.");
            var size = end - layout.StringStart - offset + 1;
            result.Add(offset, input.AsSpan(layout.StringStart + offset, size).ToArray());
            offset += size;
        }
        return result;
    }

    private static void ValidateBlockMap(Layout layout, IReadOnlyDictionary<int, int> map)
    {
        if (map.Any(item => item.Key < 0 || item.Key >= layout.Blocks || item.Value < 0) ||
            !map.Values.Order().SequenceEqual(Enumerable.Range(0, map.Count)))
            throw new InvalidDataException("Block map must be a one-to-one contiguous projection.");
    }
    private static byte[] Join(List<byte[]> rows) => rows.SelectMany(row => row).ToArray();
    private static string Group(ReadOnlySpan<byte> data, int offset) =>
        new(Encoding.ASCII.GetString(data.Slice(offset, 4)).Reverse().ToArray());
    private static int CheckedInt(ulong n) => n <= int.MaxValue ? (int)n : throw new InvalidDataException("Metadata offset/count too large.");
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static int I32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    private static void W32(Span<byte> data, int offset, int n) => BinaryPrimitives.WriteInt32LittleEndian(data[offset..], n);
    private static void W64(Span<byte> data, int offset, ulong n) => BinaryPrimitives.WriteUInt64LittleEndian(data[offset..], n);

    private sealed record Layout(int Dependencies, int Blocks, int References, int Names,
        int StringBytes, int TailBytes, int DependencyStart, int BlockStart,
        int ReferenceStart, int NameStart, int StringStart, int TailStart, int DataStart)
    {
        public static Layout Read(byte[] input)
        {
            if (input.Length < 80 || !input.AsSpan(0, 4).SequenceEqual("ucsh"u8) || U32(input, 4) != 27)
                throw new InvalidDataException("Expected bounded ucsh v27.");
            int Count(int at) => CheckedInt(U32(input, at));
            int Next(int at, int count, int width)
            {
                var end = checked(at + checked(count * width));
                if (end > input.Length) throw new InvalidDataException("Metadata table exceeds input.");
                return end;
            }
            var nDep = Count(28); var nBlock = Count(32); var nSec = Count(36);
            var n20 = Count(40); var n16 = Count(44); var n8 = Count(48);
            var nString = Count(52); var nTail = Count(56); var data = Count(60);
            var aBlock = Next(80, nDep, 24);
            var aSection = Next(aBlock, nBlock, 16);
            var a20 = Next(aSection, nSec, 32);
            var a16 = Next(a20, n20, 20);
            var a8 = Next(a16, n16, 16);
            var aString = Next(a8, n8, 8);
            var aTail = Next(aString, nString, 1);
            var end = Next(aTail, nTail, 1);
            if (end > data || data > input.Length) throw new InvalidDataException("Metadata overlaps data.");
            return new Layout(nDep, nBlock, n16, n8, nString, nTail, 80, aBlock, a16, a8, aString, aTail, data);
        }
        public (int Start, int Size) ReadBlock(byte[] input, int index)
        {
            var at = checked(BlockStart + index * 16);
            var size = CheckedInt(U32(input, at));
            var section = BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(at + 6));
            if (section is not (1 or 2)) throw new InvalidDataException("Unknown block section class.");
            var sectionBase = checked(DataStart + (section == 2 ? CheckedInt(U32(input, 64)) : 0));
            var start = checked(sectionBase + CheckedInt(U64(input, at + 8)));
            if (start > input.Length || size > input.Length - start) throw new InvalidDataException("Block data out of bounds.");
            return (start, size);
        }
    }
}
