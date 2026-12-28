using System.Buffers.Binary;
using System.Globalization;

namespace AsarNexus.Contracts.Coop;

public readonly record struct DsStateEventHeader(uint Pid, int BodyBytes, ulong Creation, ulong Gsg, Guid GameId);

public sealed record DsStateEventFrame(DsStateEventHeader Header, byte[] Body)
{
    public const uint Magic = 0x31555344;
    public const ushort Version = 1;
    public const int HeaderBytes = 48;
    public const int MaximumBodyBytes = 4096;

    public static string PipeName(int pid, ulong creation) =>
        string.Create(CultureInfo.InvariantCulture, $"asarnexus-ds-state-{pid}-{creation}");

    public bool TryEncode(Span<byte> destination, out int written)
    {
        written = 0;
        if (!IsValid(Header) || Body is null || Body.Length != Header.BodyBytes || destination.Length < HeaderBytes + Body.Length)
            return false;

        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], HeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], Header.Pid);
        BinaryPrimitives.WriteInt32LittleEndian(destination[12..], Header.BodyBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..], Header.Creation);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..], Header.Gsg);
        Header.GameId.TryWriteBytes(destination[32..HeaderBytes]);
        Body.AsSpan().CopyTo(destination[HeaderBytes..]);
        written = HeaderBytes + Body.Length;
        return true;
    }

    public static bool TryDecodeHeader(ReadOnlySpan<byte> source, out DsStateEventHeader header)
    {
        header = default;
        if (source.Length != HeaderBytes ||
            BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..]) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(source[6..]) != HeaderBytes)
            return false;
        var candidate = new DsStateEventHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
            BinaryPrimitives.ReadInt32LittleEndian(source[12..]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[24..]),
            new Guid(source[32..HeaderBytes]));
        if (!IsValid(candidate))
            return false;
        header = candidate;
        return true;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DsStateEventFrame? frame)
    {
        frame = null;
        if (source.Length < HeaderBytes || !TryDecodeHeader(source[..HeaderBytes], out var header) ||
            source.Length != HeaderBytes + header.BodyBytes)
            return false;
        frame = new DsStateEventFrame(header, source[HeaderBytes..].ToArray());
        return true;
    }

    private static bool IsValid(DsStateEventHeader header) =>
        header.Pid != 0 && header.Creation != 0 && header.Gsg != 0 && header.GameId != Guid.Empty &&
        header.BodyBytes is >= 1 and <= MaximumBodyBytes;
}
