using System.Buffers.Binary;
using System.Collections;
using System.Globalization;

namespace AsarNexus.Contracts.Wire;

/// <summary>Raised when a canonical decimal XUID is invalid.</summary>
public sealed class XuidException : Exception
{
    public XuidException() : base("invalid-xuid")
    {
        Code = "invalid-xuid";
    }

    public string Code { get; }
}

/// <summary>Canonical decimal XUID identity helpers.</summary>
public static class Xuid
{
    public static string CanonicalXuid(string? value)
    {
        if (!WireText.IsCanonicalU64(value))
        {
            throw new XuidException();
        }

        return value!;
    }

    public static string PrincipalXuid(string? xuid, string? userId = null)
    {
        var principal = CanonicalXuid(xuid);
        if (userId is not null && CanonicalXuid(userId) != principal)
        {
            throw new XuidException();
        }

        return principal;
    }
}

/// <summary>GUIDs travel as four numeric struct fields; text form stays canonical lowercase.</summary>
public static class GuidWire
{
    public const string Zero = "00000000-0000-0000-0000-000000000000";

    public static bool IsGuid(string? value)
    {
        if (value is not { Length: 36 } ||
            value[8] != '-' || value[13] != '-' || value[18] != '-' || value[23] != '-')
        {
            return false;
        }

        for (var i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23)
            {
                continue;
            }

            if (!char.IsAsciiHexDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static WireStructValue Fields(string value)
    {
        BondCompact.Require(IsGuid(value), "GUID required");
        var parts = value.Split('-');
        var tail = Convert.FromHexString(parts[3] + parts[4]);
        var tailValue = BinaryPrimitives.ReadUInt64LittleEndian(tail);
        var fields = new List<WireField>();
        var numbers = new object[]
        {
            uint.Parse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            ushort.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            ushort.Parse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            tailValue,
        };
        ReadOnlySpan<byte> types = [BondType.UInt32, BondType.UInt16, BondType.UInt16, BondType.UInt64];
        for (var i = 0; i < numbers.Length; i++)
        {
            if (Convert.ToUInt64(numbers[i], CultureInfo.InvariantCulture) != 0)
            {
                fields.Add(new WireField(i, types[i], numbers[i]));
            }
        }

        return new WireStructValue([fields]);
    }

    public static string Read(WireStructValue value)
    {
        BondCompact.Require(value.Layers.Count == 1, "wrong structure inheritance");
        var fields = Index(value.Layers[0], [0, 1, 2, 3], "unknown wire field");
        var first = Get(fields, 0, BondType.UInt32, 0u);
        var second = Get(fields, 1, BondType.UInt16, (ushort)0);
        var third = Get(fields, 2, BondType.UInt16, (ushort)0);
        var tail = Get(fields, 3, BondType.UInt64, 0ul);
        Span<byte> tailBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(tailBytes, tail);
        var tailHex = Convert.ToHexStringLower(tailBytes);
        return $"{first:x8}-{second:x4}-{third:x4}-{tailHex[..4]}-{tailHex[4..]}";
    }

    public static Dictionary<int, WireField> Index(IReadOnlyList<WireField> fields, int[] ids, string message)
    {
        BondCompact.Require(fields.All(static field => field is not null) && fields.All(f => ids.Contains(f.Id)), message);
        var map = new Dictionary<int, WireField>();
        foreach (var field in fields)
        {
            map[field.Id] = field;
        }

        return map;
    }

    public static T Get<T>(Dictionary<int, WireField> fields, int id, byte type, T fallback)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return fallback;
        }

        BondCompact.Require(field.Type == type, "wrong field type");
        return (T)field.Value!;
    }
}

/// <summary>Result of a Bond <c>maybe&lt;T&gt;</c> read: absent and present-null are distinct.</summary>
public readonly record struct Maybe<T>(bool Present, T? Value);

