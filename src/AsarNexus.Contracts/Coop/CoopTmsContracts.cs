using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AsarNexus.Contracts.Coop;

/// <summary>
/// Frozen co-op Title Managed Storage (TMS) constants isolating slots 5..9 from solo WGS slots 0..4.
/// </summary>
public static class CoopTmsConstants
{
    public const string ServerScid = "1370999b-fca2-4c53-8ec5-73493bcb67e5";
    public const string ClientScid = "e51a0100-805a-4b6c-b777-5d492db37aec";
    public const string SavePrefix = "thunderhead_campaign_saves/";
    public const int FirstCoopSlotId = 5;
    public const int LastCoopSlotId = 9;
    public const int MaxChunkBytes = 4 * 1024 * 1024;
    public const int MaxTotalBytes = 16 * 1024 * 1024;
    public const int PeerSyncFrameBytes = 32 * 1024;
    public const int DefaultSaveGameVersion = 19;
    public const int MaxActiveZoneSetLength = 256;

    private static readonly (int SlotId, string RelativePath)[] CanonicalSlots =
    [
        (5, "Auto/Campaign.gs"),
        (6, "Auto/Challenge.gs"),
        (7, "Save/Campaign/Slot0.gs"),
        (8, "Save/Campaign/Slot1.gs"),
        (9, "Save/Campaign/Slot2.gs"),
    ];

    public static IReadOnlyList<(int SlotId, string RelativePath)> AllCanonicalSlots => CanonicalSlots;

    public static string PipeName(int pid, ulong creation) => $"asarnexus-ds-tms-{pid}-{creation}";

