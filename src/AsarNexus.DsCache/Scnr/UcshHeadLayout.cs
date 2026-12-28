using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AsarNexus.DsCache.Scnr;

internal static class UcshHeadLayout
{
    public const int PrefixBytes = 80;
    public const int StructureBytes = 24;
    public const int BlockBytes = 16;
    public const int SectionBytes = 32;

    public static int BlockSectionBase(HeadLayout layout, BlockRecord block)
    {
        return block.SectionClass switch
        {
            1 => layout.DataStart,
            2 => checked(layout.DataStart + ReadInt32(layout.Payload, 64)),
            _ => throw new InputRejection(
                "BLOCK_SECTION_CLASS",
                $"block[{block.Index}] has unsupported section class {block.SectionClass}")
        };
    }

    public static int BlockDataOffset(HeadLayout layout, BlockRecord block)
    {
        var sectionBase = BlockSectionBase(layout, block);
        var start = checked(sectionBase + (long)block.Start);
        if (start < sectionBase || start > layout.Payload.Length ||
            block.Size > layout.Payload.Length - start)
        {
            throw new InputRejection(
                "BLOCK_DATA_BOUNDS",
                $"block[{block.Index}] [{start}, {start + block.Size}) is outside payload");
        }

        return checked((int)start);
    }

    public static uint ReadBlockUInt32(HeadLayout layout, BlockRecord block, int offset)
    {
        if (offset < 0 || offset + 4 > block.Size)
        {
            throw new InputRejection(
                "BLOCK_WORD_BOUNDS",
                $"block[{block.Index}] +{offset} is outside size {block.Size}");
        }

        var absolute = checked(BlockDataOffset(layout, block) + offset);
        return ReadUInt32(layout.Payload, absolute);
    }

