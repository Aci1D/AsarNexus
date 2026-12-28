namespace AsarNexus.Contracts.Wire;

/// <summary>
/// <c>Hoppers.Hopper</c> content. Image is preserved as a bounded Bond structure.
/// Playlist content is independent of <c>CampaignClientState</c> and never starts a game.
/// </summary>
public sealed record HopperDefinition
{
    public string Identity { get; init; } = "";
    public byte[]? Image { get; init; }
    public string XblHopperId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string GameMode { get; init; } = "";
    public bool AllowsMatchmakingJip { get; init; }
    public bool AllowsFriendJIP { get; init; }
    public int MinTeams { get; init; }
    public int MaxTeams { get; init; }
    public int MinTeamSize { get; init; }
    public int MaxTeamSize { get; init; }
    public int IntermissionDuration { get; init; }
    public int ExitExperienceDuration { get; init; }
    public int MatchmakingDuration { get; init; }
    public bool DisableMidgameChat { get; init; }
    public bool IsNew { get; init; }
    public bool IsRanked { get; init; }
    public bool IsFeatured { get; init; }
    public short ImageIndex { get; init; }
}

public static class ForgeHopperDefinitionCodec
{
    private sealed class WideString : WireScalar
    {
        public override byte Type => BondType.WString;
        public override object Write(object? value) => Cast<string>(value, "wstring required");
        public override object Read(object? token) => Cast<string>(token, "wrong field type");
    }

    private static readonly WireRecordType Schema = new(
    [
        WireRecordType.Scalar(0, nameof(HopperDefinition.Identity), new StringScalar(), ""),
        WireRecordType.Nullable(1, nameof(HopperDefinition.Image), new BondedScalar()),
        WireRecordType.Scalar(2, nameof(HopperDefinition.XblHopperId), new StringScalar(), ""),
        WireRecordType.Scalar(4, nameof(HopperDefinition.Name), new WideString(), ""),
        WireRecordType.Scalar(5, nameof(HopperDefinition.Description), new WideString(), ""),
        WireRecordType.Scalar(7, nameof(HopperDefinition.GameMode), new StringScalar(), ""),
        WireRecordType.Scalar(8, nameof(HopperDefinition.AllowsMatchmakingJip), new BoolScalar(), false),
        WireRecordType.Scalar(9, nameof(HopperDefinition.AllowsFriendJIP), new BoolScalar(), false),
        WireRecordType.Scalar(10, nameof(HopperDefinition.MinTeams), new Int32Scalar(), 0),
        WireRecordType.Scalar(11, nameof(HopperDefinition.MaxTeams), new Int32Scalar(), 0),
        WireRecordType.Scalar(12, nameof(HopperDefinition.MinTeamSize), new Int32Scalar(), 0),
        WireRecordType.Scalar(13, nameof(HopperDefinition.MaxTeamSize), new Int32Scalar(), 0),
        WireRecordType.Scalar(14, nameof(HopperDefinition.IntermissionDuration), new Int32Scalar(), 0),
        WireRecordType.Scalar(15, nameof(HopperDefinition.ExitExperienceDuration), new Int32Scalar(), 0),
        WireRecordType.Scalar(16, nameof(HopperDefinition.MatchmakingDuration), new Int32Scalar(), 0),
        WireRecordType.Scalar(17, nameof(HopperDefinition.DisableMidgameChat), new BoolScalar(), false),
        WireRecordType.Scalar(18, nameof(HopperDefinition.IsNew), new BoolScalar(), false),
        WireRecordType.Scalar(19, nameof(HopperDefinition.IsRanked), new BoolScalar(), false),
        WireRecordType.Scalar(20, nameof(HopperDefinition.IsFeatured), new BoolScalar(), false),
        WireRecordType.Scalar(21, nameof(HopperDefinition.ImageIndex), new Int16Scalar(), (short)0),
    ]);