    public static bool TryValidateXuid(string? xuid, out ulong parsedXuid, out string canonicalXuid)
    {
        parsedXuid = 0;
        canonicalXuid = string.Empty;
        if (string.IsNullOrWhiteSpace(xuid))
        {
            return false;
        }

        var trimmed = xuid.Trim();
        if (!ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value == 0)
        {
            return false;
        }

        parsedXuid = value;
        canonicalXuid = value.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    public static bool TryNormalizeScid(string? scid, out string canonicalScid)
    {
        canonicalScid = string.Empty;
        if (string.IsNullOrWhiteSpace(scid) || !Guid.TryParseExact(scid.Trim(), "D", out var parsed))
        {
            return false;
        }

        canonicalScid = parsed.ToString("D", CultureInfo.InvariantCulture).ToLowerInvariant();
        if (!string.Equals(canonicalScid, ServerScid, StringComparison.Ordinal) &&
            !string.Equals(canonicalScid, ClientScid, StringComparison.Ordinal))
        {
            canonicalScid = string.Empty;
            return false;
        }

        return true;
    }

    public static bool TryNormalizeSlotPath(string? rawPath, out int slotId, out string canonicalRelativePath)
    {
        slotId = 0;
        canonicalRelativePath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('?') || trimmed.Contains('#') || trimmed.StartsWith('/'))
        {
            return false;
        }

        if (trimmed.StartsWith(SavePrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[SavePrefix.Length..];
        }

        foreach (var (id, relativePath) in CanonicalSlots)
        {
            if (string.Equals(trimmed, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                slotId = id;
                canonicalRelativePath = relativePath;
                return true;
            }
        }

        return false;
    }

    public static bool TryGetSlotPath(int slotId, out string canonicalRelativePath)
    {
        foreach (var (id, relativePath) in CanonicalSlots)
        {
            if (id == slotId)
            {
                canonicalRelativePath = relativePath;
                return true;
            }
        }

        canonicalRelativePath = string.Empty;
        return false;
    }

    public static string FullClientContainerName(string canonicalRelativePath) => SavePrefix + canonicalRelativePath;
}

/// <summary>
/// Validation and canonical synthesis for Halo 5 <c>displayName</c> save metadata JSON:
/// <c>{"cl":&lt;int&gt;,"cm":&lt;int&gt;,"di":&lt;int&gt;,"is":"&lt;uint&gt;","sv":&lt;int&gt;,"zi":"&lt;str&gt;"}</c>.
/// Forge <c>0x1C5CB80</c> mandates <c>cm</c>, <c>cl</c>, and <c>di</c> (bare <c>{"sv":3}</c> is rejected);
/// both DS <c>0xE29F60</c> and Forge <c>0xA6B180</c> emit <c>"zi":""</c>, so empty <c>ActiveZoneSet</c> is valid.
/// </summary>
public static class CoopTmsMetadataJson
{
    public static bool TryParseDisplayNameJson(
        string? json,
        out CoopTmsSaveFields? fields,
        out string errorCode)
    {
        fields = null;
        errorCode = "TMS_METADATA_EMPTY";
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                errorCode = "TMS_METADATA_NOT_OBJECT";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            int? cm = null;
            int? cl = null;
            int? di = null;
            ushort skullMask = 0;
            var saveGameVersion = CoopTmsConstants.DefaultSaveGameVersion;
            var activeZoneSet = string.Empty;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    errorCode = "TMS_METADATA_DUPLICATE_KEY";
                    return false;
                }

                switch (property.Name)
                {
                    case "cm":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var mission) || mission < 0)
                        {
                            errorCode = "TMS_METADATA_INVALID_CM";
                            return false;
                        }

                        cm = mission;
                        break;

                    case "cl":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var levelOffset) || levelOffset < 0)
                        {
                            errorCode = "TMS_METADATA_INVALID_CL";
                            return false;
                        }

                        cl = levelOffset;
                        break;

                    case "di":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var difficulty) || difficulty is < 0 or > 3)
                        {
                            errorCode = "TMS_METADATA_INVALID_DI";
                            return false;
                        }

                        di = difficulty;
                        break;

                    case "is":
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            var rawMask = property.Value.GetString();
                            if (string.IsNullOrEmpty(rawMask) ||
                                !ushort.TryParse(rawMask, NumberStyles.None, CultureInfo.InvariantCulture, out skullMask))
                            {
                                errorCode = "TMS_METADATA_INVALID_IS";
                                return false;
                            }
                        }
                        else if (property.Value.ValueKind == JsonValueKind.Number)
                        {
                            if (!property.Value.TryGetUInt16(out skullMask))
                            {
                                errorCode = "TMS_METADATA_INVALID_IS";
                                return false;
                            }
                        }
                        else
                        {
                            errorCode = "TMS_METADATA_INVALID_IS";
                            return false;
                        }

                        break;

                    case "sv":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var sv) || sv <= 0)
                        {
                            errorCode = "TMS_METADATA_INVALID_SV";
                            return false;
                        }

                        saveGameVersion = sv;
                        break;

                    case "zi":
                        if (property.Value.ValueKind != JsonValueKind.String)
                        {
                            errorCode = "TMS_METADATA_INVALID_ZI";
                            return false;
                        }

                        activeZoneSet = property.Value.GetString() ?? string.Empty;
                        if (activeZoneSet.Length > CoopTmsConstants.MaxActiveZoneSetLength)
                        {
                            errorCode = "TMS_METADATA_ZI_TOO_LONG";
                            return false;
                        }

                        break;
                }
            }

            if (cm is null || cl is null || di is null)
            {
                errorCode = "TMS_METADATA_REQUIRED_FIELDS_MISSING";
                return false;
            }

            var canonical = SynthesizeDisplayNameJson(cm.Value, cl.Value, di.Value, skullMask, saveGameVersion, activeZoneSet);
            fields = new CoopTmsSaveFields(
                cm.Value,
                cl.Value,
                di.Value,
                skullMask,
                saveGameVersion,
                activeZoneSet,
                canonical);
            errorCode = string.Empty;
            return true;
        }
        catch (JsonException)
        {
            errorCode = "TMS_METADATA_MALFORMED_JSON";
            return false;
        }
    }

    public static string SynthesizeDisplayNameJson(
        int missionId,
        int levelOffset,
        int difficulty,
        ushort skullMask,
        int saveGameVersion = CoopTmsConstants.DefaultSaveGameVersion,
        string? activeZoneSet = "")
    {
        if (missionId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(missionId), missionId, "MissionId must be >= 0.");
        }

        if (levelOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(levelOffset), levelOffset, "LevelOffset must be >= 0.");
        }

        if (difficulty is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "Difficulty must be 0..3.");
        }

        if (saveGameVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(saveGameVersion), saveGameVersion, "SaveGameVersion must be > 0.");
        }

        var buffer = new ArrayBufferWriter<byte>(96);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("cl", levelOffset);
            writer.WriteNumber("cm", missionId);
            writer.WriteNumber("di", difficulty);
            writer.WriteString("is", skullMask.ToString(CultureInfo.InvariantCulture));
            writer.WriteNumber("sv", saveGameVersion);
            writer.WriteString("zi", activeZoneSet ?? string.Empty);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SynthesizeDisplayNameJson(CoopTmsSaveFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return SynthesizeDisplayNameJson(
            fields.MissionId,
            fields.LevelOffset,
            fields.Difficulty,
            fields.SkullMask,
            fields.SaveGameVersion,
            fields.ActiveZoneSet);
    }

    /// <summary>
    /// Returns validated metadata JSON if valid, or synthesizes canonical metadata from <paramref name="fallbackFields"/>.
    /// Never emits bare <c>{"sv":3}</c>.
    /// </summary>
    public static string ResolveOrSynthesizeDisplayNameJson(string? candidateJson, CoopTmsSaveFields? fallbackFields)
    {
        if (TryParseDisplayNameJson(candidateJson, out var parsed, out _))
        {
            return parsed!.ClientMetadataJson;
        }

        if (fallbackFields is not null)
        {
            return SynthesizeDisplayNameJson(fallbackFields);
        }

        throw new InvalidDataException("TMS_METADATA_REQUIRED_FIELDS_MISSING");
    }
}

