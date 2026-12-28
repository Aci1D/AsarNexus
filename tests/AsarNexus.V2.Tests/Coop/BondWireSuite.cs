using System.Text;
using AsarNexus.Contracts.Wire;

namespace AsarNexus.V2.Tests.Coop;

public static class BondWireSuite
{
    private const string SampleGuid = "12345678-9abc-def0-1122-334455667788";
    private const string PartyGuid = "12345678-1234-5678-abcd-123456789abc";
    private const string MatchGuid = "22345678-1234-5678-abcd-123456789abc";

    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.BondWire", "LobbyAndPlayerGoldenVectors", LobbyAndPlayerGoldenVectors);
        registry.Add("Coop.BondWire", "CampaignCodecAndVariantDefaults", CampaignCodecAndVariantDefaults);
        registry.Add("Coop.BondWire", "GameSessionAndMatchGoldenVectors", GameSessionAndMatchGoldenVectors);
        registry.Add("Coop.BondWire", "JoinInitializePartyAndHopperVectors", JoinInitializePartyAndHopperVectors);
        registry.Add("Coop.BondWire", "OriginalFramePreservation", OriginalFramePreservation);
        registry.Add("Coop.BondWire", "MalformedWireBoundariesReject", MalformedWireBoundariesReject);
    }

    private static void AssertHex(string expected, byte[] actual, string message) =>
        TestAssert.Equal(expected, Convert.ToHexStringLower(actual), message);

    private static void AssertWireThrows(Action action, string message)
    {
        try
        {
            action();
        }
        catch (WireException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected WireException: {message}");
    }

    private static void LobbyAndPlayerGoldenVectors()
    {
        // GamePlayerOptions golden vectors
        AssertHex("0100",
            ForgeLobbyCodec.EncodeGamePlayerOptions(new GamePlayerOptions { Xuid = "0" }),
            "GamePlayerOptions defaults");
        AssertHex("0c06ffffffffffffffffff0100",
            ForgeLobbyCodec.EncodeGamePlayerOptions(new GamePlayerOptions { Xuid = "18446744073709551615" }),
            "GamePlayerOptions max-u64");
        var nonDefault = new GamePlayerOptions
        {
            Xuid = "9007199254740993",
            ProfileChangeCounter = int.MinValue,
            MultiplayerTeam = 255,
        };
        var nonDefaultBytes = ForgeLobbyCodec.EncodeGamePlayerOptions(nonDefault);
        AssertHex("1206818080808080801030ffffffff0f43ff00", nonDefaultBytes, "GamePlayerOptions nondefault");
        var decodedPlayer = ForgeLobbyCodec.DecodeGamePlayerOptions(nonDefaultBytes);
        TestAssert.Equal(nonDefault.Xuid, decodedPlayer.Xuid, "Decoded Xuid");
        TestAssert.Equal(nonDefault.ProfileChangeCounter, decodedPlayer.ProfileChangeCounter, "Decoded ProfileChangeCounter");
        TestAssert.Equal(nonDefault.MultiplayerTeam, decodedPlayer.MultiplayerTeam, "Decoded MultiplayerTeam");

        // LobbySessionParameters golden vectors
        AssertHex("2209164c6f62627953657373696f6e506172616d657465727301ca1d0100ca26010000",
            ForgeLobbyCodec.EncodeLobbySessionParameters(new LobbySessionParameters()),
            "LobbySessionParameters default golden bytes");

        AssertHex("2a09164c6f62627953657373696f6e506172616d657465727301cb194600ca1d0100ca260100d028f50100",
            ForgeLobbyCodec.EncodeLobbySessionParameters(new LobbySessionParameters
            {
                Players = null,
                LobbyActivationNonce = -123,
                FireteamLeader = "0",
            }),
            "LobbySessionParameters leader-explicit-zero");

        var fullLobby = new LobbySessionParameters
        {
            Players = [new LobbyPlayerEntry("1", new GamePlayerOptions { Xuid = "1" })],
            SessionGameStartStatus = SessionGameStartStatus.Ready,
            FireteamLeader = "1",
            FireteamJoinabilityStatus = FireteamJoinabilityStatus.Closed,
            CurrentActivity = LobbyMenuActivity.Campaign,
            CampaignUiProperties = ForgeMatchCodec.NewCampaignUi(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
                {
                    MissionId = 7,
                    GameVariantDefinition = string.Empty,
                    GameVariantOptions = BondCompact.EncodeStruct([new List<WireField>()]),
                    CampaignSlotId = 1,
                    ActiveZoneSet = string.Empty,
                    CoreSaveLocalOverride = string.Empty,
                }),
                null),
            LobbyActivationNonce = -123,
        };
        var fullLobbyBytes = ForgeLobbyCodec.EncodeLobbySessionParameters(fullLobby);
        AssertHex(
            "5909164c6f62627953657373696f6e506172616d6574657273014b4d060a0101030601008b5004cb194601ca1d0100d02000d02106cb234a180b4a1401100e2b49004b4a010063018b4900cb0749000000ca260100d028f50100",
            fullLobbyBytes,
            "LobbySessionParameters campaign-full-lobby");
        var decodedLobby = ForgeLobbyCodec.DecodeLobbySessionParameters(fullLobbyBytes);
        TestAssert.Equal("1", decodedLobby.FireteamLeader, "Decoded FireteamLeader");
        TestAssert.Equal(LobbyMenuActivity.Campaign, decodedLobby.CurrentActivity, "Decoded CurrentActivity");
        TestAssert.Equal(-123, decodedLobby.LobbyActivationNonce, "Decoded Nonce");

        // Field 22 (ArenaHoppers) and Field 23 (WarzoneHoppers): absent != empty != present
        var omittedLobby = ForgeLobbyCodec.DecodeLobbySessionParameters(
            ForgeLobbyCodec.EncodeLobbySessionParameters(new LobbySessionParameters()));
        TestAssert.True(omittedLobby.ArenaHoppers is null && omittedLobby.WarzoneHoppers is null,
            "Field 22/23 absent when null");
        var withHoppers = new LobbySessionParameters
        {
            ArenaHoppers = LocalHopperCatalog.For(new Guid(PartyGuid)),
            WarzoneHoppers = new HopperCollection([]),
        };
        var withHoppersBytes = ForgeLobbyCodec.EncodeLobbySessionParameters(withHoppers);
        var layer1 = BondCompact.DecodeStruct(withHoppersBytes)[1];
        TestAssert.True(layer1.Any(static f => f.Id == 22) && layer1.Any(static f => f.Id == 23),
            "Field 22 and 23 emitted when non-null");
        var decodedHoppers = ForgeLobbyCodec.DecodeLobbySessionParameters(withHoppersBytes);
        TestAssert.Equal(1, decodedHoppers.ArenaHoppers?.Hoppers.Count, "ArenaHoppers count");
        TestAssert.Equal(0, decodedHoppers.WarzoneHoppers?.Hoppers.Count, "WarzoneHoppers empty distinct from null");

        // ForgePlayerCodec golden vectors
        AssertHex("13090f4c6f63616c506c61796572496e666f0100",
            ForgePlayerCodec.EncodeLocalPlayerInfo(ForgePlayerCodec.EmptyLocalPlayerInfo()),
            "LocalPlayerInfo flags-0");
        var allFlags = new LocalPlayerInfo
        {
            IsUserCreatedContentAllowed = true,
            IsFriendCreatedContentAllowed = true,
            IsOnlineEnabled = true,
            IsControllerAttached = true,
            PresenceEveryoneAllowed = true,
            PresenceFriendsAllowed = true,
        };
        var allFlagsBytes = ForgePlayerCodec.EncodeLocalPlayerInfo(allFlags);
        AssertHex("1f090f4c6f63616c506c61796572496e666f0102012201420162018201a20100",
            allFlagsBytes, "LocalPlayerInfo flags-63");
        TestAssert.True(ForgePlayerCodec.DecodeLocalPlayerInfo(allFlagsBytes).Flags().All(static f => f),
            "LocalPlayerInfo flags-63 decode");

        AssertHex("1b0917506c61796572417070656172616e63654368616e6765640100",
            ForgePlayerCodec.EncodePlayerAppearanceChanged(),
            "PlayerAppearanceChanged golden");
        _ = ForgePlayerCodec.DecodePlayerAppearanceChanged(ForgePlayerCodec.EncodePlayerAppearanceChanged());

        AssertHex("2809155570646174654d756c7469706c617965725465616d0106ffffffffffffffffff0124ffff0300",
            ForgePlayerCodec.EncodeUpdateMultiplayerTeam(new UpdateMultiplayerTeam
            {
                Xuid = "18446744073709551615",
                TeamId = 65535,
            }),
            "UpdateMultiplayerTeam maximum");

        var kickBytes = ForgePlayerCodec.EncodeKickMemberFromFireteam(2535430000430099ul);
        TestAssert.Equal("2535430000430099", ForgePlayerCodec.DecodeKickMemberFromFireteam(kickBytes),
            "KickMemberFromFireteam roundtrip");
    }

    private static void CampaignCodecAndVariantDefaults()
    {
        var defaultBytes = ForgeCampaignCodec.EncodeCampaignClientState(ForgeCampaignCodec.DefaultCampaignClientState());
        AssertHex("10012b49004b4a01008b4900cb07490000", defaultBytes, "CampaignClientState initialized-default");

        var missionAndSave = new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = string.Empty,
            GameVariantOptions = BondCompact.EncodeStruct([new List<WireField>()]),
            CampaignSlotId = 1,
            ActiveZoneSet = "synthetic-zone",
            LevelOffset = 0,
            SaveGameVersion = 2,
            CoreSaveLocalOverride = string.Empty,
        };
        var missionAndSaveBytes = ForgeCampaignCodec.EncodeCampaignClientState(missionAndSave);
        AssertHex("270110002b49004b4a010063018b490e73796e7468657469632d7a6f6e65b000c50602cb07490000",
            missionAndSaveBytes, "CampaignClientState mission-and-save");

        // EnsureVariantDefinition defaults empty/absent to "campaignnormal" and preserves existing non-empty values
        var defaulted = ForgeCampaignCodec.DecodeCampaignClientState(
            ForgeCampaignCodec.EnsureVariantDefinition(defaultBytes));
        TestAssert.Equal("campaignnormal", defaulted.GameVariantDefinition,
            "EnsureVariantDefinition defaults empty to campaignnormal");

        foreach (var existing in new[] { "campaignnormal", "campaignarcade", "campaign" })
        {
            var encoded = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 0,
                GameVariantDefinition = existing,
                GameVariantOptions = BondCompact.EncodeStruct([new List<WireField>()]),
                ActiveZoneSet = string.Empty,
                CoreSaveLocalOverride = string.Empty,
            });
            var preserved = ForgeCampaignCodec.EnsureVariantDefinition(encoded);
            TestAssert.True(encoded.SequenceEqual(preserved), $"EnsureVariantDefinition preserves '{existing}' verbatim");
            TestAssert.Equal(existing, ForgeCampaignCodec.DecodeCampaignClientState(preserved).GameVariantDefinition,
                $"Decoded preserved '{existing}'");
        }

        // Co-op resume with empty ActiveZoneSet == "" and slot 5 roundtrips cleanly
        var coopResume = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignarcade",
            GameVariantOptions = BondCompact.EncodeStruct([new List<WireField>()]),
            CampaignSlotId = 5,
            ActiveZoneSet = string.Empty,
            LevelOffset = 0,
            SaveGameVersion = 19,
            CoreSaveLocalOverride = string.Empty,
        });
        var decodedResume = ForgeCampaignCodec.DecodeCampaignClientState(coopResume);
        TestAssert.Equal((byte?)5, decodedResume.CampaignSlotId, "Coop resume slot 5");
        TestAssert.Equal(string.Empty, decodedResume.ActiveZoneSet, "Coop resume permits ActiveZoneSet == \"\"");
        TestAssert.Equal(19u, decodedResume.SaveGameVersion, "Coop resume SaveGameVersion 19");

        // AdvanceToMission clears slot/version, sets empty ActiveZoneSet, updates mission/sublevel, preserves variant
        var advanced = ForgeCampaignCodec.DecodeCampaignClientState(
            ForgeCampaignCodec.AdvanceToMission(coopResume, missionId: 1, levelOffset: 1));
        TestAssert.Equal(1, advanced.MissionId, "AdvanceToMission MissionId");
        TestAssert.Equal(1, advanced.LevelOffset, "AdvanceToMission LevelOffset");
        TestAssert.Equal("campaignarcade", advanced.GameVariantDefinition, "AdvanceToMission keeps GameVariantDefinition");
        TestAssert.True(advanced.CampaignSlotId is null && advanced.SaveGameVersion is null,
            "AdvanceToMission clears CampaignSlotId and SaveGameVersion");
        TestAssert.Equal(string.Empty, advanced.ActiveZoneSet, "AdvanceToMission sets empty ActiveZoneSet");

        var updated = ForgeCampaignCodec.DecodeCampaignClientState(
            ForgeCampaignCodec.UpdateSelection(defaultBytes, missionId: 6, levelOffset: 1));
        TestAssert.Equal(6, updated.MissionId, "UpdateSelection MissionId");
        TestAssert.Equal(1, updated.LevelOffset, "UpdateSelection LevelOffset");
    }

    private static void GameSessionAndMatchGoldenVectors()
    {
        var emptySettings = BondCompact.EncodeStruct([new List<WireField>()]);
        var bonded = BondCompact.EncodeStruct(
        [
            [
                BondCompact.Field(3, BondType.String, WireText.Encode("synthetic-mission")),
                BondCompact.Field(9, BondType.Int32, 3),
            ],
        ]);

        AssertHex("2a090d537461727443616d706169676e010a17091055706461746543616d706169676e5569010a01000000",
            ForgeGameSessionCodec.EncodeStartCampaign(emptySettings), "StartCampaign default");
        AssertHex("40090d537461727443616d706169676e010a2d091055706461746543616d706169676e5569010a17691173796e7468657469632d6d697373696f6ed00906000000",
            ForgeGameSessionCodec.EncodeStartCampaign(bonded), "StartCampaign bonded");
        AssertHex("2d091055706461746543616d706169676e5569010a17691173796e7468657469632d6d697373696f6ed009060000",
            ForgeGameSessionCodec.EncodeUpdateCampaignUi(bonded), "UpdateCampaignUi bonded");
        AssertHex("1609104c6561766547616d655265717565737401100400",
            ForgeGameSessionCodec.EncodeLeaveGameRequest(2), "LeaveGameRequest reason");
        TestAssert.Equal(2, ForgeGameSessionCodec.DecodeLeaveGameRequest(ForgeGameSessionCodec.EncodeLeaveGameRequest(2)),
            "LeaveGameRequest decode");
        AssertHex("31091343616e63656c4c6f6262794163746976697479010a1805f8acd1910224b42444b4246692e8c8a0e38a9ecdbc010000",
            ForgeGameSessionCodec.EncodeCancelLobbyActivity("22345678-1234-1234-1234-123456789abc"),
            "CancelLobbyActivity scoped");

        AssertHex(
            "4a091047616d6553657373696f6e537461746501ab4a0100cb074900cb084a09ca080100ca0c010000cb0a4a194a01006a01008a0100ca06082a0100ca06010000ca0f010000ca0c010000",
            ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState()),
            "GameSessionState default golden bytes");

        // MatchSettings + GameHostStateUpdate full golden vector (two-campaign-members)
        var roster = new RosterList();
        for (var i = 0; i < 2; i++)
        {
            var xuid = (9007199254740993UL + (ulong)i).ToString(System.Globalization.CultureInfo.InvariantCulture);
            roster.Add(new RosterEntry(xuid, new WireObject
            {
                ["xuid"] = xuid,
                ["partyId"] = PartyGuid,
                ["teamId"] = (ushort)1,
                ["mmr"] = i == 0 ? null : 0.125,
                ["keyId"] = (byte)i,
            }));
        }

        var match = ForgeMatchCodec.DefaultMatchSettings();
        match["moduleStack"] = new WireObject
        {
            ["modules"] = new List<object?> { new WireObject { ["name"] = "synthetic-common" } },
            ["scenarioName"] = new WireObject { ["name"] = "levels/campaign/synthetic" },
            ["version"] = 1u,
            ["scenarioGlobalId"] = 158432,
            ["flavorSpecId"] = long.MinValue,
            ["moduleSpecId"] = long.MaxValue,
            ["scenarioGuid"] = MatchGuid,
            ["moduleNames"] = new List<object?> { "synthetic" },
        };
        match["gameRoster"] = roster;
        match["gameHostActivity"] = ForgeMatchCodec.GameHostActivity.Campaign;
        match["userWhoHitStart"] = roster[0].Key;
        match["matchId"] = MatchGuid;
        match["campaignUi"] = ForgeMatchCodec.NewCampaignUi(
            ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 0,
                GameVariantDefinition = string.Empty,
                GameVariantOptions = emptySettings,
                CampaignSlotId = 0,
                ActiveZoneSet = string.Empty,
                CoreSaveLocalOverride = string.Empty,
            }),
            null);

        var hostRoster = new RosterList();
        foreach (var entry in roster)
        {
            hostRoster.Add(new RosterEntry(entry.Key, new WireObject
            {
                ["xuid"] = entry.Key,
                ["teamId"] = entry.Info.Get<ushort>("teamId"),
                ["connectivity"] = 1,
            }));
        }

        var host = ForgeMatchCodec.DefaultGameHostStateUpdate();
        host["state"] = ForgeMatchCodec.GameHostState.PreGame;
        host["sequenceId"] = (short)0;
        host["joinInProgressVeto"] = true;
        host["matchId"] = MatchGuid;
        host["gameSession"] = new WireObject { ["scid"] = PartyGuid, ["template"] = "synthetic", ["name"] = "synthetic" };
        host["gameRoster"] = hostRoster;
        host["campaignMissionUpdate"] = new WireObject
        {
            ["campaignMissionNonce"] = 123,
            ["clientData"] = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 0,
                GameVariantDefinition = string.Empty,
                GameVariantOptions = emptySettings,
                ActiveZoneSet = string.Empty,
                CoreSaveLocalOverride = string.Empty,
            }),
        };

        var state = ForgeGameSessionCodec.DefaultGameSessionState();
        state.State = GameSessionStage.PreGame;
        state.MatchSettings = ForgeMatchCodec.EncodeMatchSettings(match);
        state.SessionDetails = ForgeMatchCodec.EncodeGameHostStateUpdate(host);
        AssertHex(
            "a504091047616d6553657373696f6e537461746501300eab4a0100cb074900cb084ab8011008a201cd06060a0281808080808080100e068180808080808010240170020082808080808080100e0682808080808080102401700200cb074a3d092431323334353637382d313233342d353637382d616263642d313233343536373839616263290973796e746865746963490973796e74686574696300ca081905f8acd1910224b42444f8ac0166ab9bcba0e38a9ecdbc0100cb0b4a1810f6012a120110002b49004b4a01008b4900cb0749000000ca0c0100cf0d0000cb0a4ac1024a01006a01008a0100ca067a0b4a13091073796e7468657469632d636f6d6d6f6e002a1c09196c6576656c732f63616d706169676e2f73796e74686574696300450170c0ab1391ffffffffffffffffff01b1feffffffffffffffff01ca061905f8acd1910224b42444f8ac0166ab9bcba0e38a9ecdbc0100cb07490973796e74686574696300cd08060a028180808080808010270681808080808080104a1905f8acd1910124b42444f8ac0166ab9bcba0e38a9ecdbc01006401008280808080808010320682808080808080104a1905f8acd1910124b42444f8ac0166ab9bcba0e38a9ecdbc0100640188000000000000c03fa30100cb0e4a1905f8acd1910224b42444f8ac0166ab9bcba0e38a9ecdbc0100ca0f0100d01202c6138180808080808010cb144a180b4a140110002b49004b4a010063008b4900cb074900000000ca0c010000",
            ForgeGameSessionCodec.EncodeGameSessionState(state),
            "MatchSettings + GameHostStateUpdate two-campaign-members golden bytes");

        // Heartbeat response roundtrip
        var hb = ForgeMatchCodec.DefaultGameHostHeartbeatResponse();
        hb["gameRoster"] = roster;
        hb["matchId"] = MatchGuid;
        hb["gameSessionActivationNonce"] = 7;
        var hbBytes = ForgeMatchCodec.EncodeGameHostHeartbeatResponse(hb);
        var decodedHb = ForgeMatchCodec.DecodeGameHostHeartbeatResponse(hbBytes);
        TestAssert.Equal(MatchGuid, decodedHb.Get<string>("matchId"), "Heartbeat matchId");
        TestAssert.Equal(7, decodedHb.Get<int>("gameSessionActivationNonce"), "Heartbeat nonce");
        TestAssert.Equal(2, decodedHb.Get<RosterList>("gameRoster")?.Count, "Heartbeat roster count");
    }

    private static void JoinInitializePartyAndHopperVectors()
    {
        // ForgeJoinCodec
        AssertHex("210a01002a1b09104c6f63616c4d616368696e65496e666f01aa0100ca0701000000",
            ForgeJoinCodec.EncodeJoinRequest(new JoinRequest()), "JoinRequest default");
        var joinFull = new JoinRequest
        {
            Version = new JoinVersion { PartySystemVersion = 2 },
            Nonce = 0,
        };
        var joinFullBytes = ForgeJoinCodec.EncodeJoinRequest(joinFull);
        AssertHex("260a031004002a1b09104c6f63616c4d616368696e65496e666f01aa0100ca070100004b500000",
            joinFullBytes, "JoinRequest version-2015-nonce-zero");
        TestAssert.Equal(0, ForgeJoinCodec.DecodeJoinRequest(joinFullBytes).Nonce, "JoinRequest nonce=0");

        // ForgeJoinLobbyResponseCodec
        AssertHex("06100030d00f00", ForgeJoinLobbyResponseCodec.Encode(0, 1000), "JoinLobbyResponse accepted");
        AssertHex("051000300000", ForgeJoinLobbyResponseCodec.Encode(0, 0), "JoinLobbyResponse zero");
        var recovery = ForgeJoinLobbyResponseCodec.Decode(ForgeJoinLobbyResponseCodec.Encode(12, -1));
        TestAssert.Equal(12, recovery.Status, "JoinLobbyResponse status 12");
        TestAssert.Equal(-1, recovery.Nonce, "JoinLobbyResponse nonce -1");

        // ForgeInitializeCodec
        AssertHex("17090f496e697469616c697a654c6f62627901ca0d010000",
            ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby()), "InitializeLobby defaults");
        AssertHex("1a090f496e697469616c697a654c6f62627901ca0d04cb16250000",
            ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby
            {
                Overrides = new LobbyOverrides { HasCloudTitleIdOverride = true },
            }),
            "InitializeLobby overrides-cloud-null");
        var initUnicode = new InitializeLobby { LanDedicatedServerAddress = "fixture-本地-😀" };
        var initUnicodeBytes = ForgeInitializeCodec.EncodeInitializeLobby(initUnicode);
        AssertHex("2e090f496e697469616c697a654c6f62627901ca0d0100cb134913666978747572652de69cace59cb02df09f988000",
            initUnicodeBytes, "InitializeLobby lan-unicode");
        TestAssert.Equal("fixture-本地-😀",
            ForgeInitializeCodec.DecodeInitializeLobby(initUnicodeBytes).LanDedicatedServerAddress,
            "InitializeLobby lan-unicode decode");

        // ForgePartyCodec
        AssertHex("0100", ForgePartyCodec.EncodePartyRosterUpdateRequest(new PartyRosterUpdateRequest()), "Party absent");
        AssertHex("030b2b00",
            ForgePartyCodec.EncodePartyRosterUpdateRequest(new PartyRosterUpdateRequest { MembersGroupedByDevice = [] }),
            "Party empty");
        AssertHex("0a0b8b6601024603460400",
            ForgePartyCodec.EncodePartyRosterUpdateRequest(new PartyRosterUpdateRequest
            {
                MembersGroupedByDevice = [["1", "2"], ["3"], ["4"]],
            }),
            "Party four-members");

        // ForgeHopperCodec + LocalHopperCatalog + ForgeHopperDefinitionCodec (Corinth vectors)
        const string nativeSingle = "6a0b4a662a470917617361726e657875732d6c6f6262792d636f6e74656e74291c2f683570632f617361726e657875732f686f70706572732f636f6f704b4903763d31690764656661756c74006a1a05f8acd1910124bcb50244f0bd036691c4cca1d4cad9bb8801000000";
        var singleHopper = new HopperCollection(
        [
            new HopperUiEntry(
                new OnlineUriReference("asarnexus-lobby-content", "/h5pc/asarnexus/hoppers/coop", "v=1", "default"),
                SampleGuid),
        ]);
        AssertHex(nativeSingle, ForgeHopperCodec.Encode(singleHopper), "ForgeHopperCodec Corinth NativeSingle");
        TestAssert.Equal(singleHopper.Hoppers[0],
            ForgeHopperCodec.Decode(Convert.FromHexString(nativeSingle)).Hoppers[0],
            "ForgeHopperCodec roundtrip");

        var localHopper = LocalHopperCatalog.For(PartyGuid);
        TestAssert.True(localHopper is { Hoppers.Count: 1 }, "LocalHopperCatalog.For produces single entry");
        TestAssert.Equal(LocalHopperCatalog.HopperId, localHopper!.Hoppers[0].HopperId, "LocalHopperCatalog HopperId");
        TestAssert.Equal(LocalHopperCatalog.AuthorityId, localHopper.Hoppers[0].DefinitionLink.AuthorityId, "LocalHopperCatalog AuthorityId");
        TestAssert.Equal($"/h5pc/lobbies/{PartyGuid}/hoppers/{LocalHopperCatalog.HopperId}",
            localHopper.Hoppers[0].DefinitionLink.Path, "LocalHopperCatalog path");
        TestAssert.True(LocalHopperCatalog.For(Guid.Empty) is null, "LocalHopperCatalog rejects Guid.Empty");

        const string definitionVector = "ce01092431323364653461312d343133322d346165662d396666352d623961353339623035313061921641007300610072004e00650078007500730020004c006f00630061006c00200043007500730074006f006d00b22a4c006f00630061006c00200063007500730074006f006d002000730065007300730069006f006e0073003b0020006e006f002000580062006f00780020006d0061007400630068006d0061006b0069006e006700c90706437573746f6dc20901d00a02d00b02d00c02d00d08d00e8c01d00f3cd010f00100";
        var hopperDef = ForgeHopperDefinitionCodec.Decode(Convert.FromHexString(definitionVector));
        TestAssert.Equal(LocalHopperCatalog.HopperId, hopperDef.Identity, "HopperDefinition identity");
        TestAssert.Equal("AsarNexus Local Custom", hopperDef.Name, "HopperDefinition WString name");
        TestAssert.Equal(4, hopperDef.MaxTeamSize, "HopperDefinition MaxTeamSize");
        AssertHex(definitionVector, ForgeHopperDefinitionCodec.Encode(hopperDef), "HopperDefinition Corinth roundtrip");
    }

    private static void OriginalFramePreservation()
    {
        // Legal non-shortest extended field header for id 0 (d0 00 instead of 10):
        // empty base layer + id0:int32=0 + id1:bool=false.
        var extended = Convert.FromHexString("0701d00000220000");
        var decoded = BondCompact.DecodeStructValue(extended);
        TestAssert.True(decoded.OriginalFrame is { } original && original.Span.SequenceEqual(extended),
            "WireStructValue.OriginalFrame captures raw slice");
        TestAssert.True(!extended.SequenceEqual(BondCompact.EncodeStruct(decoded.Layers)),
            "Re-encoding canonicalizes extended header");

        static byte[] WrapMessage(string subject, byte[] nested) => BondCompact.Frame(
            new byte[] { 9, checked((byte)subject.Length) }.Concat(Encoding.UTF8.GetBytes(subject))
                .Concat(new byte[] { 1, 10 }).Concat(nested).Append((byte)0).ToArray());

        var update = WrapMessage("UpdateCampaignUi", extended);
        var start = WrapMessage("StartCampaign", update);
        TestAssert.True(extended.SequenceEqual(ForgeGameSessionCodec.DecodeUpdateCampaignUi(update)),
            "UpdateCampaignUi preserves OriginalFrame");
        TestAssert.True(extended.SequenceEqual(ForgeGameSessionCodec.DecodeStartCampaign(start)),
            "StartCampaign preserves OriginalFrame");
        TestAssert.True(extended.SequenceEqual(
                ForgeGameSessionCodec.DecodeStartCampaign(ForgeGameSessionCodec.EncodeStartCampaign(extended))),
            "StartCampaign encode/decode preserves OriginalFrame");

        var props = ForgeMatchCodec.NewCampaignUi(extended, null);
        var match = ForgeMatchCodec.DefaultMatchSettings();
        match["campaignUi"] = props;
        var session = ForgeGameSessionCodec.DefaultGameSessionState();
        session.MatchSettings = ForgeMatchCodec.EncodeMatchSettings(match);
        var sessionRoundtrip = ForgeGameSessionCodec.DecodeGameSessionState(ForgeGameSessionCodec.EncodeGameSessionState(session));
        TestAssert.True(session.MatchSettings.SequenceEqual(sessionRoundtrip.MatchSettings!),
            "GameSessionState preserves MatchSettings bonded frame");
        var roundtrippedClientData = ForgeMatchCodec.CampaignUiClientData(
            ForgeMatchCodec.DecodeMatchSettings(sessionRoundtrip.MatchSettings!).Get<WireObject>("campaignUi")!);
        TestAssert.True(extended.SequenceEqual(roundtrippedClientData!),
            "Nested CampaignUi clientData preserves OriginalFrame");
    }

    private static void MalformedWireBoundariesReject()
    {
        // Unknown BondType (0, 1, 7, 19)
        foreach (byte badType in new byte[] { 0, 1, 7, 19, 31 })
        {
            TestAssert.True(!BondType.IsKnown(badType), $"BondType {badType} must be unknown");
            AssertWireThrows(() => BondCompact.EncodeStruct([[BondCompact.Field(0, badType, 0)]]),
                $"Encode rejects unknown BondType {badType}");
        }

        // Trailing garbage bytes
        AssertWireThrows(() => BondCompact.DecodeStruct([0x01, 0x00, 0xFF]), "Trailing garbage rejected");

        // Noncanonical varuint (0x80 0x00 for length 0 / value 0; 0x81 0x00 for value 1)
        AssertWireThrows(() => BondCompact.DecodeStruct([0x81, 0x00, 0x00]), "Noncanonical length varuint rejected");
        AssertWireThrows(() => BondCompact.DecodeStruct([0x04, 0x05, 0x81, 0x00, 0x00]), "Noncanonical uint32 varuint rejected");

        // 64-bit varuint overflow (10th byte = 0x02)
        AssertWireThrows(() => BondCompact.DecodeStruct(
            [0x0C, 0x06, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x02, 0x00]),
            "Overflowing 64-bit varuint rejected");

        // Invalid bool (value 2)
        AssertWireThrows(() => BondCompact.DecodeStruct([0x03, 0x02, 0x02, 0x00]), "Invalid bool byte rejected");

        // Nonfinite double
        AssertWireThrows(() => BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.Double, double.NaN)]]),
            "NaN double rejected");
        AssertWireThrows(() => BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.Double, double.PositiveInfinity)]]),
            "Infinity double rejected");

        // Exceeding MaxDepth (24)
        var nested = new WireStructValue([new List<WireField>()]);
        for (var i = 0; i <= BondCompact.MaxDepth; i++)
        {
            nested = new WireStructValue([[BondCompact.Field(0, BondType.Struct, nested)]]);
        }

        AssertWireThrows(() => BondCompact.EncodeStruct(nested.Layers), "Depth > MaxDepth rejected");

        // Duplicate / unordered field IDs
        AssertWireThrows(() => BondCompact.EncodeStruct(
        [[
            BondCompact.Field(2, BondType.Bool, true),
            BondCompact.Field(1, BondType.Bool, true),
        ]]), "Unordered fields rejected");

        // XUID strictness
        TestAssert.Equal("2535430000430099", Xuid.CanonicalXuid("2535430000430099"), "Canonical XUID accepted");
        foreach (var badXuid in new[] { null, "", "0", "01", "18446744073709551616", "abc" })
        {
            var threw = false;
            try { _ = Xuid.CanonicalXuid(badXuid); }
            catch (XuidException) { threw = true; }
            TestAssert.True(threw, $"Invalid XUID '{badXuid}' rejected");
        }
    }
}