    public static byte[] Encode(HopperDefinition value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var fields = new WireObject
        {
            [nameof(HopperDefinition.Identity)] = value.Identity,
            [nameof(HopperDefinition.Image)] = value.Image,
            [nameof(HopperDefinition.XblHopperId)] = value.XblHopperId,
            [nameof(HopperDefinition.Name)] = value.Name,
            [nameof(HopperDefinition.Description)] = value.Description,
            [nameof(HopperDefinition.GameMode)] = value.GameMode,
            [nameof(HopperDefinition.AllowsMatchmakingJip)] = value.AllowsMatchmakingJip,
            [nameof(HopperDefinition.AllowsFriendJIP)] = value.AllowsFriendJIP,
            [nameof(HopperDefinition.MinTeams)] = value.MinTeams,
            [nameof(HopperDefinition.MaxTeams)] = value.MaxTeams,
            [nameof(HopperDefinition.MinTeamSize)] = value.MinTeamSize,
            [nameof(HopperDefinition.MaxTeamSize)] = value.MaxTeamSize,
            [nameof(HopperDefinition.IntermissionDuration)] = value.IntermissionDuration,
            [nameof(HopperDefinition.ExitExperienceDuration)] = value.ExitExperienceDuration,
            [nameof(HopperDefinition.MatchmakingDuration)] = value.MatchmakingDuration,
            [nameof(HopperDefinition.DisableMidgameChat)] = value.DisableMidgameChat,
            [nameof(HopperDefinition.IsNew)] = value.IsNew,
            [nameof(HopperDefinition.IsRanked)] = value.IsRanked,
            [nameof(HopperDefinition.IsFeatured)] = value.IsFeatured,
            [nameof(HopperDefinition.ImageIndex)] = value.ImageIndex,
        };
        return BondCompact.EncodeStruct(Schema.Write(fields));
    }

    public static HopperDefinition Decode(byte[] bytes)
    {
        var fields = Schema.Read(BondCompact.DecodeStruct(bytes));
        return new()
        {
            Identity = fields.Get<string>(nameof(HopperDefinition.Identity))!,
            Image = fields.Get<byte[]>(nameof(HopperDefinition.Image)),
            XblHopperId = fields.Get<string>(nameof(HopperDefinition.XblHopperId))!,
            Name = fields.Get<string>(nameof(HopperDefinition.Name))!,
            Description = fields.Get<string>(nameof(HopperDefinition.Description))!,
            GameMode = fields.Get<string>(nameof(HopperDefinition.GameMode))!,
            AllowsMatchmakingJip = fields.Get<bool>(nameof(HopperDefinition.AllowsMatchmakingJip)),
            AllowsFriendJIP = fields.Get<bool>(nameof(HopperDefinition.AllowsFriendJIP)),
            MinTeams = fields.Get<int>(nameof(HopperDefinition.MinTeams)),
            MaxTeams = fields.Get<int>(nameof(HopperDefinition.MaxTeams)),
            MinTeamSize = fields.Get<int>(nameof(HopperDefinition.MinTeamSize)),
            MaxTeamSize = fields.Get<int>(nameof(HopperDefinition.MaxTeamSize)),
            IntermissionDuration = fields.Get<int>(nameof(HopperDefinition.IntermissionDuration)),
            ExitExperienceDuration = fields.Get<int>(nameof(HopperDefinition.ExitExperienceDuration)),
            MatchmakingDuration = fields.Get<int>(nameof(HopperDefinition.MatchmakingDuration)),
            DisableMidgameChat = fields.Get<bool>(nameof(HopperDefinition.DisableMidgameChat)),
            IsNew = fields.Get<bool>(nameof(HopperDefinition.IsNew)),
            IsRanked = fields.Get<bool>(nameof(HopperDefinition.IsRanked)),
            IsFeatured = fields.Get<bool>(nameof(HopperDefinition.IsFeatured)),
            ImageIndex = fields.Get<short>(nameof(HopperDefinition.ImageIndex)),
        };
    }
}
