using AsarNexus.Contracts.Wire;

namespace AsarNexus.Contracts.Coop;

/// <summary>One node of the pinned Halo 5 campaign chain (playable mission or .bk2 cinematic slot).</summary>
public sealed record CampaignLevel(uint MapId, uint Mission, uint Sublevel, string Scenario, uint NextMapId)
{
    public bool IsTerminal => NextMapId == uint.MaxValue;

    public bool IsCinematic => CampaignCatalog.IsCinematicScenario(Scenario);

    public string SceneName
    {
        get
        {
            var slash = Scenario.LastIndexOf('/');
            return slash >= 0 ? Scenario[(slash + 1)..] : Scenario;
        }
    }
}

/// <summary>Playable mission target paired with its optional leading .bk2 cinematic node.</summary>
public sealed record CampaignMissionEntry(CampaignLevel Playable, CampaignLevel? Prelude);

/// <summary>Decoded campaign difficulty (0..3) and 16-bit engine GameSkull mask (0..0xFFFF).</summary>
public sealed record CampaignVariantOptions(
    int Difficulty,
    uint SkullMask,
    bool HasExplicitOptions)
{
    public string DifficultyName => CampaignCatalog.DifficultyNameFor(Difficulty);
}

/// <summary>
/// Pure in-memory 19-node Halo 5 1.1.31695.21 campaign chain (15 playable missions + 4 .bk2 cinematics)
/// and fail-closed variant/option codec (4 difficulties + 16 engine GameSkull bits including Blue=0xE8C3F103).
/// </summary>
public sealed class CampaignCatalog
{
    public const string BuiltInSnapshotId = "Halo5-1.1.31695.21";

    private const byte IntValueField = 1;
    private const byte BoolValueField = 4;

    public const uint DifficultyKey = 0x59461567u;
    public const int KnownSkullCount = 16;
    public const int ExpectedOptionCount = 1 + KnownSkullCount;
    public const uint AllKnownSkullsMask = 0xFFFFu;
    public const uint BlueSkullKey = 0xE8C3F103u;
    public const uint BlueSkullMask = 0x8000u;
    public const string DefaultVariantDefinition = "campaignnormal";

    /// <summary>
    /// Canonical Halo 5 <c>GameSkull</c> enum order (bits 0..15) matching native
    /// <c>ds+0x143C010</c> / <c>forge+0x147E220</c> and <c>variant + 154782</c>.
    /// </summary>
    public static IReadOnlyList<uint> KnownSkullKeys { get; } = Array.AsReadOnly(
    [
        0xAA52E902u, // 0: Iron        (0x0001)
        0xF439A3B8u, // 1: BlackEye    (0x0002)
        0x1E5BFE8Fu, // 2: ToughLuck   (0x0004)
        0x8BDFFD7Au, // 3: Catch       (0x0008)
        0x7AD915FEu, // 4: Fog         (0x0010)
        0xBD8B8E6Au, // 5: Famine      (0x0020)
        0xCDB3CD41u, // 6: Thunderstorm(0x0040)
        0x4D6D65B2u, // 7: Tilt        (0x0080)
        0x69BC7C5Cu, // 8: Mythic      (0x0100)
        0x1CC95B94u, // 9: Blind       (0x0200)
        0xFE2AC615u, // 10: Superman   (0x0400)
        0xA0CE877Fu, // 11: GruntBirthdayParty (0x0800)
        0xE21D92AEu, // 12: IWHBYD     (0x1000)
        0xEB5026FDu, // 13: Red        (0x2000)
        0x1E44B725u, // 14: Yellow     (0x4000)
        0xE8C3F103u, // 15: Blue       (0x8000)
    ]);

    public static IReadOnlyList<string> KnownSkullNames { get; } = Array.AsReadOnly(
    [
        "Iron",
        "BlackEye",
        "ToughLuck",
        "Catch",
        "Fog",
        "Famine",
        "Thunderstorm",
        "Tilt",
        "Mythic",
        "Blind",
        "Superman",
        "GruntBirthdayParty",
        "IWHBYD",
        "Red",
        "Yellow",
        "Blue",
    ]);

    private static readonly Dictionary<uint, int> SkullBitByKey = BuildSkullBitMap();

    private readonly Dictionary<uint, CampaignLevel> byMapId;
    private readonly Dictionary<string, CampaignLevel> byScenario;
    private readonly Dictionary<string, CampaignLevel> bySceneName;
    private readonly Dictionary<int, CampaignMissionEntry> byMission;