    public static HeadLayout Parse(byte[] payload, string path)
    {
        if (payload.Length < PrefixBytes)
        {
            throw new InputRejection("PAYLOAD_TRUNCATED", "payload is shorter than the 80-byte ucsh prefix");
        }

        if (!payload.AsSpan(0, 4).SequenceEqual("ucsh"u8))
        {
            throw new InputRejection("MAGIC_MISMATCH", "payload does not start with ucsh");
        }

        var version = ReadInt32(payload, 4);
        if (version != 27)
        {
            throw new InputRejection("SCHEMA_VERSION", $"ucsh version is {version}; this analyzer accepts only 27");
        }

        var counts = new HeadCounts
        {
            Structures = ReadUInt32(payload, 28),
            Blocks = ReadUInt32(payload, 32),
            Sections = ReadUInt32(payload, 36),
            Records20 = ReadUInt32(payload, 40),
            Records16 = ReadUInt32(payload, 44),
            Records8 = ReadUInt32(payload, 48),
            StringBytes = ReadUInt32(payload, 52),
            TailBytes = ReadUInt32(payload, 56)
        };

        var structureStart = PrefixBytes;
        var blockStart = CheckedEnd(structureStart, counts.Structures, StructureBytes, payload.Length, "structures");
        var sectionStart = CheckedEnd(blockStart, counts.Blocks, BlockBytes, payload.Length, "blocks");
        var record20Start = CheckedEnd(sectionStart, counts.Sections, SectionBytes, payload.Length, "sections");
        var record16Start = CheckedEnd(record20Start, counts.Records20, 20, payload.Length, "records20");
        var record8Start = CheckedEnd(record16Start, counts.Records16, 16, payload.Length, "records16");
        var stringStart = CheckedEnd(record8Start, counts.Records8, 8, payload.Length, "records8");
        var tailStart = CheckedEnd(stringStart, counts.StringBytes, 1, payload.Length, "string bytes");
        var tailBytes = counts.TailBytes;
        var tailEnd = CheckedEnd(tailStart, tailBytes, 1, payload.Length, "declared tail");
        var dataStart = ReadInt32(payload, 60);
        var dataBytes = ReadUInt32(payload, 64);
        if (dataStart < tailEnd || (long)dataStart + dataBytes > payload.Length)
        {
            throw new InputRejection("DATA_BOUNDS", $"declared data interval [{dataStart}, {(long)dataStart + dataBytes}) conflicts with tables ending at {tailEnd}");
        }

        var structures = new StructureRecord[counts.Structures];
        for (var i = 0; i < structures.Length; i++)
        {
            var at = structureStart + i * StructureBytes;
            var key = payload.AsSpan(at, 4);
            structures[i] = new StructureRecord
            {
                Index = i,
                KeyRawHex = Convert.ToHexString(key),
                Group = ReverseFourCc(key),
                StringOffset = ReadUInt32(payload, at + 4),
                StringValue = ReadCString(
                    payload,
                    stringStart,
                    counts.StringBytes,
                    ReadUInt32(payload, at + 4),
                    i),
                AssetIdLow = ReadUInt32(payload, at + 8),
                AssetIdHigh = ReadUInt32(payload, at + 12),
                TagIdCandidate = ReadUInt32(payload, at + 16),
                ParentIndex = ReadInt32(payload, at + 20),
                RawHex = Convert.ToHexString(payload.AsSpan(at, StructureBytes))
            };
        }

        var blocks = new BlockRecord[counts.Blocks];
        for (var i = 0; i < blocks.Length; i++)
        {
            var at = blockStart + i * BlockBytes;
            blocks[i] = new BlockRecord
            {
                Index = i,
                Size = ReadUInt32(payload, at),
                UnknownI16 = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(at + 4, 2)),
                SectionClass = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(at + 6, 2)),
                Start = ReadUInt64(payload, at + 8),
                RawHex = Convert.ToHexString(payload.AsSpan(at, BlockBytes))
            };
        }

        var sections = new SectionRecord[counts.Sections];
        for (var i = 0; i < sections.Length; i++)
        {
            var at = sectionStart + i * SectionBytes;
            sections[i] = new SectionRecord
            {
                Index = i,
                Identity16Hex = Convert.ToHexString(payload.AsSpan(at, 16)),
                UnknownWord16 = ReadUInt32(payload, at + 16),
                TargetBlock = ReadInt32(payload, at + 20),
                FieldBlock = ReadInt32(payload, at + 24),
                Offset = ReadUInt32(payload, at + 28),
                RawHex = Convert.ToHexString(payload.AsSpan(at, SectionBytes))
            };
        }

        return new HeadLayout
        {
            Payload = payload,
            Input = new InputReceipt
            {
                Path = path.StartsWith("x1:", StringComparison.OrdinalIgnoreCase) || path.StartsWith("ds:", StringComparison.OrdinalIgnoreCase)
                    ? path
                    : Path.GetFullPath(path),
                Bytes = payload.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(payload))
            },
            Version = version,
            Counts = counts,
            StructureStart = structureStart,
            BlockStart = blockStart,
            SectionStart = sectionStart,
            Record20Start = record20Start,
            Record16Start = record16Start,
            Record8Start = record8Start,
            StringStart = stringStart,
            TailStart = tailStart,
            UnclassifiedStart = tailEnd,
            DataStart = dataStart,
            StructuresTable = structures,
            BlocksTable = blocks,
            SectionsTable = sections
        };
    }

    private static int CheckedEnd(int start, uint count, int width, int payloadLength, string name)
    {
        long end;
        try
        {
            end = checked((long)start + checked((long)count * width));
        }
        catch (OverflowException)
        {
            throw new InputRejection("TABLE_OVERFLOW", $"{name} table overflows");
        }

        if (end < start || end > payloadLength)
        {
            throw new InputRejection("TABLE_BOUNDS", $"{name} table ends at {end}, payload has {payloadLength} bytes");
        }

        return checked((int)end);
    }

    private static string ReverseFourCc(ReadOnlySpan<byte> key)
    {
        Span<byte> reversed = stackalloc byte[4];
        key.CopyTo(reversed);
        reversed.Reverse();
        return System.Text.Encoding.ASCII.GetString(reversed);
    }

    private static string ReadCString(
        byte[] payload,
        int stringStart,
        uint stringBytes,
        uint offset,
        int structureIndex)
    {
        if (offset >= stringBytes)
        {
            throw new InputRejection(
                "STRUCTURE_STRING_OFFSET",
                $"structure[{structureIndex}] string candidate {offset} is outside [0, {stringBytes})");
        }

        var at = stringStart + checked((int)offset);
        var end = stringStart + checked((int)stringBytes);
        var terminator = Array.IndexOf(payload, (byte)0, at, end - at);
        if (terminator < 0)
        {
            throw new InputRejection(
                "STRUCTURE_STRING_TERMINATOR",
                $"structure[{structureIndex}] string candidate {offset} has no NUL terminator");
        }

        return System.Text.Encoding.UTF8.GetString(payload, at, terminator - at);
    }

    private static uint ReadUInt32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4));
    private static int ReadInt32(byte[] bytes, int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4));
    private static ulong ReadUInt64(byte[] bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at, 8));
}