public sealed record CoopTmsSaveFields(
    int MissionId,
    int LevelOffset,
    int Difficulty,
    ushort SkullMask,
    int SaveGameVersion,
    string ActiveZoneSet,
    string ClientMetadataJson);

public sealed record CoopTmsBlobMetadata(
    string Xuid,
    string Scid,
    int SlotId,
    string SlotPath,
    long SaveRevision,
    long TotalBytes,
    string Sha256Hex,
    DateTimeOffset UpdatedAtUtc,
    CoopTmsSaveFields? SaveFields = null);

public sealed record CoopTmsPutChunkRequest(
    string Xuid,
    string Scid,
    string SlotPath,
    string? TransactionId,
    long ChunkOffset,
    byte[] ChunkBytes,
    bool FinalBlock,
    string? ExpectedSha256Hex = null,
    string? DisplayNameJson = null,
    DateTimeOffset? ClientTimestampUtc = null);

public sealed record CoopTmsPutChunkResult(
    bool Accepted,
    bool Finalized,
    string? ContinuationToken,
    string TransactionId,
    long SaveRevision,
    long TotalBytes,
    string? Sha256Hex,
    CoopTmsBlobMetadata? Metadata);

public sealed record CoopTmsReadResult(
    bool Found,
    byte[] Payload,
    CoopTmsBlobMetadata? Metadata);

