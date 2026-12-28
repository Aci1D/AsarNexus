using System.Globalization;

namespace AsarNexus.Contracts.Wire;

/// <summary>Player session type carried inside <c>GamePlayerOptions</c>.</summary>
public enum PlayerSessionType
{
    None = -1,
    Game = 1,
    Pending = 2,
}

/// <summary>Lobby startup status; independent of the game-session stage.</summary>
public enum SessionGameStartStatus
{
    None = -1,
    Init = 1,
    Ready = 2,
    Countdown = 3,
    Starting = 5,
    InGame = 6,
    Matchmaking = 8,
}

public enum FireteamJoinabilityStatus
{
    Unknown = -1,
    Closed = 0,
    OpenToFriends = 1,
    InviteOnly = 2,
    OpenToPublic = 3,
}

public enum LobbyMenuActivity
{
    None = -1,
    CustomGame = 0,
    Forge = 1,
    ArenaMatchmaking = 2,
    Campaign = 3,
    WarzoneMatchmaking = 4,
    Menus = 5,
    OfflineCampaign = 6,
}

/// <summary>One lobby player configuration.</summary>
public sealed class GamePlayerOptions
{
    public string Xuid { get; set; } = "0";

    public int ProfileChangeCounter { get; set; }

    public byte MultiplayerTeam { get; set; }

    public PlayerSessionType SessionType { get; set; } = PlayerSessionType.None;
}

/// <summary>One map entry of <c>players</c>: key and value XUIDs are independent on the wire.</summary>
public sealed class LobbyPlayerEntry(string key, GamePlayerOptions options)
{
    public string Key { get; } = key;

    public GamePlayerOptions Options { get; } = options;
}

/// <summary>The single message that carries lobby identity, fireteam and campaign configuration.</summary>
public sealed class LobbySessionParameters
{
    public HopperCollection? ArenaHoppers { get; set; }

    public HopperCollection? WarzoneHoppers { get; set; }

    /// <summary>Null means the <c>players</c> field is absent; empty means an empty map.</summary>
    public List<LobbyPlayerEntry>? Players { get; set; }

    public SessionGameStartStatus? SessionGameStartStatus { get; set; }

    public string? FireteamLeader { get; set; }

    public FireteamJoinabilityStatus? FireteamJoinabilityStatus { get; set; }

    public LobbyMenuActivity? CurrentActivity { get; set; }

    public WireObject? CampaignUiProperties { get; set; }

    public string LobbyActivityId { get; set; } = GuidWire.Zero;

    public string? GameSessionGrainId { get; set; }

    public bool IsThunderheadCampaignAllowed { get; set; }

    public int LobbyActivationNonce { get; set; }
}

/// <summary><c>GamePlayerOptions</c> and <c>LobbySessionParameters</c> Bond Compact v2 codec.</summary>
public static class ForgeLobbyCodec
{
    private static readonly byte[] Subject = "LobbySessionParameters"u8.ToArray();

    public static byte[] EncodeGamePlayerOptions(GamePlayerOptions value)
    {
        var fields = new List<WireField>();
        var id = BondCompact.ParseU64(value.Xuid);
        if (id != 0)
        {
            fields.Add(BondCompact.Field(0, BondType.UInt64, id));
        }

        if (value.ProfileChangeCounter != 0)
        {
            fields.Add(BondCompact.Field(1, BondType.Int32, value.ProfileChangeCounter));
        }

        if (value.MultiplayerTeam != 0)
        {
            fields.Add(BondCompact.Field(2, BondType.UInt8, value.MultiplayerTeam));
        }

        RequireSessionType(value.SessionType);
        if (value.SessionType != PlayerSessionType.None)
        {
            fields.Add(BondCompact.Field(4, BondType.Int32, (int)value.SessionType));
        }

        return BondCompact.EncodeStruct([fields]);
    }

