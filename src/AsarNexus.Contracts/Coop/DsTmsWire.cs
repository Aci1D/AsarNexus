using System.Buffers.Binary;

namespace AsarNexus.Contracts.Coop;

/// <summary>Native <c>dsprobe::tms::DtmsRequestHeader</c> (<c>DTMS</c>, v1, 48 bytes).</summary>
public sealed record DtmsRequestHeader(
    ushort Op,
    uint Flags,
    uint ChunkOffset,
    uint PathBytes,
    uint QueryBytes,
    uint TokenBytes,
    uint PayloadBytes,
    ulong Xuid)
{
    public const uint Magic = 0x534D5444u; // DTMS
    public const ushort Version = 1;
    public const int Size = 48;
    public const ushort OpPutChunk = 1;
    public const ushort OpGetFile = 2;
    public const ushort OpAbortTx = 3;
    public const uint MaxChunkBytes = 4u * 1024u * 1024u;
    public const uint MaxSaveBytes = 16u * 1024u * 1024u;
    public const uint MaxPathBytes = 1024u;
    public const uint MaxQueryBytes = 16384u;
    public const uint MaxTokenBytes = 256u;

    public byte[] Encode()
    {
        ValidateBounds();
        var bytes = new byte[Size];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), Op);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), ChunkOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), PathBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), QueryBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), TokenBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), PayloadBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), Xuid);
        // Offset 40..48: reserved = 0
        return bytes;
    }

    public static DtmsRequestHeader Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2)) != Version ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(40, 8)) != 0)
        {
            throw new InvalidDataException("DTMS_REQUEST_HEADER_INVALID");
        }

        var header = new DtmsRequestHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)));
        header.ValidateBounds();
        return header;
    }

    private void ValidateBounds()
    {
        if (Op is not (OpPutChunk or OpGetFile or OpAbortTx))
        {
            throw new InvalidDataException("DTMS_REQUEST_OP_INVALID");
        }

        if (PathBytes > MaxPathBytes ||
            QueryBytes > MaxQueryBytes ||
            TokenBytes > MaxTokenBytes ||
            PayloadBytes > MaxChunkBytes ||
            ChunkOffset > MaxSaveBytes)
        {
            throw new InvalidDataException("DTMS_REQUEST_BOUNDS_EXCEEDED");
        }
    }
}

/// <summary>Native <c>dsprobe::tms::DtmsResponseHeader</c> (<c>DTMR</c>, v1, 32 bytes).</summary>
public sealed record DtmsResponseHeader(
    ushort HttpStatus,
    uint Finalized,
    uint BodyBytes,
    ulong SaveRevision)
{
    public const uint Magic = 0x524D5444u; // DTMR
    public const ushort Version = 1;
    public const int Size = 32;

    public byte[] Encode()
    {
        if (BodyBytes > DtmsRequestHeader.MaxSaveBytes)
        {
            throw new InvalidDataException("DTMR_BODY_TOO_LARGE");
        }

        var bytes = new byte[Size];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), HttpStatus);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), Finalized);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), BodyBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), SaveRevision);
        // Offset 24..32: reserved = 0
        return bytes;
    }

    public static DtmsResponseHeader Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2)) != Version ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8)) != 0)
        {
            throw new InvalidDataException("DTMR_RESPONSE_HEADER_INVALID");
        }

        var bodyBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        if (bodyBytes > DtmsRequestHeader.MaxSaveBytes)
        {
            throw new InvalidDataException("DTMR_BODY_TOO_LARGE");
        }

        return new DtmsResponseHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
            bodyBytes,
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8)));
    }
}
