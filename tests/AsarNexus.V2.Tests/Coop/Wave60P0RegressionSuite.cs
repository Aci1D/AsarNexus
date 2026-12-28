using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

public static class Wave60P0RegressionSuite
{
    private const ulong LeaderXuid = 2535430000007001UL;
    private const ulong GuestXuid = 2535430000007002UL;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Wave60.P0", "BondCompactOverflowThrowsWireExceptionNotOom",
            BondCompactOverflowThrowsWireExceptionNotOom);
        registry.Add("Wave60.P0", "FourPlayerContractsSchedulerActiveZoneSetAndStaleTmsPush",
            FourPlayerContractsSchedulerActiveZoneSetAndStaleTmsPush);
        if (!OperatingSystem.IsWindows()) return;
        registry.Add("Wave60.P0", "MidMatchLeaderRebindPreservesUdpPortAndRecoversMatchEndLobbyClearGame",
            MidMatchLeaderRebindPreservesUdpPortAndRecoversMatchEndLobbyClearGame);
        registry.Add("Wave60.P0", "DsPipeBridgeStartPreservesPeerStagingAndTmsStoreGuardsCollisionsAndDisplay",
            DsPipeBridgeStartPreservesPeerStagingAndTmsStoreGuardsCollisionsAndDisplay);
        registry.Add("Wave60.P0", "DedicatedUnattendedLeaderPromotionAnd26sReconnectUdpRecovery",
            DedicatedUnattendedLeaderPromotionAnd26sReconnectUdpRecovery);
        registry.Add("Wave60.P0", "PostMatchGuestDeferredTmsManifestArrivesBeforeClearGame",
            PostMatchGuestDeferredTmsManifestArrivesBeforeClearGame);
    }

    private static Task BondCompactOverflowThrowsWireExceptionNotOom()
    {
        // Field 1 BondType.String with varint length 0x7FFFFFFF (previously wrapped Position + count < 0 -> OOM).
        byte[] stringOverflow = [0x07, (byte)((1 << 5) | BondType.String), 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x00];
        AssertWireException(() => _ = BondCompact.DecodeStruct(stringOverflow), "BondCompact String 0x7FFFFFFF overflow");

        // Field 1 BondType.WString with varint length 0x3FFFFFFF (int.MaxValue / 2).
        byte[] wstringOverflow = [0x07, (byte)((1 << 5) | BondType.WString), 0xFF, 0xFF, 0xFF, 0xFF, 0x03, 0x00];
        AssertWireException(() => _ = BondCompact.DecodeStruct(wstringOverflow), "BondCompact WString 0x3FFFFFFF overflow");

        // Nested BondType.Struct with varint length 0x7FFFFFFF.
        byte[] nestedStructOverflow = [0x07, (byte)((1 << 5) | BondType.Struct), 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x00];
        AssertWireException(() => _ = BondCompact.DecodeStruct(nestedStructOverflow), "BondCompact nested Struct 0x7FFFFFFF overflow");

        // Top-level ReadStruct with varint length 0x7FFFFFFF.
        byte[] topStructOverflow = [0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x00];
        AssertWireException(() => _ = BondCompact.DecodeStruct(topStructOverflow), "BondCompact top-level Struct 0x7FFFFFFF overflow");

        // BondType.String with varint length 0x7FFFFFFF at non-zero Position inside a larger frame (tests Take() guard too).
        byte[] offsetStringOverflow = [0x09, (byte)((0 << 5) | BondType.Int8), 0x42, (byte)((1 << 5) | BondType.String), 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x00];
        AssertWireException(() => _ = BondCompact.DecodeStruct(offsetStringOverflow), "BondCompact offset String 0x7FFFFFFF overflow");

        return Task.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    private static async Task MidMatchLeaderRebindPreservesUdpPortAndRecoversMatchEndLobbyClearGame()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("rebind-clear-game");
        try
        {
            // 1. Direct LobbyProjector invariant: OpenLobby + PendingClearGameNotification propagates ClearGame=true.
            var unitLedger = new SeatLedger(Guid.NewGuid(), 1, Guid.NewGuid(), RoomTopologyMode.LocalLeaderHosted, true, true, DateTimeOffset.UtcNow);
            TestAssert.True(unitLedger.TryStageLocalLeader(Guid.NewGuid(), "inst-0", "Leader", true, out var unitSeat, out _), "Unit leader staged");
            unitSeat!.PendingClearGameNotification = true;
            var unitPush = new LobbyProjector().BuildRoomStatePush(unitLedger, unitSeat, CoopRoomPhase.OpenLobby, clearGame: false);
            TestAssert.True(unitPush.ClearGame, "LobbyProjector must propagate ClearGame=true when OpenLobby && PendingClearGameNotification");

            // 2. Deterministic wire-level verification with PeerSessionClient:
            //    (A) Mid-match RebindSeat while UdpProbe is stopped returns 127.0.0.1:{udpPort} (NEVER :0);
            //    (B) Disconnect mid-match -> match ends while offline -> RebindSeat + RequestRoomState emits ClearGame=true!
            var (wireTcp, wireUdp) = AllocateTcpAndUdpPorts();
            var wirePid = Environment.ProcessId;
            var wireCre = DateTime.UtcNow.ToFileTimeUtc() - 5_000_000L;
            var wireVerifier = new FakeVerifier(new ForgeProcessIdentity(wirePid, wireCre, LeaderXuid));
            await using (var wireHost = CreateHost(wireTcp, wireUdp, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "wire-tms")), wireVerifier))
            {
                var wireStart = await StartHostAsync(wireHost, wireTcp, wireUdp, ct);
                var wireInvite = CoopInviteWire.ParseInviteUri(wireStart.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
                var wireRoomId = wireStart.Host.Room!.RoomId;
                var wireRoomGen = wireStart.Host.RoomGeneration;
                var wireEndpoint = wireStart.Host.Room.AdvertisedTcpEndpoint;

                var prepareHandoffTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var p1 = await PeerSessionClient.ConnectAsync(wireEndpoint, wireInvite.Fingerprint, wireRoomGen,
                    onPushFrame: (_, frame) =>
                    {
                        if (frame.Type == CoopPeerMessageTypes.PrepareHandoff) prepareHandoffTcs.TrySetResult();
                        return ValueTask.CompletedTask;
                    },
                    onDisconnected: static (_, _) => { },
                    cancellationToken: ct);
                var staged = await p1.RedeemLocalBootstrapAsync(new RedeemLocalBootstrapRequest(
                    wireRoomId.ToString("D"), wireRoomGen, wireStart.LocalBootstrapSecret!, "Leader", true), ct);
                TestAssert.Equal($"127.0.0.1:{wireUdp}", staged.UdpTicket.TargetEndpoint, "Initial stage local UDP endpoint");
                await using (var probeClient = new UdpProbeClient(staged.UdpTicket, (byte)staged.Slot,
                    burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromSeconds(1)))
                {
                    TestAssert.True((await probeClient.BurstProbeAsync(ct)).Succeeded, "Initial UDP probe");
                }
                _ = await p1.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true), ct);
                var bindRes = await p1.BindForgeIdentityAsync(new BindForgeIdentityRequest(wirePid, wireCre, LeaderXuid.ToString(), 1UL, 1UL), ct);

                var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
                {
                    Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
                    Machine = new LocalMachineInfo(),
                });
                _ = await p1.SubmitMailboxAsync(new SubmitMailboxRequest(staged.ConnectionInstanceId,
                [
                    new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{wireHost.ActiveSharedPartyGuid:D}", "InitializeLobby",
                        ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby())),
                    new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{wireHost.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest",
                        joinBody),
                ]), ct);
                _ = await p1.ReportNativeLobbyStateAsync(new ReportNativeLobbyStateRequest(
                    ConnectionInstanceId: staged.ConnectionInstanceId,
                    AdmissionGeneration: bindRes.AdmissionGeneration,
                    ForgePid: wirePid,
                    ForgeCreationFileTime: wireCre,
                    IdentityRevision: 1UL,
                    ProviderKind: CoopNativeFrames.LobbyProviderCore,
                    PartyGuid: wireHost.ActiveSharedPartyGuid,
                    CoreLobbyGeneration: 1u,
                    Connected: true,
                    ReadError: 0u,
                    Connecting: false,
                    Recovery: false,
                    FrontendSafe: true,
                    InCoreLobbyReady: true), ct);
                TestAssert.True(wireHost.CurrentRoomPhase == CoopRoomPhase.OpenLobby && wireHost.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                    "Wire host advanced to OpenLobby with LeaderLobbyReady");

                var level0 = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
                var startBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
                {
                    MissionId = (int)level0.Mission, GameVariantDefinition = "campaignnormal",
                    GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                    ActiveZoneSet = string.Empty, LevelOffset = (int)level0.Sublevel, CoreSaveLocalOverride = string.Empty,
                });
                _ = await p1.SubmitMailboxAsync(new SubmitMailboxRequest(staged.ConnectionInstanceId,
                [
                    new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{wireHost.ActiveSharedPartyGuid:D}", "StartCampaign",
                        ForgeGameSessionCodec.EncodeStartCampaign(startBytes)),
                ]), ct);
                await prepareHandoffTcs.Task.WaitAsync(ct);
                _ = await p1.SendHandoffAckAsync(new HandoffAckRequest(1UL, true, null, staged.ConnectionInstanceId), ct);
                await WaitUntilAsync(() => wireHost.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "Wire host HandingOff");
                await wireHost.NotifyMatchInGameAsync(wireRoomGen, 1UL, ct);
                await WaitUntilAsync(() => wireHost.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Wire host InGame");
                TestAssert.True(!wireHost.IsUdpProbeRunning && wireHost.ActiveUdpProbePort == 0, "Wire host UdpProbe stopped during match");

                // Drop p1 while InGame -> rebind while STILL InGame -> verify UDP port is wireUdp (NEVER :0)!
                await p1.DisposeAsync();
                await WaitUntilAsync(() => wireHost.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.DisconnectedGrace,
                    ct, "Wire seat entered DisconnectedGrace mid-match");
                var p2 = await PeerSessionClient.ConnectAsync(wireEndpoint, wireInvite.Fingerprint, wireRoomGen,
                    static (_, _) => ValueTask.CompletedTask, static (_, _) => { }, cancellationToken: ct);
                var reboundMidMatch = await p2.RebindSeatAsync(
                    new RebindSeatRequest(wireRoomId.ToString("D"), wireRoomGen, staged.Slot, staged.RebindSecret, LeaderXuid.ToString()), ct);
                TestAssert.Equal($"127.0.0.1:{wireUdp}", reboundMidMatch.UdpTicket.TargetEndpoint,
                    "Mid-match leader RebindSeat must preserve non-zero UDP port instead of :0");

                // Drop p2 while InGame -> end match BEFORE p3 reconnects -> p3 RebindSeat + RequestRoomState MUST emit ClearGame=true!
                await p2.DisposeAsync();
                await WaitUntilAsync(() => wireHost.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.DisconnectedGrace,
                    ct, "Wire seat entered DisconnectedGrace before match end");
                await wireHost.NotifyMatchEndedAsync(wireRoomGen, 1UL, completed: true, playedLevel: level0, reason: "MATCH_COMPLETED", ct: ct);
                await WaitUntilAsync(() => wireHost.CurrentRoomPhase == CoopRoomPhase.OpenLobby, ct, "Wire host returned to OpenLobby while seat offline");

                var clearNotifications = 0;
                await using var p3 = await PeerSessionClient.ConnectAsync(wireEndpoint, wireInvite.Fingerprint, wireRoomGen,
                    (_, frame) =>
                    {
                        if (frame.Type == CoopPeerMessageTypes.RoomStatePush &&
                            CoopPeerFraming.DeserializePayload(frame.Payload, CoopPeerJsonContext.Default.RoomStatePush).ClearGame)
                            Interlocked.Increment(ref clearNotifications);
                        return ValueTask.CompletedTask;
                    }, static (_, _) => { }, cancellationToken: ct);
                var reboundPostMatch = await p3.RebindSeatAsync(
                    new RebindSeatRequest(wireRoomId.ToString("D"), wireRoomGen, staged.Slot, reboundMidMatch.RebindSecret, LeaderXuid.ToString()), ct);
                TestAssert.Equal($"127.0.0.1:{wireUdp}", reboundPostMatch.UdpTicket.TargetEndpoint, "Post-match rebind preserves UDP port");
                var postMatchPush = await p3.RequestRoomStateAsync(new RequestRoomStateRequest(reboundPostMatch.ConnectionInstanceId), ct);
                TestAssert.Equal(CoopRoomPhase.OpenLobby, postMatchPush.RoomPhase, "Post-match RequestRoomState phase");
                var repeated = await p3.RequestRoomStateAsync(new RequestRoomStateRequest(reboundPostMatch.ConnectionInstanceId), ct);
                TestAssert.True(!repeated.ClearGame, "ClearGame is consumed after the first delivery");
                TestAssert.Equal(1, Volatile.Read(ref clearNotifications) + (postMatchPush.ClearGame ? 1 : 0),
                    "Rebind broadcast and requested snapshot deliver exactly one missed ClearGame");
            }

            // 3. Full end-to-end Host + Leader ForgeAgentActor recovery & 2nd StartCampaign unblocked!
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var launchCount = 0;
            var backend = new FakeMatchBackend(onStartAsync: (_, _) => { Interlocked.Increment(ref launchCount); return Task.CompletedTask; });
            await using var host = CreateHost(tcpPort, udpPort, backend, new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var startReply = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsedInvite = CoopInviteWire.ParseInviteUri(startReply.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            var roomId = startReply.Host.Room!.RoomId;
            var roomGen = startReply.Host.RoomGeneration;
            var hostTcp = startReply.Host.Room.AdvertisedTcpEndpoint;

            await using var leader = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(250),
                UdpKeepaliveInterval: TimeSpan.FromMilliseconds(80),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ReconnectRetryInterval: TimeSpan.FromMilliseconds(50),
                ReconnectGraceWindow: TimeSpan.FromSeconds(10),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            var join = await leader.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "j0", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: startReply.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: parsedInvite.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)));
            TestAssert.True(join.Ok, $"Leader joined staging: {join.Error?.Code}");
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("asm", ControlCommands.JoinLeaderSquad))).Ok, "Leader entered lobby");

            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby && host.CurrentRoomPhase == CoopRoomPhase.OpenLobby && host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Leader reached InRoomLobby / Host OpenLobby");

            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            EnqueueStartCampaign(leaderPipe, host.ActiveSharedPartyGuid, level);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.HandingOff && leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch,
                ct, "Match #1 handed off and leader armed");
            await host.NotifyMatchInGameAsync(roomGen, 1UL, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Match #1 entered InGame");

            // Mid-match reconnect + match end -> post-match UDP re-probe succeeds (proves non-zero port) & 2nd launch unblocked!
            var preAbortRev = host.Snapshot.Host!.Room!.RoomRevision;
            TestAssert.True(await host.AbortSeatConnectionAsync(0, ct), "Aborted leader TLS mid-match");
            await WaitUntilAsync(() =>
                host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.DisconnectedGrace ||
                host.Snapshot.Host!.Room!.RoomRevision > preAbortRev,
                ct, "Host observed leader disconnect or fast rebind");
            await host.NotifyMatchEndedAsync(roomGen, 1UL, completed: true, playedLevel: level, reason: "MATCH_COMPLETED", ct: ct);

            await WaitUntilAsync(() =>
                host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0) is { Lifecycle: CoopSeatLifecycle.InCoreLobby, UdpVerified: true },
                ct, () => $"Post-reconnect match-end recovery (hostPhase={host.CurrentRoomPhase}, clientPhase={leader.CurrentCoopPhase})");
            TestAssert.True(!leaderPipe.BridgeEnabled && leaderPipe.ActiveGameGrantLeaseId == 0UL,
                "Leader disarmed CoopBridge and Action 34 after reconnect match-end recovery");

            EnqueueStartCampaign(leaderPipe, host.ActiveSharedPartyGuid, level);
            await WaitUntilAsync(() => Volatile.Read(ref launchCount) >= 2 && host.CurrentRoomPhase == CoopRoomPhase.HandingOff,
                ct, "Second StartCampaign launched cleanly without launch-blocked deadlock");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task DsPipeBridgeStartPreservesPeerStagingAndTmsStoreGuardsCollisionsAndDisplay()
    {
        var tempDir = CreateTempDir("tms-staging-guard");
        try
        {
            var store = new TmsStore(Path.Combine(tempDir, "tms"));
            var xuid1 = LeaderXuid.ToString();
            var xuid2 = GuestXuid.ToString();
            const string scid = CoopTmsConstants.ServerScid;
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5), "Slot 5 path");
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(6, out var slot6), "Slot 6 path");

            // 1. Seed a peer multi-chunk upload + a stale DS staging file in shared TmsStore/.staging/.
            var peerTx = $"peer-{xuid1}-upload1";
            var chunk1 = RandomNumberGenerator.GetBytes(32 * 1024);
            var chunk2 = RandomNumberGenerator.GetBytes(16 * 1024);
            var combined = new byte[chunk1.Length + chunk2.Length];
            Buffer.BlockCopy(chunk1, 0, combined, 0, chunk1.Length);
            Buffer.BlockCopy(chunk2, 0, combined, chunk1.Length, chunk2.Length);
            var expectedSha = Convert.ToHexString(SHA256.HashData(combined));

            var stagedPeer = store.PutChunk(new CoopTmsPutChunkRequest(xuid1, scid, slot5, peerTx, 0, chunk1, FinalBlock: false));
            TestAssert.True(stagedPeer.Accepted && !stagedPeer.Finalized, "Peer chunk 1 staged");

            var staleDs = store.PutChunk(new CoopTmsPutChunkRequest(xuid1, scid, slot6, "ds-abandoned-prev", 0, new byte[256], FinalBlock: false));
            TestAssert.True(staleDs.Accepted && !staleDs.Finalized, "Stale DS staging created");

            // 2. Start DsPipeBridge sharing the exact same TmsStore!
            var fakePid = Random.Shared.Next(50000, 59999);
            var fakeCre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 77UL;
            await using (var bridge = new DsPipeBridge(fakePid, fakeCre, uwpAcl: false, store, static (_, _) => ValueTask.CompletedTask, static _ => { }))
            {
                bridge.Start();
            }

            // Stale ds-* must be cleaned; active peer-* MUST survive and commit!
            TestAssert.True(!store.AbortTx(xuid1, "ds-abandoned-prev"), "DsPipeBridge.Start cleaned abandoned ds-* staging");
            var displayJson = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 0, 1, 0);
            var peerFinal = store.PutChunk(new CoopTmsPutChunkRequest(xuid1, scid, slot5, peerTx, chunk1.Length, chunk2, FinalBlock: true, expectedSha, displayJson));
            TestAssert.True(peerFinal.Finalized && string.Equals(peerFinal.Sha256Hex, expectedSha, StringComparison.OrdinalIgnoreCase),
                "Active peer staging survived DsPipeBridge.Start and committed cleanly");

            // 3. Offset-0 colliding txId with mismatched XUID or slot must throw TMS_TX_SCOPE_MISMATCH.
            var activeTx = "shared-collision-tx";
            _ = store.PutChunk(new CoopTmsPutChunkRequest(xuid1, scid, slot5, activeTx, 0, new byte[128], FinalBlock: false));
            AssertThrowsInvalidOp(() => _ = store.PutChunk(new CoopTmsPutChunkRequest(xuid2, scid, slot5, activeTx, 0, new byte[128], FinalBlock: false)),
                "TMS_TX_SCOPE_MISMATCH", "Offset-0 cross-XUID txId collision");
            AssertThrowsInvalidOp(() => _ = store.PutChunk(new CoopTmsPutChunkRequest(xuid1, scid, slot6, activeTx, 0, new byte[128], FinalBlock: false)),
                "TMS_TX_SCOPE_MISMATCH", "Offset-0 cross-slot txId collision");
            TestAssert.True(store.AbortTx(xuid1, activeTx), "Original tx still intact after rejected collisions");

            // 4. Overwriting committed slot 5 with saveFields == null must delete stale .display.txt!
            var displayPath = store.GetCommittedDataPath(xuid1, scid, slot5) + ".display.txt";
            TestAssert.True(File.Exists(displayPath), "Initial commit created .display.txt");
            var rawPayload = RandomNumberGenerator.GetBytes(2048);
            var rawSha = Convert.ToHexString(SHA256.HashData(rawPayload));
            _ = store.PutChunk(new CoopTmsPutChunkRequest(xuid1, scid, slot5, null, 0, rawPayload, FinalBlock: true, rawSha, DisplayNameJson: null));
            TestAssert.True(!File.Exists(displayPath), "Metadata-less commit deleted stale .display.txt");
            var readBack = store.GetFile(xuid1, scid, slot5);
            TestAssert.True(readBack.Found && readBack.Metadata?.SaveFields is null, "GetFile returned null SaveFields without stale display attachment");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static void AssertWireException(Action action, string label)
    {
        try { action(); }
        catch (WireException) { return; }
        catch (Exception ex) { throw new InvalidOperationException($"{label}: expected WireException but threw {ex.GetType().Name}: {ex.Message}", ex); }
        throw new InvalidOperationException($"{label}: expected WireException but succeeded.");
    }

    private static void AssertThrowsInvalidOp(Action action, string expectedMessage, string label)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(expectedMessage, StringComparison.Ordinal)) { return; }
        catch (Exception ex) { throw new InvalidOperationException($"{label}: expected InvalidOperationException({expectedMessage}) but threw {ex.GetType().Name}: {ex.Message}", ex); }
        throw new InvalidOperationException($"{label}: expected InvalidOperationException({expectedMessage}) but succeeded.");
    }

    [SupportedOSPlatform("windows")]
    private static void EnqueueStartCampaign(FakeForgeProbePipe pipe, Guid partyGuid, CampaignLevel level)
    {
        var bytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission, GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            ActiveZoneSet = string.Empty, LevelOffset = (int)level.Sublevel, CoreSaveLocalOverride = string.Empty,
        });
        pipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{partyGuid:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(bytes));
    }

    private static RoomAuthorityActor CreateHost(
        int tcpPort, int udpPort, IMatchBackend backend, TmsStore tmsStore, ILocalForgeIdentityVerifier verifier) =>
        new(new RoomAuthorityOptions(
            OverrideTcpListenPort: tcpPort, OverrideUdpProbePort: udpPort, MatchBackend: backend, TmsStore: tmsStore,
            LocalIdentityVerifier: verifier,
            DsManifestValidator: static _ => new DsRuntimeInspection(
                true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0"),
            HandoffAckTimeout: TimeSpan.FromSeconds(5), PeerInactivityTimeout: TimeSpan.FromSeconds(15),
            PeerWriteTimeout: TimeSpan.FromSeconds(5), WatchdogInterval: TimeSpan.FromMilliseconds(50)));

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
        return (tcpPort, ((IPEndPoint)udp.Client.LocalEndPoint!).Port);
    }

    private static Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string description) =>
        WaitUntilAsync(predicate, ct, () => description);

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, Func<string> describe)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {describe()}");
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-w60-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static async Task FourPlayerContractsSchedulerActiveZoneSetAndStaleTmsPush()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        // 1. SeatTmsScheduler defaults to 4 concurrent seats (SeatLedger.MaxSeats) and runs all 4 concurrently.
        TestAssert.Equal(SeatLedger.MaxSeats, SeatTmsScheduler.DefaultMaxConcurrentSeats, "DefaultMaxConcurrentSeats must equal SeatLedger.MaxSeats (4)");
        var scheduler = new SeatTmsScheduler();
        var allFourRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        for (var seat = 0; seat < 4; seat++)
        {
            var xuid = LeaderXuid + (ulong)seat;
            scheduler.Enqueue(xuid, async token =>
            {
                if (Interlocked.Increment(ref active) == 4) allFourRunning.TrySetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
            });
        }
        await allFourRunning.Task.WaitAsync(ct);
        TestAssert.Equal(4, scheduler.MaxObservedConcurrency, "All 4 seats must stream concurrently");
        release.TrySetResult();
        await scheduler.BeginTeardown().WaitAsync(ct);

        // 2. ActiveZoneSet length cap (>256 rejected, 256 accepted).
        var okZi = new string('z', CoopTmsConstants.MaxActiveZoneSetLength);
        var badZi = new string('z', CoopTmsConstants.MaxActiveZoneSetLength + 1);
        var okJson = $"{{\"cl\":0,\"cm\":1,\"di\":1,\"is\":\"0\",\"sv\":19,\"zi\":\"{okZi}\"}}";
        var badJson = $"{{\"cl\":0,\"cm\":1,\"di\":1,\"is\":\"0\",\"sv\":19,\"zi\":\"{badZi}\"}}";
        TestAssert.True(CoopTmsMetadataJson.TryParseDisplayNameJson(okJson, out _, out _), "256-char ActiveZoneSet accepted");
        TestAssert.True(!CoopTmsMetadataJson.TryParseDisplayNameJson(badJson, out _, out var ziErr) && ziErr == "TMS_METADATA_ZI_TOO_LONG",
            "257-char ActiveZoneSet rejected in TryParseDisplayNameJson");
        var sha = new string('A', 64);
        var badIntent = new CoopTmsResumeIntent(LeaderXuid.ToString(), 5, "Auto/Campaign.gs", 1, 19, 1, badZi, 1, 0, sha, DateTimeOffset.UtcNow);
        TestAssert.True(!badIntent.TryValidate(out _, out var resumeErr) && resumeErr == "TMS_RESUME_ZONESET_TOO_LONG",
            "257-char ActiveZoneSet rejected in CoopTmsResumeIntent.TryValidate");

        // 3. Leader change clears stale CampaignSlotId when new leader lacks verified resume.
        var projector = new LobbyProjector();
        var resume = new CoopTmsResumeIntent(LeaderXuid.ToString(), 5, "Auto/Campaign.gs", 1, 19, 2, "", 1, 0, sha, DateTimeOffset.UtcNow);
        TestAssert.True(projector.SetVerifiedResume(resume, out _), "Set verified resume for leader A");
        var ledger = new SeatLedger(Guid.NewGuid(), 1, Guid.NewGuid(), RoomTopologyMode.LocalLeaderHosted, true, true, DateTimeOffset.UtcNow);
        TestAssert.True(ledger.TryStageLocalLeader(Guid.NewGuid(), "c0", "A", true, out var s0, out _), "Stage A");
        _ = ledger.BindIdentity(s0!, LeaderXuid, 1UL, PeerOriginKind.VerifiedLocalProcess);
        var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.Mission == 2);
        var selBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission, GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            CampaignSlotId = 5, ActiveZoneSet = "", LevelOffset = (int)level.Sublevel, CoreSaveLocalOverride = "",
        });
        var selOutcome = projector.ProcessMailboxEntry(ledger, s0!, CoopRoomPhase.OpenLobby,
            new SubmittedMailboxEntry(1, 1, 1, 2, "/h5pc/lobbies/test", "UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(selBytes)));
        TestAssert.True(selOutcome.Receipt.Applied, "Leader A selected resume slot 5");
        projector.ClearVerifiedResumes();
        TestAssert.True(projector.ClearUnverifiedCampaignResumeSlot(GuestXuid), "ClearUnverifiedCampaignResumeSlot strips slot 5 for new leader");
        TestAssert.Equal((byte?)null, ForgeCampaignCodec.DecodeCampaignClientState(projector.CampaignSelectionBytes!).CampaignSlotId,
            "CampaignSlotId must be cleared after leader promotion without matching resume");

        // 4. Stale client TMS push (BaseSaveRevision < currentHostRevision) rejected by Host.
        if (!OperatingSystem.IsWindows()) return;
        var tempDir = CreateTempDir("stale-tms-push");
        try
        {
            var store = new TmsStore(Path.Combine(tempDir, "host-tms"));
            var dsData = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var dsMeta = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 0, 1, 0);
            _ = store.PutChunk(new CoopTmsPutChunkRequest(LeaderXuid.ToString(), CoopTmsConstants.ServerScid, "Auto/Campaign.gs",
                "ds-1", 0, dsData, true, Convert.ToHexString(SHA256.HashData(dsData)), dsMeta));
            var rev2 = store.PutChunk(new CoopTmsPutChunkRequest(LeaderXuid.ToString(), CoopTmsConstants.ServerScid, "Auto/Campaign.gs",
                "ds-2", 0, dsData, true, Convert.ToHexString(SHA256.HashData(dsData)), dsMeta));
            TestAssert.Equal(2L, rev2.SaveRevision, "Host DS committed revision 2");

            var (tcp, udp) = AllocateTcpAndUdpPorts();
            var pid = Environment.ProcessId;
            var cre = DateTime.UtcNow.ToFileTimeUtc() - 1_000_000L;
            await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), store, new FakeVerifier(new(pid, cre, LeaderXuid)));
            var start = await StartHostAsync(host, tcp, udp, ct);
            var inv = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            await using var peer = await PeerSessionClient.ConnectAsync(start.Host.Room!.AdvertisedTcpEndpoint, inv.Fingerprint,
                start.Host.RoomGeneration, static (_, _) => ValueTask.CompletedTask, static (_, _) => { }, cancellationToken: ct);
            var staged = await peer.RedeemLocalBootstrapAsync(new RedeemLocalBootstrapRequest(
                start.Host.Room.RoomId.ToString("D"), start.Host.RoomGeneration, start.LocalBootstrapSecret!, "Leader", true), ct);
            await using (var probe = new UdpProbeClient(staged.UdpTicket, (byte)staged.Slot,
                burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromSeconds(1)))
                TestAssert.True((await probe.BurstProbeAsync(ct)).Succeeded, "UDP probe");
            _ = await peer.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true), ct);
            _ = await peer.BindForgeIdentityAsync(new BindForgeIdentityRequest(pid, cre, LeaderXuid.ToString(), 1UL, 1UL), ct);

            var staleBytes = new byte[] { 9, 9, 9, 9 };
            var staleAck = await peer.PushTmsChunkAsync(new CoopTmsPeerChunkFrame(
                "stale-1", LeaderXuid.ToString(), CoopTmsConstants.ServerScid, 5, "Auto/Campaign.gs",
                0, 0, staleBytes.Length, Convert.ToHexString(SHA256.HashData(staleBytes)), staleBytes, true,
                SaveFields: rev2.Metadata!.SaveFields, BaseSaveRevision: 1L), ct);
            TestAssert.True(!staleAck.Accepted && staleAck.ErrorCode == "TMS_STALE_BASE_REVISION",
                $"Stale client push must be rejected with TMS_STALE_BASE_REVISION (got accepted={staleAck.Accepted}, code={staleAck.ErrorCode})");
            TestAssert.Equal(2L, store.GetFile(LeaderXuid.ToString(), CoopTmsConstants.ServerScid, "Auto/Campaign.gs").Metadata!.SaveRevision,
                "Host SaveRevision 2 must remain un-clobbered");
        }
        finally { CleanupTempDir(tempDir); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task DedicatedUnattendedLeaderPromotionAnd26sReconnectUdpRecovery()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("dedi-promote-udp");
        try
        {
            var (tcp, udp) = AllocateTcpAndUdpPorts();
            var clock = new AdvanceableClock(DateTimeOffset.UtcNow);
            await using var pipe1 = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var host = new RoomAuthorityActor(new RoomAuthorityOptions(
                OverrideTcpListenPort: tcp, OverrideUdpProbePort: udp,
                MatchBackend: new FakeMatchBackend(), TmsStore: new TmsStore(Path.Combine(tempDir, "host-tms")),
                LocalIdentityVerifier: new FakeVerifier(new(pipe1.SimulatedPid, pipe1.SimulatedCreation, GuestXuid)),
                DsManifestValidator: static _ => new DsRuntimeInspection(true, @"C:\fixture", @"C:\fixture\m.json", DsRuntimeKind.Overlay, "g0"),
                TimeProvider: clock, WatchdogInterval: TimeSpan.FromMilliseconds(50),
                SeatGraceTimeout: TimeSpan.FromSeconds(60)));

            var net = new CoopNetworkOptions("127.0.0.1", tcp, $"127.0.0.1:{tcp}", $"127.0.0.1:{udp}");
            var start = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("start-dedi", ControlCommands.StartHost,
                RoomOptions: new CoopRoomOptions(net, @"C:\fixture\m.json", LocalLeaderHosted: false, ReusableInvite: true))).WaitAsync(ct);
            TestAssert.True(start.Ok && start.Host?.ActiveInviteUri is not null, "Dedicated host started");
            var inviteUri = start.Host!.ActiveInviteUri!;

            await using var agent0 = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "a0"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                UdpBurstWindow: TimeSpan.FromMilliseconds(250), UdpKeepaliveInterval: TimeSpan.FromSeconds(30)));
            await using var agent1 = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "a1"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                UdpBurstWindow: TimeSpan.FromMilliseconds(250), UdpKeepaliveInterval: TimeSpan.FromSeconds(30),
                ReconnectRetryInterval: TimeSpan.FromMilliseconds(50),
                ForgeSessionLauncher: (_, _) => Task.FromResult(pipe1.CreateLaunchResult())));

            var j0 = await agent0.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                CoopJoin: new CoopJoinRequest("Spartan", InviteUri: inviteUri)));
            var j1 = await agent1.RequestAsync(Guid.NewGuid(), new ControlRequest("j1", ControlCommands.JoinCoopRoom,
                CoopJoin: new CoopJoinRequest("Spartan", InviteUri: inviteUri)));
            TestAssert.True(j0.Ok && j1.Ok, "Both remote agents staged");
            TestAssert.Equal(0, j0.Agent?.LocalSeatSlot, "Agent 0 snapshot exposes LocalSeatSlot=0");
            TestAssert.Equal(1, j1.Agent?.LocalSeatSlot, "Agent 1 snapshot exposes LocalSeatSlot=1");

            // 26s reconnect UDP recovery on Seat 1 (>25s UdpReceiptMaxAge, <60s SeatGraceTimeout).
            clock.Advance(TimeSpan.FromSeconds(26));
            await WaitUntilAsync(() => host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 1) is
                { Lifecycle: CoopSeatLifecycle.Staged, UdpVerified: false },
                ct, "Seat 1 UDP receipt expired after 26s");
            TestAssert.True(await host.AbortSeatConnectionAsync(1, ct), "Aborted seat 1 TLS");
            await WaitUntilAsync(() => host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 1) is
                { Lifecycle: CoopSeatLifecycle.Staged, TcpConnected: true, UdpVerified: true },
                ct, "Seat 1 recovered UdpVerified=true immediately after 26s reconnect");

            // Seat 0 leaves -> Host promotes Seat 1 -> Seat 1 ForgeAgentActor propagates isLeader=true and triggers JoinLeaderSquad!
            TestAssert.True((await agent0.RequestAsync(Guid.NewGuid(), new ControlRequest("l0", ControlCommands.LeaveCoopRoom))).Ok, "Agent 0 left");
            await WaitUntilAsync(() => agent1.Snapshot.Agent?.JoinedRoom?.Seats.FirstOrDefault(s => s.Slot == 1)?.IsLeader == true,
                ct, "Agent 1 received promoted IsLeader=true");
            var asm = await agent1.RequestAsync(Guid.NewGuid(), new ControlRequest("asm1", ControlCommands.JoinLeaderSquad));
            TestAssert.True(asm.Ok, $"Promoted Seat 1 must trigger JoinLeaderSquad cleanly (got {asm.Error?.Code})");
        }
        finally { CleanupTempDir(tempDir); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task PostMatchGuestDeferredTmsManifestArrivesBeforeClearGame()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        var tempDir = CreateTempDir("postmatch-tms-order");
        try
        {
            var (tcp, udp) = AllocateTcpAndUdpPorts();
            var pid = Environment.ProcessId;
            var cre = DateTime.UtcNow.ToFileTimeUtc() - 2_000_000L;
            var store = new TmsStore(Path.Combine(tempDir, "host-tms"));
            await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), store, new FakeVerifier(new(pid, cre, LeaderXuid)));
            var start = await StartHostAsync(host, tcp, udp, ct);
            var inv = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            var roomId = start.Host.Room!.RoomId;
            var roomGen = start.Host.RoomGeneration;
            var ep = start.Host.Room.AdvertisedTcpEndpoint;

            var leaderHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var guestHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var guestEvents = new List<string>();
            var guestClearGameSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var p0 = await PeerSessionClient.ConnectAsync(ep, inv.Fingerprint, roomGen,
                onPushFrame: (_, f) => { if (f.Type == CoopPeerMessageTypes.PrepareHandoff) leaderHandoff.TrySetResult(); return ValueTask.CompletedTask; },
                onDisconnected: static (_, _) => { }, cancellationToken: ct);
            await using var p1 = await PeerSessionClient.ConnectAsync(ep, inv.Fingerprint, roomGen,
                onPushFrame: (_, f) =>
                {
                    if (f.Type == CoopPeerMessageTypes.PrepareHandoff) guestHandoff.TrySetResult();
                    if (f.Type == CoopPeerMessageTypes.TmsManifestSync) lock (guestEvents) guestEvents.Add("TmsManifestSync");
                    if (f.Type == CoopPeerMessageTypes.RoomStatePush)
                    {
                        var push = CoopPeerFraming.DeserializePayload(f.Payload, CoopPeerJsonContext.Default.RoomStatePush);
                        if (push.ClearGame)
                        {
                            lock (guestEvents) guestEvents.Add("ClearGame");
                            guestClearGameSeen.TrySetResult();
                        }
                    }
                    return ValueTask.CompletedTask;
                },
                onDisconnected: static (_, _) => { }, cancellationToken: ct);

            var s0 = await p0.RedeemLocalBootstrapAsync(new RedeemLocalBootstrapRequest(roomId.ToString("D"), roomGen, start.LocalBootstrapSecret!, "L", true), ct);
            var s1 = await p1.RedeemInviteAsync(new RedeemInviteRequest(roomId.ToString("D"), roomGen, inv.InviteToken, "G", true), ct);
            await using (var pr0 = new UdpProbeClient(s0.UdpTicket, (byte)s0.Slot, burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromSeconds(1)))
            await using (var pr1 = new UdpProbeClient(s1.UdpTicket, (byte)s1.Slot, burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromSeconds(1)))
            {
                TestAssert.True((await pr0.BurstProbeAsync(ct)).Succeeded && (await pr1.BurstProbeAsync(ct)).Succeeded, "UDP probes");
            }
            _ = await p0.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true), ct);
            _ = await p1.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true), ct);
            var b0 = await p0.BindForgeIdentityAsync(new BindForgeIdentityRequest(pid, cre, LeaderXuid.ToString(), 1UL, 1UL), ct);
            var b1 = await p1.BindForgeIdentityAsync(new BindForgeIdentityRequest(pid + 1, cre, GuestXuid.ToString(), 1UL, 1UL), ct);

            var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
            {
                Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
                Machine = new LocalMachineInfo(),
            });
            _ = await p0.SubmitMailboxAsync(new SubmitMailboxRequest(s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby", ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby())),
                new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
            ]), ct);
            _ = await p0.ReportNativeLobbyStateAsync(new ReportNativeLobbyStateRequest(
                ConnectionInstanceId: s0.ConnectionInstanceId,
                AdmissionGeneration: b0.AdmissionGeneration,
                ForgePid: pid,
                ForgeCreationFileTime: cre,
                IdentityRevision: 1UL,
                ProviderKind: CoopNativeFrames.LobbyProviderCore,
                PartyGuid: host.ActiveSharedPartyGuid,
                CoreLobbyGeneration: 1u,
                Connected: true,
                ReadError: 0u,
                Connecting: false,
                Recovery: false,
                FrontendSafe: true,
                InCoreLobbyReady: true), ct);
            _ = await p1.SubmitMailboxAsync(new SubmitMailboxRequest(s1.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
            ]), ct);
            _ = await p1.ReportNativeLobbyStateAsync(new ReportNativeLobbyStateRequest(
                ConnectionInstanceId: s1.ConnectionInstanceId,
                AdmissionGeneration: b1.AdmissionGeneration,
                ForgePid: pid + 1,
                ForgeCreationFileTime: cre,
                IdentityRevision: 1UL,
                ProviderKind: CoopNativeFrames.LobbyProviderCore,
                PartyGuid: host.ActiveSharedPartyGuid,
                CoreLobbyGeneration: 1u,
                Connected: true,
                ReadError: 0u,
                Connecting: false,
                Recovery: false,
                FrontendSafe: true,
                InCoreLobbyReady: true), ct);

            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var startBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)level.Mission, GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                ActiveZoneSet = "", LevelOffset = (int)level.Sublevel, CoreSaveLocalOverride = "",
            });
            _ = await p0.SubmitMailboxAsync(new SubmitMailboxRequest(s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(startBytes)),
            ]), ct);
            await Task.WhenAll(leaderHandoff.Task, guestHandoff.Task).WaitAsync(ct);
            _ = await p0.SendHandoffAckAsync(new HandoffAckRequest(1UL, true, null, s0.ConnectionInstanceId), ct);
            _ = await p1.SendHandoffAckAsync(new HandoffAckRequest(1UL, true, null, s1.ConnectionInstanceId), ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "HandingOff");
            await host.NotifyMatchInGameAsync(roomGen, 1UL, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "InGame");

            // Commit a DS checkpoint for Guest while InGame (deferred until return-to-lobby), then end match.
            var guestSave = new byte[] { 10, 20, 30, 40 };
            var committed = store.PutChunk(new CoopTmsPutChunkRequest(GuestXuid.ToString(), CoopTmsConstants.ServerScid, "Auto/Campaign.gs",
                "ds-g1", 0, guestSave, true, Convert.ToHexString(SHA256.HashData(guestSave)),
                CoopTmsMetadataJson.SynthesizeDisplayNameJson((int)level.Mission, (int)level.Sublevel, 1, 0)));
            await host.NotifyHostTmsCommittedAsync(roomGen, 1UL, committed.Metadata!, ct);
            await host.NotifyMatchEndedAsync(roomGen, 1UL, completed: true, playedLevel: level, reason: "MATCH_COMPLETED", ct: ct);

            await guestClearGameSeen.Task.WaitAsync(ct);
            List<string> snapshot;
            lock (guestEvents) snapshot = [.. guestEvents];
            var tmsIdx = snapshot.IndexOf("TmsManifestSync");
            var clearIdx = snapshot.IndexOf("ClearGame");
            TestAssert.True(tmsIdx >= 0 && clearIdx > tmsIdx,
                $"Guest TmsManifestSync must arrive BEFORE ClearGame (observed: [{string.Join(", ", snapshot)}])");
        }
        finally { CleanupTempDir(tempDir); }
    }

    private sealed class AdvanceableClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
    }

    private sealed class FakeVerifier(ForgeProcessIdentity identity) : ILocalForgeIdentityVerifier
    {
        public Task<LocalForgeVerificationResult> VerifyAsync(int pid, long creation, ulong xuid, CancellationToken ct)
        {
            var claimed = new ForgeProcessIdentity(pid, creation, xuid);
            return Task.FromResult(new LocalForgeVerificationResult(identity, claimed == identity ? identity : null, null));
        }
    }

    private sealed class FakeMatchBackend(Func<MatchLaunchRequest, CancellationToken, Task>? onStartAsync = null) : IMatchBackend
    {
        public async Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            if (onStartAsync is not null) await onStartAsync(request, ct).ConfigureAwait(false);
            return new MatchReadyTicket(
                request.MatchGeneration, 1, $"run-{request.MatchGeneration}", 987654321UL,
                new string('a', 32), "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "11111111-2222-3333-4444-555555555555",
                DateTimeOffset.UtcNow, ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState()));
        }

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct) => Task.CompletedTask;
        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct) => Task.CompletedTask;
    }
}
