using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;

namespace AsarNexus.V2.Tests.Coop;

public static class CampaignCatalogSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.CampaignCatalog", "NineteenNodeTopologyAndCinematicSkip", NineteenNodeTopologyAndCinematicSkip);
        registry.Add("Coop.CampaignCatalog", "SeventeenOptionsAndBlueSkullRoundtrip", SeventeenOptionsAndBlueSkullRoundtrip);
        registry.Add("Coop.CampaignCatalog", "VariantGateFailClosedAndScoreAttack", VariantGateFailClosedAndScoreAttack);
    }

    private static void NineteenNodeTopologyAndCinematicSkip()
    {
        var catalog = CampaignCatalog.BuiltIn;
        TestAssert.Equal("Halo5-1.1.31695.21", catalog.SnapshotId, "Pinned snapshot ID");
        TestAssert.Equal(19, catalog.Levels.Count, "Total campaign nodes");
        TestAssert.Equal(15, catalog.PlayableLevels.Count, "Playable missions");
        TestAssert.Equal(4, catalog.Levels.Count(static l => l.IsCinematic), "Four .bk2 cinematic slots");

        var first = catalog.Levels[0];
        TestAssert.Equal(158432u, first.MapId, "First mission MapId");
        TestAssert.Equal("w3_halsey", first.SceneName, "First mission scene");
        var last = catalog.Levels[^1];
        TestAssert.Equal(3771230u, last.MapId, "Last mission MapId");
        TestAssert.Equal(14u, last.Mission, "Last mission index");
        TestAssert.True(last.IsTerminal, "Last mission is terminal");

        // Mission entry resolution & prelude pairing
        var missionsWithPrelude = new Dictionary<int, string>
        {
            [1] = "cin_030",
            [2] = "cin_060",
            [6] = "cin_110",
            [7] = "cin_120",
        };
        for (var mission = 0; mission < 15; mission++)
        {
            var entry = catalog.ResolveMissionEntry(mission);
            TestAssert.Equal((uint)mission, entry.Playable.Mission, $"Mission {mission} playable index");
            TestAssert.True(!entry.Playable.IsCinematic, $"Mission {mission} playable is non-cinematic");
            if (missionsWithPrelude.TryGetValue(mission, out var expectedPrelude))
            {
                TestAssert.True(entry.Prelude is not null && entry.Prelude.IsCinematic, $"Mission {mission} has prelude");
                TestAssert.Equal(expectedPrelude, entry.Prelude!.SceneName, $"Mission {mission} prelude name");
                TestAssert.Equal(entry.Playable.MapId, entry.Prelude.NextMapId, $"Mission {mission} prelude links to playable");
            }
            else
            {
                TestAssert.True(entry.Prelude is null, $"Mission {mission} has no prelude");
            }
        }

        TestAssert.True(!catalog.TryResolveMissionEntry(-1, out _), "Reject negative mission");
        TestAssert.True(!catalog.TryResolveMissionEntry(15, out _), "Reject mission 15");

        // ResolveByMapId & ResolveByScenario
        TestAssert.Equal("w4_station", catalog.ResolveByMapId(2362033u).SceneName, "ResolveByMapId w4_station");
        TestAssert.Equal(1453154147u, catalog.ResolveByScenario("levels/cinematics/cin_030/cin_030").MapId, "ResolveByScenario cin_030");

        // Walk full chain with ResolveNextPlayable skipping cin_030/060/110/120
        var visited = new List<string>();
        var cursor = first;
        while (cursor is not null)
        {
            TestAssert.True(!cursor.IsCinematic, $"Playable walk never lands on cinematic ({cursor.SceneName})");
            visited.Add(cursor.SceneName);
            cursor = catalog.ResolveNextPlayable(cursor);
        }

        TestAssert.Equal(15, visited.Count, "Full playable walk visits all 15 missions");
        TestAssert.Equal("w4_station", catalog.ResolveNextPlayable(first)?.SceneName, "w3_halsey skips cin_030 -> w4_station");
        TestAssert.Equal("w1_meridian",
            catalog.ResolveNextPlayable("levels/campaignworld040/w4_station/w4_station")?.SceneName,
            "w4_station skips cin_060 -> w1_meridian");
        TestAssert.Equal("w3_builder",
            catalog.ResolveNextPlayable("levels/campaignworld010/w1_evacuation/w1_evacuation")?.SceneName,
            "w1_evacuation skips cin_110 -> w3_builder");
        TestAssert.Equal("w2_grotto",
            catalog.ResolveNextPlayable("levels/campaignworld030/w3_builder/w3_builder")?.SceneName,
            "w3_builder skips cin_120 -> w2_grotto");
        TestAssert.True(catalog.ResolveNextPlayable(last) is null, "Terminal w3_innerworld yields null next");
    }

    private static void SeventeenOptionsAndBlueSkullRoundtrip()
    {
        TestAssert.Equal(17, CampaignCatalog.ExpectedOptionCount, "1 difficulty + 16 skulls");
        TestAssert.Equal(16, CampaignCatalog.KnownSkullKeys.Count, "16 known skull keys");
        TestAssert.Equal(16, CampaignCatalog.KnownSkullNames.Count, "16 known skull names");
        TestAssert.Equal(0xFFFFu, CampaignCatalog.AllKnownSkullsMask, "All 16 skull bits");
        TestAssert.Equal(0xE8C3F103u, CampaignCatalog.KnownSkullKeys[15], "Bit 15 is Blue skull hash 0xE8C3F103");
        TestAssert.Equal("Blue", CampaignCatalog.KnownSkullNames[15], "Bit 15 name is Blue");

        // All 4 difficulties + individual skull bit verification (bits 0..15)
        for (var difficulty = 0; difficulty <= 3; difficulty++)
        {
            var mask = 1u << (difficulty * 5); // bits 0, 5, 10, 15 (Blue)
            var encoded = CampaignCatalog.BuildVariantOptions(difficulty, mask);
            TestAssert.True(CampaignCatalog.TryParseVariantOptions(encoded, out var parsed),
                $"Parse difficulty {difficulty} mask 0x{mask:X4}");
            TestAssert.Equal(difficulty, parsed.Difficulty, "Roundtripped difficulty");
            TestAssert.Equal(mask, parsed.SkullMask, "Roundtripped skull mask");
            TestAssert.True(parsed.HasExplicitOptions, "Explicit options flagged");
        }

        // Full 16-skull mask 0xFFFFu + Blue-only 0x8000u
        foreach (var mask in new[] { 0u, CampaignCatalog.BlueSkullMask, CampaignCatalog.AllKnownSkullsMask })
        {
            var bytes = CampaignCatalog.BuildVariantOptions(3, mask);
            TestAssert.True(CampaignCatalog.TryParseVariantOptions(bytes, out var parsed), $"Parse 0x{mask:X4}");
            TestAssert.Equal(3, parsed.Difficulty, "Legendary difficulty");
            TestAssert.Equal("legendary", parsed.DifficultyName, "Legendary difficulty name");
            TestAssert.Equal(mask, parsed.SkullMask, $"Exact 16-bit mask 0x{mask:X4}");
        }

        // Verify each single skull bit 0..15 maps 1:1 to KnownSkullKeys[bit]
        for (var bit = 0; bit < 16; bit++)
        {
            var single = CampaignCatalog.BuildVariantOptions(1, 1u << bit);
            TestAssert.True(CampaignCatalog.TryParseVariantOptions(single, out var parsed), $"Parse bit {bit}");
            TestAssert.Equal(1u << bit, parsed.SkullMask, $"Engine GameSkull bit {bit} ({CampaignCatalog.KnownSkullNames[bit]})");
        }

        // Null / empty defaults to normal with no skulls
        TestAssert.True(CampaignCatalog.IsNormalWithoutSkulls(null), "Null options is normal without skulls");
        TestAssert.True(CampaignCatalog.IsNormalWithoutSkulls(BondCompact.EncodeStruct([new List<WireField>()])),
            "Empty struct options is normal without skulls");
    }

    private static void VariantGateFailClosedAndScoreAttack()
    {
        // Variant definition gate: accepts null/""/"campaign"/"campaignnormal"/"campaignarcade"
        foreach (var allowed in new string?[] { null, "", "campaign", "campaignnormal", "campaignarcade" })
        {
            TestAssert.True(CampaignCatalog.IsSupportedVariantDefinition(allowed), $"Supported definition '{allowed}'");
        }

        TestAssert.Equal("campaignnormal", CampaignCatalog.NormalizeVariantDefinition(null), "Null normalizes to campaignnormal");
        TestAssert.Equal("campaignnormal", CampaignCatalog.NormalizeVariantDefinition(""), "Empty normalizes to campaignnormal");
        TestAssert.Equal("campaignarcade", CampaignCatalog.NormalizeVariantDefinition("campaignarcade"), "Preserves campaignarcade");

        foreach (var rejected in new[] { " ", "CampaignNormal", "CAMPAIGN", "arena", "custom", "warzone" })
        {
            TestAssert.True(!CampaignCatalog.IsSupportedVariantDefinition(rejected), $"Rejects definition '{rejected}'");
        }

        // Out-of-range builder arguments fail closed
        AssertOutOfRange(() => CampaignCatalog.BuildVariantOptions(-1, 0), "Negative difficulty");
        AssertOutOfRange(() => CampaignCatalog.BuildVariantOptions(4, 0), "Difficulty > 3");
        AssertOutOfRange(() => CampaignCatalog.BuildVariantOptions(1, 0x10000u), "SkullMask bit 16");

        // Unknown key fails closed
        var unknownKey = BuildRawOptions([(0xDEADBEEFu, 4, BondType.Bool, true)]);
        TestAssert.True(!CampaignCatalog.TryParseVariantOptions(unknownKey, out _), "Reject unknown option key");

        // Duplicate key fails closed
        var duplicateKey = BuildRawOptions(
        [
            (CampaignCatalog.BlueSkullKey, 4, BondType.Bool, true),
            (CampaignCatalog.BlueSkullKey, 4, BondType.Bool, false),
        ]);
        TestAssert.True(!CampaignCatalog.TryParseVariantOptions(duplicateKey, out _), "Reject duplicate option key");

        // Difficulty out of range fails closed
        var badDifficulty = BuildRawOptions([(CampaignCatalog.DifficultyKey, 1, BondType.Int32, 4)]);
        TestAssert.True(!CampaignCatalog.TryParseVariantOptions(badDifficulty, out _), "Reject difficulty 4");

        // Wrong value field ID fails closed (difficulty under bool field 4, skull under int field 1)
        var wrongField = BuildRawOptions([(CampaignCatalog.DifficultyKey, 4, BondType.Bool, true)]);
        TestAssert.True(!CampaignCatalog.TryParseVariantOptions(wrongField, out _), "Reject wrong field type/id");

        // Corrupt Bond payload fails closed
        TestAssert.True(!CampaignCatalog.TryParseVariantOptions([0xFF, 0xFF], out _), "Reject corrupt Bond bytes");
    }

    private static byte[] BuildRawOptions(IReadOnlyList<(uint Key, byte FieldId, byte ElementType, object Value)> items)
    {
        var list = items.Select(static item => (object?)new WireStructValue(
        [
            [
                BondCompact.Field(0, BondType.Struct, new WireStructValue([[BondCompact.Field(0, BondType.Int32, unchecked((int)item.Key))]])),
                BondCompact.Field(1, BondType.Struct, new WireStructValue([[BondCompact.Field(item.FieldId, BondType.List, new WireList(item.ElementType, [item.Value]))]])),
            ],
        ])).ToList();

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

    private static void AssertOutOfRange(Action action, string message)
    {
        try { action(); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException($"Expected ArgumentOutOfRangeException: {message}");
    }
}
