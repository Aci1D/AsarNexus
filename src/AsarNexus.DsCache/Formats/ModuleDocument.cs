using System.Buffers.Binary;

namespace AsarNexus.DsCache.Formats;

/// <summary>
/// Read access to a <c>mohd</c> module: header, 88-byte tag records, string table,
/// resource index, block descriptors and payloads. Payloads are read on demand so a
/// multi-gigabyte source module never has to be loaded whole.
/// </summary>
public sealed class ModuleDocument : IDisposable
{
    public const int TagRecordBytes = 88;
    public const int BlockDescriptorBytes = 20;

    private readonly FileStream _stream;

    private ModuleDocument(FileStream stream, string sourcePath, ModuleHeader header, byte[] headerBytes,
        byte[] records, byte[] strings, uint[] resources, byte[] blocks)
    {
        _stream = stream;
        SourcePath = sourcePath;
        HeaderBytes = headerBytes;
        Header = header;
        Records = records;
        Strings = strings;
        Resources = resources;
        Blocks = blocks;
    }

    public string SourcePath { get; }

    /// <summary>First 48 header bytes, shared by both revisions.</summary>
    public byte[] HeaderBytes { get; }

    public ModuleHeader Header { get; }

    public byte[] Records { get; }

    public byte[] Strings { get; }

    /// <summary>Global resource index; each tag row points at a slice of it.</summary>
    public uint[] Resources { get; }

    /// <summary>Raw block records in the source container width (20 for v23, 32 for v27).</summary>
    public byte[] Blocks { get; }

    public int CountTags => Header.CountTags;

    public static ModuleDocument Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var header = ModuleConverter.ReadHeader(stream);
            var headerBytes = new byte[48];
            stream.Position = 0;
            stream.ReadExactly(headerBytes, 0, headerBytes.Length);
            stream.Position = header.HeaderBytes;

            var recordsLen = checked((long)header.CountTags * TagRecordBytes);
            var resourcesLen = checked((long)header.CountResources * 4);
            var blocksLen = checked((long)header.CountBlocks * header.BlockBytes);
            if (header.TableBytes > stream.Length ||
                recordsLen > int.MaxValue || resourcesLen > int.MaxValue || blocksLen > int.MaxValue)
            {
                throw new InvalidDataException("module table exceeds stream or buffer bounds");
            }

            var records = new byte[(int)recordsLen];
            stream.ReadExactly(records, 0, records.Length);

            var strings = new byte[header.StringBytes];
            stream.ReadExactly(strings, 0, strings.Length);

            var resourceBytes = new byte[(int)resourcesLen];
            stream.ReadExactly(resourceBytes, 0, resourceBytes.Length);
            var resources = new uint[header.CountResources];
            for (var i = 0; i < resources.Length; i++)
            {
                resources[i] = BinaryPrimitives.ReadUInt32LittleEndian(resourceBytes.AsSpan(i * 4));
            }

            var blocks = new byte[(int)blocksLen];
            stream.ReadExactly(blocks, 0, blocks.Length);

            return new ModuleDocument(stream, path, header, headerBytes, records, strings, resources, blocks);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public ReadOnlySpan<byte> Row(int index) =>
        Records.AsSpan(index * TagRecordBytes, TagRecordBytes);

    public int Parent(int index) => BinaryPrimitives.ReadInt32LittleEndian(Row(index)[4..]);

    public (int Count, int Start) ResourceRange(int index)
    {
        var row = Row(index);
        return (BinaryPrimitives.ReadInt32LittleEndian(row[8..]), BinaryPrimitives.ReadInt32LittleEndian(row[12..]));
    }

    public (int Count, int Start) BlockRange(int index)
    {
        var row = Row(index);
        return (BinaryPrimitives.ReadInt32LittleEndian(row[16..]), BinaryPrimitives.ReadInt32LittleEndian(row[20..]));
    }

    public int[] ResourceLinks(int index)
    {
        var (count, start) = ResourceRange(index);
        if (count < 0 || start < 0 || (long)start + count > Resources.Length)
        {
            throw new InvalidDataException($"resource index out of bounds at tag {index}");
        }

        var links = new int[count];
        for (var i = 0; i < count; i++)
        {
            links[i] = checked((int)Resources[start + i]);
        }

        return links;
    }

    /// <summary>20-byte block descriptor, positioned correctly for either revision.</summary>
    public ReadOnlySpan<byte> BlockDescriptor(int blockIndex)
    {
        var offset = ModuleHeader.BlockDescriptorOffset(Header.Version);
        return Blocks.AsSpan(blockIndex * Header.BlockBytes + offset, BlockDescriptorBytes);
    }

