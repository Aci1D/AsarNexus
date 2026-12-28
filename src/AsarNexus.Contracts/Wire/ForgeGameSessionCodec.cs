namespace AsarNexus.Contracts.Wire;

/// <summary>Game-session stage; independent from <see cref="SessionGameStartStatus"/>.</summary>
public enum GameSessionStage
{
    None = -1,
    Init = 1,
    ServerStartup = 2,
    InGame = 3,
    PostGame = 4,
    Aborting = 5,
    Dead = 6,
    PreGame = 7,
}

public sealed class SessionReference
{
    public string Scid { get; set; } = string.Empty;

    public string Template { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public sealed class GameSessionState
{
    public GameSessionStage State { get; set; } = GameSessionStage.None;

    public SessionReference? MultiplayerSessionReference { get; set; }

    public int? GrainError { get; set; }

    public string? RejectionReason { get; set; }

    /// <summary>Bonded <c>GameHostStateUpdate</c> frame.</summary>
    public byte[]? SessionDetails { get; set; }

    /// <summary>Bonded <c>MatchSettings</c> frame.</summary>
    public byte[]? MatchSettings { get; set; }

    public string GameSessionGrainId { get; set; } = GuidWire.Zero;

    public int GameSessionActivationNonce { get; set; }
}

/// <summary>
/// Exact NetProtocol codecs for StartCampaign, UpdateCampaignUi, GameSessionState,
/// LeaveGameRequest and CancelLobbyActivity. Raw bonded fields are preserved verbatim.
/// </summary>
public static class ForgeGameSessionCodec
{
    private static readonly byte[] UpdateCampaignUiSubject = "UpdateCampaignUi"u8.ToArray();
    private static readonly byte[] StartCampaignSubject = "StartCampaign"u8.ToArray();
    private static readonly byte[] LeaveSubject = "LeaveGameRequest"u8.ToArray();
    private static readonly byte[] CancelSubject = "CancelLobbyActivity"u8.ToArray();
    private static readonly byte[] StateSubject = "GameSessionState"u8.ToArray();

    public static byte[] EncodeUpdateCampaignUi(byte[] campaignSettings)
    {
        BondCompact.Require(campaignSettings is not null, "bonded field frame required");
        return Wire(UpdateCampaignUiSubject,
        [
            BondCompact.Field(0, BondType.Struct, BondCompact.BondedFrame(campaignSettings!)),
        ]);
    }

    public static byte[] DecodeUpdateCampaignUi(byte[] data)
    {
        var fields = Message(data, UpdateCampaignUiSubject, [0]);
        return BondCompact.OriginalOrEncoded(GuidWire.Get(fields, 0, BondType.Struct, EmptyStruct()));
    }

    public static byte[] EncodeStartCampaign(byte[] campaignSettings) =>
        Wire(StartCampaignSubject,
        [
            BondCompact.Field(0, BondType.Struct,
                BondCompact.BondedFrame(EncodeUpdateCampaignUi(campaignSettings))),
        ]);

    public static byte[] DecodeStartCampaign(byte[] data)
    {
        var fields = Message(data, StartCampaignSubject, [0]);
        var nested = GuidWire.Get<WireStructValue?>(fields, 0, BondType.Struct, null);
        BondCompact.Require(nested is not null, "campaign update required");
        BondCompact.Require(nested!.Layers.Count == 2, "wrong structure inheritance");
        var baseFields = GuidWire.Index(nested.Layers[0], [0], "unrecovered wire field");
        var inner = GuidWire.Index(nested.Layers[1], [0], "unrecovered wire field");
        BondCompact.Require(WireText.Decode(GuidWire.Get<byte[]?>(baseFields, 0, BondType.String, null)) == "UpdateCampaignUi",
            "wrong campaign update subject");
        return BondCompact.OriginalOrEncoded(GuidWire.Get(inner, 0, BondType.Struct, EmptyStruct()));
    }

    public static byte[] EncodeLeaveGameRequest(int reason = 0) =>
        Wire(LeaveSubject, reason != 0 ? [BondCompact.Field(0, BondType.Int32, reason)] : []);

    public static int DecodeLeaveGameRequest(byte[] data) =>
        GuidWire.Get(Message(data, LeaveSubject, [0]), 0, BondType.Int32, 0);

    public static byte[] EncodeCancelLobbyActivity(string lobbyActivityId) =>
        Wire(CancelSubject, [BondCompact.Field(0, BondType.Struct, GuidWire.Fields(lobbyActivityId))]);

    public static string DecodeCancelLobbyActivity(byte[] data) =>
        GuidWire.Read(GuidWire.Get(Message(data, CancelSubject, [0]), 0, BondType.Struct, EmptyStruct()));

    /// <summary>Native default fixed <c>MatchSettings</c> struct.</summary>
    public static byte[] DefaultMatchSettings() => ForgeMatchCodec.EncodeMatchSettings(ForgeMatchCodec.DefaultMatchSettings());

    public static GameSessionState DefaultGameSessionState() => new()
    {
        State = GameSessionStage.None,
        MultiplayerSessionReference = new SessionReference(),
        GrainError = null,
        RejectionReason = string.Empty,
        GameSessionGrainId = GuidWire.Zero,
        SessionDetails = ForgeMatchCodec.EncodeGameHostStateUpdate(ForgeMatchCodec.DefaultGameHostStateUpdate()),
        MatchSettings = DefaultMatchSettings(),
        GameSessionActivationNonce = 0,
    };

    public static byte[] EncodeGameSessionState(GameSessionState value)
    {
        BondCompact.Require(Enum.IsDefined(value.State), "unknown GameSessionStage");
        var fields = new List<WireField>();
        if (value.State != GameSessionStage.None)
        {
            fields.Add(BondCompact.Field(1, BondType.Int32, (int)value.State));
        }

        fields.Add(BondCompact.Field(5, BondType.List, BondCompact.Optional(BondType.Struct,
            value.MultiplayerSessionReference is null ? null : ReferenceFields(value.MultiplayerSessionReference))));
        if (value.GrainError is not null)
        {
            fields.Add(BondCompact.Field(6, BondType.List, BondCompact.Optional(BondType.Int32, value.GrainError.Value)));
        }

        fields.Add(BondCompact.Field(7, BondType.List, BondCompact.Optional(BondType.String, value.RejectionReason)));
        fields.Add(BondCompact.Field(8, BondType.List, BondCompact.Optional(BondType.Struct,
            value.SessionDetails is null ? null : BondCompact.BondedFrame(value.SessionDetails))));
        fields.Add(BondCompact.Field(10, BondType.List, BondCompact.Optional(BondType.Struct,
            value.MatchSettings is null ? null : BondCompact.BondedFrame(value.MatchSettings))));
        fields.Add(BondCompact.Field(12, BondType.Struct, GuidWire.Fields(value.GameSessionGrainId)));
        if (value.GameSessionActivationNonce != 0)
        {
            fields.Add(BondCompact.Field(13, BondType.Int32, value.GameSessionActivationNonce));
        }

        return Wire(StateSubject, fields);
    }

    public static GameSessionState DecodeGameSessionState(byte[] data)
    {
        var fields = Message(data, StateSubject, [1, 5, 6, 7, 8, 10, 12, 13]);
        return new GameSessionState
        {
            State = (GameSessionStage)GuidWire.Get(fields, 1, BondType.Int32, -1),
            MultiplayerSessionReference = NullableStruct(fields, 5) is { } reference ? ReadReference(reference) : null,
            GrainError = NullableInt32(fields, 6),
            RejectionReason = NullableString(fields, 7),
            GameSessionGrainId = GuidWire.Read(GuidWire.Get(fields, 12, BondType.Struct, EmptyStruct())),
            SessionDetails = NullableStruct(fields, 8) is { } details ? BondCompact.OriginalOrEncoded(details) : null,
            MatchSettings = NullableStruct(fields, 10) is { } match ? BondCompact.OriginalOrEncoded(match) : null,
            GameSessionActivationNonce = GuidWire.Get(fields, 13, BondType.Int32, 0),
        };
    }

    private static WireStructValue ReferenceFields(SessionReference value)
    {
        var fields = new List<WireField>();
        if (value.Scid.Length > 0)
        {
            fields.Add(BondCompact.Field(0, BondType.String, WireText.Encode(value.Scid)));
        }

        if (value.Template.Length > 0)
        {
            fields.Add(BondCompact.Field(1, BondType.String, WireText.Encode(value.Template)));
        }

        if (value.Name.Length > 0)
        {
            fields.Add(BondCompact.Field(2, BondType.String, WireText.Encode(value.Name)));
        }

        return new WireStructValue([fields]);
    }

    private static SessionReference ReadReference(WireStructValue value)
    {
        var fields = GuidWire.Index(value.Layers[0], [0, 1, 2], "unrecovered wire field");
        return new SessionReference
        {
            Scid = WireText.Decode(GuidWire.Get<byte[]?>(fields, 0, BondType.String, Array.Empty<byte>())),
            Template = WireText.Decode(GuidWire.Get<byte[]?>(fields, 1, BondType.String, Array.Empty<byte>())),
            Name = WireText.Decode(GuidWire.Get<byte[]?>(fields, 2, BondType.String, Array.Empty<byte>())),
        };
    }

    private static Dictionary<int, WireField> Message(byte[] data, byte[] subject, int[] ids)
    {
        var layers = BondCompact.DecodeStruct(data);
        BondCompact.Require(layers.Count == 2, "wrong message layers");
        var baseFields = GuidWire.Index(layers[0], [0], "unrecovered wire field");
        BondCompact.Require(WireText.Decode(GuidWire.Get<byte[]?>(baseFields, 0, BondType.String, Array.Empty<byte>()))
            == WireText.Decode(subject), "wrong message subject");
        return GuidWire.Index(layers[1], ids, "unrecovered wire field");
    }

    private static byte[] Wire(byte[] subject, List<WireField> fields) =>
        BondCompact.EncodeStruct(
        [
            [BondCompact.Field(0, BondType.String, subject)],
            fields,
        ]);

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