public sealed class RosterEntry(string key, WireObject info)
{
    public string Key { get; } = key;

    public WireObject Info { get; } = info;
}

public sealed class RosterList : List<RosterEntry>;

public enum FieldMode
{
    Value,
    Nullable,
    Maybe,
    Fixed,
}

/// <summary>A scalar or nested wire value with its own write/read contract.</summary>
public abstract class WireScalar
{
    public abstract byte Type { get; }

    public abstract object? Write(object? value);

    public abstract object? Read(object? token);

    protected static T Cast<T>(object? value, string message)
    {
        if (value is T typed)
        {
            return typed;
        }

        throw new WireException(message);
    }

    protected static bool IsSequence(object? value) =>
        value is IEnumerable and not string and not byte[];
}

public sealed class BoolScalar : WireScalar
{
    public override byte Type => BondType.Bool;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is bool, "bool required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is bool, "wrong field type");
        return token;
    }
}

public sealed class Int32Scalar : WireScalar
{
    public override byte Type => BondType.Int32;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is int, "int32 required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is int, "wrong field type");
        return token;
    }
}

public sealed class Int16Scalar : WireScalar
{
    public override byte Type => BondType.Int16;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is short, "int16 required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is short, "wrong field type");
        return token;
    }
}

public sealed class Int64Scalar : WireScalar
{
    public override byte Type => BondType.Int64;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is long, "int64 required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is long, "wrong field type");
        return token;
    }
}

public sealed class UInt32Scalar : WireScalar
{
    public override byte Type => BondType.UInt32;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is uint, "uint32 required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is uint, "wrong field type");
        return token;
    }
}

public sealed class UInt16Scalar : WireScalar
{
    public override byte Type => BondType.UInt16;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is ushort, "uint16 required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is ushort, "wrong field type");
        return token;
    }
}

public sealed class UInt8Scalar : WireScalar
{
    public override byte Type => BondType.UInt8;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is byte, "uint8 required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is byte, "wrong field type");
        return token;
    }
}

public sealed class DoubleScalar : WireScalar
{
    public override byte Type => BondType.Double;

    public override object? Write(object? value)
    {
        BondCompact.Require(value is double, "double required");
        return value;
    }

    public override object? Read(object? token)
    {
        BondCompact.Require(token is double, "wrong field type");
        return token;
    }
}

/// <summary>Bond <c>string</c>: the token is raw UTF-8 bytes.</summary>
public sealed class StringScalar : WireScalar
{
    public override byte Type => BondType.String;

    public override object? Write(object? value) => WireText.Encode(Cast<string>(value, "string required"));

    public override object? Read(object? token) => WireText.Decode(Cast<byte[]>(token, "wrong field type"));
}

/// <summary>Decimal u64 text.</summary>
public sealed class UInt64StringScalar : WireScalar
{
    public override byte Type => BondType.UInt64;

    public override object? Write(object? value) => BondCompact.ParseU64(Cast<string>(value, "decimal u64 required"));

    public override object? Read(object? token) => BondCompact.ToU64String(Cast<ulong>(token, "wrong field type"));
}

public sealed class GuidScalar : WireScalar
{
    public override byte Type => BondType.Struct;

    public override object? Write(object? value) => GuidWire.Fields(Cast<string>(value, "GUID required"));

    public override object? Read(object? token) => GuidWire.Read(Cast<WireStructValue>(token, "wrong field type"));
}

/// <summary>A validated bonded sub-frame carried through byte for byte.</summary>
public sealed class BondedScalar : WireScalar
{
    public override byte Type => BondType.Struct;

    public override object? Write(object? value) =>
        BondCompact.BondedFrame(Cast<byte[]>(value, "native bonded frame required"));

    public override object? Read(object? token) => BondCompact.OriginalOrEncoded(Cast<WireStructValue>(token, "wrong field type"));
}

