using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace AsarNexus.Contracts.Wire;

/// <summary>
/// Bond Compact Binary v2 wire field types. Values are the on-wire discriminants;
/// nothing here describes a native object layout.
/// </summary>
public static class BondType
{
    public const byte Bool = 2;
    public const byte UInt8 = 3;
    public const byte UInt16 = 4;
    public const byte UInt32 = 5;
    public const byte UInt64 = 6;
    public const byte Double = 8;
    public const byte String = 9;
    public const byte Struct = 10;
    public const byte List = 11;
    public const byte Set = 12;
    public const byte Map = 13;
    public const byte Int8 = 14;
    public const byte Int16 = 15;
    public const byte Int32 = 16;
    public const byte Int64 = 17;
    public const byte WString = 18;

    public static bool IsKnown(byte type) => type is >= Bool and <= WString && type is not (0 or 1 or 7);
}

/// <summary>Raised for every Bond Compact Binary v2 wire contract violation.</summary>
public sealed class WireException : Exception
{
    public WireException(string message) : base(message)
    {
    }
}

/// <summary>One encoded field: id, wire type and a value token.</summary>
public sealed record WireField(int Id, byte Type, object? Value);

/// <summary>A struct value as its inheritance layers.</summary>
public sealed class WireStructValue
{
    private readonly byte[]? originalFrame;

    public WireStructValue(IEnumerable<IEnumerable<WireField>> layers)
        : this(layers, null, false)
    {
    }

    internal WireStructValue(
        IEnumerable<IEnumerable<WireField>> layers,
        byte[]? originalFrame,
        bool preserveOriginalFrame)
    {
        Layers = layers.Select(static layer => layer.ToList()).ToList();
        this.originalFrame = originalFrame;
        PreserveOriginalFrame = preserveOriginalFrame;
    }

    public List<List<WireField>> Layers { get; }

    /// <summary>
    /// Original bonded slice captured during decoding so nested native frames
    /// can pass through byte-for-byte after structural validation.
    /// </summary>
    public ReadOnlyMemory<byte>? OriginalFrame => originalFrame is null ? null : originalFrame;

    internal bool PreserveOriginalFrame { get; }

    internal byte[]? CopyOriginalFrame() => originalFrame?.ToArray();
}

/// <summary>A list or set value.</summary>
public sealed class WireList
{
    public WireList(byte elementType, IEnumerable<object?> values)
    {
        ElementType = elementType;
        Values = values.ToList();
    }

    public byte ElementType { get; }

    public List<object?> Values { get; }
}

/// <summary>A map value.</summary>
public sealed class WireMap
{
    public WireMap(byte keyType, byte valueType, IEnumerable<(object? Key, object? Value)> entries)
    {
        KeyType = keyType;
        ValueType = valueType;
        Entries = entries.ToList();
    }

    public byte KeyType { get; }

    public byte ValueType { get; }

    public List<(object? Key, object? Value)> Entries { get; }
}