    public static GamePlayerOptions DecodeGamePlayerOptions(byte[] body) => ReadPlayer(BondCompact.DecodeStruct(body));

    public static byte[] EncodeLobbySessionParameters(LobbySessionParameters value)
    {
        BondCompact.Require(value.Players is null || value.Players.Count <= BondCompact.MaxItems,
            "players required, null or array");
        RequireStatus(value.SessionGameStartStatus);
        var fields = new List<WireField>();
        if (value.Players is not null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<(ulong Key, object? Value)>();
            foreach (var player in value.Players)
            {
                var key = BondCompact.ParseU64(player.Key);
                BondCompact.Require(!seen.Contains(player.Key), "duplicate player");
                seen.Add(player.Key);
                entries.Add((key, PlayerFields(player.Options)));
            }

            entries.Sort(static (a, b) => a.Key.CompareTo(b.Key));
            fields.Add(BondCompact.Field(2, BondType.List, BondCompact.Optional(BondType.Map,
                new WireMap(BondType.UInt64, BondType.Struct, entries.Select(static e => ((object?)e.Key, e.Value))))));
        }

        if (value.SessionGameStartStatus is not null)
        {
            fields.Add(BondCompact.Field(4, BondType.List,
                BondCompact.Optional(BondType.Int32, (int)value.SessionGameStartStatus.Value)));
        }

        if (value.ArenaHoppers is not null)
        {
            fields.Add(BondCompact.Field(22, BondType.List,
                BondCompact.Optional(BondType.Struct, ForgeHopperCodec.Fields(value.ArenaHoppers))));
        }

        if (value.WarzoneHoppers is not null)
        {
            fields.Add(BondCompact.Field(23, BondType.List,
                BondCompact.Optional(BondType.Struct, ForgeHopperCodec.Fields(value.WarzoneHoppers))));
        }

        if (value.FireteamLeader is not null)
        {
            fields.Add(BondCompact.Field(25, BondType.List,
                BondCompact.Optional(BondType.UInt64, BondCompact.ParseU64(UidText(value.FireteamLeader)))));
        }

        fields.Add(BondCompact.Field(29, BondType.Struct, GuidWire.Fields(value.LobbyActivityId ?? GuidWire.Zero)));
        if (value.GameSessionGrainId is not null)
        {
            BondCompact.Require(value.GameSessionGrainId != GuidWire.Zero, "nonzero game session required");
            fields.Add(BondCompact.Field(30, BondType.List,
                BondCompact.Optional(BondType.Struct, GuidWire.Fields(value.GameSessionGrainId))));
        }

        var joinability = value.FireteamJoinabilityStatus ?? FireteamJoinabilityStatus.OpenToFriends;
        var activity = value.CurrentActivity ?? LobbyMenuActivity.None;
        RequireJoinability(joinability);
        RequireActivity(activity);
        if (joinability != FireteamJoinabilityStatus.OpenToFriends)
        {
            fields.Add(BondCompact.Field(32, BondType.Int32, (int)joinability));
        }

        if (activity != LobbyMenuActivity.None)
        {
            fields.Add(BondCompact.Field(33, BondType.Int32, (int)activity));
        }

        if (value.CampaignUiProperties is not null)
        {
            var frame = ForgeMatchCodec.EncodeCampaignUiProperties(value.CampaignUiProperties);
            fields.Add(BondCompact.Field(35, BondType.List,
                BondCompact.Optional(BondType.Struct, new WireStructValue(BondCompact.DecodeStruct(frame)))));
        }

        fields.Add(BondCompact.Field(38, BondType.Struct, new WireStructValue([new List<WireField>()])));
        if (value.IsThunderheadCampaignAllowed)
        {
            fields.Add(BondCompact.Field(39, BondType.Bool, true));
        }

        if (value.LobbyActivationNonce != 0)
        {
            fields.Add(BondCompact.Field(40, BondType.Int32, value.LobbyActivationNonce));
        }

        return BondCompact.EncodeStruct(
        [
            [BondCompact.Field(0, BondType.String, Subject)],
            fields,
        ]);
    }

