namespace AsarNexus.Contracts.Wire;

public sealed class GameServerPlatformSettings
{
    public string GsiSetId { get; set; } = string.Empty;

    public string GsiSetName { get; set; } = string.Empty;

    public string Location { get; set; } = string.Empty;
}

/// <summary>
/// <c>LobbyOverrides</c>. Direct fields are <c>bond::maybe&lt;T&gt;</c>: a property
/// present with its native default is distinct from an absent property.
/// </summary>
public sealed class LobbyOverrides
{
    public Dictionary<string, object> Direct { get; } = new(StringComparer.Ordinal);

    public GameServerPlatformSettings? GameServerPlatformOverride { get; set; }

    public string? GameSessionGrainIdOverride { get; set; }

    public int? ClientEncryptionType { get; set; }

    public List<KeyValuePair<int, GameServerPlatformSettings>> GameServerPlatformOverrideMap { get; set; } = [];

    /// <summary><c>cloudTitleIdOverride</c> is <c>maybe&lt;nullable&lt;uint32&gt;&gt;</c>: absent, null or a value.</summary>
    public bool HasCloudTitleIdOverride { get; set; }

    public uint? CloudTitleIdOverride { get; set; }

    public LobbyOverrides Set(string name, object value)
    {
        Direct[name] = value;
        return this;
    }
}

public sealed class InitializeLobby
{
    public LocalMachineInfo? LocalMachineInfo { get; set; }

    public LobbyOverrides Overrides { get; set; } = new();

    public bool UseUnpublishedCmsContent { get; set; }

    public int InitialFireteamJoinabilityStatus { get; set; } = 1;

    public string? LanDedicatedServerAddress { get; set; }
}

/// <summary><c>InitializeLobby</c>, <c>LobbyOverrides</c> and <c>GameServerPlatformSettings</c> codec.</summary>
public static class ForgeInitializeCodec
{
    private static readonly byte[] Subject = "InitializeLobby"u8.ToArray();

    private static readonly (int Id, string Name, byte Type)[] Direct =
    [
        (2, "dedicatedServerAddressOverride", BondType.String),
        (4, "disableGameHostHeartbeatTimeout", BondType.Bool),
        (5, "ignoreGameStartRules", BondType.Bool),
        (7, "lobbyCountdownSeconds", BondType.Int32),
        (8, "gameSessionGrainHeartbeatTimeoutSeconds", BondType.Int32),
        (9, "gameSessionServerStartupTimeoutSeconds", BondType.Int32),
        (10, "gameHostStateUpdateTimeoutSeconds", BondType.Int32),
        (11, "clientSessionRegistrationTimeoutSeconds", BondType.Int32),
        (14, "matchSiloOverride", BondType.String),
        (15, "hopperCmsFriendlyName", BondType.String),
    ];

    public static LobbyOverrides EmptyLobbyOverrides() => new();

    public static InitializeLobby EmptyInitializeLobby() => new();

    public static byte[] EncodeInitializeLobby(InitializeLobby value)
    {
        var fields = new List<WireField>();
        if (value.LocalMachineInfo is not null)
        {
            fields.Add(BondCompact.Field(12, BondType.List,
                BondCompact.Optional(BondType.Struct, ForgeJoinCodec.MachineFields(value.LocalMachineInfo))));
        }

        fields.Add(BondCompact.Field(13, BondType.Struct, OverridesFields(value.Overrides)));
        if (value.UseUnpublishedCmsContent)
        {
            fields.Add(BondCompact.Field(17, BondType.Bool, true));
        }

        if (value.InitialFireteamJoinabilityStatus != 1)
        {
            fields.Add(BondCompact.Field(18, BondType.Int32, value.InitialFireteamJoinabilityStatus));
        }

        if (value.LanDedicatedServerAddress is not null)
        {
            fields.Add(BondCompact.Field(19, BondType.List,
                BondCompact.Optional(BondType.String, WireText.Encode(value.LanDedicatedServerAddress))));
        }

        return BondCompact.EncodeStruct(
        [
            [BondCompact.Field(0, BondType.String, Subject)],
            fields,
        ]);
    }

