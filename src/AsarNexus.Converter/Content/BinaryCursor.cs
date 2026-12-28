using System.Buffers.Binary;
using System.Text;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Content;

internal readonly struct BinaryCursor(byte[] bytes)
{
    public ReadOnlySpan<byte> Slice(long offset, long length)
    {
        if (offset < 0 || length < 0 || offset > bytes.LongLength - length)
            throw new CoreFailure("CONTENT_RANGE_INVALID", "Binary record extends past the file bounds.");
        return bytes.AsSpan(checked((int)offset), checked((int)length));
    }

    public int I32(long offset) => BinaryPrimitives.ReadInt32LittleEndian(Slice(offset, 4));
    public uint U32(long offset) => BinaryPrimitives.ReadUInt32LittleEndian(Slice(offset, 4));
    public ulong U64(long offset) => BinaryPrimitives.ReadUInt64LittleEndian(Slice(offset, 8));

    public string String(long offset, long length)
    {
        var span = Slice(offset, length);
        var end = span.IndexOf((byte)0);
        if (end < 0 || end > 32768)
            throw new CoreFailure("CONTENT_STRING_INVALID", "Name unterminated or longer than the limit.");
        try { return new UTF8Encoding(false, true).GetString(span[..end]); }
        catch (DecoderFallbackException e) { throw new CoreFailure("CONTENT_STRING_INVALID", "Name is not valid UTF-8.", e); }
    }

    public string Group(long offset)
    {
        var raw = Slice(offset, 4);
        return new string([(char)raw[3], (char)raw[2], (char)raw[1], (char)raw[0]]);
    }
}
