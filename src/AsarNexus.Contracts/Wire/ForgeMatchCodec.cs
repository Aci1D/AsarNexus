namespace AsarNexus.Contracts.Wire;

/// <summary>
/// Corinth RuntimeSchema <c>MatchSettings</c>, <c>GameHostStateUpdate</c>,
/// <c>GameHostHeartbeatResponse</c> and <c>CampaignUiProperties</c>.
/// </summary>
public static class ForgeMatchCodec
{
    public static class GameHostActivity
    {
        public const int Campaign = 1;
        public const int Arena = 2;
        public const int CustomGame = 3;
        public const int Warzone = 4;
        public const int Forge = 5;
    }

    public static class GameHostState
    {
        public const int Initializing = 0;
        public const int MatchOver = 2;
        public const int ServerShutdown = 3;
        public const int PreGame = 4;
        public const int InGame = 5;
    }

    private static readonly WireScalar Text = new StringScalar();
    private static readonly WireScalar U64 = new UInt64StringScalar();
    private static readonly WireScalar GuidValue = new GuidScalar();
    private static readonly WireScalar Bonded = new BondedScalar();
    private static readonly WireScalar Bool = new BoolScalar();
    private static readonly WireScalar I32 = new Int32Scalar();
    private static readonly WireScalar I16 = new Int16Scalar();
    private static readonly WireScalar I64 = new Int64Scalar();
    private static readonly WireScalar U32 = new UInt32Scalar();
    private static readonly WireScalar U16 = new UInt16Scalar();
    private static readonly WireScalar U8 = new UInt8Scalar();
    private static readonly WireScalar Double = new DoubleScalar();

    private static readonly WireRecordType Uri = new(
    [
        WireRecordType.Scalar(0, "authorityId", Text, ""),
        WireRecordType.Scalar(1, "path", Text, ""),
        WireRecordType.Nullable(2, "queryString", Text),
        WireRecordType.Scalar(3, "retryPolicyId", Text, ""),
        WireRecordType.Scalar(4, "topicName", Text, ""),
        WireRecordType.Scalar(5, "acknowledgementTypeId", I32, 0),
        WireRecordType.Scalar(6, "authenticationLifetimeExtensionSupported", Bool, false),
    ]);

    private static readonly WireScalar UriValue = new RecordScalar(Uri);

    private static readonly WireRecordType Definition = new(
    [
        WireRecordType.Scalar(0, "name", Text, ""),
    ]);

    private static readonly WireScalar DefinitionValue = new RecordScalar(Definition);

    private static readonly WireRecordType ModuleStack = new(
    [
        WireRecordType.Scalar(0, "modules", new ListScalar(DefinitionValue), Array.Empty<object>()),
        WireRecordType.Fixed(1, "scenarioName", DefinitionValue, Definition.Defaults()),
        WireRecordType.Scalar(2, "version", U32, 0u),
        WireRecordType.Scalar(3, "scenarioGlobalId", I32, 0),
        WireRecordType.Scalar(4, "flavorSpecId", I64, 0L),
        WireRecordType.Scalar(5, "moduleSpecId", I64, 0L),
        WireRecordType.Fixed(6, "scenarioGuid", GuidValue, GuidWire.Zero),
        WireRecordType.Scalar(7, "moduleNames", new ListScalar(Text), Array.Empty<object>()),
    ]);

    private static readonly WireScalar ModuleStackValue = new RecordScalar(ModuleStack);

    private static readonly WireRecordType Member = new(
    [
        WireRecordType.Scalar(0, "xuid", U64, "0"),
        WireRecordType.Fixed(2, "partyId", GuidValue, GuidWire.Zero),
        WireRecordType.Maybe(3, "teamId", U16),
        WireRecordType.Maybe(4, "mmr", Double),
        WireRecordType.Scalar(5, "keyId", U8, (byte)0),
    ]);

    private static readonly WireRecordType HostMember = new(
    [
        WireRecordType.Scalar(0, "xuid", U64, "0"),
        WireRecordType.Maybe(1, "teamId", U16),
        WireRecordType.Scalar(3, "connectivity", I32, -1),
    ]);

    private static readonly RosterScalar MemberRoster = new(Member);
    private static readonly RosterScalar HostMemberRoster = new(HostMember);

    // GameHostHeartbeatResponse uses GameMemberInfo, not HostMemberInfo.
    private static readonly WireRecordType Heartbeat = new(
    [
        WireRecordType.Scalar(4, "gameRoster", MemberRoster, new RosterList()),
        WireRecordType.Scalar(5, "serviceRecovering", Bool, false),
        WireRecordType.Fixed(6, "matchId", GuidValue, GuidWire.Zero),
        WireRecordType.Scalar(7, "gameSessionActivationNonce", I32, 0),
    ]);

    private static readonly WireRecordType CampaignUi = new(
    [
        WireRecordType.Nullable(0, "clientData", Bonded),
        WireRecordType.Nullable(1, "gameStartError", Bonded),
    ]);

    private static readonly WireScalar CampaignUiValue = new RecordScalar(CampaignUi);