/// <summary>
/// Bounded Compact Binary v2 primitives matching Halo 5 Corinth / Forge wire bytes exactly.
/// </summary>
public static class BondCompact
{
    public const int MaxBody = 0xFC00;
    public const int MaxItems = 512;
    public const int MaxDepth = 24;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16LittleEndian = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);

    public static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new WireException(message);
        }
    }

    public static WireField Field(int id, byte type, object? value)
    {
        Require(id is >= 0 and <= 65535, "integer out of range");
        return new WireField(id, type, value);
    }

    /// <summary>Bond <c>maybe&lt;T&gt;</c>: an empty list is null, otherwise one value.</summary>
    public static WireList Optional(byte type, object? value) =>
        new(type, value is null ? Array.Empty<object?>() : [value]);

    public static byte[] EncodeStruct(IReadOnlyList<List<WireField>> layers, int depth = 0)
    {
        Require(depth <= MaxDepth && layers.Count > 0 && layers.Count <= MaxDepth, "invalid struct layers");
        var output = new List<byte>();
        for (var layerIndex = 0; layerIndex < layers.Count; layerIndex++)
        {
            var layer = layers[layerIndex];
            Require(layer.Count <= MaxItems, "invalid fields");
            var previous = -1;
            foreach (var field in layer)
            {
                Require(field.Id is >= 0 and <= 65535, "integer out of range");
                Require(field.Id > previous, "duplicate or unordered field");
                previous = field.Id;
                WriteFieldHeader(output, field.Id, field.Type);
                output.AddRange(EncodeValue(field.Type, field.Value, depth + 1));
            }

            output.Add(layerIndex == layers.Count - 1 ? (byte)0 : (byte)1);
        }

        return Frame(output);
    }

    public static List<List<WireField>> DecodeStruct(byte[] data)
    {
        Require(data is not null, "invalid body");
        var reader = new Reader(data!);
        var value = reader.ReadStruct(data!.Length, 0);
        Require(reader.Position == data.Length, "trailing body");
        return value.Layers;
    }

    public static WireStructValue DecodeStructValue(byte[] data)
    {
        Require(data is not null, "invalid body");
        var reader = new Reader(data!);
        var value = reader.ReadStruct(data!.Length, 0);
        Require(reader.Position == data.Length, "trailing body");
        return value;
    }

    internal static byte[] OriginalOrEncoded(WireStructValue value) =>
        value.CopyOriginalFrame() ?? EncodeStruct(value.Layers);

    internal static WireStructValue BondedFrame(byte[] frame)
    {
        var layers = DecodeStruct(frame);
        return new WireStructValue(layers, frame.ToArray(), preserveOriginalFrame: true);
    }

    public static byte[] Frame(IReadOnlyList<byte> body)
    {
        Require(body.Count <= MaxBody, "body too large");
        var prefix = VarUInt((ulong)body.Count, 32);
        Require(prefix.Length + body.Count <= MaxBody, "frame too large");
        var framed = new byte[prefix.Length + body.Count];
        prefix.CopyTo(framed, 0);
        for (var i = 0; i < body.Count; i++)
        {
            framed[prefix.Length + i] = body[i];
        }

        return framed;
    }

    public static byte[] VarUInt(ulong value, int bits)
    {
        Require(bits is 16 or 32 or 64, "unsupported varuint width");
        if (bits != 64)
        {
            Require(value < 1UL << bits, "unsigned overflow");
        }

        var output = new List<byte>();
        do
        {
            var b = (byte)(value & 127);
            value >>= 7;
            output.Add(value != 0 ? (byte)(b | 128) : b);
        }
        while (value != 0);
        return output.ToArray();
    }

    public static ulong ParseU64(string value)
    {
        Require(WireText.IsDecimalU64(value), "canonical u64 string required");
        return ulong.Parse(value, CultureInfo.InvariantCulture);
    }

    public static string ToU64String(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    private static void WriteFieldHeader(List<byte> output, int id, byte type)
    {
        Require(BondType.IsKnown(type), "unsupported Bond type");
        if (id < 6)
        {
            output.Add((byte)((id << 5) | type));
        }
        else if (id < 256)
        {
            output.Add((byte)(0xC0 | type));
            output.Add((byte)id);
        }
        else
        {
            output.Add((byte)(0xE0 | type));
            output.Add((byte)(id & 0xFF));
            output.Add((byte)(id >> 8));
        }
    }

    private static T Cast<T>(object? value, string message)
    {
        if (value is T typed)
        {
            return typed;
        }

        throw new WireException(message);
    }

    private static byte[] EncodeValue(byte type, object? value, int depth)
    {
        Require(depth <= MaxDepth, "nesting limit");
        Require(BondType.IsKnown(type), "unsupported Bond type");
        switch (type)
        {
            case BondType.Bool:
                return [(byte)(Cast<bool>(value, "bool required") ? 1 : 0)];
            case BondType.UInt8:
                return [Cast<byte>(value, "uint8 required")];
            case BondType.UInt16:
                return VarUInt(Cast<ushort>(value, "uint16 required"), 16);
            case BondType.UInt32:
                return VarUInt(Cast<uint>(value, "uint32 required"), 32);
            case BondType.UInt64:
                return VarUInt(Cast<ulong>(value, "uint64 required"), 64);
            case BondType.Int8:
                return [unchecked((byte)Cast<sbyte>(value, "int8 required"))];
            case BondType.Int16:
                return VarUInt(ZigZag(Cast<short>(value, "int16 required")), 16);
            case BondType.Int32:
                return VarUInt(ZigZag(Cast<int>(value, "int32 required")), 32);
            case BondType.Int64:
                return VarUInt(ZigZag(Cast<long>(value, "int64 required")), 64);
            case BondType.Double:
            {
                var number = Cast<double>(value, "double required");
                Require(double.IsFinite(number), "finite double required");
                var doubleBytes = new byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(doubleBytes, number);
                return doubleBytes;
            }
            case BondType.WString:
            {
                var wide = Cast<string>(value, "wstring required");
                Require(wide.Length <= MaxBody / 2, "wstring required");
                var wideBody = Utf16LittleEndian.GetBytes(wide);
                return VarUInt((ulong)wide.Length, 32).Concat(wideBody).ToArray();
            }
            case BondType.String:
            {
                Require(value is byte[] or string, "string bytes required");
                var body = value is byte[] raw ? raw : WireText.Encode((string)value!);
                Require(body.Length <= MaxBody, "string too large");
                return VarUInt((ulong)body.Length, 32).Concat(body).ToArray();
            }
            case BondType.Struct:
            {
                var structure = Cast<WireStructValue>(value, "struct value required");
                var validated = EncodeStruct(structure.Layers, depth + 1);
                return structure.PreserveOriginalFrame ? OriginalOrEncoded(structure) : validated;
            }
            case BondType.List:
            case BondType.Set:
            {
                var list = Cast<WireList>(value, "invalid list");
                Require(list.Values.Count <= MaxItems, "invalid list");
                Require(BondType.IsKnown(list.ElementType), "unsupported Bond type");
                var count = list.Values.Count;
                var chunks = new List<byte>();
                if (count < 7)
                {
                    chunks.Add((byte)(((count + 1) << 5) | list.ElementType));
                }
                else
                {
                    chunks.Add(list.ElementType);
                    chunks.AddRange(VarUInt((ulong)count, 32));
                }

                foreach (var item in list.Values)
                {
                    chunks.AddRange(EncodeValue(list.ElementType, item, depth + 1));
                }

                return chunks.ToArray();
            }
            case BondType.Map:
            {
                var map = Cast<WireMap>(value, "invalid map");
                Require(map.Entries.Count <= MaxItems, "invalid map");
                Require(BondType.IsKnown(map.KeyType), "unsupported Bond type");
                Require(BondType.IsKnown(map.ValueType), "unsupported Bond type");
                var mapBytes = new List<byte> { map.KeyType, map.ValueType };
                mapBytes.AddRange(VarUInt((ulong)map.Entries.Count, 32));
                foreach (var (key, entryValue) in map.Entries)
                {
                    mapBytes.AddRange(EncodeValue(map.KeyType, key, depth + 1));
                    mapBytes.AddRange(EncodeValue(map.ValueType, entryValue, depth + 1));
                }

                return mapBytes.ToArray();
            }
            default:
                throw new WireException("unsupported Bond type");
        }
    }

    private static ulong ZigZag(short value) => value < 0 ? (ulong)(-(long)value * 2 - 1) : (ulong)((long)value * 2);

    private static ulong ZigZag(int value) => value < 0 ? (ulong)(-(long)value * 2 - 1) : (ulong)((long)value * 2);

    private static ulong ZigZag(long value) => value < 0 ? (ulong)(-(value + 1)) * 2 + 1 : (ulong)value * 2;

    private static short UnZigZag16(ulong value) => value % 2 == 1 ? (short)(-((long)(value + 1) / 2)) : (short)((long)value / 2);

    private static int UnZigZag32(ulong value) => value % 2 == 1 ? (int)(-((long)(value + 1) / 2)) : (int)((long)value / 2);

    private static long UnZigZag64(ulong value) => value % 2 == 1 ? -(long)((value >> 1) + 1) : (long)(value >> 1);

    internal static string DecodeUtf8(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new WireException("invalid UTF-8");
        }
    }

    private sealed class Reader
    {
        private readonly byte[] data;

        public Reader(byte[] data)
        {
            Require(data.Length > 0 && data.Length <= MaxBody, "invalid body");
            this.data = data;
        }

        public int Position { get; private set; }

        public byte[] Take(int count, int end)
        {
            Require(count >= 0 && count <= end - Position, "truncated value");
            var slice = new byte[count];
            Array.Copy(data, Position, slice, 0, count);
            Position += count;
            return slice;
        }

        public ulong UInt(int end, int bits = 32)
        {
            ulong value = 0;
            var maxBytes = (bits + 6) / 7;
            for (var i = 0; i < maxBytes; i++)
            {
                var b = Take(1, end)[0];
                if (i == 9)
                {
                    Require((b & 127) <= 1, "noncanonical or overflowing varuint");
                }

                value |= (ulong)(b & 127) << (i * 7);
                if ((b & 128) == 0)
                {
                    Require((i == 0 || b != 0) && (bits == 64 || value < 1UL << bits), "noncanonical or overflowing varuint");
                    return value;
                }
            }

            throw new WireException("unterminated varuint");
        }

        public int Count(ulong value)
        {
            Require(value <= MaxItems, "collection limit");
            return (int)value;
        }

        public object? Value(byte type, int end, int depth)
        {
            Require(depth <= MaxDepth, "nesting limit");
            Require(BondType.IsKnown(type), "unsupported Bond type");
            switch (type)
            {
                case BondType.Bool:
                {
                    var n = Take(1, end)[0];
                    Require(n <= 1, "invalid bool");
                    return n == 1;
                }
                case BondType.UInt8:
                    return Take(1, end)[0];
                case BondType.UInt16:
                {
                    var n = UInt(end);
                    Require(n <= ushort.MaxValue, "uint16 overflow");
                    return (ushort)n;
                }
                case BondType.UInt32:
                    return (uint)UInt(end);
                case BondType.UInt64:
                    return UInt(end, 64);
                case BondType.Int8:
                    return unchecked((sbyte)Take(1, end)[0]);
                case BondType.Int16:
                    return UnZigZag16(UInt(end, 16));
                case BondType.Int32:
                    return UnZigZag32(UInt(end));
                case BondType.Int64:
                    return UnZigZag64(UInt(end, 64));
                case BondType.Double:
                {
                    var n = BinaryPrimitives.ReadDoubleLittleEndian(Take(8, end));
                    Require(double.IsFinite(n), "nonfinite double");
                    return n;
                }
                case BondType.WString:
                {
                    var length = UInt(end);
                    Require(length <= (ulong)((end - Position) / 2), "wstring overflow");
                    return Utf16LittleEndian.GetString(Take((int)length * 2, end));
                }
                case BondType.String:
                {
                    var length = UInt(end);
                    Require(length <= (ulong)(end - Position), "string overflow");
                    return Take((int)length, end);
                }
                case BondType.Struct:
                    return ReadStruct(end, depth + 1);
                case BondType.List:
                case BondType.Set:
                {
                    var head = Take(1, end)[0];
                    var elementType = (byte)(head & 31);
                    var packed = head >> 5;
                    Require(BondType.IsKnown(elementType), "unsupported Bond type");
                    var count = Count(packed != 0 ? (ulong)(packed - 1) : UInt(end));
                    var values = new List<object?>(count);
                    for (var i = 0; i < count; i++)
                    {
                        values.Add(Value(elementType, end, depth + 1));
                    }

                    return new WireList(elementType, values);
                }
                case BondType.Map:
                {
                    var keyType = Take(1, end)[0];
                    var valueType = Take(1, end)[0];
                    Require(BondType.IsKnown(keyType), "unsupported Bond type");
                    Require(BondType.IsKnown(valueType), "unsupported Bond type");
                    var count = Count(UInt(end));
                    var entries = new List<(object?, object?)>(count);
                    for (var i = 0; i < count; i++)
                    {
                        entries.Add((Value(keyType, end, depth + 1), Value(valueType, end, depth + 1)));
                    }

                    return new WireMap(keyType, valueType, entries);
                }
                default:
                    throw new WireException("unsupported Bond type");
            }
        }

        public WireStructValue ReadStruct(int parentEnd, int depth)
        {
            var start = Position;
            Require(depth <= MaxDepth, "nesting limit");
            var length = UInt(parentEnd);
            Require(length > 0 && length <= (ulong)(parentEnd - Position), "invalid struct length");
            var end = Position + (int)length;
            var layers = new List<List<WireField>> { new() };
            var previous = -1;
            while (Position < end)
            {
                var head = Take(1, end)[0];
                if (head == 0)
                {
                    Require(Position == end, "data after stop");
                    return new WireStructValue(layers, data[start..Position], preserveOriginalFrame: false);
                }

                if (head == 1)
                {
                    Require(layers.Count < MaxDepth, "base layer limit");
                    layers.Add(new List<WireField>());
                    previous = -1;
                    continue;
                }

                var id = head >> 5;
                var type = (byte)(head & 31);
                if (id == 6)
                {
                    id = Take(1, end)[0];
                }
                else if (id == 7)
                {
                    id = BinaryPrimitives.ReadUInt16LittleEndian(Take(2, end));
                }

                Require(id > previous && layers[^1].Count < MaxItems, "duplicate or unordered field");
                previous = id;
                layers[^1].Add(Field(id, type, Value(type, end, depth + 1)));
            }

            throw new WireException("missing struct stop");
        }
    }
}

/// <summary>Strict text helpers shared by the wire codecs.</summary>
public static class WireText
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Returns true when <paramref name="value"/> is the canonical non-zero decimal form of a u64.</summary>
    public static bool IsCanonicalU64(string? value) =>
        value is { Length: >= 1 and <= 20 } &&
        value[0] is >= '1' and <= '9' &&
        value.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 &&
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    public static bool IsDecimalU64(string? value) =>
        value is { Length: > 0 and <= 20 } &&
        value.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0 &&
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>UTF-8 encodes and re-decodes so lone surrogates cannot slip onto the wire.</summary>
    public static byte[] Encode(string value)
    {
        byte[] bytes;
        try
        {
            bytes = Strict.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            throw new WireException("UTF-8 string required");
        }

        if (Strict.GetString(bytes) != value)
        {
            throw new WireException("UTF-8 string required");
        }

        return bytes;
    }

    public static string Decode(byte[]? bytes) => BondCompact.DecodeUtf8(bytes ?? Array.Empty<byte>());
}
