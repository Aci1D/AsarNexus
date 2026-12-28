namespace AsarNexus.Contracts.Wire;

/// <summary>
/// <c>CampaignClientState</c>, derived from the empty <c>CampaignClientDataBase</c>.
/// The embedded game variant stays bonded data owned by the native variant system.
/// </summary>
public sealed class CampaignClientState
{
    public int? MissionId { get; set; }

    public string? GameVariantDefinition { get; set; }

    /// <summary>Bonded variant frame; canonicalized on write, preserved via OriginalFrame on transform.</summary>
    public byte[]? GameVariantOptions { get; set; }

    public byte? CampaignSlotId { get; set; }

    /// <summary>Active zone set name; empty string is a native engine constant for co-op resume.</summary>
    public string? ActiveZoneSet { get; set; }

    public int? LevelOffset { get; set; }

    public uint? SaveGameVersion { get; set; }

    public string? CoreSaveLocalOverride { get; set; }
}

public static class ForgeCampaignCodec
{
    public const string DefaultVariantDefinition = "campaignnormal";

    public static CampaignClientState DefaultCampaignClientState() => new()
    {
        MissionId = null,
        GameVariantDefinition = string.Empty,
        GameVariantOptions = BondCompact.EncodeStruct([new List<WireField>()]),
        CampaignSlotId = null,
        ActiveZoneSet = string.Empty,
        LevelOffset = null,
        SaveGameVersion = null,
        CoreSaveLocalOverride = string.Empty,
    };

    public static byte[] EncodeCampaignClientState(CampaignClientState value)
    {
        var fields = new List<WireField>();
        AddInteger(fields, 0, value.MissionId);
        AddNullableText(fields, 1, value.GameVariantDefinition);
        fields.Add(BondCompact.Field(2, BondType.List, BondCompact.Optional(BondType.Struct,
            value.GameVariantOptions is null ? null : new WireStructValue(BondCompact.DecodeStruct(value.GameVariantOptions)))));
        if (value.CampaignSlotId is not null)
        {
            fields.Add(BondCompact.Field(3, BondType.UInt8, value.CampaignSlotId.Value));
        }

        AddNullableText(fields, 4, value.ActiveZoneSet);
        AddInteger(fields, 5, value.LevelOffset);
        if (value.SaveGameVersion is not null)
        {
            fields.Add(BondCompact.Field(6, BondType.UInt32, value.SaveGameVersion.Value));
        }

        AddNullableText(fields, 7, value.CoreSaveLocalOverride);
        return BondCompact.EncodeStruct([new List<WireField>(), fields]);
    }

    public static CampaignClientState DecodeCampaignClientState(byte[] body)
    {
        var layers = BondCompact.DecodeStruct(body);
        BondCompact.Require(layers.Count == 2 && layers[0].Count == 0 && layers[1].All(static field => field.Id <= 7),
            "wrong campaign structure");
        var map = layers[1].ToDictionary(static field => field.Id, static field => field);
        return new CampaignClientState
        {
            MissionId = ReadInteger(map, 0, BondType.Int32) as int?,
            GameVariantDefinition = ReadNullableText(map, 1),
            GameVariantOptions = ReadBonded(map, 2),
            CampaignSlotId = ReadInteger(map, 3, BondType.UInt8) as byte?,
            ActiveZoneSet = ReadNullableText(map, 4),
            LevelOffset = ReadInteger(map, 5, BondType.Int32) as int?,
            SaveGameVersion = ReadInteger(map, 6, BondType.UInt32) as uint?,
            CoreSaveLocalOverride = ReadNullableText(map, 7),
        };
    }

    /// <summary>
    /// Updates <c>MissionId</c> (field 0) and/or <c>LevelOffset</c> (field 5) while keeping all
    /// untouched fields and nested bonded <c>GameVariantOptions</c> bytes verbatim.
    /// </summary>
    public static byte[] UpdateSelection(byte[] body, int? missionId = null, int? levelOffset = null)
    {
        _ = DecodeCampaignClientState(body);
        var layers = BondCompact.DecodeStruct(body);
        var preserved = layers[1]
            .Select(static field => new WireField(field.Id, field.Type, PreserveStructFrames(field.Value)))
            .ToList();
        if (missionId is { } mission)
        {
            UpsertInt32Field(preserved, 0, mission);
        }

        if (levelOffset is { } offset)
        {
            UpsertInt32Field(preserved, 5, offset);
        }

        layers[1] = preserved;
        return BondCompact.EncodeStruct(layers);
    }

