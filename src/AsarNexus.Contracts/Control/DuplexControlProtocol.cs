using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace AsarNexus.Contracts.Control;

public enum ControlFrameKind : byte
{
    Request = 1,
    Reply = 2,
    Push = 3,
    Cancel = 4,
}

public readonly record struct DuplexFrameHeader(ControlFrameKind Kind, int PayloadLength)
{
    public const ushort Magic = 0x584e;
    public const int Size = 8;

    public static DuplexFrameHeader Parse(ReadOnlySpan<byte> header)
    {
        if (header.Length != Size || BinaryPrimitives.ReadUInt16LittleEndian(header) != Magic ||
            header[2] != DuplexControlProtocol.Version)
            throw new InvalidDataException("Invalid duplex control frame header.");

        var result = new DuplexFrameHeader(
            (ControlFrameKind)header[3], BinaryPrimitives.ReadInt32LittleEndian(header[4..]));
        result.Validate();
        return result;
    }

    public void Write(Span<byte> header)
    {
        Validate();
        BinaryPrimitives.WriteUInt16LittleEndian(header, Magic);
        header[2] = DuplexControlProtocol.Version;
        header[3] = (byte)Kind;
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], PayloadLength);
    }

    private void Validate()
    {
        if (Kind is < ControlFrameKind.Request or > ControlFrameKind.Cancel ||
            PayloadLength is < 1 or > DuplexControlProtocol.MaxPayloadBytes)
            throw new InvalidDataException("Invalid duplex control frame kind or payload length.");
    }
}

public static class DuplexControlProtocol
{
    public const byte Version = 1;
    public const int MaxPayloadBytes = 512 * 1024;

    public static byte[] Encode<T>(ControlFrameKind kind, T message, JsonTypeInfo<T> type)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, type);
        if (json.Length > MaxPayloadBytes)
            throw new InvalidDataException("Duplex control payload exceeds the limit.");
        var frame = new byte[DuplexFrameHeader.Size + json.Length];
        new DuplexFrameHeader(kind, json.Length).Write(frame);
        json.CopyTo(frame.AsSpan(DuplexFrameHeader.Size));
        return frame;
    }

    public static T Decode<T>(ReadOnlySpan<byte> payload, JsonTypeInfo<T> type)
    {
        try
        {
            return JsonSerializer.Deserialize(payload, type)
                ?? throw new InvalidDataException("Null duplex control payload.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid duplex control JSON payload.", ex); }
    }
}