/// <summary><c>list&lt;int8&gt;</c> byte blob.</summary>
public sealed class ByteListScalar : WireScalar
{
    public override byte Type => BondType.List;

    public override object? Write(object? value) =>
        new WireList(BondType.Int8, Cast<sbyte[]>(value, "int8 list required").Cast<object?>());

    public override object? Read(object? token)
    {
        var list = Cast<WireList>(token, "wrong collection element type");
        BondCompact.Require(list.ElementType == BondType.Int8, "wrong collection element type");
        return list.Values.Select(static value => (sbyte)value!).ToArray();
    }
}

public sealed class ListScalar(WireScalar item, byte listType = BondType.List) : WireScalar
{
    public override byte Type => listType;

    public override object? Write(object? value)
    {
        BondCompact.Require(IsSequence(value), "array required");
        var values = ((IEnumerable)value!).Cast<object?>().Select(item.Write).ToList();
        return new WireList(item.Type, values);
    }

    public override object? Read(object? token)
    {
        var list = Cast<WireList>(token, "wrong collection element type");
        BondCompact.Require(list.ElementType == item.Type, "wrong collection element type");
        return list.Values.Select(item.Read).ToList();
    }
}

/// <summary>Fixed-capacity XUID roster keyed by u64 and carried as a struct map.</summary>
public sealed class RosterScalar(WireRecordType item) : WireScalar
{
    public override byte Type => BondType.Map;

    public override object? Write(object? value)
    {
        var roster = Cast<RosterList>(value, "four-player roster required");
        BondCompact.Require(roster.Count <= 4, "four-player roster required");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<(ulong Key, object? Value)>();
        foreach (var entry in roster)
        {
            BondCompact.Require(entry.Key != "0", "roster identity mismatch");
            BondCompact.Require(!seen.Contains(entry.Key), "roster identity mismatch");
            BondCompact.Require(entry.Info.TryGetValue("xuid", out var xuid) && xuid is string text && text == entry.Key,
                "roster identity mismatch");
            seen.Add(entry.Key);
            entries.Add((BondCompact.ParseU64(entry.Key), new WireStructValue(item.Write(entry.Info))));
        }

        entries.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return new WireMap(BondType.UInt64, BondType.Struct, entries.Select(static e => ((object?)e.Key, e.Value)));
    }

    public override object? Read(object? token)
    {
        var map = Cast<WireMap>(token, "invalid roster map");
        BondCompact.Require(map.KeyType == BondType.UInt64 && map.ValueType == BondType.Struct && map.Entries.Count <= 4,
            "invalid roster map");
        var result = new RosterList();
        foreach (var (key, value) in map.Entries)
        {
            var number = Cast<ulong>(key, "wrong roster key type");
            var structure = Cast<WireStructValue>(value, "wrong roster value type");
            result.Add(new RosterEntry(BondCompact.ToU64String(number), item.Read(structure.Layers)));
        }

        result.Sort(static (a, b) => BondCompact.ParseU64(a.Key).CompareTo(BondCompact.ParseU64(b.Key)));
        _ = Write(result);
        return result;
    }
}

/// <summary>Nested typed struct used as a field value.</summary>
public sealed class RecordScalar(WireRecordType record) : WireScalar
{
    public override byte Type => BondType.Struct;

    public override object? Write(object? value) =>
        new WireStructValue(record.Write(Cast<WireObject>(value, "struct value required")));

    public override object? Read(object? token) =>
        record.Read(Cast<WireStructValue>(token, "wrong field type").Layers);
}

/// <summary>One field of a typed wire record.</summary>
public sealed record WireFieldSpec(int Id, string Name, WireScalar Value, Func<object?> MakeDefault, FieldMode Mode);

/// <summary>Named values for one typed wire record; absent keys take native defaults.</summary>
public sealed class WireObject : Dictionary<string, object?>
{
    public WireObject()
    {
    }

    public WireObject(IDictionary<string, object?> values) : base(values)
    {
    }