    public static LobbySessionParameters DecodeLobbySessionParameters(byte[] body)
    {
        var layers = BondCompact.DecodeStruct(body);
        BondCompact.Require(layers.Count == 2, "wrong schema layers");
        var baseFields = GuidWire.Index(layers[0], [0], "unrecovered wire field");
        var subject = GuidWire.Get(baseFields, 0, BondType.String, Subject);
        BondCompact.Require(subject.SequenceEqual(Subject), "wrong message subject");
        var fields = GuidWire.Index(layers[1], [2, 4, 22, 23, 25, 29, 30, 32, 33, 35, 38, 39, 40], "unrecovered wire field");
        var field38 = GuidWire.Get(fields, 38, BondType.Struct, new WireStructValue([new List<WireField>()]));
        BondCompact.Require(field38.Layers.Count == 1 && field38.Layers[0].Count == 0,
            "nonempty fixed structure outside recovered slice");
        var lobbyActivityId = GuidWire.Read(GuidWire.Get(fields, 29, BondType.Struct,
            new WireStructValue([new List<WireField>()])));
        var map = Nullable<WireMap>(fields, 2, BondType.Map);
        List<LobbyPlayerEntry>? players = null;
        if (map is not null)
        {
            BondCompact.Require(map.KeyType == BondType.UInt64 && map.ValueType == BondType.Struct,
                "wrong players map types");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            players = new List<LobbyPlayerEntry>();
            foreach (var (key, entryValue) in map.Entries)
            {
                BondCompact.Require(key is ulong && entryValue is WireStructValue, "wrong players map types");
                var text = BondCompact.ToU64String((ulong)key!);
                BondCompact.Require(!seen.Contains(text), "duplicate player key");
                seen.Add(text);
                players.Add(new LobbyPlayerEntry(text, ReadPlayer(((WireStructValue)entryValue!).Layers)));
            }

            players.Sort(static (a, b) => BondCompact.ParseU64(a.Key).CompareTo(BondCompact.ParseU64(b.Key)));
        }

        var status = NullableValue<SessionGameStartStatus>(fields, 4, BondType.Int32);
        if (status is not null)
        {
            RequireStatus(status);
        }

        var game = Nullable<WireStructValue>(fields, 30, BondType.Struct);
        var gameId = game is null ? null : GuidWire.Read(game);
        BondCompact.Require(gameId != GuidWire.Zero, "nonzero game session required");
        var leader = NullableU64(fields, 25);
        var arena = Nullable<WireStructValue>(fields, 22, BondType.Struct);
        var warzone = Nullable<WireStructValue>(fields, 23, BondType.Struct);
        var ui = Nullable<WireStructValue>(fields, 35, BondType.Struct);
        var joinability = (FireteamJoinabilityStatus)Get(fields, 32, BondType.Int32,
            (int)FireteamJoinabilityStatus.OpenToFriends);
        var activity = (LobbyMenuActivity)Get(fields, 33, BondType.Int32, (int)LobbyMenuActivity.None);
        RequireJoinability(joinability);
        RequireActivity(activity);
        return new LobbySessionParameters
        {
            Players = players,
            ArenaHoppers = arena is null ? null : ForgeHopperCodec.Read(arena),
            WarzoneHoppers = warzone is null ? null : ForgeHopperCodec.Read(warzone),
            SessionGameStartStatus = status,
            GameSessionGrainId = gameId,
            LobbyActivityId = lobbyActivityId == GuidWire.Zero ? GuidWire.Zero : lobbyActivityId,
            FireteamLeader = leader is null ? null : BondCompact.ToU64String(leader.Value),
            FireteamJoinabilityStatus = joinability,
            CurrentActivity = activity,
            CampaignUiProperties = ui is null
                ? null
                : ForgeMatchCodec.DecodeCampaignUiProperties(BondCompact.EncodeStruct(ui.Layers)),
            IsThunderheadCampaignAllowed = Get(fields, 39, BondType.Bool, false),
            LobbyActivationNonce = Get(fields, 40, BondType.Int32, 0),
        };
    }