    public static InitializeLobby DecodeInitializeLobby(byte[] data)
    {
        var layers = BondCompact.DecodeStruct(data);
        BondCompact.Require(layers.Count == 2, "wrong structure inheritance");
        var baseFields = GuidWire.Index(layers[0], [0], "unsupported wire field");
        var fields = GuidWire.Index(layers[1], [12, 13, 17, 18, 19], "unsupported wire field");
        var subject = WireText.Decode(GuidWire.Get<byte[]?>(baseFields, 0, BondType.String, null));
        BondCompact.Require(subject == "InitializeLobby", "wrong message type");
        return new InitializeLobby
        {
            LocalMachineInfo = NullableStruct(fields, 12) is { } machine ? ForgeJoinCodec.ReadMachine(machine) : null,
            Overrides = ReadOverrides(GuidWire.Get(fields, 13, BondType.Struct, EmptyStruct())),
            UseUnpublishedCmsContent = GuidWire.Get(fields, 17, BondType.Bool, false),
            InitialFireteamJoinabilityStatus = GuidWire.Get(fields, 18, BondType.Int32, 1),
            LanDedicatedServerAddress = NullableString(fields, 19),
        };
    }

    public static byte[] EncodeLobbyOverrides(LobbyOverrides value) => BondCompact.EncodeStruct(OverridesFields(value).Layers);

    public static LobbyOverrides DecodeLobbyOverrides(byte[] data) => ReadOverrides(new WireStructValue(BondCompact.DecodeStruct(data)));

    public static byte[] EncodeGameServerPlatformSettings(GameServerPlatformSettings value) =>
        BondCompact.EncodeStruct(PlatformFields(value).Layers);

    public static GameServerPlatformSettings DecodeGameServerPlatformSettings(byte[] data) =>
        ReadPlatform(new WireStructValue(BondCompact.DecodeStruct(data)));

    private static WireStructValue PlatformFields(GameServerPlatformSettings value)
    {
        var fields = new List<WireField>();
        var values = new[] { value.GsiSetId, value.GsiSetName, value.Location };
        for (var i = 0; i < values.Length; i++)
        {
            var text = values[i] ?? throw new WireException("UTF-8 string required");
            if (text.Length > 0)
            {
                fields.Add(BondCompact.Field(i + 1, BondType.String, WireText.Encode(text)));
            }
        }

        return new WireStructValue([fields]);
    }

    private static GameServerPlatformSettings ReadPlatform(WireStructValue value)
    {
        var fields = GuidWire.Index(value.Layers[0], [1, 2, 3], "unknown wire field");
        return new GameServerPlatformSettings
        {
            GsiSetId = WireText.Decode(GuidWire.Get<byte[]?>(fields, 1, BondType.String, Array.Empty<byte>())),
            GsiSetName = WireText.Decode(GuidWire.Get<byte[]?>(fields, 2, BondType.String, Array.Empty<byte>())),
            Location = WireText.Decode(GuidWire.Get<byte[]?>(fields, 3, BondType.String, Array.Empty<byte>())),
        };
    }