    public T? Get<T>(string name) =>
        TryGetValue(name, out var value) && value is T typed ? typed : default;
}

/// <summary>Typed Bond struct schema: defaults, presence rules and strict read-back.</summary>
public sealed class WireRecordType(IReadOnlyList<WireFieldSpec> fields)
{
    public IReadOnlyList<WireFieldSpec> Fields { get; } = fields;

    public static WireFieldSpec Scalar(int id, string name, WireScalar value, object? defaultValue) =>
        new(id, name, value, defaultValue switch
        {
            RosterList => static () => new RosterList(),
            IList => static () => new List<object?>(),
            _ => () => defaultValue,
        }, FieldMode.Value);

    public static WireFieldSpec Nullable(int id, string name, WireScalar value) =>
        new(id, name, value, static () => null, FieldMode.Nullable);

    public static WireFieldSpec Maybe(int id, string name, WireScalar value) =>
        new(id, name, value, static () => null, FieldMode.Maybe);

    public static WireFieldSpec Fixed(int id, string name, WireScalar value, object? defaultValue) =>
        new(id, name, value, () => Clone(defaultValue), FieldMode.Fixed);

    private static object? Clone(object? value) => value is WireObject obj ? CloneObject(obj) : value;

    private static WireObject CloneObject(WireObject obj)
    {
        var copy = new WireObject();
        foreach (var (key, value) in obj)
        {
            copy[key] = Clone(value);
        }

        return copy;
    }

    public WireObject Defaults()
    {
        var result = new WireObject();
        foreach (var field in Fields)
        {
            result[field.Name] = field.MakeDefault();
        }

        return result;
    }

    public List<List<WireField>> Write(WireObject value)
    {
        var output = new List<WireField>();
        foreach (var spec in Fields)
        {
            var present = value.TryGetValue(spec.Name, out var provided);
            var item = present ? provided : spec.MakeDefault();
            switch (spec.Mode)
            {
                case FieldMode.Nullable:
                    if (item is not null)
                    {
                        output.Add(BondCompact.Field(spec.Id, BondType.List,
                            BondCompact.Optional(spec.Value.Type, spec.Value.Write(item))));
                    }

                    break;
                case FieldMode.Maybe:
                    if (item is not null)
                    {
                        output.Add(BondCompact.Field(spec.Id, spec.Value.Type, spec.Value.Write(item)));
                    }

                    break;
                default:
                    var emit = spec.Mode == FieldMode.Fixed ||
                               (item is IList list ? list.Count > 0 : !Equals(item, spec.MakeDefault()));
                    if (emit)
                    {
                        output.Add(BondCompact.Field(spec.Id, spec.Value.Type, spec.Value.Write(item)));
                    }

                    break;
            }
        }

        return [output];
    }

    public WireObject Read(List<List<WireField>> layers)
    {
        BondCompact.Require(layers.Count == 1 && layers[0].All(field => Fields.Any(spec => spec.Id == field.Id)),
            "unexpected native struct field");
        var result = Defaults();
        foreach (var field in layers[0])
        {
            var spec = Fields.First(candidate => candidate.Id == field.Id);
            if (spec.Mode == FieldMode.Nullable)
            {
                BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
                var nullable = (WireList)field.Value!;
                BondCompact.Require(nullable.ElementType == spec.Value.Type && nullable.Values.Count <= 1, "invalid nullable");
                result[spec.Name] = nullable.Values.Count == 0 ? null : spec.Value.Read(nullable.Values[0]);
            }
            else
            {
                BondCompact.Require(field.Type == spec.Value.Type, "wrong native field type");
                result[spec.Name] = spec.Value.Read(field.Value);
            }
        }

        return result;
    }

    public byte[] Encode(WireObject value) => BondCompact.EncodeStruct(Write(value));

    public WireObject Decode(byte[] body) => Read(BondCompact.DecodeStruct(body));
}
