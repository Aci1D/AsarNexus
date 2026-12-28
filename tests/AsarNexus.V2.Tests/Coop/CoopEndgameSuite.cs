using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

public static class CoopEndgameSuite
{
    private const ulong LeaderXuid = 2535430000007001UL;
    private const ulong GuestXuid = 2535430000007002UL;

    public static void Register(TestRegistry registry)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        registry.Add("Coop.Endgame", "MatchEndQuitAndCompletionNeverMutateCampaignSelection",
            MatchEndQuitAndCompletionNeverMutateCampaignSelection);
        registry.Add("Coop.Endgame", "LeaveGameRequestInGameCancelsForLeaderAndSoloButNotMultiPlayerGuest",
            LeaveGameRequestInGameCancelsForLeaderAndSoloButNotMultiPlayerGuest);
        registry.Add("Coop.Endgame", "ClearGameAction27HeldWhilePostgameUiOpenAndReleasedBeforeTheaterLobby",
            ClearGameAction27HeldWhilePostgameUiOpenAndReleasedBeforeTheaterLobby);
        registry.Add("Coop.Endgame", "NormalCampaignClearsAfterSimulationAndReturnsAfterUnload",
            NormalCampaignClearsAfterSimulationAndReturnsAfterUnload);
    }

    [SupportedOSPlatform("windows")]
    private static async Task MatchEndQuitAndCompletionNeverMutateCampaignSelection()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("no-autoadvance");
        try
        {
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new RecordingMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

            await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader-tms"), leaderPipe);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            var w3Halsey = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w3_halsey");
            var selectionBytes = EncodeMissionState(w3Halsey, difficulty: 2, skullMask: 0x0001u, variant: "campaignnormal");

            // Match 1: early quit / uncompleted -> selection MUST remain byte-for-byte unchanged on w3_halsey.
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(selectionBytes));
            var launch1 = await backend.WaitLaunchAsync(ct);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.CurrentRoomPhase == CoopRoomPhase.HandingOff,
                ct, "Match 1 entered HandingOff");
            await host.NotifyMatchInGameAsync(launch1.RoomGeneration, launch1.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Match 1 entered InGame");

            var grantsBeforeQuit = leaderPipe.SnapshotLobbyGrants().Count;
            await host.NotifyMatchEndedAsync(launch1.RoomGeneration, launch1.MatchGeneration,
                completed: false, playedLevel: w3Halsey, reason: "MATCH_ENDED_UNCOMPLETED", ct: ct);
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                HasClearGameReadyUpload(leaderPipe, grantsBeforeQuit),
                ct, "Match 1 quit returned to lobby");

            var afterQuitSelection = ExtractLatestReadyCampaignBytes(leaderPipe, grantsBeforeQuit);
            TestAssert.True(afterQuitSelection.AsSpan().SequenceEqual(selectionBytes),
                "Quit match end MUST NOT mutate CampaignSelectionBytes");

            // Match 2: true completion -> selection MUST STILL remain byte-for-byte unchanged on w3_halsey (zero auto-advance).
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(selectionBytes));
            var launch2 = await backend.WaitLaunchAsync(ct);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.CurrentRoomPhase == CoopRoomPhase.HandingOff,
                ct, "Match 2 entered HandingOff");
            await host.NotifyMatchInGameAsync(launch2.RoomGeneration, launch2.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Match 2 entered InGame");

            var grantsBeforeWin = leaderPipe.SnapshotLobbyGrants().Count;
            await host.NotifyMatchEndedAsync(launch2.RoomGeneration, launch2.MatchGeneration,
                completed: true, playedLevel: w3Halsey, reason: "MATCH_COMPLETED", ct: ct);
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                HasClearGameReadyUpload(leaderPipe, grantsBeforeWin),
                ct, "Match 2 completion returned to lobby");

            var afterWinSelection = ExtractLatestReadyCampaignBytes(leaderPipe, grantsBeforeWin);
            TestAssert.True(afterWinSelection.AsSpan().SequenceEqual(selectionBytes),
                "True completion MUST NOT auto-advance or mutate CampaignSelectionBytes");
            var decodedAfterWin = ForgeCampaignCodec.DecodeCampaignClientState(afterWinSelection);
            TestAssert.Equal((int)w3Halsey.Mission, decodedAfterWin.MissionId!.Value, "MissionId stayed on w3_halsey after completion");
            TestAssert.Equal((int)w3Halsey.Sublevel, decodedAfterWin.LevelOffset!.Value, "LevelOffset stayed on 0 after completion");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task LeaveGameRequestInGameCancelsForLeaderAndSoloButNotMultiPlayerGuest()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var tempDir = CreateTempDir("leave-game-req");
        try
        {
            var w3Halsey = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w3_halsey");
            var selectionBytes = EncodeMissionState(w3Halsey, difficulty: 1, skullMask: 0u, variant: "campaignnormal");
            var leaveReqBody = ForgeGameSessionCodec.EncodeLeaveGameRequest(0);

            // Subtest A: 2P room -> non-leader guest LeaveGameRequest does NOT cancel match; leader LeaveGameRequest cancels immediately.
            {
                await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
                await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
                var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
                var backend = new RecordingMatchBackend();
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host-2p")), verifier);
                var start = await StartHostAsync(host, tcpPort, udpPort, ct);
                var inviteUri = start.Host!.ActiveInviteUri!;
                var parsed = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);

                await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader-2p"), leaderPipe);
                await using var guest = CreateTestAgent(Path.Combine(tempDir, "guest-2p"), guestPipe);

                TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                    LocalBootstrapSecret: start.LocalBootstrapSecret,
                    CoopJoin: new("Leader", LocalHostEndpoint: start.Host.Room!.AdvertisedTcpEndpoint, LocalHostFingerprint: parsed.Fingerprint,
                        RoomId: start.Host.Room.RoomId, RoomGeneration: start.Host.RoomGeneration)))).Ok, "2P leader join");
                TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("j1", ControlCommands.JoinCoopRoom,
                    InviteUri: inviteUri, CoopJoin: new("Guest")))).Ok, "2P guest join");
                TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("ls0", ControlCommands.JoinLeaderSquad))).Ok, "2P leader join lobby");
                await WaitUntilAsync(() =>
                    leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    host.Snapshot.Host?.Room?.LeaderLobbyReady == true, ct, "2P leader ready in lobby");
                TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1", ControlCommands.JoinLeaderSquad))).Ok, "2P guest join squad");
                await WaitUntilAsync(() =>
                    leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    host.CurrentRoomPhase == CoopRoomPhase.OpenLobby, ct, "2P converged in lobby");

                leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(selectionBytes));
                var launch = await backend.WaitLaunchAsync(ct);
                await WaitUntilAsync(() =>
                    leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                    guest.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                    host.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "2P handed off");
                await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "2P host InGame");

                // Guest submits LeaveGameRequest -> MUST NOT stop DS or cancel 2P match!
                guestPipe.EnqueueMailboxEntry(3, $"/lobbies/{guestPipe.CurrentPartyGuid:D}", "LobbyMessage", leaveReqBody);
                await Task.Delay(180, ct);
                TestAssert.Equal(0, backend.StopCount, "Non-leader guest LeaveGameRequest in 2P room MUST NOT stop DS");
                TestAssert.Equal(CoopRoomPhase.InGame, host.CurrentRoomPhase, "2P room stayed InGame after non-leader guest LeaveGameRequest");

                // Leader submits LeaveGameRequest -> MUST immediately cancel match and stop DS!
                var grantsBeforeCancel = leaderPipe.SnapshotLobbyGrants().Count;
                leaderPipe.EnqueueMailboxEntry(3, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}", "LobbyMessage", leaveReqBody);
                var stoppedGen = await backend.WaitStopAsync(ct);
                TestAssert.Equal(launch.MatchGeneration, stoppedGen, "Leader LeaveGameRequest in 2P InGame stopped DS immediately");
                await WaitUntilAsync(() =>
                    host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                    leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    HasClearGameReadyUpload(leaderPipe, grantsBeforeCancel),
                    ct, "2P room returned cleanly to lobby after leader LeaveGameRequest");

                var afterCancelSelection = ExtractLatestReadyCampaignBytes(leaderPipe, grantsBeforeCancel);
                TestAssert.True(afterCancelSelection.AsSpan().SequenceEqual(selectionBytes),
                    "Leader LeaveGameRequest preserved CampaignSelectionBytes without advancing");
            }

            // Subtest B: 1P solo-in-coop-room -> LeaveGameRequest in InGame cancels match immediately!
            {
                await using var soloPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
                var verifier = new FakeVerifier(new ForgeProcessIdentity(soloPipe.SimulatedPid, soloPipe.SimulatedCreation, LeaderXuid));
                var backend = new RecordingMatchBackend();
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host-1p")), verifier);
                var start = await StartHostAsync(host, tcpPort, udpPort, ct);
                var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

                await using var solo = CreateTestAgent(Path.Combine(tempDir, "solo-1p"), soloPipe);
                await StageAndAssembleLeaderAsync(solo, start, parsed, ct);

                soloPipe.EnqueueMailboxEntry(2, $"/lobbies/{soloPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(selectionBytes));
                var launch = await backend.WaitLaunchAsync(ct);
                await WaitUntilAsync(() => solo.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.CurrentRoomPhase == CoopRoomPhase.HandingOff,
                    ct, "1P handed off");
                await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "1P host InGame");

                soloPipe.EnqueueMailboxEntry(3, $"/lobbies/{soloPipe.CurrentPartyGuid:D}", "LobbyMessage", leaveReqBody);
                var stoppedGen = await backend.WaitStopAsync(ct);
                TestAssert.Equal(launch.MatchGeneration, stoppedGen, "1P solo LeaveGameRequest in InGame stopped DS immediately");
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.OpenLobby && solo.CurrentCoopPhase == CoopClientPhase.InRoomLobby,
                    ct, "1P solo room returned cleanly to lobby after LeaveGameRequest");
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ClearGameAction27HeldWhilePostgameUiOpenAndReleasedBeforeTheaterLobby()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("pgcr-hold-a27");
        try
        {
            var w3Halsey = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w3_halsey");
            var arcadeState = EncodeMissionState(w3Halsey, difficulty: 2, skullMask: 0u, variant: "campaignarcade");

            // Subtest A: Action 27 ClearGame Ready is held while postgameUi == 4 (even across extra RoomStatePush revisions)
            // and released IMMEDIATELY when postgameUi drops to 0 even while Forge is still in ClientTeardown (Op12NodeHash == 0).
            {
                await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
                var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
                var backend = new RecordingMatchBackend();
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host-a")), verifier);
                var start = await StartHostAsync(host, tcpPort, udpPort, ct);
                var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

                await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader-a"), leaderPipe);
                await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

                leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(arcadeState));
                var launch = await backend.WaitLaunchAsync(ct);
                await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.CurrentRoomPhase == CoopRoomPhase.HandingOff,
                    ct, "Entered HandingOff");
                await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Entered InGame");

                // Simulate ClientEndGame showing campaign_carnage PGCR (postgameUi == 4, not on theater_lobby).
                leaderPipe.Op12NodeHash = 0u;
                leaderPipe.Op12PostgameUi = 4u;
                var grantsBeforeEnd = leaderPipe.SnapshotLobbyGrants().Count;

                await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration,
                    completed: true, playedLevel: w3Halsey, reason: "MATCH_COMPLETED", ct: ct);
                await WaitUntilAsync(() =>
                    !leaderPipe.BridgeEnabled &&
                    leaderPipe.ActiveGameGrantLeaseId == 0 &&
                    host.CurrentRoomPhase == CoopRoomPhase.OpenLobby,
                    ct, "Host returned to OpenLobby and client disarmed match transport");

                var revAfterClearGame = host.Snapshot.Host!.Room!.RoomRevision;

                // Trigger another RoomStatePush revision bump while postgameUi == 4 to prove mailbox drain stays alive
                // while Ready Action 27 uploads remain strictly held!
                var joinabilityBody = BondCompact.EncodeStruct(
                [
                    [BondCompact.Field(0, BondType.String, WireText.Encode("SetJoinability"))],
                    [BondCompact.Field(0, BondType.Int32, (int)FireteamJoinabilityStatus.InviteOnly)],
                ]);
                leaderPipe.EnqueueMailboxEntry(3, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}", "LobbyMessage", joinabilityBody);
                await WaitUntilAsync(() => host.Snapshot.Host!.Room!.RoomRevision > revAfterClearGame,
                    ct, "Mailbox drain processed SetJoinability while holding Action 27 for PGCR");
                await Task.Delay(150, ct);

                TestAssert.True(!HasClearGameReadyUpload(leaderPipe, grantsBeforeEnd),
                    "ClearGame Action 27 Ready upload MUST stay held while postgameUi == 4 across revision bumps");
                TestAssert.Equal(CoopClientPhase.InDedicatedMatch, leader.CurrentCoopPhase,
                    "Client remained in InDedicatedMatch while PGCR open");

                // Player clicks Continue (LeaveExitExperience): postgameUi drops 4 -> 0 while Forge is still in ClientTeardown (Op12NodeHash == 0)!
                leaderPipe.Op12PostgameUi = 0u;
                await WaitUntilAsync(() => HasClearGameReadyUpload(leaderPipe, grantsBeforeEnd),
                    ct, "ClearGame Action 27 Ready uploaded IMMEDIATELY once postgameUi dropped to 0 (before theater_lobby mount)");
                TestAssert.Equal(CoopClientPhase.InDedicatedMatch, leader.CurrentCoopPhase,
                    "Return barrier still awaits theater_lobby after Action 27 Ready release");

                // Forge finishes teardown and mounts theater_lobby -> settles into InRoomLobby cleanly!
                leaderPipe.Op12NodeHash = CoopNativeFrames.TheaterLobbyNodeHash;
                await WaitUntilAsync(() =>
                    leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.InCoreLobby,
                    ct, "Client settled into InRoomLobby once theater_lobby mounted");
            }

            // Subtest B: Generous safety ceiling (configured to 220ms here) ensures ClearGame Action 27 can never deadlock if postgameUi sticks.
            {
                await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
                var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
                var backend = new RecordingMatchBackend();
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host-b")), verifier);
                var start = await StartHostAsync(host, tcpPort, udpPort, ct);
                var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

                await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader-b"), leaderPipe,
                    pgcrHoldTimeout: TimeSpan.FromMilliseconds(220));
                await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

                leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(arcadeState));
                var launch = await backend.WaitLaunchAsync(ct);
                await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.CurrentRoomPhase == CoopRoomPhase.HandingOff,
                    ct, "Subtest B entered HandingOff");
                await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Subtest B entered InGame");

                leaderPipe.Op12NodeHash = 0u;
                leaderPipe.Op12PostgameUi = 4u;
                var grantsBeforeEnd = leaderPipe.SnapshotLobbyGrants().Count;

                await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration,
                    completed: true, playedLevel: w3Halsey, reason: "MATCH_COMPLETED", ct: ct);

                await WaitUntilAsync(() => HasClearGameReadyUpload(leaderPipe, grantsBeforeEnd),
                    ct, "Safety ceiling released held ClearGame Action 27 upload even when postgameUi stayed 4");
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task NormalCampaignClearsAfterSimulationAndReturnsAfterUnload()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var tempDir = CreateTempDir("normal-endgame");
        try
        {
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid));
            var backend = new RecordingMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host")), verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            var clock = new RenewalClock();
            await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader"), pipe, clock: clock);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w3_halsey");
            var mission = EncodeMissionState(level, difficulty: 2, skullMask: 0, variant: "campaignnormal");
            pipe.EnqueueMailboxEntry(2, $"/lobbies/{pipe.CurrentPartyGuid:D}/start", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(mission));
            var launch = await backend.WaitLaunchAsync(ct);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                host.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "Entered HandingOff");
            await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Entered InGame");

            var next = CampaignCatalog.BuiltIn.ResolveNextPlayable(level)!;
            var initialGame = pipe.SnapshotGameGrants().Single();
            await WaitUntilAsync(() => pipe.SnapshotLobbyGrants().Any(g =>
                !string.IsNullOrEmpty(ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot).GameSessionGrainId)),
                ct, "Initial Action 27 game session is published");
            var grantsBeforeAdvance = pipe.SnapshotLobbyGrants().Count;
            var actionsBeforeAdvance = pipe.SnapshotEvents().Count;
            var nextMission = ForgeCampaignCodec.AdvanceToMission(mission, (int)next.Mission, levelOffset: 0);
            await host.NotifyMissionAdvanceAsync(launch.RoomGeneration, launch.MatchGeneration,
                new DsMissionAdvanceRequest(RecordingMatchBackend.FirstMatchId, 1, nextMission), ct);
            await WaitUntilAsync(() => pipe.SnapshotGameGrants().Count >= 2, ct, "Action 34 immediately published the new mission");
            var advanced = pipe.SnapshotGameGrants().Last();
            var decoded = ForgeGameSessionCodec.DecodeGameSessionState(advanced.Snapshot);
            TestAssert.True(advanced.GameId == initialGame.GameId && advanced.Revision > initialGame.Revision &&
                decoded.State == GameSessionStage.InGame && decoded.GameSessionActivationNonce == 1,
                "Mission update retains the same native GameId and active game stage");
            TestAssert.True(pipe.BridgeEnabled && pipe.SnapshotLobbyGrants().Count == grantsBeforeAdvance &&
                pipe.SnapshotEvents().Skip(actionsBeforeAdvance).All(e => !e.StartsWith("Action2:") && !e.StartsWith("Action3:")),
                "A mission push leaves Action 2, Action 3 and Action 27 untouched");
            clock.Advance(TimeSpan.FromSeconds(121));
            await WaitUntilAsync(() => pipe.SnapshotGameGrants().Any(g => g.Revision > advanced.Revision), ct, "Periodic Action 34 renewal observed");
            TestAssert.True(pipe.SnapshotGameGrants().Where(g => g.Revision > advanced.Revision)
                .All(g => g.Snapshot.AsSpan().SequenceEqual(advanced.Snapshot)),
                "Every renewed Action 34 lease uses the newer mission bytes");

            var grantsBeforeEnd = pipe.SnapshotLobbyGrants().Count;
            pipe.Op12NodeHash = 0;
            pipe.Op12InCampaignWorld = true;
            pipe.Op12LifecycleState = 3;
            pipe.ReturnEmptyOp12Payload = true;
            await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration, completed: true,
                playedLevel: next, reason: "MATCH_COMPLETED", ct: ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.OpenLobby, ct, "Host completed the match");
            await ObserveHeldActionsAsync("Empty op 12");

            pipe.ReturnEmptyOp12Payload = false;
            await ObserveHeldActionsAsync("ClientInGame without PGCR");

            pipe.Op12LifecycleState = 1;
            pipe.Op12NodeHash = CoopNativeFrames.TheaterLobbyNodeHash;
            await WaitUntilAsync(() => !pipe.BridgeEnabled && HasClearGameReadyUpload(pipe, grantsBeforeEnd),
                ct, "ClientPreGame permits Action 3 and Action 27 while the campaign map is still loaded");
            await ObservePendingReturnAsync("Campaign world still loaded");

            pipe.Op12ScreenReady = false;
            pipe.Op12InCampaignWorld = false;
            await ObservePendingReturnAsync("Theater lobby screen still loading");

            pipe.Op12ScreenReady = true;
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.InCoreLobby,
                ct, "Client and host settled into the ready theater lobby after unload");

            async Task ObserveHeldActionsAsync(string window)
            {
                await ObserveOp12PollsAsync(window);
                TestAssert.True(pipe.BridgeEnabled && !HasClearGameReadyUpload(pipe, grantsBeforeEnd),
                    $"{window} held Action 3 and Action 27");
            }

            async Task ObservePendingReturnAsync(string window)
            {
                await ObserveOp12PollsAsync(window);
                TestAssert.Equal(CoopClientPhase.InDedicatedMatch, leader.CurrentCoopPhase, $"{window} held the return barrier");
            }

            Task ObserveOp12PollsAsync(string window)
            {
                var count = pipe.Op12RequestCount;
                return WaitUntilAsync(() => pipe.Op12RequestCount >= count + 4, ct, $"{window} observed by op 12 polling");
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static byte[] EncodeMissionState(CampaignLevel level, int difficulty, uint skullMask, string variant) =>
        ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission,
            GameVariantDefinition = variant,
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(difficulty, skullMask),
            ActiveZoneSet = string.Empty,
            LevelOffset = (int)level.Sublevel,
            CoreSaveLocalOverride = string.Empty,
        });

    [SupportedOSPlatform("windows")]
    private static bool HasClearGameReadyUpload(FakeForgeProbePipe pipe, int skipCount) =>
        pipe.SnapshotLobbyGrants().Skip(skipCount).Any(static g =>
        {
            var p = ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot);
            return p.SessionGameStartStatus == SessionGameStartStatus.Ready && p.GameSessionGrainId is null;
        });

    [SupportedOSPlatform("windows")]
    private static byte[] ExtractLatestReadyCampaignBytes(FakeForgeProbePipe pipe, int skipCount)
    {
        var readyGrant = pipe.SnapshotLobbyGrants().Skip(skipCount).Last(static g =>
        {
            var p = ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot);
            return p.SessionGameStartStatus == SessionGameStartStatus.Ready && p.GameSessionGrainId is null;
        });
        var decoded = ForgeLobbyCodec.DecodeLobbySessionParameters(readyGrant.Snapshot);
        return ForgeMatchCodec.CampaignUiClientData(decoded.CampaignUiProperties!)!;
    }

    [SupportedOSPlatform("windows")]
    private static ForgeAgentActor CreateTestAgent(
        string clientTmsDir,
        FakeForgeProbePipe pipe,
        TimeSpan? pgcrHoldTimeout = null,
        TimeProvider? clock = null) =>
        new(new ForgeAgentOptions(
            TimeProvider: clock,
            TmsLocalRoot: clientTmsDir,
            ApplyTmsForgeAcl: false,
            RelayLocalPort: 0,
            LocalBundleReadyOverride: true,
            UdpBurstInterval: TimeSpan.FromMilliseconds(30),
            UdpBurstWindow: TimeSpan.FromMilliseconds(250),
            NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
            NativeLoopMatchInterval: TimeSpan.FromMilliseconds(25),
            PostMatchPollInterval: TimeSpan.FromMilliseconds(25),
            ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult()),
            PgcrAction27HoldTimeout: pgcrHoldTimeout));

    [SupportedOSPlatform("windows")]
    private static async Task StageAndAssembleLeaderAsync(
        ForgeAgentActor leader, ControlReply start, CoopInvite parsed, CancellationToken ct)
    {
        TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
            LocalBootstrapSecret: start.LocalBootstrapSecret,
            CoopJoin: new("Leader", LocalHostEndpoint: start.Host!.Room!.AdvertisedTcpEndpoint, LocalHostFingerprint: parsed.Fingerprint,
                RoomId: start.Host.Room.RoomId, RoomGeneration: start.Host.RoomGeneration)))).Ok, "Leader join");
        TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("asm", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
        await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "Leader reached InRoomLobby");
    }

    private static RoomAuthorityActor CreateHost(
        int tcpPort, int udpPort, IMatchBackend backend, TmsStore tmsStore, ILocalForgeIdentityVerifier verifier) =>
        new(new RoomAuthorityOptions(
            OverrideTcpListenPort: tcpPort,
            OverrideUdpProbePort: udpPort,
            MatchBackend: backend,
            TmsStore: tmsStore,
            LocalIdentityVerifier: verifier,
            DsManifestValidator: static _ => new DsRuntimeInspection(
                true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0"),
            HandoffAckTimeout: TimeSpan.FromSeconds(5),
            PeerInactivityTimeout: TimeSpan.FromSeconds(15),
            PeerWriteTimeout: TimeSpan.FromSeconds(5),
            WatchdogInterval: TimeSpan.FromMilliseconds(50)));

    private static async Task<ControlReply> StartHostAsync(RoomAuthorityActor host, int tcpPort, int udpPort, CancellationToken ct)
    {
        var net = new CoopNetworkOptions("127.0.0.1", tcpPort, $"127.0.0.1:{tcpPort}", $"127.0.0.1:{udpPort}");
        var opts = new CoopRoomOptions(net, @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: true, ReusableInvite: true);
        var reply = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("start-host", ControlCommands.StartHost, RoomOptions: opts)).WaitAsync(ct);
        TestAssert.True(reply.Ok && reply.Host?.ActiveInviteUri is not null, $"Host started: {reply.Error?.Code}");
        return reply;
    }

    private static (int TcpPort, int UdpPort) AllocateTcpAndUdpPorts()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var tcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        return (tcpPort, udpPort);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {description}");
            }
            try { await Task.Delay(20, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Test deadline expired waiting for: {description}");
            }
        }
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-endgame-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class FakeVerifier(ForgeProcessIdentity identity) : ILocalForgeIdentityVerifier
    {
        public Task<LocalForgeVerificationResult> VerifyAsync(int pid, long creation, ulong xuid, CancellationToken ct)
        {
            var claimed = new ForgeProcessIdentity(pid, creation, xuid);
            var ok = claimed == identity;
            return Task.FromResult(new LocalForgeVerificationResult(identity, ok ? identity : null, ok ? null : "MISMATCH"));
        }
    }

    private sealed class RecordingMatchBackend : IMatchBackend
    {
        public static Guid FirstMatchId { get; } = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private static readonly Guid GameId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        private readonly Channel<MatchLaunchRequest> launches = Channel.CreateUnbounded<MatchLaunchRequest>();
        private readonly Channel<ulong> stops = Channel.CreateUnbounded<ulong>();
        private int stopCount;

        public int StopCount => Volatile.Read(ref stopCount);

        public ValueTask<MatchLaunchRequest> WaitLaunchAsync(CancellationToken ct) => launches.Reader.ReadAsync(ct);
        public ValueTask<ulong> WaitStopAsync(CancellationToken ct) => stops.Reader.ReadAsync(ct);

        public Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            launches.Writer.TryWrite(request);
            return Task.FromResult(new MatchReadyTicket(
                MatchGeneration: request.MatchGeneration,
                SelectionRevision: 1,
                RunId: $"run-{request.MatchGeneration}",
                DsCreation: 987654321UL,
                GameId16: Convert.ToHexString(GameId.ToByteArray()),
                GameSessionGrainId: GameId.ToString("D"),
                LobbyActivityId: FirstMatchId.ToString("D"),
                ReadySinceUtc: DateTimeOffset.UtcNow,
                GameSessionStateBytes: ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState())));
        }

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<byte[]> ApplyMissionAdvanceAsync(MissionAdvanceRequest request, CancellationToken ct)
        {
            var match = ForgeMatchCodec.DefaultMatchSettings();
            match["matchId"] = request.MatchId.ToString("D");
            match["campaignUi"] = ForgeMatchCodec.NewCampaignUi(request.CampaignClientStateBytes, null);
            return Task.FromResult(ForgeGameSessionCodec.EncodeGameSessionState(new GameSessionState
            {
                State = GameSessionStage.InGame,
                GameSessionGrainId = GameId.ToString("D"),
                GameSessionActivationNonce = 1,
                MatchSettings = ForgeMatchCodec.EncodeMatchSettings(match),
            }));
        }

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct)
        {
            Interlocked.Increment(ref stopCount);
            stops.Writer.TryWrite(matchGeneration);
            return Task.CompletedTask;
        }
    }

    private sealed class RenewalClock : TimeProvider
    {
        private long offset;
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref offset);
        public void Advance(TimeSpan time) => Interlocked.Add(ref offset, (long)(time.TotalSeconds * TimestampFrequency));
    }
}
