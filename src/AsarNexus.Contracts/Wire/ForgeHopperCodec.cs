namespace AsarNexus.Contracts.Wire;

/// <summary>Native OnlineUriReference, independent of URI authority registration.</summary>
public sealed record OnlineUriReference(
    string AuthorityId = "", string Path = "", string? QueryString = null,
    string RetryPolicyId = "", string TopicName = "", int AcknowledgementTypeId = 0,
    bool AuthenticationLifetimeExtensionSupported = false);

public sealed record HopperUiEntry(OnlineUriReference DefinitionLink, string HopperId, byte[]? GameStartError = null);

/// <summary>Presence is significant: null collection means no update; empty is a published empty collection.</summary>
public sealed record HopperCollection(IReadOnlyList<HopperUiEntry> Hoppers);

/// <summary>Corinth RuntimeSchema <c>HopperCollection</c> and <c>OnlineUriReference</c> codec.</summary>
public static class ForgeHopperCodec
{
    private static readonly WireRecordType Uri = new(
    [
        WireRecordType.Scalar(0, "authorityId", new StringScalar(), ""),
        WireRecordType.Scalar(1, "path", new StringScalar(), ""),
        WireRecordType.Nullable(2, "queryString", new StringScalar()),
        WireRecordType.Scalar(3, "retryPolicyId", new StringScalar(), ""),
        WireRecordType.Scalar(4, "topicName", new StringScalar(), ""),
        WireRecordType.Scalar(5, "acknowledgementTypeId", new Int32Scalar(), 0),
        WireRecordType.Scalar(6, "authenticationLifetimeExtensionSupported", new BoolScalar(), false),
    ]);

    public static byte[] EncodeOnlineUriReference(OnlineUriReference value) =>
        BondCompact.EncodeStruct(UriFields(value).Layers);

    public static OnlineUriReference DecodeOnlineUriReference(byte[] body) =>
        ReadUri(new WireStructValue(BondCompact.DecodeStruct(body)));

    public static byte[] Encode(HopperCollection value) => BondCompact.EncodeStruct(Fields(value).Layers);

    public static HopperCollection Decode(byte[] body) => Read(new WireStructValue(BondCompact.DecodeStruct(body)));

    internal static WireStructValue UriFields(OnlineUriReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(Uri.Write(new WireObject
        {
            ["authorityId"] = value.AuthorityId,
            ["path"] = value.Path,
            ["queryString"] = value.QueryString,
            ["retryPolicyId"] = value.RetryPolicyId,
            ["topicName"] = value.TopicName,
            ["acknowledgementTypeId"] = value.AcknowledgementTypeId,
            ["authenticationLifetimeExtensionSupported"] = value.AuthenticationLifetimeExtensionSupported,
        }));
    }

    internal static OnlineUriReference ReadUri(WireStructValue value)
    {
        var uri = Uri.Read(value.Layers);
        return new(uri.Get<string>("authorityId")!, uri.Get<string>("path")!, uri.Get<string>("queryString"),
            uri.Get<string>("retryPolicyId")!, uri.Get<string>("topicName")!,
            uri.Get<int>("acknowledgementTypeId"), uri.Get<bool>("authenticationLifetimeExtensionSupported"));
    }

    internal static WireStructValue Fields(HopperCollection value)
    {
        ArgumentNullException.ThrowIfNull(value);
        BondCompact.Require(value.Hoppers is not null && value.Hoppers.Count <= BondCompact.MaxItems, "invalid hopper collection");
        var entries = value.Hoppers!.Select(static entry =>
        {
            BondCompact.Require(entry is not null, "invalid hopper entry");
            var fields = new List<WireField>
            {
                BondCompact.Field(1, BondType.Struct, UriFields(entry!.DefinitionLink)),
            };
            if (entry.GameStartError is not null)
            {
                var error = new WireStructValue(BondCompact.DecodeStruct(entry.GameStartError));
                ValidateError(error);
                fields.Add(BondCompact.Field(2, BondType.List, BondCompact.Optional(BondType.Struct, error)));
            }

            fields.Add(BondCompact.Field(3, BondType.Struct, GuidWire.Fields(entry.HopperId)));
            return (object?)new WireStructValue([fields]);
        }).ToArray();
        var collection = new List<WireField>();
        if (entries.Length != 0)
        {
            collection.Add(BondCompact.Field(0, BondType.List, new WireList(BondType.Struct, entries)));
        }

        return new([collection]);
    }