    private static WireStructValue OverridesFields(LobbyOverrides value)
    {
        var fields = new List<WireField>();
        foreach (var (id, name, type) in Direct)
        {
            if (!value.Direct.TryGetValue(name, out var item))
            {
                continue;
            }

            object? token = type switch
            {
                BondType.String => WireText.Encode(item as string ?? throw new WireException("UTF-8 string required")),
                BondType.Bool => item is bool flag ? flag : throw new WireException("bool required"),
                BondType.Int32 => item is int number ? number : throw new WireException("int32 required"),
                _ => throw new WireException("unsupported wire field"),
            };
            fields.Add(BondCompact.Field(id, type, token));
        }

        if (value.GameServerPlatformOverride is not null)
        {
            fields.Add(BondCompact.Field(16, BondType.List,
                BondCompact.Optional(BondType.Struct, PlatformFields(value.GameServerPlatformOverride))));
        }

        if (value.GameSessionGrainIdOverride is not null)
        {
            fields.Add(BondCompact.Field(17, BondType.List,
                BondCompact.Optional(BondType.Struct, GuidWire.Fields(value.GameSessionGrainIdOverride))));
        }

        if (value.ClientEncryptionType is not null)
        {
            fields.Add(BondCompact.Field(18, BondType.List,
                BondCompact.Optional(BondType.Int32, value.ClientEncryptionType.Value)));
        }

        BondCompact.Require(value.GameServerPlatformOverrideMap.Count <= BondCompact.MaxItems, "invalid platform map");
        var seen = new HashSet<int>();
        var entries = new List<(int Key, object? Value)>();
        foreach (var (key, platform) in value.GameServerPlatformOverrideMap)
        {
            BondCompact.Require(seen.Add(key), "duplicate platform key");
            entries.Add((key, PlatformFields(platform)));
        }

        entries.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        if (entries.Count > 0)
        {
            fields.Add(BondCompact.Field(20, BondType.Map, new WireMap(BondType.Int32, BondType.Struct,
                entries.Select(static entry => ((object?)entry.Key, entry.Value)))));
        }

        if (value.HasCloudTitleIdOverride)
        {
            fields.Add(BondCompact.Field(22, BondType.List,
                BondCompact.Optional(BondType.UInt32, value.CloudTitleIdOverride)));
        }

        return new WireStructValue([fields]);
    }

    private static LobbyOverrides ReadOverrides(WireStructValue value)
    {
        BondCompact.Require(value.Layers.Count == 1, "wrong structure inheritance");
        var allowed = Direct.Select(static item => item.Id).Concat([16, 17, 18, 20, 22]).ToArray();
        var fields = GuidWire.Index(value.Layers[0], allowed, "unsupported wire field");
        var result = EmptyLobbyOverrides();
        foreach (var (id, name, type) in Direct)
        {
            if (fields.TryGetValue(id, out var field))
            {
                BondCompact.Require(field.Type == type, "wrong field type");
                result.Direct[name] = type == BondType.String ? WireText.Decode((byte[]?)field.Value) : field.Value!;
            }
        }

        result.GameServerPlatformOverride = NullableStruct(fields, 16) is { } platform ? ReadPlatform(platform) : null;
        result.GameSessionGrainIdOverride = NullableStruct(fields, 17) is { } guid ? GuidWire.Read(guid) : null;
        result.ClientEncryptionType = NullableInt32(fields, 18);
        var map = GuidWire.Get(fields, 20, BondType.Map, new WireMap(BondType.Int32, BondType.Struct, Array.Empty<(object?, object?)>()));
        BondCompact.Require(map.KeyType == BondType.Int32 && map.ValueType == BondType.Struct, "wrong platform map type");
        var seen = new HashSet<int>();
        foreach (var (key, entryValue) in map.Entries)
        {
            BondCompact.Require(key is int, "wrong platform map type");
            var number = (int)key!;
            BondCompact.Require(seen.Add(number), "duplicate platform key");
            result.GameServerPlatformOverrideMap.Add(new KeyValuePair<int, GameServerPlatformSettings>(
                number, ReadPlatform((WireStructValue)entryValue!)));
        }

        result.GameServerPlatformOverrideMap.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        if (fields.ContainsKey(22))
        {
            result.HasCloudTitleIdOverride = true;
            result.CloudTitleIdOverride = NullableUInt32(fields, 22);
        }

        return result;
    }

    private static WireStructValue? NullableStruct(Dictionary<int, WireField> fields, int id)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == BondType.Struct && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : (WireStructValue)list.Values[0]!;
    }

    private static int? NullableInt32(Dictionary<int, WireField> fields, int id)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == BondType.Int32 && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : (int)list.Values[0]!;
    }

    private static uint? NullableUInt32(Dictionary<int, WireField> fields, int id)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == BondType.UInt32 && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : (uint)list.Values[0]!;
    }

    private static string? NullableString(Dictionary<int, WireField> fields, int id)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == BondType.String && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : WireText.Decode((byte[]?)list.Values[0]);
    }

    private static WireStructValue EmptyStruct() => new([new List<WireField>()]);
}