    private static string UidText(string value)
    {
        BondCompact.Require(value.All(static c => c is >= '0' and <= '9'), "canonical u64 string required");
        return value;
    }

    private static WireStructValue PlayerFields(GamePlayerOptions options)
    {
        RequireSessionType(options.SessionType);
        var fields = new List<WireField>();
        var id = BondCompact.ParseU64(options.Xuid);
        if (id != 0)
        {
            fields.Add(BondCompact.Field(0, BondType.UInt64, id));
        }

        if (options.ProfileChangeCounter != 0)
        {
            fields.Add(BondCompact.Field(1, BondType.Int32, options.ProfileChangeCounter));
        }

        if (options.MultiplayerTeam != 0)
        {
            fields.Add(BondCompact.Field(2, BondType.UInt8, options.MultiplayerTeam));
        }

        if (options.SessionType != PlayerSessionType.None)
        {
            fields.Add(BondCompact.Field(4, BondType.Int32, (int)options.SessionType));
        }

        return new WireStructValue([fields]);
    }

    private static GamePlayerOptions ReadPlayer(List<List<WireField>> layers)
    {
        BondCompact.Require(layers.Count == 1, "wrong schema layers");
        var fields = GuidWire.Index(layers[0], [0, 1, 2, 4, 5], "unrecovered wire field");
        BondCompact.Require(Nullable<WireStructValue>(fields, 5, BondType.Struct) is null,
            "gameJoinFailureInfo internals not recovered");
        var result = new GamePlayerOptions
        {
            Xuid = Get(fields, 0, BondType.UInt64, 0ul).ToString(CultureInfo.InvariantCulture),
            ProfileChangeCounter = Get(fields, 1, BondType.Int32, 0),
            MultiplayerTeam = Get(fields, 2, BondType.UInt8, (byte)0),
            SessionType = (PlayerSessionType)Get(fields, 4, BondType.Int32, -1),
        };
        RequireSessionType(result.SessionType);
        return result;
    }

    private static T Get<T>(Dictionary<int, WireField> fields, int id, byte type, T fallback)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return fallback;
        }

        BondCompact.Require(field.Type == type, "wrong field type");
        return (T)field.Value!;
    }

    private static T? Nullable<T>(Dictionary<int, WireField> fields, int id, byte type)
        where T : class
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == type && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : (T?)list.Values[0];
    }

    private static ulong? NullableU64(Dictionary<int, WireField> fields, int id)
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == BondType.UInt64 && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : (ulong)list.Values[0]!;
    }

    private static TEnum? NullableValue<TEnum>(Dictionary<int, WireField> fields, int id, byte type)
        where TEnum : struct, Enum
    {
        if (!fields.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList, "invalid nullable");
        var list = (WireList)field.Value!;
        BondCompact.Require(list.ElementType == type && list.Values.Count <= 1, "invalid nullable");
        return list.Values.Count == 0 ? null : (TEnum)list.Values[0]!;
    }

    private static void RequireSessionType(PlayerSessionType value) =>
        BondCompact.Require(Enum.IsDefined(value), "unknown PlayerSessionType");

    private static void RequireStatus(SessionGameStartStatus? value) =>
        BondCompact.Require(value is null || Enum.IsDefined(value.Value), "unknown SessionGameStartStatus");

    private static void RequireJoinability(FireteamJoinabilityStatus value) =>
        BondCompact.Require(Enum.IsDefined(value), "unknown FireteamJoinabilityStatus");

    private static void RequireActivity(LobbyMenuActivity value) =>
        BondCompact.Require(Enum.IsDefined(value), "unknown LobbyMenuActivity");
}
