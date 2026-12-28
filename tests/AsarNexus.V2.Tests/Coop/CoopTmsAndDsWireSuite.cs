using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.V2.Tests.Coop;

public static class CoopTmsAndDsWireSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.TmsAndDsWire", "TmsSlotsAndMetadataContracts", TmsSlotsAndMetadataContracts);
        registry.Add("Coop.TmsAndDsWire", "DsReportAndProtocolCommandAbiAlignment", DsReportAndProtocolCommandAbiAlignment);
        registry.Add("Coop.TmsAndDsWire", "DsPlatformV4AndExpectationAbiAlignment", DsPlatformV4AndExpectationAbiAlignment);
        registry.Add("Coop.TmsAndDsWire", "DtmsHeadersAndManifestDtos", DtmsHeadersAndManifestDtos);
    }

    private static void TmsSlotsAndMetadataContracts()
    {
        // Only co-op slots 5..9 are accepted; solo WGS slots 0..4 and traversal paths are rejected
        for (var solo = 0; solo <= 4; solo++)
        {
            TestAssert.True(!CoopTmsConstants.TryGetSlotPath(solo, out _), $"Reject solo WGS slot {solo}");
        }

        TestAssert.True(!CoopTmsConstants.TryGetSlotPath(10, out _), "Reject out-of-range slot 10");
        foreach (var (slot, path) in CoopTmsConstants.AllCanonicalSlots)
        {
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(slot, out var resolved) && resolved == path,
                $"Canonical slot {slot}");
            TestAssert.True(CoopTmsConstants.TryNormalizeSlotPath(path, out var parsedSlot, out var canon) &&
                            parsedSlot == slot && canon == path,
                $"Normalize bare path {path}");
            TestAssert.True(CoopTmsConstants.TryNormalizeSlotPath(CoopTmsConstants.SavePrefix + path, out parsedSlot, out canon) &&
                            parsedSlot == slot && canon == path,
                $"Normalize prefixed path {path}");
        }

        foreach (var badPath in new[] { "", "../Auto/Campaign.gs", "Auto\\Campaign.gs", "/Auto/Campaign.gs", "Auto/Campaign.gs?x=1", "Save/Solo/Slot0.gs" })
        {
            TestAssert.True(!CoopTmsConstants.TryNormalizeSlotPath(badPath, out _, out _), $"Reject bad slot path '{badPath}'");
        }

        // SCID normalization
        TestAssert.True(CoopTmsConstants.TryNormalizeScid(CoopTmsConstants.ServerScid.ToUpperInvariant(), out var scid) &&
                        scid == CoopTmsConstants.ServerScid, "Normalize server SCID");
        TestAssert.True(CoopTmsConstants.TryNormalizeScid(CoopTmsConstants.ClientScid, out scid) &&
                        scid == CoopTmsConstants.ClientScid, "Normalize client SCID");
        TestAssert.True(!CoopTmsConstants.TryNormalizeScid(Guid.NewGuid().ToString("D"), out _), "Reject unknown SCID");

        // Metadata JSON synthesis & parse: requires cm/cl/di, rejects bare {"sv":3}, allows zi == ""
        var synthesized = CoopTmsMetadataJson.SynthesizeDisplayNameJson(
            missionId: 0, levelOffset: 0, difficulty: 3, skullMask: 0x8000, saveGameVersion: 19, activeZoneSet: "");
        TestAssert.Equal("{\"cl\":0,\"cm\":0,\"di\":3,\"is\":\"32768\",\"sv\":19,\"zi\":\"\"}",
            synthesized, "Canonical displayName JSON layout");
        TestAssert.True(CoopTmsMetadataJson.TryParseDisplayNameJson(synthesized, out var parsedFields, out var err),
            $"Parse valid metadata JSON ({err})");
        TestAssert.Equal(0, parsedFields!.MissionId, "Parsed cm");
        TestAssert.Equal(0, parsedFields.LevelOffset, "Parsed cl");
        TestAssert.Equal(3, parsedFields.Difficulty, "Parsed di");
        TestAssert.Equal((ushort)0x8000, parsedFields.SkullMask, "Parsed is (Blue skull)");
        TestAssert.Equal(19, parsedFields.SaveGameVersion, "Parsed sv");
        TestAssert.Equal(string.Empty, parsedFields.ActiveZoneSet, "Parsed empty zi == \"\"");

        foreach (var invalidMeta in new[]
        {
            "{\"sv\":3}",
            "{\"cl\":0,\"di\":1}",
            "{\"cm\":0,\"di\":1}",
            "{\"cm\":0,\"cl\":0}",
            "{\"cm\":0,\"cl\":0,\"di\":4}",
            "{\"cm\":-1,\"cl\":0,\"di\":1}",
            "{\"cm\":0,\"cl\":0,\"di\":1,\"sv\":0}",
            "{\"cm\":0,\"cl\":0,\"di\":1,\"zi\":123}",
            "[]",
            "not-json",
        })
        {
            TestAssert.True(!CoopTmsMetadataJson.TryParseDisplayNameJson(invalidMeta, out _, out _),
                $"Reject invalid metadata JSON: {invalidMeta}");
        }

        // ResolveOrSynthesize replaces bare {"sv":3} when fallback SaveFields are present, and throws otherwise
        TestAssert.Equal(synthesized, CoopTmsMetadataJson.ResolveOrSynthesizeDisplayNameJson("{\"sv\":3}", parsedFields),
            "ResolveOrSynthesize repairs bare {\"sv\":3} from SaveFields");
        AssertInvalidData(() => CoopTmsMetadataJson.ResolveOrSynthesizeDisplayNameJson("{\"sv\":3}", null),
            "Reject bare {\"sv\":3} with no fallback SaveFields");

        // ResumeIntent validation accepts empty ActiveZoneSet == "" and rejects solo slot 0..4 or null ActiveZoneSet
        var resume = new CoopTmsResumeIntent(
            "2535430000430099", 5, "thunderhead_campaign_saves/Auto/Campaign.gs", 2, 19, 0,
            ActiveZoneSet: "", Difficulty: 3, SkullMask: 0xFFFF, ExpectedSha256Hex: new string('a', 64),
            IssuedAtUtc: DateTimeOffset.UnixEpoch);
        TestAssert.True(resume.TryValidate(out var normalizedResume, out var resumeErr), $"Resume with empty ActiveZoneSet valid ({resumeErr})");
        TestAssert.Equal("Auto/Campaign.gs", normalizedResume!.SlotPath, "Normalized resume slot path");
        TestAssert.Equal(string.Empty, normalizedResume.ActiveZoneSet, "Normalized resume preserves empty ActiveZoneSet");

        TestAssert.True(!(resume with { SlotId = 4 }).TryValidate(out _, out _), "Reject solo slot 4 in resume intent");
        TestAssert.True(!(resume with { ActiveZoneSet = null! }).TryValidate(out _, out _), "Reject null ActiveZoneSet");
        TestAssert.True(!(resume with { ExpectedSha256Hex = "short" }).TryValidate(out _, out _), "Reject short SHA-256");

        // Pure LocalOnly mode wire value & source-gen JSON roundtrip (incl. LevelOffset & backward-compat default 0)
        TestAssert.Equal((ushort)0, (ushort)TmsClientMode.Unknown, "TmsClientMode.Unknown == 0");
        TestAssert.Equal((ushort)2, (ushort)TmsClientMode.LocalOnly, "TmsClientMode.LocalOnly == 2");
        var resumeWithOffset = resume with { LevelOffset = 1 };
        TestAssert.True(resumeWithOffset.TryValidate(out var validatedWithOffset, out _), "Resume with LevelOffset=1 valid");
        TestAssert.Equal(1, validatedWithOffset!.LevelOffset, "Validated resume preserves LevelOffset=1");
        TestAssert.True(!(resume with { LevelOffset = -1 }).TryValidate(out _, out _), "Reject negative LevelOffset");
        var resumeBytes = JsonSerializer.SerializeToUtf8Bytes(validatedWithOffset, CoopTmsJsonContext.Default.CoopTmsResumeIntent);
        var roundtripResume = JsonSerializer.Deserialize(resumeBytes, CoopTmsJsonContext.Default.CoopTmsResumeIntent);
        TestAssert.Equal(validatedWithOffset, roundtripResume, "CoopTmsResumeIntent LevelOffset=1 source-gen JSON roundtrip");
        const string legacyResumeJson =
            """{"leaderXuid":"2535430000430099","slotId":5,"slotPath":"Auto/Campaign.gs","saveRevision":2,"saveGameVersion":19,"missionId":1,"activeZoneSet":"","difficulty":3,"skullMask":1,"expectedSha256Hex":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","issuedAtUtc":"1970-01-01T00:00:00+00:00"}""";
        var legacyResume = JsonSerializer.Deserialize(legacyResumeJson, CoopTmsJsonContext.Default.CoopTmsResumeIntent);
        TestAssert.Equal(0, legacyResume!.LevelOffset, "Legacy CoopTmsResumeIntent JSON missing levelOffset defaults to 0");

        var metaDto = new CoopTmsBlobMetadata("2535430000430099", CoopTmsConstants.ServerScid, 5, "Auto/Campaign.gs",
            4, 1024, new string('b', 64), DateTimeOffset.UnixEpoch, parsedFields);
        var metaBytes = JsonSerializer.SerializeToUtf8Bytes(metaDto, CoopTmsJsonContext.Default.CoopTmsBlobMetadata);
        var roundtripMeta = JsonSerializer.Deserialize(metaBytes, CoopTmsJsonContext.Default.CoopTmsBlobMetadata);
        TestAssert.Equal(metaDto, roundtripMeta, "CoopTmsBlobMetadata source-gen JSON roundtrip");

        var nullFieldsManifest = new CoopTmsPeerManifest("tx-1", "2535430000430099", CoopTmsConstants.ServerScid,
            5, "Auto/Campaign.gs", 1, 512, new string('c', 64), DateTimeOffset.UnixEpoch, SaveFields: null);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(nullFieldsManifest, CoopTmsJsonContext.Default.CoopTmsPeerManifest);
        TestAssert.Equal(nullFieldsManifest,
            JsonSerializer.Deserialize(manifestBytes, CoopTmsJsonContext.Default.CoopTmsPeerManifest),
            "CoopTmsPeerManifest null SaveFields roundtrip");
    }

    private static void DsReportAndProtocolCommandAbiAlignment()
    {
        // DSR1 508B exact offset alignment with AbiContracts.h
        var gameId = "0123456789abcdef0011223344556677";
        var ports = Enumerable.Range(0, 16).Select(static i => (ushort)(1343 + i)).ToArray();
        var report = new DsReportFrame
        {
            Pid = 12345,
            Flags = 0x700u,
            Creation = 134397361524118290ul,
            Sequence = 42,
            Qpc = 1000000,
            Frequency = 10000000,
            MapState = 0x1111,
            Scnr = 0x2222,
            World = 0x3333,
            TickEntries = 777,
            HostObject = 0x4444555566667777ul,
            Match = 0x8888,
            Pregame = 0x9999,
            UpdateCount = 555,
            Zones = 3,
            WorldState = 4,
            Lifecycle = 14,
            Next = 15,
            HostState = 5,
            SessionMode = 2,
            Error = 0,
            Members = 2,
            ValidMask = DsReportFrame.FullValidMask,
            FrameRequested = 10,
            FrameExecuted = 10,
            UdpPorts = ports,
            Transition = 1,
            Processing = 2,
            Processed = 1,
            Retry = 0,
            Starting = 0,
            Precache = 1,
            Configured = 1,
            Udp1343 = true,
            GameId16 = gameId,
            LoadedMap = "levels/campaignworld030/w3_halsey/w3_halsey",
            LobbyAnswered = 61,
            LobbyRefused = 2,
            LobbyPassed = 59,
            StateResults = 11,
            StateFailed = 0,
        };
        var reportBytes = report.Encode();
        TestAssert.Equal(508, reportBytes.Length, "DSR1 sizeof == 508");
        TestAssert.Equal(0x31525344u, BinaryPrimitives.ReadUInt32LittleEndian(reportBytes.AsSpan(0, 4)), "DSR1 magic @0");
        TestAssert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(reportBytes.AsSpan(4, 2)), "DSR1 version @4");
        TestAssert.Equal((ushort)508, BinaryPrimitives.ReadUInt16LittleEndian(reportBytes.AsSpan(6, 2)), "DSR1 bytes @6");
        TestAssert.Equal(12345u, BinaryPrimitives.ReadUInt32LittleEndian(reportBytes.AsSpan(8, 4)), "DSR1 pid @8");
        TestAssert.Equal(0x700u, BinaryPrimitives.ReadUInt32LittleEndian(reportBytes.AsSpan(12, 4)), "DSR1 flags @12");
        TestAssert.Equal(0x4444555566667777ul, BinaryPrimitives.ReadUInt64LittleEndian(reportBytes.AsSpan(80, 8)), "DSR1 hostObject @80");
        TestAssert.Equal(14u, BinaryPrimitives.ReadUInt32LittleEndian(reportBytes.AsSpan(120, 4)), "DSR1 lifecycle @120");
        TestAssert.Equal(DsReportFrame.FullValidMask, BinaryPrimitives.ReadUInt32LittleEndian(reportBytes.AsSpan(144, 4)), "DSR1 validMask @144");
        TestAssert.Equal((ushort)1343, BinaryPrimitives.ReadUInt16LittleEndian(reportBytes.AsSpan(152, 2)), "DSR1 udpPorts[0] @152");
        TestAssert.Equal((byte)1, reportBytes[191], "DSR1 udp1343 @191");
        TestAssert.Equal(gameId, Convert.ToHexStringLower(reportBytes.AsSpan(192, 16)), "DSR1 gameId @192");
        TestAssert.Equal("levels/campaignworld030/w3_halsey/w3_halsey",
            Encoding.UTF8.GetString(reportBytes.AsSpan(208, report.LoadedMap.Length)), "DSR1 loadedMap @208");
        TestAssert.Equal(61ul, BinaryPrimitives.ReadUInt64LittleEndian(reportBytes.AsSpan(468, 8)), "DSR1 lobbyAnswered @468");
        TestAssert.Equal(0ul, BinaryPrimitives.ReadUInt64LittleEndian(reportBytes.AsSpan(500, 8)), "DSR1 stateFailed @500");

        var decodedReport = DsReportFrame.Decode(reportBytes);
        TestAssert.True(decodedReport.Valid && decodedReport.ProtocolInstalled && decodedReport.ProtocolActive && decodedReport.SimulationPaused,
            "DSR1 flag accessors");
        TestAssert.Equal(0x0800u, DsReportFrame.FlagCampaignWon, "DSR1 FlagCampaignWon bit is 0x0800");
        TestAssert.True(!decodedReport.CampaignWon, "DSR1 flags=0x700 decodes CampaignWon == false");
        TestAssert.Equal(report.LoadedMap, decodedReport.LoadedMap, "DSR1 LoadedMap roundtrip");
        TestAssert.Equal(report.GameId16, decodedReport.GameId16, "DSR1 GameId16 roundtrip");

        var wonReportBytes = (report with { Flags = 0x700u | DsReportFrame.FlagCampaignWon }).Encode();
        TestAssert.Equal(508, wonReportBytes.Length, "DSR1 with FlagCampaignWon stays 508 bytes");
        TestAssert.Equal(0x0F00u, BinaryPrimitives.ReadUInt32LittleEndian(wonReportBytes.AsSpan(12, 4)), "DSR1 CampaignWon flags @12");
        var decodedWon = DsReportFrame.Decode(wonReportBytes);
        TestAssert.True(decodedWon.CampaignWon && decodedWon.ProtocolInstalled && decodedWon.ProtocolActive && decodedWon.SimulationPaused,
            "DSR1 decodes CampaignWon bit 0x0800 alongside existing flags");

        // DSC1 v1 64B & v2 80B exact offset alignment with AbiContracts.h + reserved == 0 enforcement
        var cmdV1 = new DsProtocolCommand(12345, 999999ul, 0x10203040ul, gameId, 7, true, "127.0.0.1");
        var v1Bytes = cmdV1.Encode();
        TestAssert.Equal(64, v1Bytes.Length, "DSC1 v1 sizeof == 64");
        TestAssert.Equal(0x31435344u, BinaryPrimitives.ReadUInt32LittleEndian(v1Bytes.AsSpan(0, 4)), "DSC1 v1 magic @0");
        TestAssert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(v1Bytes.AsSpan(4, 2)), "DSC1 v1 version @4");
        TestAssert.Equal((ushort)64, BinaryPrimitives.ReadUInt16LittleEndian(v1Bytes.AsSpan(6, 2)), "DSC1 v1 bytes @6");
        TestAssert.Equal(127, v1Bytes[56], "DSC1 v1 peerIpv4[0] @56");
        TestAssert.Equal(1, v1Bytes[59], "DSC1 v1 peerIpv4[3] @59");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(v1Bytes.AsSpan(60, 4)), "DSC1 v1 reserved == 0 @60");
        TestAssert.Equal(cmdV1, DsProtocolCommand.Decode(v1Bytes), "DSC1 v1 roundtrip");

        var v1BadReserved = v1Bytes.ToArray();
        v1BadReserved[60] = 1;
        AssertInvalidData(() => DsProtocolCommand.Decode(v1BadReserved), "DSC1 v1 rejects nonzero reserved");

        var cmdV2 = DsProtocolCommandV2.ForUnicastSession(12345, 999999ul, 0x10203040ul, gameId, 8);
        var v2Bytes = cmdV2.Encode();
        TestAssert.Equal(80, v2Bytes.Length, "DSC1 v2 sizeof == 80");
        TestAssert.Equal(0x31435344u, BinaryPrimitives.ReadUInt32LittleEndian(v2Bytes.AsSpan(0, 4)), "DSC1 v2 magic @0");
        TestAssert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(v2Bytes.AsSpan(4, 2)), "DSC1 v2 version @4");
        TestAssert.Equal((ushort)80, BinaryPrimitives.ReadUInt16LittleEndian(v2Bytes.AsSpan(6, 2)), "DSC1 v2 bytes @6");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(v2Bytes.AsSpan(56, 4)), "DSC1 v2 peerCount @56");
        TestAssert.Equal(127, v2Bytes[60], "DSC1 v2 peerIpv4s[0][0] @60");
        TestAssert.Equal(1, v2Bytes[63], "DSC1 v2 peerIpv4s[0][3] @63");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(v2Bytes.AsSpan(76, 4)), "DSC1 v2 reserved == 0 @76 (zero new modeFlags)");

        var decodedV2 = DsProtocolCommandV2.Decode(v2Bytes);
        TestAssert.Equal(1, decodedV2.PeerIpv4s?.Count, "DSC1 v2 decoded peer count");
        TestAssert.Equal("127.0.0.1", decodedV2.PeerIpv4s?[0], "DSC1 v2 default unicast placeholder");

        var v2BadReserved = v2Bytes.ToArray();
        v2BadReserved[76] = 1;
        AssertInvalidData(() => DsProtocolCommandV2.Decode(v2BadReserved), "DSC1 v2 rejects nonzero reserved/modeFlags");

        var disconnectBytes = DsProtocolCommandV2.ForDisconnect(12345, 999999ul, 9).Encode();
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(disconnectBytes.AsSpan(12, 4)), "Disconnect enabled=0");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(disconnectBytes.AsSpan(56, 4)), "Disconnect peerCount=0");
    }

    private static void DsPlatformV4AndExpectationAbiAlignment()
    {
        var gameId = "fedcba98765432100123456789abcdef";
        var matchId = new Guid("22345678-1234-5678-abcd-123456789abc");
        var partyId = new Guid("12345678-1234-5678-abcd-123456789abc");

        var baseHeader = new DsPlatformHeader(4, 96, 4321, 356, 111222333ul, 0xAABBCCDDul, 5, gameId, 128, 512);
        var headerV4 = new DsPlatformHeaderV4(baseHeader, ExpectedProtocolSequence: 9, ExpectedProtocolEnabled: true, ["127.0.0.1"]);
        var headerBytes = headerV4.Encode();
        TestAssert.Equal(96, headerBytes.Length, "DPC1 HeaderV4 sizeof == 96");
        TestAssert.Equal(0x31435044u, BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(0, 4)), "DPC1 magic @0");
        TestAssert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.AsSpan(4, 2)), "DPC1 version @4");
        TestAssert.Equal((ushort)96, BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.AsSpan(6, 2)), "DPC1 bytes @6");
        TestAssert.Equal(9ul, BinaryPrimitives.ReadUInt64LittleEndian(headerBytes.AsSpan(64, 8)), "HeaderV4 expectedProtocolSequence @64");
        TestAssert.Equal((byte)1, headerBytes[72], "HeaderV4 expectedProtocolEnabled @72");
        TestAssert.Equal((byte)1, headerBytes[73], "HeaderV4 expectedPeerCount @73");
        TestAssert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.AsSpan(74, 2)), "HeaderV4 reserved4 == 0 @74");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(76, 4)), "HeaderV4 reserved5 == 0 @76");
        TestAssert.Equal((byte)127, headerBytes[80], "HeaderV4 expectedPeerIpv4s[0][0] @80");
        TestAssert.Equal((byte)1, headerBytes[83], "HeaderV4 expectedPeerIpv4s[0][3] @83");

        var decodedHeader = DsPlatformHeaderV4.Decode(headerBytes);
        TestAssert.Equal(9ul, decodedHeader.ExpectedProtocolSequence, "HeaderV4 sequence roundtrip");
        TestAssert.Equal("127.0.0.1", decodedHeader.ExpectedPeerIpv4s[0], "HeaderV4 peer roundtrip");

        var badTail = headerBytes.ToArray();
        badTail[74] = 1;
        AssertInvalidData(() => DsPlatformHeaderV4.Decode(badTail), "HeaderV4 rejects nonzero reserved4");

        // AckV4 96B
        var ackV4 = new DsPlatformAckV4(
            new DsPlatformAck(4, 96, 4321, 31u, 0, 111222333ul, 0xAABBCCDDul, 5, gameId),
            ProtocolSequence: 9,
            ProtocolEnabled: true,
            ProtocolMatchedFlags: 1u,
            ProtocolPeers: ["127.0.0.1"]);
        var ackBytes = ackV4.Encode();
        TestAssert.Equal(96, ackBytes.Length, "DPA1 AckV4 sizeof == 96");
        TestAssert.Equal(0x31415044u, BinaryPrimitives.ReadUInt32LittleEndian(ackBytes.AsSpan(0, 4)), "DPA1 magic @0");
        TestAssert.Equal(9ul, BinaryPrimitives.ReadUInt64LittleEndian(ackBytes.AsSpan(64, 8)), "AckV4 protocolSequence @64");
        TestAssert.Equal((byte)1, ackBytes[72], "AckV4 protocolEnabled @72");
        TestAssert.Equal((byte)1, ackBytes[73], "AckV4 protocolPeerCount @73");
        TestAssert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(ackBytes.AsSpan(74, 2)), "AckV4 protocolReserved @74");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(ackBytes.AsSpan(76, 4)), "AckV4 protocolMatchedFlags @76");
        var decodedAck = DsPlatformAckV4.Decode(ackBytes);
        TestAssert.True(decodedAck.Base.AllFlagsGreen && decodedAck.ProtocolMatched, "AckV4 flags green & protocol matched");

        var errorAck = new DsPlatformAckV4(ackV4.Base with { Flags = 0, Error = 13 }, 0, false, 0, []);
        using var errorStream = new MemoryStream(errorAck.Encode());
        var errorBytes = new byte[DsPlatformAckV4.Size];
        errorStream.ReadExactly(errorBytes);
        TestAssert.Equal(96, errorBytes.Length, "A v4 rejection satisfies the production ReadExactly width");
        TestAssert.Equal(errorAck.Base, DsPlatformAckV4.Decode(errorBytes).Base, "A v4 rejection preserves error and identity");
        AssertInvalidData(() => DsPlatformAckV4.Decode(errorBytes.AsSpan(0, DsPlatformAck.Size)), "AckV4 rejects a short error frame");

        // Expectation 356B
        var expectation = new DsPlatformExpectation(
            matchId, partyId, 1000u, 1u,
            [2535430000430100ul, 2535430000430099ul],
            158432u, 2535430000430099ul, "levels/campaignworld030/w3_halsey/w3_halsey");
        var expBytes = expectation.Encode();
        TestAssert.Equal(356, expBytes.Length, "Expectation sizeof == 356");
        TestAssert.Equal(matchId, new Guid(expBytes.AsSpan(0, 16)), "Expectation match @0");
        TestAssert.Equal(partyId, new Guid(expBytes.AsSpan(16, 16)), "Expectation party @16");
        TestAssert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(expBytes.AsSpan(32, 4)), "Expectation count @32");
        TestAssert.Equal(1000u, BinaryPrimitives.ReadUInt32LittleEndian(expBytes.AsSpan(36, 4)), "Expectation interval @36");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(expBytes.AsSpan(40, 4)), "Expectation activity @40");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(expBytes.AsSpan(44, 4)), "Expectation reserved @44");
        TestAssert.Equal(2535430000430099ul, BinaryPrimitives.ReadUInt64LittleEndian(expBytes.AsSpan(48, 8)), "Expectation sorted xuid[0] @48");
        TestAssert.Equal(2535430000430100ul, BinaryPrimitives.ReadUInt64LittleEndian(expBytes.AsSpan(56, 8)), "Expectation sorted xuid[1] @56");
        TestAssert.Equal(158432u, BinaryPrimitives.ReadUInt32LittleEndian(expBytes.AsSpan(80, 4)), "Expectation mapId @80");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(expBytes.AsSpan(84, 4)), "Expectation reserved2 @84");
        TestAssert.Equal(2535430000430099ul, BinaryPrimitives.ReadUInt64LittleEndian(expBytes.AsSpan(88, 8)), "Expectation starter @88");
        var decodedExp = DsPlatformExpectation.Decode(expBytes);
        TestAssert.Equal(expectation.Scenario, decodedExp.Scenario, "Expectation scenario @96");

        // Full packet assembly
        var packet = DsPlatformWire.EncodeV4Packet(headerV4, expBytes, [0x01, 0x00], [0x01, 0x00, 0x00]);
        TestAssert.Equal(96 + 356 + 2 + 3, packet.Length, "Encoded V4 platform packet length");
    }

    private static void DtmsHeadersAndManifestDtos()
    {
        // DTMS RequestHeader 48B
        var req = new DtmsRequestHeader(
            DtmsRequestHeader.OpPutChunk, Flags: 1, ChunkOffset: 4096, PathBytes: 32,
            QueryBytes: 128, TokenBytes: 16, PayloadBytes: 65536, Xuid: 2535430000430099ul);
        var reqBytes = req.Encode();
        TestAssert.Equal(48, reqBytes.Length, "DtmsRequestHeader sizeof == 48");
        TestAssert.Equal(0x534D5444u, BinaryPrimitives.ReadUInt32LittleEndian(reqBytes.AsSpan(0, 4)), "DTMS magic @0");
        TestAssert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(reqBytes.AsSpan(4, 2)), "DTMS version @4");
        TestAssert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(reqBytes.AsSpan(6, 2)), "DTMS op @6");
        TestAssert.Equal(4096u, BinaryPrimitives.ReadUInt32LittleEndian(reqBytes.AsSpan(12, 4)), "DTMS chunkOffset @12");
        TestAssert.Equal(65536u, BinaryPrimitives.ReadUInt32LittleEndian(reqBytes.AsSpan(28, 4)), "DTMS payloadBytes @28");
        TestAssert.Equal(2535430000430099ul, BinaryPrimitives.ReadUInt64LittleEndian(reqBytes.AsSpan(32, 8)), "DTMS xuid @32");
        TestAssert.Equal(0ul, BinaryPrimitives.ReadUInt64LittleEndian(reqBytes.AsSpan(40, 8)), "DTMS reserved @40");
        TestAssert.Equal(req, DtmsRequestHeader.Decode(reqBytes), "DtmsRequestHeader roundtrip");

        AssertInvalidData(() => (req with { PayloadBytes = DtmsRequestHeader.MaxChunkBytes + 1 }).Encode(),
            "DTMS rejects chunk > 4 MiB");

        // DTMR ResponseHeader 32B
        var rsp = new DtmsResponseHeader(HttpStatus: 200, Finalized: 1, BodyBytes: 1024, SaveRevision: 7);
        var rspBytes = rsp.Encode();
        TestAssert.Equal(32, rspBytes.Length, "DtmsResponseHeader sizeof == 32");
        TestAssert.Equal(0x524D5444u, BinaryPrimitives.ReadUInt32LittleEndian(rspBytes.AsSpan(0, 4)), "DTMR magic @0");
        TestAssert.Equal((ushort)200, BinaryPrimitives.ReadUInt16LittleEndian(rspBytes.AsSpan(6, 2)), "DTMR httpStatus @6");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(rspBytes.AsSpan(8, 4)), "DTMR finalized @8");
        TestAssert.Equal(1024u, BinaryPrimitives.ReadUInt32LittleEndian(rspBytes.AsSpan(12, 4)), "DTMR bodyBytes @12");
        TestAssert.Equal(7ul, BinaryPrimitives.ReadUInt64LittleEndian(rspBytes.AsSpan(16, 8)), "DTMR saveRevision @16");
        TestAssert.Equal(0ul, BinaryPrimitives.ReadUInt64LittleEndian(rspBytes.AsSpan(24, 8)), "DTMR reserved @24");
        TestAssert.Equal(rsp, DtmsResponseHeader.Decode(rspBytes), "DtmsResponseHeader roundtrip");

        // Standalone & Overlay Manifest DTO source-gen JSON + CampaignCatalog verification
        var digest = new string('A', 64);
        var standaloneScenes = CampaignCatalog.BuiltIn.PlayableLevels.Select(l => new DsStandaloneSceneDto(
            l.SceneName, l.Scenario, l.MapId, DsProfileDigests.ApprovedAlgorithmProfile, [$"deploy/ds/{l.SceneName}.module"],
            $"__cms__/rtx/{l.Scenario}.mapinfo", $"__cms__/rtx/variants/{l.Scenario}.mvar", $"receipts/{l.SceneName}.json", digest)).ToArray();
        var standalone = new DsStandaloneManifestDto(
            DsStandaloneManifestDto.ExpectedSchema, DateTimeOffset.UnixEpoch,
            DsProfileDigests.ApprovedProfileId, DsProfileDigests.ApprovedAlgorithmProfile,
            digest,
            "payload", "receipts",
            [new DsManifestRecordDto("halo5server.exe", DsProfileDigests.OfficialDsExeSha256, 1024, "official-base")],
            standaloneScenes, [.. DsManifestValidator.DefaultMutableRoutes]);
        var standaloneJson = JsonSerializer.SerializeToUtf8Bytes(standalone, DsWireJsonContext.Default.DsStandaloneManifestDto);
        var decodedStandalone = JsonSerializer.Deserialize(standaloneJson, DsWireJsonContext.Default.DsStandaloneManifestDto)!;
        TestAssert.Equal(15, decodedStandalone.Scenes.Length, "Standalone manifest 15 scenes roundtrip");
        CampaignCatalog.BuiltIn.VerifyRuntimeScenes(
            decodedStandalone.Scenes.Select(static s => (s.Name, s.Scenario, s.MapId, true)).ToArray());

        var overlayScenes = CampaignCatalog.BuiltIn.PlayableLevels.Select(l => new DsOverlaySceneDto(
            l.SceneName, l.Scenario, l.MapId, DsProfileDigests.ApprovedAlgorithmProfile, $"deploy/ds/{l.SceneName}.module",
            $"__cms__/rtx/{l.Scenario}.mapinfo", $"__cms__/rtx/variants/{l.Scenario}.mvar",
            $"receipts/{l.SceneName}.json", digest)).ToArray();
        var overlay = new DsOverlayManifestDto(
            DsOverlayManifestDto.ExpectedSchema, DateTimeOffset.UnixEpoch,
            DsProfileDigests.ApprovedProfileId, DsProfileDigests.ApprovedAlgorithmProfile, digest,
            "payload", "receipts", digest,
            [new DsManifestRecordDto("deploy/ds/w3_halsey.module", digest, 2048, "ds-converted", DsProfileDigests.ApprovedAlgorithmProfile)],
            [new DsOverlayX1AnyRecordDto("deploy/any/common.module", digest, 4096)],
            overlayScenes, [.. DsManifestValidator.DefaultMutableRoutes], "../x1");
        var overlayJson = JsonSerializer.SerializeToUtf8Bytes(overlay, DsWireJsonContext.Default.DsOverlayManifestDto);
        var decodedOverlay = JsonSerializer.Deserialize(overlayJson, DsWireJsonContext.Default.DsOverlayManifestDto)!;
        TestAssert.Equal(DsOverlayManifestDto.ExpectedSchema, decodedOverlay.Schema, "Overlay manifest schema roundtrip");
        CampaignCatalog.BuiltIn.VerifyRuntimeScenes(
            decodedOverlay.Scenes.Select(static s => (s.Name, s.Scenario, s.MapId, true)).ToArray());

        // Tampered MapId or cinematic scene rejected by CampaignCatalog
        var badOverlay = decodedOverlay with
        {
            Scenes = decodedOverlay.Scenes.Select((s, i) => i == 0 ? s with { MapId = 999999u } : s).ToArray(),
        };
        AssertInvalidData(() => CampaignCatalog.BuiltIn.VerifyRuntimeScenes(
                badOverlay.Scenes.Select(static s => (s.Name, s.Scenario, s.MapId, true)).ToArray()),
            "CampaignCatalog rejects mismatched MapId in manifest");
    }

    private static void AssertInvalidData(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"Expected InvalidDataException: {message}");
    }
}