    private CampaignCatalog(IReadOnlyList<CampaignLevel> levels, string snapshotId)
    {
        Levels = levels;
        PlayableLevels = Array.AsReadOnly(levels.Where(static level => !level.IsCinematic).ToArray());
        SnapshotId = snapshotId;
        byMapId = levels.ToDictionary(static level => level.MapId);
        byScenario = levels.ToDictionary(static level => level.Scenario, StringComparer.OrdinalIgnoreCase);
        bySceneName = levels.ToDictionary(static level => level.SceneName, StringComparer.OrdinalIgnoreCase);

        byMission = new Dictionary<int, CampaignMissionEntry>();
        foreach (var group in levels.GroupBy(static level => checked((int)level.Mission)))
        {
            var playable = group.Single(static level => !level.IsCinematic);
            var prelude = group.SingleOrDefault(static level => level.IsCinematic);
            if (prelude is not null && prelude.NextMapId != playable.MapId)
            {
                throw new InvalidOperationException($"Prelude {prelude.Scenario} does not link to {playable.Scenario}.");
            }

            byMission[group.Key] = new CampaignMissionEntry(playable, prelude);
        }
    }

    public static CampaignCatalog BuiltIn { get; } = CreateBuiltInCampaign();

    public IReadOnlyList<CampaignLevel> Levels { get; }

    public IReadOnlyList<CampaignLevel> PlayableLevels { get; }

    public string SnapshotId { get; }

    public static bool IsCinematicScenario(string? scenario) =>
        !string.IsNullOrWhiteSpace(scenario) &&
        scenario.StartsWith("levels/cinematics/", StringComparison.OrdinalIgnoreCase);

    public bool TryResolveByMapId(uint mapId, out CampaignLevel? level) =>
        byMapId.TryGetValue(mapId, out level);

    public CampaignLevel ResolveByMapId(uint mapId) =>
        byMapId.TryGetValue(mapId, out var level)
            ? level
            : throw new KeyNotFoundException($"MapId {mapId} is not part of snapshot {SnapshotId}.");

    public bool TryResolveByScenario(string? scenario, out CampaignLevel? level)
    {
        level = null;
        return !string.IsNullOrWhiteSpace(scenario) && byScenario.TryGetValue(scenario, out level);
    }

    public CampaignLevel ResolveByScenario(string scenario) =>
        TryResolveByScenario(scenario, out var level)
            ? level!
            : throw new KeyNotFoundException($"Scenario '{scenario}' is not part of snapshot {SnapshotId}.");

    public bool TryResolveBySceneName(string? sceneName, out CampaignLevel? level)
    {
        level = null;
        return !string.IsNullOrWhiteSpace(sceneName) && bySceneName.TryGetValue(sceneName, out level);
    }

    public bool TryResolveMissionEntry(int mission, out CampaignMissionEntry? entry) =>
        byMission.TryGetValue(mission, out entry);

    public CampaignMissionEntry ResolveMissionEntry(int mission) =>
        byMission.TryGetValue(mission, out var entry)
            ? entry
            : throw new ArgumentOutOfRangeException(nameof(mission), mission, $"Mission {mission} is outside 0..14.");

    /// <summary>
    /// Advances across any intermediate <c>cin_*</c> slots to the next playable mission,
    /// returning <c>null</c> after the terminal mission (<c>w3_innerworld</c>).
    /// </summary>
    public CampaignLevel? ResolveNextPlayable(CampaignLevel played)
    {
        ArgumentNullException.ThrowIfNull(played);
        var visited = new HashSet<uint> { played.MapId };
        var current = played;
        while (!current.IsTerminal)
        {
            if (!byMapId.TryGetValue(current.NextMapId, out var candidate) || !visited.Add(candidate.MapId))
            {
                return null;
            }

            if (!candidate.IsCinematic)
            {
                return candidate;
            }

            current = candidate;
        }

        return null;
    }

    public CampaignLevel? ResolveNextPlayable(string scenario) =>
        ResolveNextPlayable(ResolveByScenario(scenario));

    public void VerifyStandaloneManifest(DsStandaloneManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        VerifyRuntimeScenes(manifest.Scenes?.Select(static s => s is null ? default : (s.Name, s.Scenario, s.MapId, true)).ToArray());
    }