    internal static HopperCollection Read(WireStructValue value)
    {
        var fields = Index(value, [0]);
        if (!fields.TryGetValue(0, out var field))
        {
            return new(Array.Empty<HopperUiEntry>());
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList { ElementType: BondType.Struct },
            "invalid hopper list");
        var list = (WireList)field.Value!;
        var entries = list.Values.Select(static token =>
        {
            BondCompact.Require(token is WireStructValue, "invalid hopper entry");
            var entry = Index((WireStructValue)token!, [1, 2, 3]);
            var uri = GuidWire.Get(entry, 1, BondType.Struct, Empty());
            var id = GuidWire.Read(GuidWire.Get(entry, 3, BondType.Struct, Empty()));
            byte[]? error = null;
            if (entry.TryGetValue(2, out var errorField))
            {
                BondCompact.Require(errorField.Type == BondType.List && errorField.Value is WireList
                { ElementType: BondType.Struct, Values.Count: <= 1 }, "invalid optional hopper error");
                var optional = (WireList)errorField.Value!;
                if (optional.Values.Count != 0)
                {
                    BondCompact.Require(optional.Values[0] is WireStructValue, "invalid hopper error");
                    var structure = (WireStructValue)optional.Values[0]!;
                    ValidateError(structure);
                    error = BondCompact.EncodeStruct(structure.Layers);
                }
            }

            return new HopperUiEntry(ReadUri(uri), id, error);
        }).ToArray();
        return new(entries);
    }

    private static void ValidateError(WireStructValue value)
    {
        var fields = Index(value, [1, 2, 3, 4]);
        _ = GuidWire.Get(fields, 1, BondType.Int32, 1);
        _ = GuidWire.Get(fields, 4, BondType.Int32, -1);
        if (fields.TryGetValue(2, out var players))
        {
            BondCompact.Require(players.Type == BondType.Set && players.Value is WireList { ElementType: BondType.UInt64 },
                "invalid hopper error players");
        }

        if (fields.TryGetValue(3, out var parameters))
        {
            BondCompact.Require(parameters.Type == BondType.List && parameters.Value is WireList { ElementType: BondType.String },
                "invalid hopper error parameters");
        }
    }

    private static Dictionary<int, WireField> Index(WireStructValue value, int[] ids)
    {
        BondCompact.Require(value.Layers.Count == 1, "wrong hopper structure inheritance");
        return GuidWire.Index(value.Layers[0], ids, "unrecovered hopper field");
    }

    private static WireStructValue Empty() => new([new List<WireField>()]);
}

/// <summary>
/// Local custom-session hopper projected into <c>ArenaHoppers</c> (Field 22) once Forge has
/// joined its Party, matching native <c>asar::lobby_route::LocalHopperId</c>.
/// </summary>
public static class LocalHopperCatalog
{
    public const string HopperId = "123de4a1-4132-4aef-9ff5-b9a539b0510a";

    public const string AuthorityId = "lobby";

    public static string DefinitionPath(Guid party) => $"/h5pc/lobbies/{party:D}/hoppers/{HopperId}";

    /// <summary>Single-entry collection for a real Party GUID, or null without one.</summary>
    public static HopperCollection? For(Guid party) =>
        party == Guid.Empty
            ? null
            : new HopperCollection(
            [
                new HopperUiEntry(new OnlineUriReference(AuthorityId, DefinitionPath(party)), HopperId),
            ]);

    /// <summary>Single-entry collection for a canonical hyphenated Party GUID string, or null without one.</summary>
    public static HopperCollection? For(string? partyId) =>
        Guid.TryParseExact(partyId, "D", out var party) ? For(party) : null;
}
