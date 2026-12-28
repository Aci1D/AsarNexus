using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Host;

namespace AsarNexus.V2.Tests.Coop;

public static class LobbyProjectorSuite
{
    private const ulong LeaderXuid = 2535430000001001UL;
    private const ulong GuestXuid = 2535430000002002UL;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.LobbyProjector", "JoinabilityFocusActivityAndLeaveGameWithFireteamEnforceLeaderAuthority",
            JoinabilityFocusActivityAndLeaveGameWithFireteamEnforceLeaderAuthority);
        registry.Add("Coop.LobbyProjector", "LeaveGameRequestCancelsForLeaderOrSoloButNotMultiPlayerGuest",
            LeaveGameRequestCancelsForLeaderOrSoloButNotMultiPlayerGuest);
        registry.Add("Coop.LobbyProjector", "MultiSlotVerifiedResumePreservesIndependentSlotsAndValidatesLeader",
            MultiSlotVerifiedResumePreservesIndependentSlotsAndValidatesLeader);
        registry.Add("Coop.LobbyProjector", nameof(MissionReselectionClearsStaleSlotOnlyForLobbyUpdate),
            MissionReselectionClearsStaleSlotOnlyForLobbyUpdate);
        registry.Add("Coop.LobbyProjector", "LeaveLobbyTransitionsToStagedOmitsPlayerPreservesNonceAndAllowsReEntry",
            LeaveLobbyTransitionsToStagedOmitsPlayerPreservesNonceAndAllowsReEntry);
    }

    private static Task JoinabilityFocusActivityAndLeaveGameWithFireteamEnforceLeaderAuthority()
    {
        var now = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        var partyId = Guid.NewGuid();
        var ledger = new SeatLedger(Guid.NewGuid(), 1, partyId, RoomTopologyMode.LocalLeaderHosted, reusableInvite: true, dsManifestReady: true, nowUtc: now);
        TestAssert.True(ledger.TryStageLocalLeader(Guid.NewGuid(), "inst-leader", "Leader", true, out var leader, out _), "Stage leader");
        TestAssert.True(ledger.TryStageRemoteInvite(CoopRoomPhase.OpenLobby, Guid.NewGuid(), "inst-guest", false, ledger.ActiveInviteToken, "Guest", true, now, out var guest, out _), "Stage guest");
        _ = ledger.BindIdentity(leader!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);
        _ = ledger.BindIdentity(guest!, GuestXuid, 1, PeerOriginKind.AuthenticatedRemotePeer);

        var projector = new LobbyProjector();
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 1 });
        var initOutcome = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(1, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "InitializeLobby", initBody));
        TestAssert.True(initOutcome.Receipt.Applied && !initOutcome.IsBenign, "InitializeLobby applied");

        // 1. SetJoinability & UpdatedCurrentFireteamJoinabilityStatus
        var inviteOnlyBody = EncodeSubjectInt32("SetJoinability", (int)FireteamJoinabilityStatus.InviteOnly);
        var guestJoinability = projector.ProcessMailboxEntry(ledger, guest!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(2, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", inviteOnlyBody));
        TestAssert.True(!guestJoinability.Receipt.Applied && guestJoinability.Receipt.Code == "LEADER_REQUIRED", "Guest SetJoinability rejected");

        var leaderJoinability = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(3, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", inviteOnlyBody));
        TestAssert.True(leaderJoinability.Receipt.Applied && !leaderJoinability.IsBenign && leaderJoinability.RoomStateChanged,
            "Leader SetJoinability applied and changed room state");
        TestAssert.Equal(FireteamJoinabilityStatus.InviteOnly, projector.Joinability, "Joinability updated to InviteOnly");

        var closedBody = EncodeSubjectInt32("UpdatedCurrentFireteamJoinabilityStatus", (int)FireteamJoinabilityStatus.Closed);
        var leaderClosed = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(4, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", closedBody));
        TestAssert.True(leaderClosed.Receipt.Applied && leaderClosed.RoomStateChanged, "UpdatedCurrentFireteamJoinabilityStatus applied");
        var projected = ForgeLobbyCodec.DecodeLobbySessionParameters(projector.ProjectLobbyParametersBytes(ledger, leader!, CoopRoomPhase.OpenLobby));
        TestAssert.Equal(FireteamJoinabilityStatus.Closed, projected.FireteamJoinabilityStatus, "Projected joinability matches Closed");

        var invalidJoinability = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(5, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", EncodeSubjectInt32("SetJoinability", 99)));
        TestAssert.True(!invalidJoinability.Receipt.Applied && invalidJoinability.Receipt.Code == "JOINABILITY_INVALID",
            "Out-of-range joinability rejected");

        // 2. LobbyMenuActivityFocus updates RoomStatePush.FocusActivity while preserving CurrentActivity == None
        var focusMenusBody = EncodeSubjectInt32("LobbyMenuActivityFocus", (int)LobbyMenuActivity.Menus);
        var guestFocus = projector.ProcessMailboxEntry(ledger, guest!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(6, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", focusMenusBody));
        TestAssert.True(!guestFocus.Receipt.Applied && guestFocus.Receipt.Code == "LEADER_REQUIRED", "Guest LobbyMenuActivityFocus rejected");

        var leaderFocus = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(7, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", focusMenusBody));
        TestAssert.True(leaderFocus.Receipt.Applied && !leaderFocus.IsBenign && leaderFocus.RoomStateChanged, "Leader FocusActivity=Menus applied");
        TestAssert.Equal((int)LobbyMenuActivity.Menus, projector.FocusActivity, "FocusActivity recorded Menus (5)");

        var focusCampaignBody = EncodeSubjectInt32("LobbyMenuActivityFocus", (int)LobbyMenuActivity.Campaign);
        var leaderCampaignFocus = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(8, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", focusCampaignBody));
        TestAssert.True(leaderCampaignFocus.Receipt.Applied && leaderCampaignFocus.RoomStateChanged, "Leader FocusActivity=Campaign applied");
        var push = projector.BuildRoomStatePush(ledger, leader!, CoopRoomPhase.OpenLobby);
        TestAssert.Equal((int)LobbyMenuActivity.Campaign, push.FocusActivity, "RoomStatePush exposes tracked FocusActivity");
        var projectedAfterFocus = ForgeLobbyCodec.DecodeLobbySessionParameters(push.NativeLobbySnapshotBody!);
        TestAssert.Equal(LobbyMenuActivity.None, projectedAfterFocus.CurrentActivity,
            "CurrentActivity remains None until UpdateCampaignUi publishes CampaignSelectionBytes");

        // 3. LeaveGameWithFireteam cancels PreparingMatch, HandingOff, and InGame for leader only
        var leaveFireteamBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveGameWithFireteam"u8.ToArray())], []]);
        var guestLeaveFireteam = projector.ProcessMailboxEntry(ledger, guest!, CoopRoomPhase.PreparingMatch,
            new SubmittedMailboxEntry(9, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveFireteamBody));
        TestAssert.True(!guestLeaveFireteam.Receipt.Applied && guestLeaveFireteam.Receipt.Code == "LEADER_REQUIRED",
            "Guest LeaveGameWithFireteam rejected");

        var leaderLeaveInLobby = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(10, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveFireteamBody));
        TestAssert.True(leaderLeaveInLobby.Receipt.Applied && !leaderLeaveInLobby.CancelMatchRequested,
            "Leader LeaveGameWithFireteam in OpenLobby does not cancel match");

        var leaderLeavePreparing = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.PreparingMatch,
            new SubmittedMailboxEntry(11, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveFireteamBody));
        TestAssert.True(leaderLeavePreparing.Receipt.Applied && !leaderLeavePreparing.IsBenign && leaderLeavePreparing.CancelMatchRequested,
            "Leader LeaveGameWithFireteam in PreparingMatch requests match cancellation");

        var leaderLeaveInGame = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.InGame,
            new SubmittedMailboxEntry(12, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveFireteamBody));
        TestAssert.True(leaderLeaveInGame.Receipt.Applied && !leaderLeaveInGame.IsBenign && leaderLeaveInGame.CancelMatchRequested,
            "Leader LeaveGameWithFireteam in InGame requests match cancellation");

        // 4. Unknown benign command sets IsBenign == true
        var benignBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "FireteamLeaderAck"u8.ToArray())], []]);
        var benign = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(13, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", benignBody));
        TestAssert.True(benign.Receipt.Applied && benign.IsBenign && !benign.RoomStateChanged,
            "Unknown benign command marks IsBenign=true");

        return Task.CompletedTask;
    }

    private static Task LeaveGameRequestCancelsForLeaderOrSoloButNotMultiPlayerGuest()
    {
        var now = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        var partyId = Guid.NewGuid();
        var leaveBody = ForgeGameSessionCodec.EncodeLeaveGameRequest(0);

        // 1. 2P room: non-leader guest LeaveGameRequest does NOT cancel active match; leader LeaveGameRequest cancels with PLAYER_LEFT_MATCH.
        var ledger2p = new SeatLedger(Guid.NewGuid(), 1, partyId, RoomTopologyMode.LocalLeaderHosted, true, true, now);
        TestAssert.True(ledger2p.TryStageLocalLeader(Guid.NewGuid(), "inst-leader", "Leader", true, out var leader, out _), "Stage 2P leader");
        TestAssert.True(ledger2p.TryStageRemoteInvite(CoopRoomPhase.OpenLobby, Guid.NewGuid(), "inst-guest", false, ledger2p.ActiveInviteToken, "Guest", true, now, out var guest, out _), "Stage 2P guest");
        _ = ledger2p.BindIdentity(leader!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);
        _ = ledger2p.BindIdentity(guest!, GuestXuid, 1, PeerOriginKind.AuthenticatedRemotePeer);

        var projector = new LobbyProjector();
        var leaderLobby = projector.ProcessMailboxEntry(ledger2p, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(1, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveBody));
        TestAssert.True(leaderLobby.Receipt.Applied && !leaderLobby.CancelMatchRequested && !leaderLobby.RoomStateChanged,
            "Leader LeaveGameRequest in OpenLobby does not cancel match");

        foreach (var activePhase in new[] { CoopRoomPhase.PreparingMatch, CoopRoomPhase.HandingOff, CoopRoomPhase.InGame })
        {
            var guestLeave = projector.ProcessMailboxEntry(ledger2p, guest!, activePhase,
                new SubmittedMailboxEntry(2, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveBody));
            TestAssert.True(guestLeave.Receipt.Applied && !guestLeave.CancelMatchRequested && !guestLeave.RoomStateChanged && guestLeave.CancelMatchReason is null,
                $"Non-leader guest LeaveGameRequest in 2P {activePhase} does NOT cancel match");

            var leaderLeave = projector.ProcessMailboxEntry(ledger2p, leader!, activePhase,
                new SubmittedMailboxEntry(3, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveBody));
            TestAssert.True(leaderLeave.Receipt.Applied && !leaderLeave.IsBenign && leaderLeave.CancelMatchRequested && leaderLeave.RoomStateChanged,
                $"Leader LeaveGameRequest in 2P {activePhase} requests match cancellation");
            TestAssert.Equal("PLAYER_LEFT_MATCH", leaderLeave.CancelMatchReason,
                $"Leader LeaveGameRequest in {activePhase} carries PLAYER_LEFT_MATCH reason");
        }

        // 2. 1P solo-in-coop-room (OccupiedCount == 1): cancels match immediately even if actor.IsLeader is false.
        var ledger1p = new SeatLedger(Guid.NewGuid(), 2, partyId, RoomTopologyMode.LocalLeaderHosted, true, true, now);
        TestAssert.True(ledger1p.TryStageLocalLeader(Guid.NewGuid(), "inst-solo", "Solo", true, out var solo, out _), "Stage 1P solo");
        _ = ledger1p.BindIdentity(solo!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);

        var soloLeaderLeave = projector.ProcessMailboxEntry(ledger1p, solo!, CoopRoomPhase.InGame,
            new SubmittedMailboxEntry(4, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveBody));
        TestAssert.True(soloLeaderLeave.Receipt.Applied && soloLeaderLeave.CancelMatchRequested && soloLeaderLeave.CancelMatchReason == "PLAYER_LEFT_MATCH",
            "1P solo leader LeaveGameRequest in InGame cancels match");

        solo!.IsLeader = false;
        var soloNonLeaderLeave = projector.ProcessMailboxEntry(ledger1p, solo, CoopRoomPhase.InGame,
            new SubmittedMailboxEntry(5, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LobbyMessage", leaveBody));
        TestAssert.True(soloNonLeaderLeave.Receipt.Applied && soloNonLeaderLeave.CancelMatchRequested && soloNonLeaderLeave.CancelMatchReason == "PLAYER_LEFT_MATCH",
            "1P solo seat (OccupiedCount <= 1) LeaveGameRequest in InGame cancels match even if !IsLeader");

        return Task.CompletedTask;
    }

    private static Task MultiSlotVerifiedResumePreservesIndependentSlotsAndValidatesLeader()
    {
        var now = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        var partyId = Guid.NewGuid();
        var ledger = new SeatLedger(Guid.NewGuid(), 1, partyId, RoomTopologyMode.LocalLeaderHosted, true, true, now);
        TestAssert.True(ledger.TryStageLocalLeader(Guid.NewGuid(), "inst-leader", "Leader", true, out var leader, out _), "Stage leader");
        _ = ledger.BindIdentity(leader!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);
        leader!.Lifecycle = CoopSeatLifecycle.InCoreLobby;

        var projector = new LobbyProjector();
        _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(0, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "InitializeLobby",
                ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 1 })));
        _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(0, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}/join", "JoinLobbyRequest",
                ForgeJoinCodec.EncodeJoinRequest(new JoinRequest { Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 }, Machine = new LocalMachineInfo() })));
        TestAssert.True(projector.VerifiedResume is null && !projector.HasVerifiedResumes, "Empty projector has no verified resumes");

        var slot7 = new CoopTmsResumeIntent(LeaderXuid.ToString(), 7, "Save/Campaign/Slot0.gs", 1, 19, 2, "", 2, 0x0001, new string('7', 64), now, LevelOffset: 1);
        var slot9 = new CoopTmsResumeIntent(LeaderXuid.ToString(), 9, "Save/Campaign/Slot2.gs", 1, 19, 3, "", 3, 0x0002, new string('9', 64), now, LevelOffset: 0);
        var slot5 = new CoopTmsResumeIntent(LeaderXuid.ToString(), 5, "Auto/Campaign.gs", 2, 19, 1, "", 1, 0x0004, new string('5', 64), now, LevelOffset: 1);

        TestAssert.True(projector.SetVerifiedResume(slot7, out _), "Set slot 7");
        TestAssert.Equal(7, projector.VerifiedResume!.SlotId, "VerifiedResume returns slot 7 when slot 5 absent");

        TestAssert.True(projector.SetVerifiedResume(slot9, out _), "Set slot 9");
        TestAssert.Equal(9, projector.VerifiedResume!.SlotId, "VerifiedResume returns most recently updated slot 9 when slot 5 absent");
        TestAssert.True(projector.TryGetVerifiedResume(7, out var got7) && got7.MissionId == 2, "Slot 7 preserved after slot 9");
        TestAssert.True(projector.TryGetVerifiedResume(9, out var got9) && got9.MissionId == 3, "Slot 9 stored");

        TestAssert.True(projector.SetVerifiedResume(slot5, out _), "Set slot 5");
        TestAssert.Equal(5, projector.VerifiedResume!.SlotId, "VerifiedResume prefers slot 5 once present");
        TestAssert.True(projector.TryGetVerifiedResume(7, out _) && projector.TryGetVerifiedResume(9, out _), "Slots 7 and 9 preserved after slot 5");

        // UpdateCampaignUi selects slot 7 -> updating slot 5 MUST NOT overwrite slot 7 CampaignSelectionBytes,
        // while updating slot 7 MUST re-align CampaignSelectionBytes!
        var uiSlot7 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 2, GameVariantDefinition = "campaignnormal", GameVariantOptions = CampaignCatalog.BuildVariantOptions(0, 0u),
            CampaignSlotId = 7, ActiveZoneSet = string.Empty, LevelOffset = 0, SaveGameVersion = 19, CoreSaveLocalOverride = string.Empty,
        });
        var uiOut = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(uiSlot7)));
        TestAssert.True(uiOut.Receipt.Applied, "UpdateCampaignUi(slot=7) accepted");
        var revAfterUi = projector.CampaignSelectionRevision;

        var slot5Updated = slot5 with { SaveRevision = 3, Difficulty = 3 };
        TestAssert.True(projector.SetVerifiedResume(slot5Updated, out _), "Update slot 5 while slot 7 selected");
        TestAssert.Equal(revAfterUi, projector.CampaignSelectionRevision, "Updating slot 5 did not alter slot 7 CampaignSelectionBytes");

        var slot7Updated = slot7 with { SaveRevision = 2, Difficulty = 3, SkullMask = 0x0008 };
        TestAssert.True(projector.SetVerifiedResume(slot7Updated, out _), "Update slot 7 while slot 7 selected");
        TestAssert.True(projector.CampaignSelectionRevision > revAfterUi, "Updating active slot 7 re-aligned CampaignSelectionBytes");
        var realigned = ForgeCampaignCodec.DecodeCampaignClientState(projector.CampaignSelectionBytes!);
        TestAssert.True(CampaignCatalog.TryParseVariantOptions(realigned.GameVariantOptions, out var realignedOpts), "Parse realigned options");
        TestAssert.Equal(3, realignedOpts.Difficulty, "Re-aligned slot 7 Difficulty");
        TestAssert.Equal(0x0008u, realignedOpts.SkullMask, "Re-aligned slot 7 SkullMask");

        // Uncommitted slot 8 rejected in both UpdateCampaignUi and StartCampaign.
        var uiSlot8 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 1, CampaignSlotId = 8 });
        var badUi = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(uiSlot8)));
        TestAssert.True(!badUi.Receipt.Applied && badUi.Receipt.Code == "CAMPAIGN_RESUME_SLOT_NOT_VERIFIED", "UpdateCampaignUi rejects uncommitted slot 8");

        // Wrong-leader verified resume rejected with CAMPAIGN_RESUME_SLOT_MISMATCH.
        var foreignSlot6 = new CoopTmsResumeIntent(GuestXuid.ToString(), 6, "Auto/Challenge.gs", 1, 19, 1, "", 2, 0, new string('6', 64), now, LevelOffset: 1);
        TestAssert.True(projector.SetVerifiedResume(foreignSlot6, out _), "Set slot 6 with foreign leader XUID");
        var startSlot6 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 1, CampaignSlotId = 6 });
        var wrongLeader = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(startSlot6)));
        TestAssert.True(!wrongLeader.Receipt.Applied && wrongLeader.Receipt.Code == "CAMPAIGN_RESUME_SLOT_MISMATCH",
            "StartCampaign rejects slot whose verified resume belongs to another leader");

        var fresh = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(4, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(ForgeCampaignCodec.EncodeCampaignClientState(ForgeCampaignCodec.DefaultCampaignClientState()))));
        TestAssert.True(fresh.StartCampaign is { ActiveResume: null } start &&
            ForgeCampaignCodec.DecodeCampaignClientState(start.CampaignClientStateBytes) is { MissionId: 2, CampaignSlotId: null },
            "Fresh Start inherits the lobby mission while leaving the previously selected manual slot behind");

        // ClearVerifiedResumes & SetVerifiedResume(null) both clear all slots.
        projector.ClearVerifiedResumes();
        TestAssert.True(projector.VerifiedResume is null && !projector.HasVerifiedResumes && !projector.TryGetVerifiedResume(5, out _) && !projector.TryGetVerifiedResume(7, out _),
            "ClearVerifiedResumes cleared all slots");
        TestAssert.True(projector.SetVerifiedResume(slot7, out _), "Re-add slot 7");
        TestAssert.True(projector.SetVerifiedResume(null, out _), "SetVerifiedResume(null) succeeds");
        TestAssert.True(projector.VerifiedResume is null && !projector.HasVerifiedResumes, "SetVerifiedResume(null) cleared all slots");

        return Task.CompletedTask;
    }

    private static Task MissionReselectionClearsStaleSlotOnlyForLobbyUpdate()
    {
        const int savedMission = 2, newMission = 3;
        const byte slot = 5;
        const int saveRevision = 12;
        const ushort skulls = 0x8004;
        var now = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        foreach (var topology in new[] { RoomTopologyMode.LocalLeaderHosted, RoomTopologyMode.DedicatedUnattended })
        {
            var partyId = Guid.NewGuid();
            var ledger = new SeatLedger(Guid.NewGuid(), 1, partyId, topology, true, true, now);
            var localHost = topology == RoomTopologyMode.LocalLeaderHosted;
            var connection = Guid.NewGuid();
            SeatRecord? seat;
            var staged = localHost
                ? ledger.TryStageLocalLeader(connection, "inst-leader", "Leader", true, out seat, out _)
                : ledger.TryStageRemoteInvite(CoopRoomPhase.OpenLobby, connection, "inst-leader", false,
                    ledger.ActiveInviteToken, "Leader", true, now, out seat, out _);
            TestAssert.True(staged && seat is { IsLeader: true }, $"{topology}: stage leader");
            var leader = seat!;
            _ = ledger.BindIdentity(leader, LeaderXuid, 1,
                localHost ? PeerOriginKind.VerifiedLocalProcess : PeerOriginKind.AuthenticatedRemotePeer);
            leader.UdpVerified = true;

            var projector = new LobbyProjector();
            var checkpoint = new CoopTmsResumeIntent(LeaderXuid.ToString(), slot, "Auto/Campaign.gs",
                saveRevision, 19, savedMission, "checkpoint_zone", 2, skulls, new string('5', 64), now, LevelOffset: 1);
            TestAssert.True(projector.SetVerifiedResume(checkpoint, out _), $"{topology}: verify slot");
            var resumeState = new CampaignClientState
            {
                MissionId = savedMission,
                CampaignSlotId = slot,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(2, skulls),
                ActiveZoneSet = "checkpoint_zone",
                LevelOffset = 1,
                SaveGameVersion = 19,
            };
            var resumeBytes = ForgeCampaignCodec.EncodeCampaignClientState(resumeState);
            ulong sequence = 0;
            MailboxProcessOutcome Submit(string command, byte[] body) =>
                projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                    new SubmittedMailboxEntry(++sequence, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", command, body));

            TestAssert.True(Submit("UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(resumeBytes)).Receipt.Applied,
                $"{topology}: show the selected checkpoint");
            var staleSelection = ForgeCampaignCodec.UpdateSelection(resumeBytes, missionId: newMission);
            var change = Submit("UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(staleSelection));
            TestAssert.True(change.Receipt.Applied && change.RoomStateChanged && change.StartCampaign is null,
                $"{topology}: selecting a different mission with the old slot updates only the lobby");

            var snapshot = ForgeLobbyCodec.DecodeLobbySessionParameters(
                projector.ProjectLobbyParametersBytes(ledger, leader, CoopRoomPhase.OpenLobby));
            var selectedBytes = ForgeMatchCodec.CampaignUiClientData(snapshot.CampaignUiProperties!)!;
            var selected = ForgeCampaignCodec.DecodeCampaignClientState(selectedBytes);
            TestAssert.True(selected is { MissionId: newMission, CampaignSlotId: null, SaveGameVersion: null, ActiveZoneSet: "", LevelOffset: 0 },
                $"{topology}: lobby snapshot projects the new mission from its beginning");
            var originalOptions = ForgeCampaignCodec.DecodeCampaignClientState(staleSelection).GameVariantOptions;
            TestAssert.True(selected.GameVariantDefinition == resumeState.GameVariantDefinition &&
                selected.GameVariantOptions!.AsSpan().SequenceEqual(originalOptions),
                $"{topology}: variant and bonded options are preserved");

            var revision = projector.CampaignSelectionRevision;
            var repeated = Submit("UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(staleSelection));
            TestAssert.True(repeated.Receipt.Applied && !repeated.RoomStateChanged && projector.CampaignSelectionRevision == revision,
                $"{topology}: repeated selection is idempotent");
            resumeState.MissionId = newMission;
            resumeState.CoreSaveLocalOverride = "local-checkpoint";
            var overrideUpdate = Submit("UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(
                ForgeCampaignCodec.EncodeCampaignClientState(resumeState)));
            TestAssert.True(overrideUpdate.Receipt is { Applied: false, Code: "CAMPAIGN_RESUME_MISSION_MISMATCH" },
                $"{topology}: an explicit local checkpoint override remains rejected");

            var staleStart = Submit("StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(staleSelection));
            TestAssert.True(staleStart.Receipt is { Applied: false, Code: "CAMPAIGN_RESUME_MISSION_MISMATCH" } && staleStart.StartCampaign is null,
                $"{topology}: opening with the mismatched slot remains rejected");
            var freshStart = Submit("StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(selectedBytes));
            TestAssert.True(freshStart.StartCampaign is { ActiveResume: null } start && (int)start.TargetLevel.Mission == newMission,
                $"{topology}: the projected mission starts without a checkpoint");
            var resumeStart = Submit("StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(resumeBytes));
            TestAssert.True(resumeStart.StartCampaign is { ActiveResume: { SlotId: slot, SaveRevision: saveRevision } } resume &&
                (int)resume.TargetLevel.Mission == savedMission, $"{topology}: the original slot and revision remain available for resume");
        }

        return Task.CompletedTask;
    }

    private static Task LeaveLobbyTransitionsToStagedOmitsPlayerPreservesNonceAndAllowsReEntry()
    {
        var now = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        var partyId = Guid.NewGuid();
        var ledger = new SeatLedger(Guid.NewGuid(), 1, partyId, RoomTopologyMode.LocalLeaderHosted, reusableInvite: true, dsManifestReady: true, nowUtc: now);
        TestAssert.True(ledger.TryStageLocalLeader(Guid.NewGuid(), "inst-leader", "Leader", true, out var leader, out _), "Stage leader");
        TestAssert.True(ledger.TryStageRemoteInvite(CoopRoomPhase.OpenLobby, Guid.NewGuid(), "inst-guest", false, ledger.ActiveInviteToken, "Guest", true, now, out var guest, out _), "Stage guest");
        var leaderNonce = ledger.BindIdentity(leader!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);
        var guestNonce = ledger.BindIdentity(guest!, GuestXuid, 1, PeerOriginKind.AuthenticatedRemotePeer);

        var projector = new LobbyProjector();
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 1 });
        var localInfoBody = ForgePlayerCodec.EncodeLocalPlayerInfo(new LocalPlayerInfo { IsOnlineEnabled = true });
        var leaveBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);

        // Protocol InitializeLobby / LocalPlayerInfo alone MUST NOT promote to InCoreLobby!
        _ = projector.ProcessMailboxEntry(ledger, leader!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(1, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "InitializeLobby", initBody));
        _ = projector.ProcessMailboxEntry(ledger, guest!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(2, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LocalPlayerInfo", localInfoBody));
        TestAssert.True(leader!.Lifecycle != CoopSeatLifecycle.InCoreLobby && guest!.Lifecycle != CoopSeatLifecycle.InCoreLobby,
            "Protocol mailbox commands alone must NOT promote to InCoreLobby without native Action 26 evidence");

        // Confirm native Action 26 evidence on both seats -> InCoreLobby!
        leader!.Lifecycle = CoopSeatLifecycle.InCoreLobby;
        guest!.Lifecycle = CoopSeatLifecycle.InCoreLobby;

        var bothIn = ForgeLobbyCodec.DecodeLobbySessionParameters(
            projector.ProjectLobbyParametersBytes(ledger, leader, CoopRoomPhase.OpenLobby));
        TestAssert.Equal(2, bothIn.Players!.Count, "Both joined seats projected in LobbySessionParameters");

        // Waiting seat (!InStartupRoster) MUST NEVER receive GameSessionGrainId or Starting during HandingOff/InGame!
        leader.InStartupRoster = true;
        guest.InStartupRoster = false;
        projector.PublishHandoffGameSession("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", Guid.NewGuid().ToString("D"));
        var participantSnap = ForgeLobbyCodec.DecodeLobbySessionParameters(
            projector.ProjectLobbyParametersBytes(ledger, leader, CoopRoomPhase.HandingOff));
        var waitingSnap = ForgeLobbyCodec.DecodeLobbySessionParameters(
            projector.ProjectLobbyParametersBytes(ledger, guest, CoopRoomPhase.HandingOff));
        TestAssert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", participantSnap.GameSessionGrainId, "StartupRoster participant receives GSG");
        TestAssert.Equal(SessionGameStartStatus.Starting, participantSnap.SessionGameStartStatus, "StartupRoster participant sees Starting");
        TestAssert.True(waitingSnap.GameSessionGrainId is null, "Waiting seat outside StartupRoster receives null GSG");
        TestAssert.Equal(SessionGameStartStatus.Ready, waitingSnap.SessionGameStartStatus, "Waiting seat outside StartupRoster stays Ready");
        projector.ClearActiveGameSession();
        leader.InStartupRoster = false;

        // Guest leaves native lobby -> seat & nonce preserved, lifecycle Staged, omitted from Players.
        var guestLeave = projector.ProcessMailboxEntry(ledger, guest, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(3, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LeaveLobby", leaveBody));
        TestAssert.True(guestLeave.Receipt.Applied && guestLeave.RoomStateChanged, "Guest LeaveLobby applied with RoomStateChanged=true");
        TestAssert.True(!guest.JoinedNativeLobby && guest.Lifecycle == CoopSeatLifecycle.Staged, "Guest transitioned to Staged");
        TestAssert.Equal(guestNonce, guest.ClientActivationNonce, "Guest constant ClientActivationNonce preserved");
        var afterGuestLeave = ForgeLobbyCodec.DecodeLobbySessionParameters(
            projector.ProjectLobbyParametersBytes(ledger, leader, CoopRoomPhase.OpenLobby));
        TestAssert.Equal(1, afterGuestLeave.Players!.Count, "Departed guest omitted from LobbySessionParameters.Players");
        TestAssert.Equal(LeaderXuid.ToString(), afterGuestLeave.Players[0].Key, "Leader remains in Players");

        // Leader Seat 0 leaves native lobby -> seat & nonce preserved, lifecycle Staged, omitted from Players.
        var leaderLeave = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(4, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "LeaveLobby", leaveBody));
        TestAssert.True(leaderLeave.Receipt.Applied && leaderLeave.RoomStateChanged, "Leader LeaveLobby applied with RoomStateChanged=true");
        TestAssert.True(!leader.JoinedNativeLobby && leader.Lifecycle == CoopSeatLifecycle.Staged, "Leader transitioned to Staged");
        TestAssert.Equal(leaderNonce, leader.ClientActivationNonce, "Leader constant ClientActivationNonce preserved");
        var afterLeaderLeave = ForgeLobbyCodec.DecodeLobbySessionParameters(
            projector.ProjectLobbyParametersBytes(ledger, leader, CoopRoomPhase.OpenLobby));
        TestAssert.Equal(0, afterLeaderLeave.Players!.Count, "Departed leader omitted from LobbySessionParameters.Players");

        // Re-joining restores JoinedNativeLobby -> InCoreLobby + Players membership with unchanged nonce.
        _ = ledger.BindIdentity(leader, LeaderXuid, 2, PeerOriginKind.VerifiedLocalProcess);
        _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(5, 1, 1, 3, $"/h5pc/lobbies/{partyId:D}", "JoinLobbyRequest",
                ForgeJoinCodec.EncodeJoinRequest(new JoinRequest())));
        TestAssert.True(leader.JoinedNativeLobby && leader.Lifecycle == CoopSeatLifecycle.IdentityBound, "Protocol re-entry restores membership");
        TestAssert.Equal(leaderNonce, leader.ClientActivationNonce, "Leader kept constant nonce across LeaveLobby + re-entry");
        var afterReEntry = ForgeLobbyCodec.DecodeLobbySessionParameters(
            projector.ProjectLobbyParametersBytes(ledger, leader, CoopRoomPhase.OpenLobby));
        TestAssert.Equal(1, afterReEntry.Players!.Count, "Re-entered leader projected back into Players");

        return Task.CompletedTask;
    }

    private static byte[] EncodeSubjectInt32(string subject, int value) =>
        BondCompact.EncodeStruct(
        [
            [BondCompact.Field(0, BondType.String, WireText.Encode(subject))],
            value == 0 ? [] : [BondCompact.Field(0, BondType.Int32, value)],
        ]);
}