    public void VerifyOverlayManifest(DsOverlayManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        VerifyRuntimeScenes(manifest.Scenes?.Select(static s => s is null ? default : (s.Name, s.Scenario, s.MapId, true)).ToArray());
    }

    public void VerifyRuntimeScenes(IReadOnlyList<(string Name, string Scenario, uint MapId, bool Present)>? scenes)
    {
        if (scenes is null)
        {
            throw new InvalidDataException("DS_RUNTIME_SCENES_MISSING");
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenScenarios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenMapIds = new HashSet<uint>();
        var actualByScenario = new Dictionary<string, (string Name, string Scenario, uint MapId)>(StringComparer.OrdinalIgnoreCase);
        foreach (var scene in scenes)
        {
            if (!scene.Present || string.IsNullOrWhiteSpace(scene.Name) || string.IsNullOrWhiteSpace(scene.Scenario))
            {
                throw new InvalidDataException("DS_RUNTIME_SCENE_INVALID");
            }

            if (IsCinematicScenario(scene.Scenario))
            {
                throw new InvalidDataException($"DS_RUNTIME_CINEMATIC_UNSUPPORTED: {scene.Scenario}");
            }

            if (!seenNames.Add(scene.Name) || !seenScenarios.Add(scene.Scenario) || !seenMapIds.Add(scene.MapId))
            {
                throw new InvalidDataException($"DS_RUNTIME_SCENE_DUPLICATE: {scene.Scenario}");
            }

            actualByScenario[scene.Scenario] = (scene.Name, scene.Scenario, scene.MapId);
        }

        if (actualByScenario.Count != PlayableLevels.Count)
        {
            throw new InvalidDataException(
                $"DS_RUNTIME_CAMPAIGN_MISMATCH: expected {PlayableLevels.Count} playable scenes, found {actualByScenario.Count}.");
        }

        foreach (var expected in PlayableLevels)
        {
            if (!actualByScenario.TryGetValue(expected.Scenario, out var actual))
            {
                throw new InvalidDataException($"DS_RUNTIME_CAMPAIGN_MISSING: {expected.Scenario}");
            }

            if (actual.MapId != expected.MapId)
            {
                throw new InvalidDataException(
                    $"DS_RUNTIME_MAPID_MISMATCH: {expected.Scenario} expected MapId {expected.MapId}, found {actual.MapId}.");
            }
        }
    }

    public static string DifficultyNameFor(int difficulty) => difficulty switch
    {
        0 => "easy",
        1 => "normal",
        2 => "heroic",
        3 => "legendary",
        _ => throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "Difficulty must be 0..3."),
    };

    public static bool TryDifficultyName(int difficulty, out string difficultyName)
    {
        if (difficulty is >= 0 and <= 3)
        {
            difficultyName = DifficultyNameFor(difficulty);
            return true;
        }

        difficultyName = string.Empty;
        return false;
    }

    public static bool TryDifficultyCode(string? difficultyName, out int difficulty)
    {
        switch (difficultyName)
        {
            case "easy":
                difficulty = 0;
                return true;
            case "normal":
                difficulty = 1;
                return true;
            case "heroic":
                difficulty = 2;
                return true;
            case "legendary":
                difficulty = 3;
                return true;
            default:
                difficulty = 1;
                return false;
        }
    }

    /// <summary>
    /// Accepts empty/absent definitions (defaulted to <c>"campaignnormal"</c> on assembly),
    /// <c>"campaign"</c>, <c>"campaignnormal"</c>, and Score Attack <c>"campaignarcade"</c>.
    /// </summary>
    public static bool IsSupportedVariantDefinition(string? definition) =>
        string.IsNullOrEmpty(definition) ||
        string.Equals(definition, "campaign", StringComparison.Ordinal) ||
        string.Equals(definition, "campaignnormal", StringComparison.Ordinal) ||
        string.Equals(definition, "campaignarcade", StringComparison.Ordinal);

    public static string NormalizeVariantDefinition(string? definition)
    {
        if (!IsSupportedVariantDefinition(definition))
        {
            throw new ArgumentException($"Unsupported campaign variant definition '{definition}'.", nameof(definition));
        }

        return string.IsNullOrEmpty(definition) ? DefaultVariantDefinition : definition;
    }