    /// <summary>
    /// Advances campaign selection to the next mission for fresh co-op progression: updates
    /// <c>MissionId</c> (0) and <c>LevelOffset</c> (5), preserves <c>GameVariantDefinition</c> (1)
    /// and bonded <c>GameVariantOptions</c> (2) verbatim, and clears save-resume fields
    /// (<c>CampaignSlotId</c> (3), <c>ActiveZoneSet</c> (4), <c>SaveGameVersion</c> (6)).
    /// </summary>
    public static byte[] AdvanceToMission(byte[] body, int missionId, int levelOffset)
    {
        _ = DecodeCampaignClientState(body);
        var layers = BondCompact.DecodeStruct(body);
        var preserved = layers[1]
            .Where(static field => field.Id is not (3 or 6))
            .Select(static field => new WireField(field.Id, field.Type, PreserveStructFrames(field.Value)))
            .ToList();
        UpsertInt32Field(preserved, 0, missionId);
        UpsertField(preserved, BondCompact.Field(4, BondType.List, BondCompact.Optional(BondType.String, string.Empty)));
        UpsertInt32Field(preserved, 5, levelOffset);
        layers[1] = preserved;
        return BondCompact.EncodeStruct(layers);
    }

    /// <summary>
    /// Ensures field 1 (<c>GameVariantDefinition</c>) is populated when absent or empty,
    /// preserving any existing non-empty definition such as <c>"campaignnormal"</c>,
    /// <c>"campaignarcade"</c>, or <c>"campaign"</c> and untouched bonded frames verbatim.
    /// </summary>
    public static byte[] EnsureVariantDefinition(byte[] body, string defaultDefinition = DefaultVariantDefinition)
    {
        if (string.IsNullOrEmpty(defaultDefinition))
        {
            throw new ArgumentException("Variant definition must be non-empty.", nameof(defaultDefinition));
        }

        var decoded = DecodeCampaignClientState(body);
        if (!string.IsNullOrEmpty(decoded.GameVariantDefinition))
        {
            return body;
        }

        var layers = BondCompact.DecodeStruct(body);
        var preserved = layers[1]
            .Select(static field => new WireField(field.Id, field.Type, PreserveStructFrames(field.Value)))
            .ToList();
        UpsertField(preserved, BondCompact.Field(1, BondType.List, BondCompact.Optional(BondType.String, defaultDefinition)));
        layers[1] = preserved;
        return BondCompact.EncodeStruct(layers);
    }

    private static void UpsertInt32Field(List<WireField> fields, int id, int value) =>
        UpsertField(fields, BondCompact.Field(id, BondType.Int32, value));

    private static void UpsertField(List<WireField> fields, WireField updated)
    {
        var existing = fields.FindIndex(field => field.Id == updated.Id);
        if (existing >= 0)
        {
            fields[existing] = updated;
            return;
        }

        var insertAt = fields.FindIndex(field => field.Id > updated.Id);
        if (insertAt < 0)
        {
            fields.Add(updated);
        }
        else
        {
            fields.Insert(insertAt, updated);
        }
    }

    private static object? PreserveStructFrames(object? value) => value switch
    {
        WireStructValue structure => new WireStructValue(
            structure.Layers,
            structure.CopyOriginalFrame(),
            preserveOriginalFrame: structure.OriginalFrame is not null),
        WireList list => new WireList(list.ElementType, list.Values.Select(PreserveStructFrames)),
        WireMap map => new WireMap(map.KeyType, map.ValueType,
            map.Entries.Select(static entry => (PreserveStructFrames(entry.Key), PreserveStructFrames(entry.Value)))),
        _ => value,
    };

    private static void AddInteger(List<WireField> fields, int id, object? value)
    {
        if (value is null)
        {
            return;
        }

        var (type, token) = id switch
        {
            0 => (BondType.Int32, (object)(int)value),
            3 => (BondType.UInt8, (byte)value),
            5 => (BondType.Int32, (object)(int)value),
            6 => (BondType.UInt32, (object)(uint)value),
            _ => throw new WireException("unknown campaign field"),
        };
        fields.Add(BondCompact.Field(id, type, token));
    }

    private static void AddNullableText(List<WireField> fields, int id, string? value) =>
        fields.Add(BondCompact.Field(id, BondType.List, BondCompact.Optional(BondType.String, value)));

    private static object? ReadInteger(Dictionary<int, WireField> map, int id, byte type)
    {
        if (!map.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == type, "wrong campaign integer type");
        return field.Value;
    }

    private static string? ReadNullableText(Dictionary<int, WireField> map, int id)
    {
        if (!map.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList
            && ((WireList)field.Value!).ElementType == BondType.String
            && ((WireList)field.Value!).Values.Count <= 1, "invalid campaign nullable");
        var list = (WireList)field.Value!;
        return list.Values.Count == 0 ? null : WireText.Decode((byte[]?)list.Values[0]);
    }

    private static byte[]? ReadBonded(Dictionary<int, WireField> map, int id)
    {
        if (!map.TryGetValue(id, out var field))
        {
            return null;
        }

        BondCompact.Require(field.Type == BondType.List && field.Value is WireList
            && ((WireList)field.Value!).ElementType == BondType.Struct
            && ((WireList)field.Value!).Values.Count <= 1, "invalid campaign nullable");
        var list = (WireList)field.Value!;
        return list.Values.Count == 0 ? null : BondCompact.EncodeStruct(((WireStructValue)list.Values[0]!).Layers);
    }
}