    /// <summary>
    /// Decoded logical payload: each block is read through its descriptor and
    /// inflated when the descriptor says it is compressed. The returned array is
    /// exactly the tag's declared logical size.
    /// </summary>
    public byte[] ReadPayload(int index)
    {
        const uint maxPayloadBytes = 512u * 1024 * 1024;
        var row = Row(index);
        var rawOffset = BinaryPrimitives.ReadUInt64LittleEndian(row[24..]);
        var storedBytes = BinaryPrimitives.ReadUInt32LittleEndian(row[32..]);
        var logicalBytes = BinaryPrimitives.ReadUInt32LittleEndian(row[36..]);
        var (blockCount, blockStart) = BlockRange(index);
        if (logicalBytes == 0)
        {
            return Array.Empty<byte>();
        }

        if (_stream.Length < Header.TableBytes)
        {
            throw new InvalidDataException($"module stream truncated before table end at tag {index}");
        }

        var payloadAvail = (ulong)(_stream.Length - Header.TableBytes);
        if (logicalBytes > maxPayloadBytes || storedBytes > maxPayloadBytes || rawOffset > payloadAvail)
        {
            throw new InvalidDataException($"payload bounds invalid at tag {index}");
        }

        var tagStart = checked(Header.TableBytes + (long)rawOffset);

        // A tag with no block descriptors is stored as one piece: the record itself
        // carries the compression flag (byte 43, bit 0), which the reference decoder
        // only honours when the piece is actually smaller than its logical size.
        var pieces = new List<(uint StoredOffset, uint StoredLength, uint LogicalOffset, uint LogicalLength, bool Compressed)>();
        if (blockCount == 0)
        {
            var compressed = (row[43] & 1) != 0 && storedBytes < logicalBytes;
            pieces.Add((0, storedBytes, 0, logicalBytes, compressed));
        }
        else
        {
            if (blockCount < 0 || blockStart < 0 || (long)blockStart + blockCount > Header.CountBlocks)
            {
                throw new InvalidDataException($"block range out of bounds at tag {index}");
            }

            for (var b = blockStart; b < blockStart + blockCount; b++)
            {
                var descriptor = BlockDescriptor(b);
                pieces.Add((
                    BinaryPrimitives.ReadUInt32LittleEndian(descriptor),
                    BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(descriptor[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(descriptor[12..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(descriptor[16..]) switch
                    {
                        0 => false,
                        1 => true,
                        var other => throw new InvalidDataException($"unsupported compression flag {other}"),
                    }));
            }
        }

        var logical = new byte[logicalBytes];
        var filled = 0;
        foreach (var piece in pieces)
        {
            if (piece.LogicalOffset != (uint)filled ||
                (ulong)piece.LogicalOffset + piece.LogicalLength > logicalBytes ||
                piece.StoredLength > maxPayloadBytes ||
                piece.StoredOffset > payloadAvail - rawOffset ||
                piece.StoredLength > (payloadAvail - rawOffset) - piece.StoredOffset)
            {
                throw new InvalidDataException($"invalid piece bounds at tag {index}");
            }

            var stored = new byte[piece.StoredLength];
            _stream.Position = checked(tagStart + piece.StoredOffset);
            _stream.ReadExactly(stored, 0, stored.Length);

            var target = logical.AsSpan((int)piece.LogicalOffset, (int)piece.LogicalLength);
            if (piece.Compressed)
            {
                using var input = new MemoryStream(stored);
                using var zlib = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
                zlib.ReadExactly(target);
                if (zlib.ReadByte() != -1)
                {
                    throw new InvalidDataException($"compressed block expanded beyond declared size at tag {index}");
                }
            }
            else
            {
                if (piece.StoredLength < piece.LogicalLength)
                {
                    throw new InvalidDataException($"uncompressed block shorter than logical size at tag {index}");
                }

                stored.AsSpan(0, (int)piece.LogicalLength).CopyTo(target);
            }

            filled += (int)piece.LogicalLength;
        }

        if ((uint)filled != logicalBytes)
        {
            throw new InvalidDataException($"partial block coverage at tag {index}");
        }

        return logical;
    }

    /// <summary>Raw stored payload bytes without decoding.</summary>
    public byte[] ReadStored(int index, out ulong offset, out uint stored)
    {
        const uint maxPayloadBytes = 512u * 1024 * 1024;
        var row = Row(index);
        offset = BinaryPrimitives.ReadUInt64LittleEndian(row[24..]);
        stored = BinaryPrimitives.ReadUInt32LittleEndian(row[32..]);
        if (_stream.Length < Header.TableBytes)
        {
            throw new InvalidDataException($"module stream truncated before table end at tag {index}");
        }

        var payloadAvail = (ulong)(_stream.Length - Header.TableBytes);
        if (offset > payloadAvail || stored > payloadAvail - offset || stored > maxPayloadBytes)
        {
            throw new InvalidDataException($"stored payload out of bounds at tag {index}");
        }

        var buffer = new byte[stored];
        _stream.Position = checked(Header.TableBytes + (long)offset);
        _stream.ReadExactly(buffer, 0, buffer.Length);
        return buffer;
    }

    /// <summary>Tag identity: group reversed four-CC, tag id, asset id.</summary>
    public (string Group, uint TagId, ulong AssetId) Identity(int index)
    {
        var row = Row(index);
        var group = new string([(char)row[67], (char)row[66], (char)row[65], (char)row[64]]);
        return (group, BinaryPrimitives.ReadUInt32LittleEndian(row[44..]), BinaryPrimitives.ReadUInt64LittleEndian(row[48..]));
    }

    public void Dispose() => _stream.Dispose();
}