    public static bool TryParseVariantOptions(byte[]? options, out CampaignVariantOptions parsed)
    {
        parsed = new CampaignVariantOptions(1, 0u, false);
        if (options is null)
        {
            return true;
        }

        try
        {
            var layers = BondCompact.DecodeStruct(options);
            if (layers.Count == 1 && layers[0].Count == 0)
            {
                return true;
            }

            if (!TryReadOptions(layers, out var decoded) || decoded.Count > ExpectedOptionCount)
            {
                return false;
            }

            if (decoded.Count == 0)
            {
                return true;
            }

            var difficulty = 1;
            var skullMask = 0u;
            foreach (var (key, option) in decoded)
            {
                if (key == DifficultyKey)
                {
                    if (option.Field != IntValueField ||
                        option.Type != BondType.Int32 ||
                        option.Value is < 0 or > 3)
                    {
                        return false;
                    }

                    difficulty = checked((int)option.Value);
                    continue;
                }

                if (!SkullBitByKey.TryGetValue(key, out var skullBit) ||
                    option.Field != BoolValueField ||
                    option.Type != BondType.Bool ||
                    option.Value is not (0 or 1))
                {
                    return false;
                }

                if (option.Value != 0)
                {
                    skullMask |= 1u << skullBit;
                }
            }

            parsed = new CampaignVariantOptions(difficulty, skullMask, true);
            return true;
        }
        catch (WireException)
        {
            return false;
        }
    }

    public static bool IsNormalWithoutSkulls(byte[]? options) =>
        TryParseVariantOptions(options, out var parsed) && parsed.Difficulty == 1 && parsed.SkullMask == 0;

    public static byte[] BuildVariantOptions(int difficulty, uint skullMask)
    {
        if (difficulty is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "Difficulty must be 0..3.");
        }

