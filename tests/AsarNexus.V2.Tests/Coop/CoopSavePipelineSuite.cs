using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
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

public static class CoopSavePipelineSuite
{
    private const ulong LeaderXuid = 2535430000009001UL;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.SavePipeline", "LevelOffsetRoundTripsTmsStoreSaveFieldsToBuildResumeAlignedBytes",
            LevelOffsetRoundTripsTmsStoreSaveFieldsToBuildResumeAlignedBytes);
        registry.Add("Coop.SavePipeline", "MultiSlotCommitPreservesSlot5AndSlot7AndRejectsUncommittedSlot8",
            MultiSlotCommitPreservesSlot5AndSlot7AndRejectsUncommittedSlot8);
        if (!OperatingSystem.IsWindows()) return;

        registry.Add("Coop.SavePipeline", "DtmsStorageFailureReturns500AndKeepAccepting",
            DtmsStorageFailureReturns500AndKeepAccepting);
        registry.Add("Coop.SavePipeline", "CommittedManifestRetriesRefreshWithoutAnotherPull",
            CommittedManifestRetriesRefreshWithoutAnotherPull);
        registry.Add("Coop.SavePipeline", nameof(CrossProcessForgeRestartForcesBridgeRecheckAndCachedManifestForceRecheckWithoutChunkRedownload),
            CrossProcessForgeRestartForcesBridgeRecheckAndCachedManifestForceRecheckWithoutChunkRedownload);
        registry.Add("Coop.SavePipeline", nameof(ReconnectResumesInterruptedManifestAndOtherSlot), ReconnectResumesInterruptedManifestAndOtherSlot);
        registry.Add("Coop.SavePipeline", "ForceRecheckFlagsPreLobbyZeroVsOnTheaterLobbyOne",
            ForceRecheckFlagsPreLobbyZeroVsOnTheaterLobbyOne);
        registry.Add("Coop.SavePipeline", "ColdRoomLeaderBindSeedsVerifiedResumeAndAlignsStartCampaignLevelOffset",
            ColdRoomLeaderBindSeedsVerifiedResumeAndAlignsStartCampaignLevelOffset);
        registry.Add("Coop.SavePipeline", "ColdRoomSeedsSlot5AndSlot7AndPostMatchDualSlotSyncAllowsResumeSlot5",
            ColdRoomSeedsSlot5AndSlot7AndPostMatchDualSlotSyncAllowsResumeSlot5);
        registry.Add("Coop.SavePipeline", "LeaveGameWithFireteamInGameCancelsMatchWithoutStallAndSyncsLeaderTmsBeforeClearGame",
            LeaveGameWithFireteamInGameCancelsMatchWithoutStallAndSyncsLeaderTmsBeforeClearGame);
        registry.Add("Coop.SavePipeline", "PostMatchLeaderTmsWaitNeverHangsOnTimeoutOrDisconnect",
            PostMatchLeaderTmsWaitNeverHangsOnTimeoutOrDisconnect);
    }

    [SupportedOSPlatform("windows")]
    private static async Task DtmsStorageFailureReturns500AndKeepAccepting()
    {
        var root = CreateTempDir("dtms-storage-failure");
        try
        {
            var store = new TmsStore(root);
            var attempts = 0;
            var commits = 0;
            var failures = DsPipeBridge.TmsWorkerConcurrency;
            store.BeforeCommitStepForTest = step =>
            {
                if (step != 1) return;
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt < failures) throw new UnauthorizedAccessException("injected permissions failure");
                if (attempt == failures) throw new IOException("injected sharing failure");
            };
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc();
            await using var bridge = new DsPipeBridge(Environment.ProcessId, creation, uwpAcl: false, store,
                static (_, _) => ValueTask.CompletedTask, static _ => { }, _ => Interlocked.Increment(ref commits));
            bridge.Start();

            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slotPath), "Slot 5 path");
            var path = Encoding.UTF8.GetBytes($"/h5localds/tms/users/xuid({LeaderXuid})/scids/{CoopTmsConstants.ServerScid}/data/{slotPath}");
            var metadata = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 0, 1, 0);
            var query = Encoding.UTF8.GetBytes("displayName=" + Uri.EscapeDataString(metadata));
            byte[] payload = [1, 2, 3];
            var request = new DtmsRequestHeader(DtmsRequestHeader.OpPutChunk, 1, 0, (uint)path.Length,
                (uint)query.Length, 0, (uint)payload.Length, LeaderXuid).Encode();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            for (var i = 0; i <= failures; i++)
            {
                await using var client = new NamedPipeClientStream(".", bridge.TmsPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(timeout.Token);
                await client.WriteAsync(request, timeout.Token);
                await client.WriteAsync(path, timeout.Token);
                await client.WriteAsync(query, timeout.Token);
                await client.WriteAsync(payload, timeout.Token);
                var reply = new byte[DtmsResponseHeader.Size];
                await client.ReadExactlyAsync(reply, timeout.Token);
                var response = DtmsResponseHeader.Decode(reply);
                var shouldCommit = i == failures;
                TestAssert.Equal(shouldCommit ? (ushort)200 : (ushort)500, response.HttpStatus, "DTMS response for storage outcome");
                TestAssert.Equal(shouldCommit, response.Finalized != 0, "Only successful requests finalize");
                TestAssert.Equal(shouldCommit ? 1 : 0, Volatile.Read(ref commits), "Only successful requests notify the host");
            }
        }
        finally
        {
            CleanupTempDir(root);
        }
    }

    private static Task LevelOffsetRoundTripsTmsStoreSaveFieldsToBuildResumeAlignedBytes()
    {
        var tempDir = CreateTempDir("save-cl1-roundtrip");
        try
        {
            var store = new TmsStore(tempDir);
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 canonical path");

            // Mission 1 (w4_station) after prelude cin_030 has LevelOffset (cl) == 1.
            var blob = RandomNumberGenerator.GetBytes(4096);
            var sha = Convert.ToHexString(SHA256.HashData(blob));
            var fallback = new CoopTmsSaveFields(
                MissionId: 1,
                LevelOffset: 1,
                Difficulty: 2,
                SkullMask: 0x0005,
                SaveGameVersion: 19,
                ActiveZoneSet: string.Empty,
                ClientMetadataJson: string.Empty);
            var synthesized = TmsStore.ValidateOrSynthesizeDisplayMetadata("""{"sv":3}""", fallback);
            TestAssert.Equal(1, synthesized.LevelOffset, "ValidateOrSynthesizeDisplayMetadata preserves LevelOffset=1");
            TestAssert.Equal("""{"cl":1,"cm":1,"di":2,"is":"5","sv":19,"zi":""}""", synthesized.ClientMetadataJson,
                "ValidateOrSynthesizeDisplayMetadata serializes cl=1");

            var commit = store.PutChunk(new CoopTmsPutChunkRequest(
                leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, null, 0, blob,
                FinalBlock: true, ExpectedSha256Hex: sha, DisplayNameJson: synthesized.ClientMetadataJson));
            TestAssert.True(commit.Finalized && commit.Metadata?.SaveFields is { LevelOffset: 1, MissionId: 1 },
                "TmsStore PutChunk persisted LevelOffset=1");

            var listed = store.ListManifests(leaderXuidStr).Single(static m => m.SlotId == 5);
            var fields = listed.SaveFields!;
            TestAssert.Equal(1, fields.LevelOffset, "ListManifests round-tripped LevelOffset=1");

            var now = DateTimeOffset.UtcNow;
            var partyId = Guid.NewGuid();
            var ledger = new SeatLedger(Guid.NewGuid(), 1, partyId, RoomTopologyMode.LocalLeaderHosted, true, true, now);
            TestAssert.True(ledger.TryStageLocalLeader(Guid.NewGuid(), "inst-0", "Leader", true, out var leader, out _), "Stage leader");
            _ = ledger.BindIdentity(leader!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);
            leader!.Lifecycle = CoopSeatLifecycle.InCoreLobby;

            var projector = new LobbyProjector();
            _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "InitializeLobby",
                    ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 1 })));
            _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}/join", "JoinLobbyRequest",
                    ForgeJoinCodec.EncodeJoinRequest(new JoinRequest { Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 }, Machine = new LocalMachineInfo() })));
            var resumeIntent = new CoopTmsResumeIntent(
                LeaderXuid: listed.Xuid,
                SlotId: listed.SlotId,
                SlotPath: listed.SlotPath,
                SaveRevision: listed.SaveRevision,
                SaveGameVersion: fields.SaveGameVersion,
                MissionId: fields.MissionId,
                ActiveZoneSet: fields.ActiveZoneSet,
                Difficulty: fields.Difficulty,
                SkullMask: fields.SkullMask,
                ExpectedSha256Hex: listed.Sha256Hex,
                IssuedAtUtc: listed.UpdatedAtUtc,
                LevelOffset: fields.LevelOffset);
            TestAssert.True(projector.SetVerifiedResume(resumeIntent, out var err), $"SetVerifiedResume ok ({err})");

            // Submit StartCampaign with stale LevelOffset = 0 (and null) + wrong Normal difficulty;
            // BuildResumeAlignedBytes MUST align LevelOffset -> 1 (playable w4_station, not .bk2 sublevel 0)!
            foreach (var rawOffset in new int?[] { 0, null })
            {
                var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
                {
                    MissionId = 1,
                    GameVariantDefinition = "campaignnormal",
                    GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                    CampaignSlotId = 5,
                    ActiveZoneSet = string.Empty,
                    LevelOffset = rawOffset,
                    SaveGameVersion = 19,
                    CoreSaveLocalOverride = string.Empty,
                });
                var outcome = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                    new SubmittedMailboxEntry(10, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "StartCampaign",
                        ForgeGameSessionCodec.EncodeStartCampaign(startState)));
                TestAssert.True(outcome.Receipt.Applied && outcome.StartCampaign is not null,
                    $"StartCampaign accepted for rawOffset={rawOffset?.ToString() ?? "null"}");
                var aligned = ForgeCampaignCodec.DecodeCampaignClientState(outcome.StartCampaign!.CampaignClientStateBytes);
                TestAssert.Equal(1, aligned.LevelOffset!.Value, "BuildResumeAlignedBytes preserved verifiedResume.LevelOffset=1");
                TestAssert.Equal(2, outcome.StartCampaign.VariantOptions.Difficulty, "BuildResumeAlignedBytes preserved Difficulty=2");
                TestAssert.Equal(0x0005u, outcome.StartCampaign.VariantOptions.SkullMask, "BuildResumeAlignedBytes preserved SkullMask=5");
                TestAssert.Equal(1, outcome.StartCampaign.ActiveResume!.LevelOffset, "ActiveResume carried LevelOffset=1");
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }

        return Task.CompletedTask;
    }

    private static Task MultiSlotCommitPreservesSlot5AndSlot7AndRejectsUncommittedSlot8()
    {
        var tempDir = CreateTempDir("save-multislot-preserve");
        try
        {
            var store = new TmsStore(tempDir);
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(7, out var slot7Rel), "Slot 7 path");

            var blob5 = RandomNumberGenerator.GetBytes(4096);
            var sha5 = Convert.ToHexString(SHA256.HashData(blob5));
            var commit5 = CommitBlob(store, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, blob5, sha5,
                CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 1, 2, 0x0005, 19, string.Empty));

            var blob7 = RandomNumberGenerator.GetBytes(4096);
            var sha7 = Convert.ToHexString(SHA256.HashData(blob7));
            var skull7 = (ushort)(0x0001u | CampaignCatalog.BlueSkullMask);
            var commit7 = CommitBlob(store, leaderXuidStr, CoopTmsConstants.ServerScid, slot7Rel, blob7, sha7,
                CoopTmsMetadataJson.SynthesizeDisplayNameJson(2, 1, 3, skull7, 20, "zone_meridian"));

            var partyId = Guid.NewGuid();
            var ledger = new SeatLedger(Guid.NewGuid(), 1, partyId, RoomTopologyMode.LocalLeaderHosted, true, true, DateTimeOffset.UtcNow);
            TestAssert.True(ledger.TryStageLocalLeader(Guid.NewGuid(), "inst-0", "Leader", true, out var leader, out _), "Stage leader");
            _ = ledger.BindIdentity(leader!, LeaderXuid, 1, PeerOriginKind.VerifiedLocalProcess);
            leader!.Lifecycle = CoopSeatLifecycle.InCoreLobby;

            var projector = new LobbyProjector();
            _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "InitializeLobby",
                    ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 1 })));
            _ = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}/join", "JoinLobbyRequest",
                    ForgeJoinCodec.EncodeJoinRequest(new JoinRequest { Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 }, Machine = new LocalMachineInfo() })));
            TestAssert.True(projector.SetVerifiedResume(ToResumeIntent(commit5.Metadata!), out _), "Commit slot 5 verified resume");
            TestAssert.True(projector.SetVerifiedResume(ToResumeIntent(commit7.Metadata!), out _), "Commit slot 7 after slot 5");

            TestAssert.True(projector.TryGetVerifiedResume(5, out var r5) && r5.MissionId == 1, "Slot 5 preserved after slot 7 commit");
            TestAssert.True(projector.TryGetVerifiedResume(7, out var r7) && r7.MissionId == 2, "Slot 7 stored independently");
            TestAssert.True(!projector.TryGetVerifiedResume(8, out _), "Uncommitted slot 8 absent");
            TestAssert.Equal(5, projector.VerifiedResume!.SlotId, "VerifiedResume returns slot 5 when present");

            var start5Bytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 1, GameVariantDefinition = "campaignnormal", GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                CampaignSlotId = 5, ActiveZoneSet = string.Empty, LevelOffset = 0, SaveGameVersion = 18, CoreSaveLocalOverride = string.Empty,
            });
            var out5 = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(10, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(start5Bytes)));
            TestAssert.True(out5.Receipt.Applied && out5.StartCampaign is not null, $"StartCampaign(slot=5) accepted ({out5.Receipt.Code})");
            var aligned5 = ForgeCampaignCodec.DecodeCampaignClientState(out5.StartCampaign!.CampaignClientStateBytes);
            TestAssert.Equal((byte)5, aligned5.CampaignSlotId!.Value, "Slot 5 aligned slotId");
            TestAssert.Equal(1, aligned5.MissionId!.Value, "Slot 5 aligned MissionId");
            TestAssert.Equal(1, aligned5.LevelOffset!.Value, "Slot 5 aligned LevelOffset");
            TestAssert.Equal(19u, aligned5.SaveGameVersion!.Value, "Slot 5 aligned SaveGameVersion");
            TestAssert.Equal(2, out5.StartCampaign.VariantOptions.Difficulty, "Slot 5 aligned Difficulty");
            TestAssert.Equal(0x0005u, out5.StartCampaign.VariantOptions.SkullMask, "Slot 5 aligned SkullMask");
            TestAssert.Equal(5, out5.StartCampaign.ActiveResume!.SlotId, "Slot 5 ActiveResume");

            var start7Bytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 2, GameVariantDefinition = "campaignnormal", GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                CampaignSlotId = 7, ActiveZoneSet = string.Empty, LevelOffset = 0, SaveGameVersion = 18, CoreSaveLocalOverride = string.Empty,
            });
            var out7 = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(11, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(start7Bytes)));
            TestAssert.True(out7.Receipt.Applied && out7.StartCampaign is not null, $"StartCampaign(slot=7) accepted ({out7.Receipt.Code})");
            var aligned7 = ForgeCampaignCodec.DecodeCampaignClientState(out7.StartCampaign!.CampaignClientStateBytes);
            TestAssert.Equal((byte)7, aligned7.CampaignSlotId!.Value, "Slot 7 aligned slotId");
            TestAssert.Equal(2, aligned7.MissionId!.Value, "Slot 7 aligned MissionId");
            TestAssert.Equal(1, aligned7.LevelOffset!.Value, "Slot 7 aligned LevelOffset");
            TestAssert.Equal(20u, aligned7.SaveGameVersion!.Value, "Slot 7 aligned SaveGameVersion");
            TestAssert.Equal("zone_meridian", aligned7.ActiveZoneSet, "Slot 7 aligned ActiveZoneSet");
            TestAssert.Equal(3, out7.StartCampaign.VariantOptions.Difficulty, "Slot 7 aligned Difficulty");
            TestAssert.Equal((uint)skull7, out7.StartCampaign.VariantOptions.SkullMask, "Slot 7 aligned SkullMask");
            TestAssert.Equal(7, out7.StartCampaign.ActiveResume!.SlotId, "Slot 7 ActiveResume");

            var start8Bytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 1, GameVariantDefinition = "campaignnormal", GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                CampaignSlotId = 8, ActiveZoneSet = string.Empty, LevelOffset = 0, SaveGameVersion = 19, CoreSaveLocalOverride = string.Empty,
            });
            var out8 = projector.ProcessMailboxEntry(ledger, leader, CoopRoomPhase.OpenLobby,
                new SubmittedMailboxEntry(12, 1, 1, 2, $"/h5pc/lobbies/{partyId:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(start8Bytes)));
            TestAssert.True(!out8.Receipt.Applied && out8.StartCampaign is null && out8.Receipt.Code == "CAMPAIGN_RESUME_SLOT_NOT_VERIFIED",
                $"Uncommitted slot 8 failed closed ({out8.Receipt.Code})");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }

        return Task.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    private static async Task ColdRoomSeedsSlot5AndSlot7AndPostMatchDualSlotSyncAllowsResumeSlot5()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("save-cold-multislot");
        try
        {
            var hostTms = new TmsStore(Path.Combine(tempDir, "host-tms"));
            var clientTmsDir = Path.Combine(tempDir, "leader-tms");
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(7, out var slot7Rel), "Slot 7 path");

            var skull7 = (ushort)(0x0001u | CampaignCatalog.BlueSkullMask);
            var blob5 = RandomNumberGenerator.GetBytes(32 * 1024);
            var sha5 = Convert.ToHexString(SHA256.HashData(blob5));
            CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, blob5, sha5,
                CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 1, 2, 0x0005));
            var blob7 = RandomNumberGenerator.GetBytes(40 * 1024);
            var sha7 = Convert.ToHexString(SHA256.HashData(blob7));
            CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot7Rel, blob7, sha7,
                CoopTmsMetadataJson.SynthesizeDisplayNameJson(2, 1, 3, skull7));

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            leaderPipe.Op12NodeHash = CoopNativeFrames.MainMenuNodeHash;
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new RecordingMatchBackend();
            var observations = new ConcurrentQueue<HostMailboxObservation>();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, backend, hostTms, verifier, observations.Enqueue);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

            await using var leader = CreateTestAgent(clientTmsDir, leaderPipe);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            // Cold room seeded BOTH slot 5 and slot 7 from disk without overwriting either.
            TestAssert.Equal(5, host.ActiveVerifiedResume!.SlotId, "ActiveVerifiedResume prefers slot 5");
            TestAssert.True(host.TryGetActiveVerifiedResume(5, out var seeded5) && seeded5.MissionId == 1 && seeded5.Difficulty == 2,
                "Cold room seeded slot 5");
            TestAssert.True(host.TryGetActiveVerifiedResume(7, out var seeded7) && seeded7.MissionId == 2 && seeded7.Difficulty == 3 && seeded7.SkullMask == skull7,
                "Cold room seeded slot 7");
            TestAssert.True(!host.TryGetActiveVerifiedResume(8, out _), "Uncommitted slot 8 not seeded");
            await WaitUntilAsync(() => leaderPipe.SnapshotForceRecheckFlags().Count >= 2, ct, "Cold room pulled both slots 5 and 7");

            // Uncommitted slot 8 fails closed.
            var badSlot8 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 1, CampaignSlotId = 8 });
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(badSlot8));
            await WaitUntilAsync(() => observations.Any(static o => o.ResolvedCommand == "StartCampaign" && o.Code == "CAMPAIGN_RESUME_SLOT_NOT_VERIFIED"),
                ct, "StartCampaign(slot=8) rejected with CAMPAIGN_RESUME_SLOT_NOT_VERIFIED");
            TestAssert.Equal(CoopRoomPhase.OpenLobby, host.CurrentRoomPhase, "Rejected slot 8 stayed in OpenLobby");

            // Launch Match 1 from slot 7 -> enter InGame -> DS commits BOTH new slot 5 and new slot 7.
            var startSlot7 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2, CampaignSlotId = 7, ActiveZoneSet = string.Empty });
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(startSlot7));
            var launch1 = await backend.WaitLaunchAsync(ct);
            TestAssert.Equal("w1_meridian", launch1.TargetLevel.SceneName, "Match 1 launched slot 7 mission");
            TestAssert.Equal(7, launch1.VerifiedResume!.SlotId, "Match 1 carried slot 7 VerifiedResume");
            TestAssert.Equal(3, launch1.VariantOptions.Difficulty, "Match 1 aligned slot 7 Legendary");

            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "Match 1 HandingOff");
            await host.NotifyMatchInGameAsync(launch1.RoomGeneration, launch1.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Match 1 InGame");
            leaderPipe.Op12NodeHash = 0u;

            var newBlob5 = RandomNumberGenerator.GetBytes(48 * 1024);
            var newSha5 = Convert.ToHexString(SHA256.HashData(newBlob5));
            var newCommit5 = CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, newBlob5, newSha5,
                CoopTmsMetadataJson.SynthesizeDisplayNameJson(3, 0, 2, 0x0004));
            var newBlob7 = RandomNumberGenerator.GetBytes(48 * 1024);
            var newSha7 = Convert.ToHexString(SHA256.HashData(newBlob7));
            var newCommit7 = CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot7Rel, newBlob7, newSha7,
                CoopTmsMetadataJson.SynthesizeDisplayNameJson(8, 0, 3, 0x0008));
            await host.NotifyHostTmsCommittedAsync(launch1.RoomGeneration, launch1.MatchGeneration, newCommit5.Metadata!, ct);
            await host.NotifyHostTmsCommittedAsync(launch1.RoomGeneration, launch1.MatchGeneration, newCommit7.Metadata!, ct);
            await WaitUntilAsync(() => host.ActiveDeferredTmsSyncCount == 2, ct, "Host deferred both slot 5 and slot 7 commits");

            var eventsBeforeLeave = leaderPipe.SnapshotEvents().Count;
            var leaveBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveGameWithFireteam"u8.ToArray())], []]);
            leaderPipe.EnqueueMailboxEntry(3, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}", "LobbyMessage", leaveBody);
            TestAssert.Equal(launch1.MatchGeneration, await backend.WaitStopAsync(ct), "Match 1 stopped cleanly");

            await WaitUntilAsync(() =>
                leaderPipe.SnapshotEvents().Skip(eventsBeforeLeave).Count(static e => e == "Op49:ForceRecheck:flags=0") >= 2 &&
                leaderPipe.SnapshotEvents().Skip(eventsBeforeLeave).Any(static e => e.EndsWith(":Ready", StringComparison.Ordinal)),
                ct, "Post-match synced both slot 5 and slot 7 before theater_lobby mount");

            var clientStore = new TmsStore(clientTmsDir);
            TestAssert.Equal(newSha5, clientStore.ReadNativeOrCommittedSlot(leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel).Sha256Hex,
                "Client synced updated slot 5 before theater_lobby");
            TestAssert.Equal(newSha7, clientStore.ReadNativeOrCommittedSlot(leaderXuidStr, CoopTmsConstants.ServerScid, slot7Rel).Sha256Hex,
                "Client synced updated slot 7 before theater_lobby");
            TestAssert.Equal(0, leaderPipe.TmsRemountCalls, "Dual-slot pre-lobby sync performed zero remounts");

            leaderPipe.Op12NodeHash = CoopNativeFrames.TheaterLobbyNodeHash;
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby && host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.InCoreLobby, ct, "Returned to InRoomLobby");

            // Exact Live Issue #2 regression: clicking Resume (slot 5) AFTER DS wrote slot 5 then slot 7 succeeds cleanly!
            var resumeSlot5 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 3, CampaignSlotId = 5, ActiveZoneSet = string.Empty });
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(resumeSlot5));
            var launch2 = await backend.WaitLaunchAsync(ct);
            TestAssert.Equal("w1_miningtown", launch2.TargetLevel.SceneName, "Match 2 resumed slot 5 after dual-slot save");
            TestAssert.Equal(5, launch2.VerifiedResume!.SlotId, "Match 2 carried slot 5 VerifiedResume");
            TestAssert.Equal(newSha5, launch2.VerifiedResume.ExpectedSha256Hex, "Match 2 carried updated slot 5 SHA-256");
            TestAssert.Equal(2, launch2.VariantOptions.Difficulty, "Match 2 aligned slot 5 Heroic difficulty");
            TestAssert.Equal(0x0004u, launch2.VariantOptions.SkullMask, "Match 2 aligned slot 5 skull mask");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task CommittedManifestRetriesRefreshWithoutAnotherPull() => RunManifestRefreshAsync(restart: false);

    [SupportedOSPlatform("windows")]
    private static Task CrossProcessForgeRestartForcesBridgeRecheckAndCachedManifestForceRecheckWithoutChunkRedownload() => RunManifestRefreshAsync(restart: true);

    [SupportedOSPlatform("windows")]
    private static async Task RunManifestRefreshAsync(bool restart)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var root = CreateTempDir("tms-recheck-retry");
        try
        {
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var sync = new TmsClientSync(root, applyForgeAcl: false);
            await sync.InitializeAsync(pipe.Transport, LeaderXuid, ct, 6236, 100);

            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot), "Slot 5 path");
            var xuid = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            byte[] payload = [1, 2, 3, 4];
            var sha = Convert.ToHexString(SHA256.HashData(payload));
            var fields = TmsStore.ValidateOrSynthesizeDisplayMetadata(CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 0, 1, 0));
            var manifest = new CoopTmsPeerManifest("manifest", xuid, CoopTmsConstants.ServerScid,
                5, slot, 3, payload.Length, sha, DateTimeOffset.UtcNow, fields);
            var pulls = 0;
            var json = CoopPeerJsonContext.Default;
            TlsPeerServer? listener = null;
            await using var server = new TlsPeerServer(IPAddress.Loopback, 0, roomGeneration: 1, advertisedHost: "127.0.0.1",
                onFrame: async (env, token) =>
                {
                    if (env.Frame.Type != CoopPeerMessageTypes.TmsPullSlot) return;
                    Interlocked.Increment(ref pulls);
                    var request = CoopPeerFraming.DeserializePayload(env.Frame.Payload, json.TmsPullSlotRequest);
                    var transfer = request.TransferId!;
                    await listener!.SendPayloadAsync(env.ConnectionId, env.Frame.RequestId, CoopPeerMessageTypes.TmsPullSlotReply,
                        new TmsPullSlotReply(true, manifest with { TransferId = transfer }, false), json.TmsPullSlotReply, 1, token);
                    await listener.SendBulkPayloadAsync(env.ConnectionId, env.Frame.RequestId + "-c0", CoopPeerMessageTypes.TmsChunkFrame,
                        new CoopTmsPeerChunkFrame(transfer, xuid, manifest.Scid, 5, slot, 3, 0, payload.Length, sha, payload, true, fields),
                        json.CoopTmsPeerChunkFrame, 1, token);
                }, onDisconnected: static _ => { }, onRttSample: static _ => { });
            listener = server;
            server.Start();
            await using var peer = await PeerSessionClient.ConnectAsync($"127.0.0.1:{server.BoundPort}", server.FingerprintHex, 1,
                onPushFrame: (_, frame) =>
                {
                    if (frame.Type == CoopPeerMessageTypes.TmsChunkFrame)
                        sync.OnChunkFrameReceived(CoopPeerFraming.DeserializePayload(frame.Payload, json.CoopTmsPeerChunkFrame));
                    return ValueTask.CompletedTask;
                }, onDisconnected: static (_, _) => { }, cancellationToken: ct);

            if (restart)
            {
                TestAssert.True(pipe.SnapshotEvents().Contains("Op49:ConfigureRecheck"), "Cold process requests pre-enumeration");
                TestAssert.Equal(ManifestSyncResult.Refreshed, await sync.HandleManifestSyncAsync(manifest, peer, pipe.Transport, false, ct), "First process pulls the save");
                TestAssert.Equal(1, Volatile.Read(ref pulls), "One initial transfer");
                sync.NotifyForgeDetached();
                await using var reopened = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 2, Guid.NewGuid(), isLeader: true, ct: ct);
                await sync.InitializeAsync(reopened.Transport, LeaderXuid, ct, 45480, 200);
                TestAssert.True(reopened.SnapshotEvents().Contains("Op49:ConfigureRecheck"), "New process requests pre-enumeration");
                TestAssert.Equal(ManifestSyncResult.Refreshed, await sync.HandleManifestSyncAsync(manifest, peer, reopened.Transport, true, ct), "Disk hit refreshed the new process");
                TestAssert.Equal(1, reopened.TmsForceRecheckCalls, "One Action 4");
                TestAssert.Equal(1, reopened.TmsRemountCalls, "Action 4 requested theater remount");
                TestAssert.Equal(1, Volatile.Read(ref pulls), "New process used zero additional network pulls");
                return;
            }

            pipe.FailNextTmsRecheck = true;
            try
            {
                await sync.HandleManifestSyncAsync(manifest, peer, pipe.Transport, remountLobbyIfOnTheater: false, ct);
                throw new InvalidOperationException("The injected Action 4 failure must surface");
            }
            catch (ForgeOperationException ex) when (ex.Code == "TMS_FORCE_RECHECK_FAILED") { }

            var localStore = new TmsStore(root);
            var read = localStore.GetFile(xuid, manifest.Scid, slot);
            TestAssert.True(read.Found && read.Payload.SequenceEqual(payload), "Save was committed before Action 4 failed");

            TestAssert.Equal(ManifestSyncResult.Refreshed, await sync.HandleManifestSyncAsync(manifest, peer, pipe.Transport, false, ct),
                "The identical manifest retries Action 4 using the existing save");
            TestAssert.Equal(2, pipe.TmsForceRecheckCalls, "Exactly one refresh was retried");
            TestAssert.Equal(1, Volatile.Read(ref pulls), "Retry sends no additional pull");
            TestAssert.Equal(read.Metadata!.SaveRevision, localStore.GetFile(xuid, manifest.Scid, slot).Metadata!.SaveRevision,
                "Retry leaves the local commit revision unchanged");
            TestAssert.Equal(ManifestSyncResult.Settled, await sync.HandleManifestSyncAsync(manifest, peer, pipe.Transport, false, ct),
                "The identical manifest is deduplicated after the refresh succeeds");
            TestAssert.Equal(2, pipe.TmsForceRecheckCalls, "The third manifest sends no refresh");
        }
        finally
        {
            CleanupTempDir(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ReconnectResumesInterruptedManifestAndOtherSlot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var root = CreateTempDir("tms-reconnect");
        try
        {
            var store = new TmsStore(Path.Combine(root, "host"));
            var clientRoot = Path.Combine(root, "client");
            var xuid = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            var display = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 0, 1, 0);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var auto), "Auto slot available");
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(7, out var manual), "Manual slot available");
            var autoBody = new byte[] { 1, 2, 3 };
            var manualBody = new byte[] { 4, 5, 6 };
            var autoSha = Convert.ToHexString(SHA256.HashData(autoBody));
            var manualSha = Convert.ToHexString(SHA256.HashData(manualBody));
            _ = CommitBlob(store, xuid, CoopTmsConstants.ServerScid, auto, autoBody, autoSha, display);
            _ = CommitBlob(store, xuid, CoopTmsConstants.ServerScid, manual, manualBody, manualSha, display);

            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim(false);
            var attempts = 0;
            pipe.FailNextTmsRecheck = true;
            pipe.OnTmsForceRecheck = () =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    entered.TrySetResult();
                    release.Wait(ct);
                }
            };

            var (tcp, udp) = AllocateTcpAndUdpPorts();
            var verifier = new FakeVerifier(new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid));
            await using var host = CreateHost(tcp, udp, new RecordingMatchBackend(), store, verifier);
            var start = await StartHostAsync(host, tcp, udp, ct);
            var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            await using var leader = CreateTestAgent(clientRoot, pipe);
            try
            {
                await StageAndAssembleLeaderAsync(leader, start, invite, ct);
                await entered.Task.WaitAsync(ct);
                var before = host.Snapshot.Host!.Room!.RoomRevision;
                TestAssert.True(await host.AbortSeatConnectionAsync(0, ct), "Disconnect during the first slot refresh");
                await WaitUntilAsync(() => host.Snapshot.Host?.Room is { } room && room.RoomRevision > before &&
                    room.Seats.Single(s => s.Slot == 0).TcpConnected && !leader.IsCoopReconnecting, ct, "Rebound while first slot was interrupted");
            }
            finally { release.Set(); }

            await WaitUntilAsync(() => pipe.SnapshotForceRecheckFlags().Count >= 2, ct, "Both slots refreshed after reconnect");
            var clientStore = new TmsStore(clientRoot);
            TestAssert.Equal(autoSha, clientStore.ReadNativeOrCommittedSlot(xuid, CoopTmsConstants.ServerScid, auto).Sha256Hex, "Auto slot available");
            TestAssert.Equal(manualSha, clientStore.ReadNativeOrCommittedSlot(xuid, CoopTmsConstants.ServerScid, manual).Sha256Hex, "Other slot available");

            var priorRefreshCount = pipe.SnapshotForceRecheckFlags().Count;
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseOld = new ManualResetEventSlim(false);
            var holdOnce = 0;
            pipe.OnTmsForceRecheck = () =>
            {
                if (Interlocked.Exchange(ref holdOnce, 1) == 0)
                {
                    held.TrySetResult();
                    releaseOld.Wait(ct);
                }
            };
            try
            {
                var prior = new byte[] { 7, 8, 9 };
                var priorSha = Convert.ToHexString(SHA256.HashData(prior));
                var priorSave = CommitBlob(store, xuid, CoopTmsConstants.ServerScid, auto, prior, priorSha, display);
                await host.NotifyHostTmsCommittedAsync(start.Host.RoomGeneration, 0, priorSave.Metadata!, ct);
                await held.Task.WaitAsync(ct);

                var latestSave = CommitBlob(store, xuid, CoopTmsConstants.ServerScid, auto, autoBody, autoSha, display);
                await host.NotifyHostTmsCommittedAsync(start.Host.RoomGeneration, 0, latestSave.Metadata!, ct);
                // The host queues the new manifest before this following control push on the same TLS connection.
                var rotated = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("tms-fence", ControlCommands.RotateInvite)).WaitAsync(ct);
                TestAssert.True(rotated.Ok, "Invite rotation provides a following TLS snapshot");
                var fence = rotated.Host!.Room!.RoomRevision;
                await WaitUntilAsync(() => leader.Snapshot.Agent?.JoinedRoom?.RoomRevision >= fence, ct,
                    "Newer manifest reached the Actor before the older refresh completed");
            }
            finally { releaseOld.Set(); }

            await WaitUntilAsync(() => pipe.SnapshotForceRecheckFlags().Count >= priorRefreshCount + 2, ct,
                "The newer manifest was refreshed after the older batch completed");
            TestAssert.Equal(autoSha, clientStore.ReadNativeOrCommittedSlot(xuid, CoopTmsConstants.ServerScid, auto).Sha256Hex,
                "Older completion did not erase the newer host revision");

        }
        finally { CleanupTempDir(root); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ForceRecheckFlagsPreLobbyZeroVsOnTheaterLobbyOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("save-recheck-flags");
        try
        {
            var hostTms = new TmsStore(Path.Combine(tempDir, "host-tms"));
            var clientTmsDir = Path.Combine(tempDir, "client-tms");
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");

            // Seed rev 1 before cold join; leader Forge starts on main_menu (pre-lobby, NOT theater_lobby).
            var blob1 = RandomNumberGenerator.GetBytes(48 * 1024);
            var sha1 = Convert.ToHexString(SHA256.HashData(blob1));
            var display1 = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 1, 2, 0);
            CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, blob1, sha1, display1);

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            leaderPipe.Op12NodeHash = CoopNativeFrames.MainMenuNodeHash;
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new RecordingMatchBackend(), hostTms, verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

            await using var leader = CreateTestAgent(clientTmsDir, leaderPipe);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            // 1. Pre-lobby sync (MainMenuNodeHash) -> op 49 Action 4 ForceRecheck MUST carry flags == 0 (no remount)!
            await WaitUntilAsync(() => leaderPipe.SnapshotForceRecheckFlags().Count >= 1, ct,
                "Pre-lobby ForceRecheck invoked");
            TestAssert.Equal(0u, leaderPipe.SnapshotForceRecheckFlags()[0],
                "Pre-lobby ForceRecheck sets remountLobbyIfOnTheater=false (flags=0)");
            TestAssert.Equal(0, leaderPipe.TmsRemountCalls, "Pre-lobby ForceRecheck performed zero theater_lobby remounts");

            // 2. Now Forge IS already on TheaterLobbyNodeHash when a new Host save commits -> flags MUST be 1!
            leaderPipe.Op12NodeHash = CoopNativeFrames.TheaterLobbyNodeHash;
            var blob2 = RandomNumberGenerator.GetBytes(64 * 1024);
            var sha2 = Convert.ToHexString(SHA256.HashData(blob2));
            var display2 = CoopTmsMetadataJson.SynthesizeDisplayNameJson(2, 1, 3, 1);
            var commit2 = CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, blob2, sha2, display2);
            await host.NotifyHostTmsCommittedAsync(start.Host.RoomGeneration, targetMatchGeneration: 0, commit2.Metadata!, ct);

            await WaitUntilAsync(() => leaderPipe.SnapshotForceRecheckFlags().Count >= 2, ct,
                "On-theater_lobby ForceRecheck invoked");
            TestAssert.Equal(1u, leaderPipe.SnapshotForceRecheckFlags()[1],
                "On-theater_lobby ForceRecheck sets remountLobbyIfOnTheater=true (flags=1)");
            TestAssert.Equal(1, leaderPipe.TmsRemountCalls, "On-theater_lobby ForceRecheck requested native remount");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ColdRoomLeaderBindSeedsVerifiedResumeAndAlignsStartCampaignLevelOffset()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("save-cold-seed");
        try
        {
            var hostTms = new TmsStore(Path.Combine(tempDir, "host-tms"));
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");

            // Pre-populate Host TmsStore BEFORE room starts (cold lobby with existing w4_station cl=1 Legendary+Blue save).
            var saveBlob = RandomNumberGenerator.GetBytes(32 * 1024);
            var saveSha = Convert.ToHexString(SHA256.HashData(saveBlob));
            var displayJson = CoopTmsMetadataJson.SynthesizeDisplayNameJson(
                missionId: 1, levelOffset: 1, difficulty: 3, skullMask: (ushort)(0x0001u | CampaignCatalog.BlueSkullMask));
            CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, saveBlob, saveSha, displayJson);

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new RecordingMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, backend, hostTms, verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

            TestAssert.True(host.ActiveVerifiedResume is null, "VerifiedResume is null before leader binds");

            await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader-tms"), leaderPipe);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            // Cold room leader bind MUST have seeded VerifiedResume immediately from TmsStore on disk!
            var seeded = host.ActiveVerifiedResume;
            TestAssert.True(seeded is not null, "Cold room leader bind seeded LobbyProjector.VerifiedResume from TmsStore");
            TestAssert.Equal(5, seeded!.SlotId, "Seeded VerifiedResume SlotId=5");
            TestAssert.Equal(1, seeded.MissionId, "Seeded VerifiedResume MissionId=1 (w4_station)");
            TestAssert.Equal(1, seeded.LevelOffset, "Seeded VerifiedResume LevelOffset=1 (skip prelude cin_030)");
            TestAssert.Equal(3, seeded.Difficulty, "Seeded VerifiedResume Difficulty=3 (Legendary)");
            TestAssert.Equal((ushort)(0x0001u | CampaignCatalog.BlueSkullMask), seeded.SkullMask, "Seeded VerifiedResume SkullMask");

            // Clicking Resume sends StartCampaign(slot=5) with Normal/0 skulls and missing LevelOffset -> aligned to cl=1, Legendary+Blue!
            var resumeStartBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = 1,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                CampaignSlotId = 5,
                ActiveZoneSet = string.Empty,
                LevelOffset = null,
                SaveGameVersion = 19,
                CoreSaveLocalOverride = string.Empty,
            });
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(resumeStartBytes));

            var launch = await backend.WaitLaunchAsync(ct);
            var alignedState = ForgeCampaignCodec.DecodeCampaignClientState(launch.CampaignClientStateBytes);
            TestAssert.Equal(1, alignedState.LevelOffset!.Value, "Cold-start Resume aligned DS CampaignClientState.LevelOffset=1");
            TestAssert.Equal(3, launch.VariantOptions.Difficulty, "Cold-start Resume aligned DS Difficulty=3");
            TestAssert.Equal(0x0001u | CampaignCatalog.BlueSkullMask, launch.VariantOptions.SkullMask, "Cold-start Resume aligned DS Skulls");
            TestAssert.Equal(1, launch.VerifiedResume!.LevelOffset, "MatchLaunchRequest carried VerifiedResume.LevelOffset=1");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task LeaveGameWithFireteamInGameCancelsMatchWithoutStallAndSyncsLeaderTmsBeforeClearGame()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("save-ingame-leave-sync");
        try
        {
            var hostTms = new TmsStore(Path.Combine(tempDir, "host-tms"));
            var clientTmsDir = Path.Combine(tempDir, "leader-tms");
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new RecordingMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, backend, hostTms, verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

            await using var leader = CreateTestAgent(clientTmsDir, leaderPipe);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            // Launch w4_station and reach InGame.
            var startCampaignBody = ForgeGameSessionCodec.EncodeStartCampaign(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
                {
                    MissionId = 1,
                    GameVariantDefinition = "campaignnormal",
                    GameVariantOptions = CampaignCatalog.BuildVariantOptions(2, 0u),
                    ActiveZoneSet = string.Empty,
                    LevelOffset = 1,
                    CoreSaveLocalOverride = string.Empty,
                }));
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);
            var launch = await backend.WaitLaunchAsync(ct);

            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                host.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "Entered HandingOff / InDedicatedMatch");
            await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Host entered InGame");

            // Simulate active gameplay in Forge (NOT on TheaterLobbyNodeHash!).
            leaderPipe.Op12NodeHash = 0u;

            // DS commits a mid-mission slot-5 checkpoint (cl=1, cm=1, di=2, is="4") while InGame.
            var checkpointBlob = RandomNumberGenerator.GetBytes(128 * 1024);
            var checkpointSha = Convert.ToHexString(SHA256.HashData(checkpointBlob));
            var checkpointDisplay = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 1, 2, 4);
            var committed = CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel,
                checkpointBlob, checkpointSha, checkpointDisplay);
            await host.NotifyHostTmsCommittedAsync(launch.RoomGeneration, launch.MatchGeneration, committed.Metadata!, ct);
            await WaitUntilAsync(() => host.ActiveDeferredTmsSyncCount == 1, ct, "Host deferred InGame slot-5 checkpoint");

            var eventsBeforeLeave = leaderPipe.SnapshotEvents().Count;

            // Leader submits LeaveGameWithFireteam while phase == InGame!
            var leaveFireteamBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveGameWithFireteam"u8.ToArray())], []]);
            leaderPipe.EnqueueMailboxEntry(3, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}", "LobbyMessage", leaveFireteamBody);

            // 1. Clean match cancellation stops DS immediately (without waiting for DS_LIVENESS_STALLED).
            var stoppedGen = await backend.WaitStopAsync(ct);
            TestAssert.Equal(launch.MatchGeneration, stoppedGen, "LeaveGameWithFireteam in InGame triggered immediate clean DS stop");

            // 2. Leader MUST pull checkpoint & invoke op 49 Action 4 ForceRecheck(flags=0) WHILE still in InDedicatedMatch
            // and BEFORE TheaterLobbyNodeHash AND BEFORE post-match Action 27 Ready snapshot is uploaded!
            await WaitUntilAsync(() =>
                leaderPipe.SnapshotEvents().Skip(eventsBeforeLeave).Any(static e => e == "Op49:ForceRecheck:flags=0") &&
                leaderPipe.SnapshotEvents().Skip(eventsBeforeLeave).Any(static e => e.EndsWith(":Ready", StringComparison.Ordinal)),
                ct, () => $"Post-match ForceRecheck(flags=0) + Ready upload (host={host.CurrentRoomPhase}, client={leader.CurrentCoopPhase}, ev={string.Join("|", leaderPipe.SnapshotEvents().Skip(eventsBeforeLeave))})");

            var postLeaveEvents = leaderPipe.SnapshotEvents().Skip(eventsBeforeLeave).ToList();
            var idxRecheck = postLeaveEvents.FindIndex(static e => e == "Op49:ForceRecheck:flags=0");
            var idxReady = postLeaveEvents.FindIndex(static e => e.EndsWith(":Ready", StringComparison.Ordinal));
            TestAssert.True(idxRecheck >= 0 && idxReady > idxRecheck,
                $"ForceRecheck(flags=0) MUST precede Action 27 Ready upload (idxRecheck={idxRecheck}, idxReady={idxReady}, ev={string.Join("|", postLeaveEvents)})");
            TestAssert.Equal(CoopClientPhase.InDedicatedMatch, leader.CurrentCoopPhase,
                "Leader completed TMS pull + ForceRecheck(flags=0) BEFORE Forge mounted TheaterLobbyNodeHash");
            TestAssert.Equal(0, leaderPipe.TmsRemountCalls, "Pre-theater_lobby post-match sync required zero remounts");

            var clientStore = new TmsStore(clientTmsDir);
            var clientRead = clientStore.ReadNativeOrCommittedSlot(leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel);
            TestAssert.True(clientRead.Found && string.Equals(clientRead.Sha256Hex, checkpointSha, StringComparison.OrdinalIgnoreCase),
                "Leader client TmsStore holds committed checkpoint BEFORE theater_lobby mount");
            TestAssert.Equal(checkpointDisplay, clientRead.DisplayNameJson,
                "Leader client .display.txt carries cl=1 metadata BEFORE theater_lobby mount");

            // 3. Now Forge mounts TheaterLobbyNodeHash -> post-match return barrier settles cleanly into InRoomLobby!
            leaderPipe.Op12NodeHash = CoopNativeFrames.TheaterLobbyNodeHash;
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.InCoreLobby,
                ct, "Leader returned cleanly to InRoomLobby after TheaterLobbyNodeHash mount");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task PostMatchLeaderTmsWaitNeverHangsOnTimeoutOrDisconnect()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        var tempDir = CreateTempDir("save-wait-timeout");
        try
        {
            var hostTms = new TmsStore(Path.Combine(tempDir, "host-tms"));
            var leaderXuidStr = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new RecordingMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, backend, hostTms, verifier);
            host.LeaderPostMatchTmsSyncTimeout = TimeSpan.FromMilliseconds(150);

            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            await using var leader = CreateTestAgent(Path.Combine(tempDir, "leader-tms"), leaderPipe);
            await StageAndAssembleLeaderAsync(leader, start, parsed, ct);

            var startBody = ForgeGameSessionCodec.EncodeStartCampaign(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 0 }));
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", startBody);
            var launch = await backend.WaitLaunchAsync(ct);
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                host.CurrentRoomPhase == CoopRoomPhase.HandingOff, ct, "Entered HandingOff");
            await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Host InGame");

            // Notify a slot-5 commit whose blob is absent from Host TmsStore (TmsPullSlot -> Found=false / bounded timeout) ->
            // match cleanup MUST unblock and return to InForgeLobby without hanging!
            var fields = new CoopTmsSaveFields(0, 0, 2, 0, 19, string.Empty, """{"cl":0,"cm":0,"di":2,"is":"0","sv":19,"zi":""}""");
            var missingMeta = new CoopTmsBlobMetadata(
                leaderXuidStr, CoopTmsConstants.ServerScid, 5, slot5Rel, 1, 4096, new string('9', 64), DateTimeOffset.UtcNow, fields);
            await host.NotifyHostTmsCommittedAsync(launch.RoomGeneration, launch.MatchGeneration, missingMeta, ct);
            await WaitUntilAsync(() => host.ActiveDeferredTmsSyncCount == 1, ct, "Deferred unpulled slot-5 commit");

            await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration, completed: false, reason: "ENDED", ct: ct);

            // Must finish cleanup and return to OpenLobby cleanly without hanging!
            await WaitUntilAsync(() =>
                host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                host.ActiveDeferredTmsSyncCount == 0,
                ct, "Post-match leader TMS wait bounded and completed cleanly");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static ForgeAgentActor CreateTestAgent(string clientTmsDir, FakeForgeProbePipe pipe) =>
        new(new ForgeAgentOptions(
            TmsLocalRoot: clientTmsDir,
            ApplyTmsForgeAcl: false,
            RelayLocalPort: 0,
            LocalBundleReadyOverride: true,
            UdpBurstInterval: TimeSpan.FromMilliseconds(30),
            UdpBurstWindow: TimeSpan.FromMilliseconds(250),
            NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
            NativeLoopMatchInterval: TimeSpan.FromMilliseconds(25),
            PostMatchPollInterval: TimeSpan.FromMilliseconds(25),
            ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult())));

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
        int tcpPort, int udpPort, IMatchBackend backend, TmsStore tmsStore, ILocalForgeIdentityVerifier verifier,
        Action<HostMailboxObservation>? onMailboxObserved = null) =>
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
            WatchdogInterval: TimeSpan.FromMilliseconds(50),
            OnMailboxObserved: onMailboxObserved));

    private static CoopTmsResumeIntent ToResumeIntent(CoopTmsBlobMetadata meta) =>
        new(meta.Xuid, meta.SlotId, meta.SlotPath, meta.SaveRevision, meta.SaveFields!.SaveGameVersion,
            meta.SaveFields.MissionId, meta.SaveFields.ActiveZoneSet, meta.SaveFields.Difficulty,
            meta.SaveFields.SkullMask, meta.Sha256Hex, meta.UpdatedAtUtc, meta.SaveFields.LevelOffset);

    private static async Task<ControlReply> StartHostAsync(RoomAuthorityActor host, int tcpPort, int udpPort, CancellationToken ct)
    {
        var net = new CoopNetworkOptions("127.0.0.1", tcpPort, $"127.0.0.1:{tcpPort}", $"127.0.0.1:{udpPort}");
        var opts = new CoopRoomOptions(net, @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: true, ReusableInvite: true);
        var reply = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("start-host", ControlCommands.StartHost, RoomOptions: opts)).WaitAsync(ct);
        TestAssert.True(reply.Ok && reply.Host?.ActiveInviteUri is not null, $"Host started: {reply.Error?.Code}");
        return reply;
    }

    private static CoopTmsPutChunkResult CommitBlob(
        TmsStore store, string xuid, string scid, string slotRel, byte[] blob, string sha, string displayJson)
    {
        string? txId = null;
        CoopTmsPutChunkResult? last = null;
        for (var off = 0; off < blob.Length; off += CoopTmsConstants.MaxChunkBytes)
        {
            var count = Math.Min(CoopTmsConstants.MaxChunkBytes, blob.Length - off);
            var final = off + count == blob.Length;
            last = store.PutChunk(new CoopTmsPutChunkRequest(
                xuid, scid, slotRel, txId, off, blob.AsSpan(off, count).ToArray(),
                final, final ? sha : null, displayJson));
            txId ??= last.ContinuationToken;
        }
        return last!;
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

    private static Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string description) =>
        WaitUntilAsync(predicate, ct, () => description);

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, Func<string> describe)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {describe()}");
            await Task.Delay(20, ct);
        }
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-save-{tag}-{Guid.NewGuid():N}");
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
        private readonly Channel<MatchLaunchRequest> launches = Channel.CreateUnbounded<MatchLaunchRequest>();
        private readonly Channel<ulong> stops = Channel.CreateUnbounded<ulong>();

        public Task<MatchLaunchRequest> WaitLaunchAsync(CancellationToken ct) => launches.Reader.ReadAsync(ct).AsTask();
        public Task<ulong> WaitStopAsync(CancellationToken ct) => stops.Reader.ReadAsync(ct).AsTask();

        public Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            launches.Writer.TryWrite(request);
            return Task.FromResult(new MatchReadyTicket(
                MatchGeneration: request.MatchGeneration,
                SelectionRevision: 1,
                RunId: $"run-{request.MatchGeneration}",
                DsCreation: 987654321UL,
                GameId16: new string('a', 32),
                GameSessionGrainId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                LobbyActivityId: "11111111-2222-3333-4444-555555555555",
                ReadySinceUtc: DateTimeOffset.UtcNow,
                GameSessionStateBytes: ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState())));
        }

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct) =>
            Task.CompletedTask;

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct)
        {
            stops.Writer.TryWrite(matchGeneration);
            return Task.CompletedTask;
        }
    }
}