public sealed record CoopTmsResumeIntent(
    string LeaderXuid,
    int SlotId,
    string SlotPath,
    long SaveRevision,
    int SaveGameVersion,
    int MissionId,
    string ActiveZoneSet,
    int Difficulty,
    ushort SkullMask,
    string ExpectedSha256Hex,
    DateTimeOffset IssuedAtUtc,
    int LevelOffset = 0,
    string? Scid = null)
{
    /// <summary>
    /// Validates and canonicalizes a co-op resume intent. Explicitly permits <c>ActiveZoneSet == ""</c>
    /// to match native engine <c>"zi":""</c> output while rejecting null or out-of-range slots 0..4.
    /// </summary>
    public bool TryValidate(out CoopTmsResumeIntent? normalized, out string errorCode)
    {
        normalized = null;
        if (!CoopTmsConstants.TryValidateXuid(LeaderXuid, out _, out var canonicalLeader))
        {
            errorCode = "TMS_RESUME_XUID_INVALID";
            return false;
        }

        if (SlotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId ||
            !CoopTmsConstants.TryNormalizeSlotPath(SlotPath, out var slotFromPath, out var canonicalPath) ||
            slotFromPath != SlotId)
        {
            errorCode = "TMS_RESUME_SLOT_INVALID";
            return false;
        }

        if (SaveRevision <= 0 || SaveGameVersion <= 0 || MissionId < 0 || LevelOffset < 0 || Difficulty is < 0 or > 3)
        {
            errorCode = "TMS_RESUME_FIELDS_INVALID";
            return false;
        }

        if (ActiveZoneSet is null)
        {
            errorCode = "TMS_RESUME_ZONESET_NULL";
            return false;
        }

        if (ActiveZoneSet.Length > CoopTmsConstants.MaxActiveZoneSetLength)
        {
            errorCode = "TMS_RESUME_ZONESET_TOO_LONG";
            return false;
        }

        if (string.IsNullOrEmpty(ExpectedSha256Hex) ||
            ExpectedSha256Hex.Length != 64 ||
            !ExpectedSha256Hex.All(char.IsAsciiHexDigit))
        {
            errorCode = "TMS_RESUME_DIGEST_INVALID";
            return false;
        }

        string? sourceScid = null;
        if (Scid is not null && !CoopTmsConstants.TryNormalizeScid(Scid, out sourceScid))
        {
            errorCode = "TMS_RESUME_SCID_INVALID";
            return false;
        }
        normalized = this with
        {
            Scid = sourceScid,
            LeaderXuid = canonicalLeader,
            SlotPath = canonicalPath,
            ExpectedSha256Hex = ExpectedSha256Hex.ToUpperInvariant(),
        };
        errorCode = string.Empty;
        return true;
    }
}

public sealed record CoopTmsPeerManifest(
    string TransferId,
    string TargetXuid,
    string Scid,
    int SlotId,
    string SlotPath,
    long SaveRevision,
    long TotalBytes,
    string Sha256Hex,
    DateTimeOffset UpdatedAtUtc,
    CoopTmsSaveFields? SaveFields = null);

public sealed record CoopTmsPeerChunkFrame(
    string TransferId,
    string TargetXuid,
    string Scid,
    int SlotId,
    string SlotPath,
    long SaveRevision,
    long Offset,
    long TotalBytes,
    string ExpectedSha256Hex,
    byte[] Data,
    bool IsLast,
    CoopTmsSaveFields? SaveFields = null,
    long? BaseSaveRevision = null);

public enum TmsClientMode : ushort
{
    Unknown = 0,
    LocalOnly = 2,
}

public sealed record TmsBridgeEventFact(
    TmsClientMode Mode,
    uint ErrorCode,
    uint IatInstalledMask,
    ulong ConfiguredXuid,
    uint DirtySlotMask,
    uint MetadataCalls,
    uint LoadCalls,
    uint SaveCalls,
    uint DeleteCalls,
    uint PassthroughCalls,
    uint RecheckCalls,
    uint RemountCalls,
    ulong LastSaveEpochMs);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CoopTmsSaveFields))]
[JsonSerializable(typeof(CoopTmsBlobMetadata))]
[JsonSerializable(typeof(CoopTmsResumeIntent))]
[JsonSerializable(typeof(CoopTmsPeerManifest))]
[JsonSerializable(typeof(CoopTmsPeerChunkFrame))]
public sealed partial class CoopTmsJsonContext : JsonSerializerContext;