        if ((skullMask & ~AllKnownSkullsMask) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skullMask), skullMask, "SkullMask must fit bits 0..15.");
        }

        static WireStructValue Option(uint key, byte valueFieldId, byte elementType, object value) =>
            new(
            [
                [
                    BondCompact.Field(0, BondType.Struct, new WireStructValue([[BondCompact.Field(0, BondType.Int32, unchecked((int)key))]])),
                    BondCompact.Field(1, BondType.Struct, new WireStructValue([[BondCompact.Field(valueFieldId, BondType.List, new WireList(elementType, [value]))]])),
                ],
            ]);

        var list = new List<object?>(ExpectedOptionCount)
        {
            Option(DifficultyKey, IntValueField, BondType.Int32, difficulty),
        };
        for (var bit = 0; bit < KnownSkullKeys.Count; bit++)
        {
            list.Add(Option(KnownSkullKeys[bit], BoolValueField, BondType.Bool, (skullMask & (1u << bit)) != 0));
        }

        return BondCompact.EncodeStruct(
        [
            [],
            [
                BondCompact.Field(0, BondType.Struct, new WireStructValue(
                [
                    [
                        BondCompact.Field(0, BondType.Struct, new WireStructValue([[]])),
                        BondCompact.Field(2, BondType.List, new WireList(BondType.Struct, list)),
                    ],
                ])),
            ],
        ]);
    }

    private static bool TryReadOptions(
        List<List<WireField>> layers,
        out Dictionary<uint, (int Field, byte Type, long Value)> options)
    {
        options = new Dictionary<uint, (int, byte, long)>();
        if (layers.Count != 2 || layers[0].Count != 0 || layers[1].Count != 1)
        {
            return false;
        }

        if (!TryStruct(layers[1][0], 0, out var body) || body.Count != 2)
        {
            return false;
        }

        if (!TryStruct(body[0], 0, out var reserved) || reserved.Count != 0)
        {
            return false;
        }

        if (body[1] is not { Id: 2, Type: BondType.List, Value: WireList { ElementType: BondType.Struct } list })
        {
            return false;
        }

        foreach (var element in list.Values)
        {
            if (element is not WireStructValue { Layers.Count: 1 } option || option.Layers[0].Count != 2)
            {
                return false;
            }

            if (!TryStruct(option.Layers[0][0], 0, out var key) ||
                key is not [{ Id: 0, Type: BondType.Int32, Value: int hash }])
            {
                return false;
            }

            if (!TryStruct(option.Layers[0][1], 1, out var value) || value.Count != 1)
            {
                return false;
            }

            if (value[0] is not { Type: BondType.List, Value: WireList { Values.Count: 1 } single })
            {
                return false;
            }

            long scalar;
            switch (single.ElementType, single.Values[0])
            {
                case (BondType.Int32, int number):
                    scalar = number;
                    break;
                case (BondType.Bool, bool flag):
                    scalar = flag ? 1 : 0;
                    break;
                default:
                    return false;
            }

            if (!options.TryAdd(unchecked((uint)hash), (value[0].Id, single.ElementType, scalar)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryStruct(WireField field, int id, out List<WireField> fields)
    {
        fields = [];
        if (field is not { Type: BondType.Struct, Value: WireStructValue { Layers.Count: 1 } value } || field.Id != id)
        {
            return false;
        }

        fields = value.Layers[0];
        return true;
    }

    private static Dictionary<uint, int> BuildSkullBitMap()
    {
        var map = new Dictionary<uint, int>(KnownSkullKeys.Count);
        for (var i = 0; i < KnownSkullKeys.Count; i++)
        {
            map.Add(KnownSkullKeys[i], i);
        }

        return map;
    }

    private static CampaignCatalog CreateBuiltInCampaign()
    {
        CampaignLevel[] levels =
        [
            new(158432u, 0u, 0u, "levels/campaignworld030/w3_halsey/w3_halsey", 1453154147u),
            new(1453154147u, 1u, 0u, "levels/cinematics/cin_030/cin_030", 2362033u),
            new(2362033u, 1u, 1u, "levels/campaignworld040/w4_station/w4_station", 3323466730u),
            new(3323466730u, 2u, 0u, "levels/cinematics/cin_060/cin_060", 4198816u),
            new(4198816u, 2u, 1u, "levels/campaignworld010/w1_meridian/w1_meridian", 4309647u),
            new(4309647u, 3u, 0u, "levels/campaignworld010/w1_miningtown/w1_miningtown", 4199692u),
            new(4199692u, 4u, 0u, "levels/campaignworld010/w1_unconfirmed_reports/w1_unconfirmed_reports", 193574u),
            new(193574u, 5u, 0u, "levels/campaignworld010/w1_evacuation/w1_evacuation", 1496944548u),
            new(1496944548u, 6u, 0u, "levels/cinematics/cin_110/cin_110", 158874u),
            new(158874u, 6u, 1u, "levels/campaignworld030/w3_builder/w3_builder", 1601191485u),
            new(1601191485u, 7u, 0u, "levels/cinematics/cin_120/cin_120", 558531u),
            new(558531u, 7u, 1u, "levels/campaignworld020/w2_grotto/w2_grotto", 4143105u),
            new(4143105u, 8u, 0u, "levels/campaignworld020/w2_campsite/w2_campsite", 4142841u),
            new(4142841u, 9u, 0u, "levels/campaignworld020/w2_plateau/w2_plateau", 4316546u),
            new(4316546u, 10u, 0u, "levels/campaignworld020/w2_campsite_return/w2_campsite_return", 69764u),
            new(69764u, 11u, 0u, "levels/campaignworld020/w2_tsunami/w2_tsunami", 3762540u),
            new(3762540u, 12u, 0u, "levels/campaignworld030/w3_arrival/w3_arrival", 157705u),
            new(157705u, 13u, 0u, "levels/campaignworld030/w3_citadel/w3_citadel", 3771230u),
            new(3771230u, 14u, 0u, "levels/campaignworld030/w3_innerworld/w3_innerworld", uint.MaxValue),
        ];

        if (levels.Length != 19 ||
            levels.Count(static l => l.IsCinematic) != 4 ||
            levels.Count(static l => !l.IsCinematic) != 15 ||
            !levels[^1].IsTerminal)
        {
            throw new InvalidOperationException("BuiltIn campaign topology integrity check failed.");
        }

        var mapIds = new HashSet<uint>();
        var missions = new HashSet<(uint Mission, uint Sublevel)>();
        for (var i = 0; i < levels.Length; i++)
        {
            if (!mapIds.Add(levels[i].MapId) || !missions.Add((levels[i].Mission, levels[i].Sublevel)))
            {
                throw new InvalidOperationException($"Duplicate BuiltIn campaign identity at index {i}.");
            }

            if (i < levels.Length - 1 && levels[i].NextMapId != levels[i + 1].MapId)
            {
                throw new InvalidOperationException($"Broken BuiltIn campaign chain at index {i}.");
            }
        }

        return new CampaignCatalog(Array.AsReadOnly(levels), BuiltInSnapshotId);
    }
}