    private static readonly WireRecordType CampaignMission = new(
    [
        WireRecordType.Scalar(0, "campaignMissionNonce", I32, 0),
        WireRecordType.Fixed(1, "clientData", Bonded, BondCompact.EncodeStruct([new List<WireField>()])),
    ]);

    private static readonly WireScalar CampaignMissionValue = new RecordScalar(CampaignMission);

    private static readonly WireRecordType Reference = new(
    [
        WireRecordType.Scalar(0, "scid", Text, ""),
        WireRecordType.Scalar(1, "template", Text, ""),
        WireRecordType.Scalar(2, "name", Text, ""),
    ]);

    private static readonly WireScalar ReferenceValue = new RecordScalar(Reference);

    private static readonly WireRecordType Match = new(
    [
        WireRecordType.Fixed(2, "hopperLink", UriValue, Uri.Defaults()),
        WireRecordType.Fixed(3, "mapVariantLink", UriValue, Uri.Defaults()),
        WireRecordType.Fixed(4, "gameVariantLink", UriValue, Uri.Defaults()),
        WireRecordType.Nullable(5, "gameVariantOptions", Bonded),
        WireRecordType.Fixed(6, "moduleStack", ModuleStackValue, ModuleStack.Defaults()),
        WireRecordType.Scalar(7, "gameHostHeartbeatIntervalMs", U32, 0u),
        WireRecordType.Scalar(8, "gameRoster", MemberRoster, new RosterList()),
        WireRecordType.Scalar(9, "usingUnpublishedHoppers", Bool, false),
        WireRecordType.Nullable(14, "matchId", GuidValue),
        WireRecordType.Fixed(15, "hopperId", GuidValue, GuidWire.Zero),
        WireRecordType.Scalar(16, "encryptionType", I32, 0),
        WireRecordType.Maybe(17, "encryptionKey", new ByteListScalar()),
        WireRecordType.Scalar(18, "gameHostActivity", I32, GameHostActivity.Arena),
        WireRecordType.Scalar(19, "userWhoHitStart", U64, "0"),
        WireRecordType.Nullable(20, "campaignUi", CampaignUiValue),
        WireRecordType.Nullable(21, "mapVariantIdentity", Bonded),
        WireRecordType.Nullable(22, "gameVariantIdentity", Bonded),
        WireRecordType.Nullable(24, "clientBcryptKeyInfo", Bonded),
        WireRecordType.Nullable(25, "gameHostBcryptKeyInfo", Bonded),
        WireRecordType.Nullable(26, "ugcGameVariantIdentity", Bonded),
        WireRecordType.Scalar(27, "gameHostDatacenter", Text, ""),
    ]);

    private static readonly WireRecordType Host = new(
    [
        WireRecordType.Scalar(0, "state", I32, GameHostState.Initializing),
        WireRecordType.Nullable(1, "matchCompletedReason", I32),
        WireRecordType.Scalar(5, "joinInProgressVeto", Bool, false),
        WireRecordType.Scalar(6, "gameRoster", HostMemberRoster, new RosterList()),
        WireRecordType.Nullable(7, "gameSession", ReferenceValue),
        WireRecordType.Fixed(8, "matchId", GuidValue, GuidWire.Zero),
        WireRecordType.Scalar(9, "sandbox", Text, ""),
        WireRecordType.Nullable(11, "campaignMissionUpdate", CampaignMissionValue),
        WireRecordType.Fixed(12, "cellTelemetrySessionId", GuidValue, GuidWire.Zero),
        WireRecordType.Scalar(13, "sequenceId", I16, (short)-1),
        WireRecordType.Nullable(14, "shutdownReason", I32),
    ]);

    public static WireObject DefaultMatchSettings() => Match.Defaults();

    public static WireObject DefaultGameHostHeartbeatResponse() => Heartbeat.Defaults();

    public static byte[] EncodeGameHostHeartbeatResponse(WireObject value) => Heartbeat.Encode(value);

    public static WireObject DecodeGameHostHeartbeatResponse(byte[] body) => Heartbeat.Decode(body);

    public static byte[] EncodeMatchSettings(WireObject value) => Match.Encode(value);

    public static WireObject DecodeMatchSettings(byte[] body) => Match.Decode(body);

    public static WireObject DefaultGameHostStateUpdate() => Host.Defaults();

    public static byte[] EncodeGameHostStateUpdate(WireObject value) => Host.Encode(value);

    public static WireObject DecodeGameHostStateUpdate(byte[] body) => Host.Decode(body);

    /// <summary>CampaignUi wire value: <c>clientData</c> and <c>gameStartError</c> frames.</summary>
    public static WireObject NewCampaignUi(byte[]? clientData, byte[]? gameStartError) => new()
    {
        ["clientData"] = clientData,
        ["gameStartError"] = gameStartError,
    };

    public static byte[] EncodeCampaignUiProperties(WireObject value) => CampaignUi.Encode(value);

    public static WireObject DecodeCampaignUiProperties(byte[] body) => CampaignUi.Decode(body);

    public static byte[]? CampaignUiClientData(WireObject value) => value.Get<byte[]>("clientData");

    public static byte[]? CampaignUiGameStartError(WireObject value) => value.Get<byte[]>("gameStartError");
}
