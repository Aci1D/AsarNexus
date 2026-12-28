namespace AsarNexus.Contracts.Wire;

/// <summary>Forge player permission message. Field order defines the wire.</summary>
public sealed class LocalPlayerInfo
{
    public bool IsUserCreatedContentAllowed { get; set; }

    public bool IsFriendCreatedContentAllowed { get; set; }

    public bool IsOnlineEnabled { get; set; }

    public bool IsControllerAttached { get; set; }

    public bool PresenceEveryoneAllowed { get; set; }

    public bool PresenceFriendsAllowed { get; set; }

    public bool[] Flags() =>
    [
        IsUserCreatedContentAllowed, IsFriendCreatedContentAllowed, IsOnlineEnabled,
        IsControllerAttached, PresenceEveryoneAllowed, PresenceFriendsAllowed,
    ];
}

public sealed record PlayerAppearanceChanged;

public sealed class UpdateMultiplayerTeam
{
    public string Xuid { get; set; } = "0";

    public ushort TeamId { get; set; }
}

public static class ForgePlayerCodec
{
    private static readonly byte[] LocalPlayerInfoSubject = "LocalPlayerInfo"u8.ToArray();
    private static readonly byte[] AppearanceSubject = "PlayerAppearanceChanged"u8.ToArray();
    private static readonly byte[] TeamSubject = "UpdateMultiplayerTeam"u8.ToArray();
    private static readonly byte[] KickMemberFromFireteamSubject = "KickMemberFromFireteam"u8.ToArray();

    public static LocalPlayerInfo EmptyLocalPlayerInfo() => new();

    public static byte[] EncodeLocalPlayerInfo(LocalPlayerInfo value)
    {
        var fields = new List<WireField>();
        var flags = value.Flags();
        for (var id = 0; id < flags.Length; id++)
        {
            if (flags[id])
            {
                fields.Add(BondCompact.Field(id, BondType.Bool, true));
            }
        }

        return Encode(LocalPlayerInfoSubject, fields);
    }

    public static LocalPlayerInfo DecodeLocalPlayerInfo(byte[] body)
    {
        var values = DecodeMessage(body, LocalPlayerInfoSubject,
            [BondType.Bool, BondType.Bool, BondType.Bool, BondType.Bool, BondType.Bool, BondType.Bool]);
        return new LocalPlayerInfo
        {
            IsUserCreatedContentAllowed = values.GetValueOrDefault(0) is true,
            IsFriendCreatedContentAllowed = values.GetValueOrDefault(1) is true,
            IsOnlineEnabled = values.GetValueOrDefault(2) is true,
            IsControllerAttached = values.GetValueOrDefault(3) is true,
            PresenceEveryoneAllowed = values.GetValueOrDefault(4) is true,
            PresenceFriendsAllowed = values.GetValueOrDefault(5) is true,
        };
    }

    public static byte[] EncodePlayerAppearanceChanged() => Encode(AppearanceSubject, []);

    public static PlayerAppearanceChanged DecodePlayerAppearanceChanged(byte[] body)
    {
        _ = DecodeMessage(body, AppearanceSubject, []);
        return new PlayerAppearanceChanged();
    }

    public static byte[] EncodeUpdateMultiplayerTeam(UpdateMultiplayerTeam value)
    {
        BondCompact.Require(WireText.IsDecimalU64(value.Xuid), "wire XUID required");
        var xuid = BondCompact.ParseU64(value.Xuid);
        var fields = new List<WireField>();
        if (xuid != 0)
        {
            fields.Add(BondCompact.Field(0, BondType.UInt64, xuid));
        }

        if (value.TeamId != 0)
        {
            fields.Add(BondCompact.Field(1, BondType.UInt16, value.TeamId));
        }

        return Encode(TeamSubject, fields);
    }

    public static UpdateMultiplayerTeam DecodeUpdateMultiplayerTeam(byte[] body)
    {
        var values = DecodeMessage(body, TeamSubject, [BondType.UInt64, BondType.UInt16]);
        return new UpdateMultiplayerTeam
        {
            Xuid = BondCompact.ToU64String(values.GetValueOrDefault(0) is ulong number ? number : 0UL),
            TeamId = values.GetValueOrDefault(1) is ushort team ? team : (ushort)0,
        };
    }

    public static byte[] EncodeKickMemberFromFireteam(ulong targetXuid)
    {
        BondCompact.Require(targetXuid != 0, "target XUID required");
        return Encode(KickMemberFromFireteamSubject,
        [
            BondCompact.Field(0, BondType.UInt64, targetXuid),
        ]);
    }

    public static string DecodeKickMemberFromFireteam(byte[] body)
    {
        var values = DecodeMessage(body, KickMemberFromFireteamSubject, [BondType.UInt64]);
        var targetXuid = values.GetValueOrDefault(0) is ulong number ? number : 0UL;
        BondCompact.Require(targetXuid != 0, "target XUID required");
        return BondCompact.ToU64String(targetXuid);
    }

    private static byte[] Encode(byte[] subject, List<WireField> fields) =>
        BondCompact.EncodeStruct(
        [
            [BondCompact.Field(0, BondType.String, subject)],
            fields,
        ]);

    private static Dictionary<int, object?> DecodeMessage(byte[] body, byte[] subject, byte[] types)
    {
        var layers = BondCompact.DecodeStruct(body);
        BondCompact.Require(layers.Count == 2, "invalid player message inheritance");
        BondCompact.Require(layers[0].Count == 1 && layers[0][0].Id == 0 && layers[0][0].Type == BondType.String &&
                            ((byte[])layers[0][0].Value!).SequenceEqual(subject), "wrong player message type");
        var values = new Dictionary<int, object?>();
        foreach (var field in layers[1])
        {
            BondCompact.Require(field.Id < types.Length && field.Type == types[field.Id], "unsupported player message field");
            values[field.Id] = field.Value;
        }

        return values;
    }
}
