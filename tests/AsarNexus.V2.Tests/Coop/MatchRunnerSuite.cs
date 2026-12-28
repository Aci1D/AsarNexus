using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

public static class MatchRunnerSuite
{
    private const ulong LeaderXuid = 2535430000430099ul;
    private const ulong GuestXuid = 2535430000430200ul;
    private const ulong FixedGsg = 0x000001AA55BB1000ul;
    private const string FixedGameId16 = "0123456789abcdef0123456789abcdef";

    public static void Register(TestRegistry registry)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        registry.Add("Coop.MatchRunner", "CheckpointVariantVariableLayoutAndMalformedFrames", CheckpointVariantVariableLayoutAndMalformedFrames);
        registry.Add("Coop.MatchRunner", "PregameStabilityGateDsc1V2Dpc1V4AndArcadeResumePreserved", PregameStabilityGateDsc1V2Dpc1V4AndArcadeResumePreserved);
        registry.Add("Coop.MatchRunner", "SimulationPausedNoFalseFailMatchCompletedSuppressionAndRosterShrink", SimulationPausedNoFalseFailMatchCompletedSuppressionAndRosterShrink);
        registry.Add("Coop.MatchRunner", "EndGameTransitionGatedStrictlyOnCampaignWon", EndGameTransitionGatedStrictlyOnCampaignWon);
        registry.Add("Coop.MatchRunner", "RepeatedCampaignTransitionsKeepWatchdogsArmed", RepeatedCampaignTransitionsKeepWatchdogsArmed);
        registry.Add("Coop.MatchRunner", "R1D_MissionAdvancePreservesPhysicalSessionAndClearsPriorWin", R1D_MissionAdvancePreservesPhysicalSessionAndClearsPriorWin);
        registry.Add("Coop.MatchRunner", "R1D_HostEndGameTimesOutWithoutAdvance", R1D_HostEndGameTimesOutWithoutAdvance);
        registry.Add("Coop.MatchRunner", "DtmsPipe9_5MiBChunkedCommitAndNativeMembershipDecode", DtmsPipe9_5MiBChunkedCommitAndNativeMembershipDecode);
        registry.Add("Coop.MatchRunner", "StopTimeoutRetainsLeaseBlocksSecondMatchPropagatesToRoomAndRecoversOnRetry", StopTimeoutRetainsLeaseBlocksSecondMatchPropagatesToRoomAndRecoversOnRetry);
        registry.Add("Coop.MatchRunner", "ProvisionalActiveSessionBlocksConcurrentLaunchAndCleansUpOnStartupCancel", ProvisionalActiveSessionBlocksConcurrentLaunchAndCleansUpOnStartupCancel);
        registry.Add("Coop.MatchRunner", "Win32ProbeEnvironmentPolicyAndSanitizedBlock", Win32ProbeEnvironmentPolicyAndSanitizedBlock);
        registry.Add("Coop.MatchRunner", "BootAcceptance_RejectsWrongIdentityReplayTamperAndPreservesStopTimeout", BootAcceptance_RejectsWrongIdentityReplayTamperAndPreservesStopTimeout);
    }

    private static byte[] MakeCheckpoint(byte[] variant, bool optionalBlock)
    {
        var checkpoint = new byte[0x90005];
        var bit = 0x170 * 8 + 209;
        void Write(int value, int width)
        {
            for (var shift = width - 1; shift >= 0; shift--, bit++)
                if (((value >> shift) & 1) != 0)
                    checkpoint[bit / 8] |= (byte)(0x80 >> (bit % 8));
        }
        Write(1, 8); // empty compact ModuleStack
        Write(0, 8);
        if (optionalBlock) Write('a', 8);
        Write(0, 8);
        bit += 32;
        Write(optionalBlock ? 1 : 0, 1);
        if (optionalBlock) bit += 1536;
        bit += 70;
        Write(1, 1);
        foreach (var value in variant) Write(value, 8);
        return checkpoint;
    }

    private static async Task CheckpointVariantVariableLayoutAndMalformedFrames()
    {
        byte[] variant = [8, 0x6b, 0x4a, 4, 0x04, 0x90, 0x1a, 0, 0];
        foreach (var optional in new[] { false, true })
            TestAssert.True(CheckpointCampaignVariant.Extract(MakeCheckpoint(variant, optional)).SequenceEqual(variant),
                "Unaligned container survives a variable zone and optional block");
        foreach (byte[] invalid in new byte[][] { [1, 0], [5, 0x4b, 0x4a, 1, 0, 0], [5, 0x6b, 0x4a, 127, 0, 0], [255, 255, 255] })
            await TestAssert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(CheckpointCampaignVariant.Extract(MakeCheckpoint(invalid, false))),
                "Missing, non-campaign and malformed frames are rejected");
    }

    [SupportedOSPlatform("windows")]
    private static async Task PregameStabilityGateDsc1V2Dpc1V4AndArcadeResumePreserved()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var root = CreateTempDirectory("mr-pregame");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");

            const string manual = "Save/Campaign/Slot0.gs";
            var xuid = LeaderXuid.ToString(CultureInfo.InvariantCulture);
            byte[] savedVariant = [8, 0x6b, 0x4a, 4, 0x04, 0x90, 0x1a, 0, 0];
            var checkpoint = MakeCheckpoint(savedVariant, optionalBlock: true);
            var manualPut = new CoopTmsPutChunkRequest(xuid, CoopTmsConstants.ClientScid, manual, null, 0, checkpoint, true);
            var commit = tmsStore.PutChunk(manualPut);
            var resume = new CoopTmsResumeIntent(xuid, 7, manual, commit.SaveRevision, 19, (int)targetLevel.Mission,
                "", 3, 0xffff, commit.Sha256Hex!, DateTimeOffset.UtcNow, Scid: CoopTmsConstants.ClientScid);
            tmsStore.PutChunk(manualPut with { Scid = CoopTmsConstants.ServerScid, SlotPath = "Auto/Campaign.gs", ChunkBytes = [123] });

            // Score Attack ("campaignarcade") + Legendary (3) + all 16 skulls (incl. Blue=0xE8C3F103) + ActiveZoneSet == "" resume on Slot 7.
            const string arcadeDef = "campaignarcade";
            var arcadeOptions = CampaignCatalog.BuildVariantOptions(difficulty: 3, skullMask: 0xFFFFu);
            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)targetLevel.Mission,
                GameVariantDefinition = arcadeDef,
                GameVariantOptions = arcadeOptions,
                CampaignSlotId = 7,
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)targetLevel.Sublevel,
                SaveGameVersion = 19,
                CoreSaveLocalOverride = string.Empty,
            });

            var pid = Random.Shared.Next(40000, 59000);
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 111ul;
            FakeDsClient? fakeDs = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(180),
                StartupTimeout: TimeSpan.FromSeconds(10),
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pid, creation, false);
                    fakeDs = new FakeDsClient(pid, creation, targetLevel.Scenario, runDir);
                    fakeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(fakeDs);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var roster = new LocalLobbyCampaignMember[]
            {
                new(LeaderXuid, 0, true),
                new(GuestXuid, 1, false),
            };
            var request = new MatchLaunchRequest(
                RoomId: Guid.NewGuid(),
                RoomGeneration: 1,
                MatchGeneration: 1,
                SharedPartyGuid: Guid.NewGuid(),
                DsSelection: new DsServerSelection(manifestPath),
                TargetLevel: targetLevel,
                PreludeLevel: null,
                VariantDefinition: arcadeDef,
                VariantOptions: new CampaignVariantOptions(3, 0xFFFFu, true),
                CampaignClientStateBytes: campaignBytes,
                StarterXuid: LeaderXuid,
                StartupRoster: roster,
                VerifiedResume: resume);

            var startTask = runner.StartMatchAsync(request, ct);
            await WaitUntilAsync(() => fakeDs is not null && fakeDs.PipesConnected, ct, "Fake DS connected to pipes");

            // While match is active, runtime.lock MUST be held shared-read (blocking exclusive writers).
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            TestAssert.True(IsWriteLockBlocked(lockPath), "runtime.lock blocks exclusive writers while match is active");

            // Send initial boot frame (Lifecycle=12) then stable Pregame (Lifecycle=13, WorldState=4, ValidMask=0x3FFFF, Udp1343=true).
            await fakeDs!.SendReportAsync(MakeFrame(pid, creation, seq: 1, lifecycle: 12, worldState: 1, updateCount: 1, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            for (ulong i = 2; i <= 10 && !startTask.IsCompleted; i++)
            {
                await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq: i, lifecycle: 13, worldState: 4, updateCount: i * 10, tickEntries: 0, scenario: targetLevel.Scenario), ct);
                await Task.Delay(40, ct);
            }

            var ticket = await startTask.WaitAsync(ct);
            TestAssert.Equal(1ul, ticket.MatchGeneration, "Ticket match generation == 1");
            TestAssert.Equal(FixedGameId16, ticket.GameId16, "Ticket GameId16 matches DSR1");
            TestAssert.Equal(new Guid(Convert.FromHexString(FixedGameId16)).ToString("D"), ticket.GameSessionGrainId, "Ticket GrainId derived from GameId16");

            // Verify exact 80B DSC1 v2 command (reserved == 0, enabled == 1, peerCount == 1, ["127.0.0.1"]).
            var dscCommands = fakeDs.ReceivedProtocolCommands;
            TestAssert.True(dscCommands.Count >= 1, "Received DSC1 v2 enable command");
            var rawEnable = fakeDs.ReceivedProtocolRaw[0];
            TestAssert.Equal(DsProtocolCommandV2.Size, rawEnable.Length, "DSC1 v2 is exactly 80 bytes");
            TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(rawEnable.AsSpan(76, 4)), "DSC1 v2 reserved field is strictly 0");
            TestAssert.True(dscCommands[0].Enabled && dscCommands[0].PeerIpv4s is ["127.0.0.1"], "DSC1 v2 enabled loopback unicast placeholder");

            // Verify exact 96B DPC1 v4 packet (zero new modeFlags, Score Attack + 16 skulls + ActiveZoneSet == "" preserved).
            var lastDpc = fakeDs.LastPlatformRequest!;
            TestAssert.Equal(DsPlatformHeaderV4.Size, lastDpc.HeaderBytes.Length, "DPC1 v4 header is exactly 96 bytes");
            TestAssert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(lastDpc.HeaderBytes.AsSpan(74, 2)), "DPC1 v4 reserved4 == 0");
            TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(lastDpc.HeaderBytes.AsSpan(76, 4)), "DPC1 v4 reserved5 == 0 (zero new modeFlags)");
            TestAssert.True(lastDpc.Header.ExpectedProtocolEnabled && lastDpc.Header.ExpectedPeerIpv4s is ["127.0.0.1"],
                "DPC1 v4 confirmed expected protocol enabled with 127.0.0.1");

            var mutable = Path.Combine(runner.ActiveRunDirectory!, "mutable");
            TestAssert.True(File.ReadAllBytes(Path.Combine(mutable, "campaign-start.bond")).SequenceEqual(lastDpc.MatchSettingsBytes),
                "Early-init and the first DPC1 carry identical settings");
            TestAssert.True(File.ReadAllBytes(Path.Combine(mutable, "__cms__", "campaign", "asarnexus_resume.bin")).SequenceEqual(savedVariant),
                "Run-local CMS preserves the entire manual checkpoint variant");
            tmsStore.PutChunk(manualPut with { ChunkBytes = [99] });
            await using (var pipe = new NamedPipeClientStream(".", CoopTmsConstants.PipeName(pid, creation), PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(5000, ct);
                var path = $"/h5localds/tms/users/xuid({LeaderXuid})/scids/{CoopTmsConstants.ServerScid}/data/{manual},binary";
                var (status, _, revision, body) = await SendDtmsAsync(pipe, DtmsRequestHeader.OpGetFile, 0, 0, path, "", "", [], LeaderXuid, ct);
                TestAssert.True(status == 200 && revision == (ulong)resume.SaveRevision && body.SequenceEqual(checkpoint),
                    "Native server-SCID GET uses the frozen manual client-SCID save despite a newer commit");
            }
            var decodedSettings = ForgeMatchCodec.DecodeMatchSettings(lastDpc.MatchSettingsBytes);
            var campaignUi = (WireObject)decodedSettings["campaignUi"]!;
            var decodedCampaign = ForgeCampaignCodec.DecodeCampaignClientState(ForgeMatchCodec.CampaignUiClientData(campaignUi)!);
            TestAssert.Equal(arcadeDef, decodedCampaign.GameVariantDefinition, "Preserved campaignarcade definition");
            TestAssert.Equal((byte)7, decodedCampaign.CampaignSlotId!.Value, "Preserved co-op resume slot 7");
            TestAssert.Equal(string.Empty, decodedCampaign.ActiveZoneSet, "Permitted ActiveZoneSet == \"\" for co-op resume");
            TestAssert.True(CampaignCatalog.TryParseVariantOptions(decodedCampaign.GameVariantOptions!, out var parsedOpts), "Parsed variant options cleanly");
            TestAssert.Equal(3, parsedOpts.Difficulty, "Preserved Legendary difficulty");
            TestAssert.Equal(0xFFFFu, parsedOpts.SkullMask, "Preserved all 16 skulls including Blue");
            TestAssert.True(parsedOpts.HasExplicitOptions, "Preserved explicit options flag");

            // Verify Action 34 GameSessionStateBytes decodes cleanly.
            var sessionState = ForgeGameSessionCodec.DecodeGameSessionState(ticket.GameSessionStateBytes);
            TestAssert.Equal(GameSessionStage.InGame, sessionState.State, "GameSessionState stage is InGame");
            TestAssert.Equal(ticket.GameSessionGrainId, sessionState.GameSessionGrainId, "GameSessionState carries matching GrainId");

            // StopMatchAsync stops the process before sending DSC1 enabled=0 and releasing runtime.lock.
            await runner.StopMatchAsync(1, ct);
            TestAssert.True(fakeDs.ReceivedProtocolCommands.Any(c => !c.Enabled), "StopMatchAsync sent DSC1 v2 enabled=0");
            TestAssert.True(fakeDs.StopCallOrder > 0 && fakeDs.DisconnectReceiptOrder > fakeDs.StopCallOrder,
                "StopAsync preceded the DSC1 disconnect");
            TestAssert.True(!IsWriteLockBlocked(lockPath), "runtime.lock released immediately on StopMatchAsync");
            try
            {
                await runner.StartMatchAsync(request, ct);
                throw new InvalidOperationException("Stale manual revision launched.");
            }
            catch (ForgeOperationException ex) when (ex.Code == "DS_RESUME_REVISION_UNAVAILABLE") { }
            TestAssert.True(!runner.HasActiveSession && !IsWriteLockBlocked(lockPath), "Rejected stale selection releases the lease");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task SimulationPausedNoFalseFailMatchCompletedSuppressionAndRosterShrink()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var root = CreateTempDirectory("mr-lifecycle");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");

            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)targetLevel.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(2, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)targetLevel.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });

            var inGameObserved = new TaskCompletionSource<(ulong RoomGen, ulong MatchGen)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var endedEvents = new List<(ulong RoomGen, ulong MatchGen, bool Completed, string? Reason)>();
            var firstEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var pid = Random.Shared.Next(40000, 59000);
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 222ul;
            FakeDsClient? fakeDs = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(100),
                LivenessStallTimeout: TimeSpan.FromMilliseconds(220),
                StartupTimeout: TimeSpan.FromSeconds(10),
                OnMatchInGame: (rg, mg, _) =>
                {
                    inGameObserved.TrySetResult((rg, mg));
                    return ValueTask.CompletedTask;
                },
                OnMatchEnded: (rg, mg, completed, _, result, _) =>
                {
                    lock (endedEvents) { endedEvents.Add((rg, mg, completed, result.Code)); }
                    firstEnded.TrySetResult();
                    return ValueTask.CompletedTask;
                },
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pid, creation, false);
                    fakeDs = new FakeDsClient(pid, creation, targetLevel.Scenario, runDir);
                    fakeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(fakeDs);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var startupRoster = new LocalLobbyCampaignMember[]
            {
                new(LeaderXuid, 0, true),
                new(GuestXuid, 1, false),
            };
            var request = new MatchLaunchRequest(
                Guid.NewGuid(), 3, 7, Guid.NewGuid(), new DsServerSelection(manifestPath), targetLevel, null,
                "campaignnormal", new CampaignVariantOptions(2, 0u, false),
                campaignBytes, LeaderXuid, startupRoster, null);

            var startTask = runner.StartMatchAsync(request, ct);
            await WaitUntilAsync(() => fakeDs is not null && fakeDs.PipesConnected, ct, "Fake DS connected");
            var freshRoot = Path.Combine(runner.ActiveRunDirectory!, "mutable");
            var freshSettings = ForgeMatchCodec.DecodeMatchSettings(File.ReadAllBytes(Path.Combine(freshRoot, "campaign-start.bond")));
            var freshUi = (WireObject)freshSettings["campaignUi"]!;
            TestAssert.True(ForgeMatchCodec.CampaignUiClientData(freshUi)!.SequenceEqual(campaignBytes) &&
                !File.Exists(Path.Combine(freshRoot, "__cms__", "campaign", "asarnexus_resume.bin")),
                "Fresh campaign starts from the room settings without selecting a checkpoint");

            ulong seq = 1;
            while (!startTask.IsCompleted)
            {
                await fakeDs!.SendReportAsync(MakeFrame(pid, creation, seq++, 13, 4, updateCount: seq * 5, tickEntries: 0, scenario: targetLevel.Scenario), ct);
                await Task.Delay(30, ct);
            }

            _ = await startTask.WaitAsync(ct);
            var startupSettingsBytes = fakeDs!.LastPlatformRequest!.MatchSettingsBytes.ToArray();

            // Enter InGame (Lifecycle=14, WorldState=4).
            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 14, 4, updateCount: 100, tickEntries: 10, scenario: targetLevel.Scenario), ct);
            var (igRoom, igMatch) = await inGameObserved.Task.WaitAsync(ct);
            TestAssert.Equal(3ul, igRoom, "OnMatchInGame delivered RoomGeneration=3");
            TestAssert.Equal(7ul, igMatch, "OnMatchInGame delivered MatchGeneration=7");

            // SimulationPaused (Flags |= 0x400): TickEntries frozen at 10 while UpdateCount advances past LivenessStallTimeout (220ms) -> MUST NOT false-fail!
            for (var i = 0; i < 8; i++)
            {
                await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 14, 4, updateCount: 101ul + (ulong)i, tickEntries: 10, scenario: targetLevel.Scenario, flags: 0x400u), ct);
                await Task.Delay(45, ct);
            }

            lock (endedEvents)
            {
                TestAssert.Equal(0, endedEvents.Count, "SimulationPaused with advancing UpdateCount and frozen TickEntries did NOT false-fail");
            }

            // Runtime roster shrinkage (FT-DS-05): unknown XUID rejected; subset shrinking to Leader increments Revision=2 and preserves MatchSettings byte-for-byte.
            var rejectedUnknown = false;
            try
            {
                await runner.UpdateActiveRosterAsync(7, [new(LeaderXuid, 0, true), new(2535443667439999ul, 2, false)], ct);
            }
            catch (ForgeOperationException ex) when (ex.Code == "DS_ROSTER_SHRINK_UNEXPECTED_MEMBER")
            {
                rejectedUnknown = true;
            }

            TestAssert.True(rejectedUnknown, "UpdateActiveRosterAsync rejected unknown XUID");

            await runner.UpdateActiveRosterAsync(7, [new(LeaderXuid, 0, true)], ct);
            var rev2 = fakeDs.LastPlatformRequest!;
            TestAssert.Equal(2ul, rev2.Header.Base.Revision, "Roster shrinkage incremented platform Revision to 2");
            TestAssert.True(rev2.MatchSettingsBytes.AsSpan().SequenceEqual(startupSettingsBytes), "Startup MatchSettings remained byte-for-byte immutable on Revision=2");
            var rev2Exp = DsPlatformExpectation.Decode(rev2.ExpectationBytes);
            TestAssert.Equal(1, rev2Exp.Xuids.Count, "Updated Expectation reflects shrunk 1-player roster");
            TestAssert.Equal(LeaderXuid, rev2Exp.Xuids[0], "Remaining player is LeaderXuid");

            // HostEndGame preserves CampaignWon until the terminal report.
            const uint wonFlags = 0x300u | DsReportFrame.FlagCampaignWon;
            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 14, 4, updateCount: 200, tickEntries: 50, scenario: targetLevel.Scenario, flags: wonFlags), ct);
            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 15, 1, updateCount: 201, tickEntries: 50, scenario: targetLevel.Scenario, flags: wonFlags), ct);
            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 17, 1, updateCount: 202, tickEntries: 50, scenario: targetLevel.Scenario), ct);
            await firstEnded.Task.WaitAsync(ct);

            // Flood post-completion 15->12->17 transitions and a brand-new GSG/GameId -> MUST be suppressed!
            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 12, 1, updateCount: 202, tickEntries: 50, scenario: targetLevel.Scenario), ct);
            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 17, 0, updateCount: 203, tickEntries: 50, scenario: targetLevel.Scenario, gsg: FixedGsg + 0x1000, gameId16: new string('b', 32)), ct);
            await Task.Delay(120, ct);

            lock (endedEvents)
            {
                TestAssert.Equal(1, endedEvents.Count, "Draining suppressed all post-MatchCompleted 15->12/17 & new GSG alerts");
                TestAssert.True(endedEvents[0].Completed && endedEvents[0].Reason == "MATCH_COMPLETED", "Single ended callback was MATCH_COMPLETED");
            }

            await runner.StopMatchAsync(7, ct);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task EndGameTransitionGatedStrictlyOnCampaignWon()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;

        // 1. Early exit without FlagCampaignWon.
        var uncompleted = await RunEndGameFlagsScenarioAsync(prevFlags: 0x300u, endFlags: 0x300u, ct);
        TestAssert.Equal(1, uncompleted.Count, "HostTeardown emitted exactly one ended event");
        TestAssert.True(!uncompleted[0].Completed && uncompleted[0].Reason == "MATCH_ENDED_UNCOMPLETED",
            $"Expected completed=false MATCH_ENDED_UNCOMPLETED, got completed={uncompleted[0].Completed} reason={uncompleted[0].Reason}");

        // 2. FlagCampaignWon latched on prevFrame (14,4) only -> completed: true ("MATCH_COMPLETED").
        var prevWon = await RunEndGameFlagsScenarioAsync(prevFlags: 0x300u | DsReportFrame.FlagCampaignWon, endFlags: 0x300u, ct);
        TestAssert.Equal(1, prevWon.Count, "Prev-frame CampaignWon emitted single ended event");
        TestAssert.True(prevWon[0].Completed && prevWon[0].Reason == "MATCH_COMPLETED",
            "Prev-frame CampaignWon reported completed=true MATCH_COMPLETED");

        // 3. FlagCampaignWon set on the terminal report.
        var currWon = await RunEndGameFlagsScenarioAsync(prevFlags: 0x300u, endFlags: 0x300u | DsReportFrame.FlagCampaignWon, ct);
        TestAssert.Equal(1, currWon.Count, "End-frame CampaignWon emitted single ended event");
        TestAssert.True(currWon[0].Completed && currWon[0].Reason == "MATCH_COMPLETED",
            "End-frame CampaignWon reported completed=true MATCH_COMPLETED");

        const uint wonFlags = 0x300u | DsReportFrame.FlagCampaignWon;
        var finale = await RunEndGameFlagsScenarioAsync(wonFlags, wonFlags, ct,
            endLifecycle: 17, transitionFlags: wonFlags);
        TestAssert.True(finale is [(true, "MATCH_COMPLETED")],
            "Torn (14,1) report followed by direct HostTeardown completed the final mission");

        var latched = await RunEndGameFlagsScenarioAsync(wonFlags, 0x300u, ct,
            endLifecycle: 17, transitionFlags: 0x300u);
        TestAssert.True(latched is [(true, "MATCH_COMPLETED")],
            "Same-session CampaignWon survives (14,1) and a skipped HostEndGame report");

        foreach (var lifecycle in new uint[] { 12, 17 })
        {
            var stopped = await RunEndGameFlagsScenarioAsync(0x300u, 0x300u, ct, endLifecycle: lifecycle);
            TestAssert.True(stopped is [(false, "MATCH_ENDED_UNCOMPLETED")],
                $"Direct lifecycle {lifecycle} without CampaignWon reported an uncompleted match");
        }
        ControlError? terminal = null;
        var matchOver = await RunEndGameFlagsScenarioAsync(wonFlags, 0x300u, ct,
            endLifecycle: 15, terminalState: ForgeMatchCodec.GameHostState.MatchOver, observeEnd: result => terminal = result);
        TestAssert.True(matchOver is [(true, "MATCH_COMPLETED")], "MatchOver DSU1 completed the won finale");
        TestAssert.True(terminal?.Detail?.Contains("source=DSU1.MatchOver", StringComparison.Ordinal) == true,
            "MatchOver carries the native termination source");
        var shutdown = await RunEndGameFlagsScenarioAsync(0x300u, 0x300u, ct,
            endLifecycle: 15, terminalState: ForgeMatchCodec.GameHostState.ServerShutdown, observeEnd: result => terminal = result);
        TestAssert.True(shutdown is [(false, "MATCH_ENDED_UNCOMPLETED")], "ServerShutdown DSU1 ended the unfinished mission");
        TestAssert.True(terminal?.Detail?.Contains("source=DSU1.ServerShutdown", StringComparison.Ordinal) == true,
            "ServerShutdown carries its own native termination source");
    }

    [SupportedOSPlatform("windows")]
    private static async Task<List<(bool Completed, string? Reason)>> RunEndGameFlagsScenarioAsync(
        uint prevFlags, uint endFlags, CancellationToken ct, uint endLifecycle = 17, uint? transitionFlags = null,
        int? terminalState = null, TimeSpan? missionTimeout = null, Action<ControlError>? observeEnd = null,
        Func<DsReportFrame, DsReportFrame[]>? activeReports = null)
    {
        var root = CreateTempDirectory("mr-won-gate");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");
            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)targetLevel.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)targetLevel.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });

            var endedEvents = new List<(bool Completed, string? Reason)>();
            var firstEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pid = Random.Shared.Next(40000, 59000);
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + (ulong)Random.Shared.Next(100, 999);
            FakeDsClient? fakeDs = null;
            var clock = activeReports is null ? null : new ReportClock();

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                TimeProvider: clock,
                PregameStabilityDuration: TimeSpan.FromMilliseconds(60),
                StartupTimeout: TimeSpan.FromSeconds(10),
                MissionAdvanceTimeout: missionTimeout,
                OnReportFrame: clock is null ? null : clock.Observe,
                OnMatchEnded: (_, _, completed, _, result, _) =>
                {
                    lock (endedEvents) { endedEvents.Add((completed, result.Code)); }
                    observeEnd?.Invoke(result);
                    firstEnded.TrySetResult();
                    return ValueTask.CompletedTask;
                },
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pid, creation, false);
                    fakeDs = new FakeDsClient(pid, creation, targetLevel.Scenario, runDir);
                    fakeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(fakeDs);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var startTask = runner.StartMatchAsync(new MatchLaunchRequest(
                Guid.NewGuid(), 1, 1, Guid.NewGuid(), new DsServerSelection(manifestPath), targetLevel, null,
                "campaignnormal", new CampaignVariantOptions(1, 0u, false),
                campaignBytes, LeaderXuid, [new(LeaderXuid, 0, true)], null), ct);
            await WaitUntilAsync(() => fakeDs is not null && fakeDs.PipesConnected, ct, "Fake DS connected");

            ulong seq = 1;
            while (!startTask.IsCompleted)
            {
                await fakeDs!.SendReportAsync(MakeFrame(pid, creation, seq++, 13, 4, updateCount: seq * 5, tickEntries: 0, scenario: targetLevel.Scenario), ct);
                await Task.Delay(25, ct);
            }

            var ticket = await startTask.WaitAsync(ct);
            var inGame = MakeFrame(pid, creation, seq++, 14, 4, updateCount: 100, tickEntries: 10, scenario: targetLevel.Scenario, flags: prevFlags);
            await fakeDs!.SendReportAsync(inGame, ct);
            if (activeReports is not null)
            {
                foreach (var frame in activeReports(inGame))
                    await fakeDs.SendReportAsync(frame with { Sequence = seq++ }, ct);
            }
            else
            {
                if (transitionFlags is { } interim)
                {
                    await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 14, 1, updateCount: 101, tickEntries: 10,
                        scenario: targetLevel.Scenario, flags: interim), ct);
                }
                await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, endLifecycle, 1, updateCount: 102, tickEntries: 10,
                    scenario: targetLevel.Scenario, flags: endFlags), ct);
            }
            if (terminalState is { } state)
            {
                await WaitUntilAsync(() => runner.LastReportFrame?.Lifecycle == endLifecycle, ct, "Wait for the report before DSU1 termination");
                await SendStateUpdateAsync(pid, creation, Guid.Parse(ticket.LobbyActivityId), state, ct);
            }
            if (missionTimeout is { } timeout)
            {
                await WaitUntilAsync(() => runner.LastReportFrame?.Lifecycle == 15, ct, "First HostEndGame report seen");
                TestAssert.True(!firstEnded.Task.IsCompleted, "First HostEndGame report keeps the run alive");
                await Task.Delay(timeout + TimeSpan.FromMilliseconds(50), ct);
                await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 15, 1, updateCount: 102, tickEntries: 10,
                    scenario: targetLevel.Scenario), ct);
            }
            await firstEnded.Task.WaitAsync(ct);

            await fakeDs.SendReportAsync(MakeFrame(pid, creation, seq++, 12, 1, updateCount: 102, tickEntries: 10, scenario: targetLevel.Scenario), ct);
            await Task.Delay(80, ct);
            await runner.StopMatchAsync(1, ct);
            lock (endedEvents) { return endedEvents.ToList(); }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task RepeatedCampaignTransitionsKeepWatchdogsArmed()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var code in new[] { "DS_PROGRESS_REGRESSED", "DS_LIVENESS_STALLED", "DS_TRANSITION_TIMEOUT", "DS_GSG_CHANGED" })
        {
            ControlError? termination = null;
            ulong terminalSequence = 0;
            var events = await RunEndGameFlagsScenarioAsync(0x300u, 0x300u, cts.Token,
                observeEnd: result => termination = result, activeReports: initial =>
                {
                    DsReportFrame At(ulong seconds) => initial with { Qpc = initial.Qpc + seconds * initial.Frequency };

                    // Two pause and load cycles. Each load stays below 30s. Each pause exceeds 5s with main loop progress.
                    DsReportFrame[] cycle =
                    [
                        At(1) with { Flags = 0x700, UpdateCount = 101 },
                        At(7) with { Flags = 0x700, UpdateCount = 102 },
                        At(8) with { WorldState = 1, UpdateCount = 102 },
                        At(26) with { WorldState = 2, UpdateCount = 102 },
                        At(27) with { TickEntries = 11, UpdateCount = 102, World = 0x1000 },
                        At(28) with { Flags = 0x700, TickEntries = 11, UpdateCount = 103, World = 0x1000 },
                        At(34) with { Flags = 0x700, TickEntries = 11, UpdateCount = 104, World = 0x1000 },
                        At(35) with { Lifecycle = 16, WorldState = 1, TickEntries = 11, UpdateCount = 104 },
                        At(53) with { WorldState = 2, TickEntries = 11, UpdateCount = 104 },
                        At(54) with { TickEntries = 12, UpdateCount = 104, World = 0x2000 },
                        At(58) with { TickEntries = 12, UpdateCount = 104, World = 0x2000 },
                    ];
                    var terminal = At(59) with { TickEntries = 12, UpdateCount = 104, World = 0x2000 };
                    DsReportFrame[] fault = code switch
                    {
                        "DS_PROGRESS_REGRESSED" => [terminal with { TickEntries = 11 }],
                        "DS_LIVENESS_STALLED" => [terminal],
                        "DS_GSG_CHANGED" => [terminal with { HostObject = FixedGsg + 0x1000 }],
                        _ => [terminal with { WorldState = 2 }, terminal with { WorldState = 2, Qpc = At(89).Qpc }],
                    };
                    terminalSequence = initial.Sequence + (ulong)(cycle.Length + fault.Length);
                    return [..cycle, ..fault];
                });

            TestAssert.True(events is [(false, var actual)] && actual == code, $"Expected only {code} after both pause and load cycles");
            TestAssert.True(termination?.Detail?.Contains($"dsrSeq={terminalSequence} ", StringComparison.Ordinal) == true,
                $"{code} recorded the terminal report, after both cycles and any pre-deadline samples");
        }
    }

    private sealed class ReportClock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref timestamp);
        internal void Observe(DsReportFrame frame) => Interlocked.Exchange(ref timestamp, (long)frame.Qpc);
    }

    [SupportedOSPlatform("windows")]
    private static async Task R1D_HostEndGameTimesOutWithoutAdvance()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = await RunEndGameFlagsScenarioAsync(0x300u | DsReportFrame.FlagCampaignWon, 0x300u, cts.Token,
            endLifecycle: 15, missionTimeout: TimeSpan.FromMilliseconds(250));
        TestAssert.True(events is [(false, "DS_MISSION_ADVANCE_TIMEOUT")], "Mission timeout is a controlled uncompleted stop");
    }

    [SupportedOSPlatform("windows")]
    private static async Task R1D_MissionAdvancePreservesPhysicalSessionAndClearsPriorWin()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var root = CreateTempDirectory("mr-r1d");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockFile = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(manifestPath), DsWireJsonContext.Default.DsStandaloneManifestDto)!;
            var halsey = CampaignCatalog.BuiltIn.PlayableLevels.Single(l => l.SceneName == "w3_halsey");
            var station = CampaignCatalog.BuiltIn.ResolveNextPlayable(halsey)!;
            var meridian = CampaignCatalog.BuiltIn.ResolveNextPlayable(station)!;
            TestAssert.Equal("w4_station", station.SceneName, "First adjacent mission");
            TestAssert.Equal("w1_meridian", meridian.SceneName, "Skip the cin_060 slot");
            var pid = Random.Shared.Next(40000, 59000);
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc();
            var advances = Channel.CreateUnbounded<DsMissionAdvanceRequest>();
            var ended = new TaskCompletionSource<(bool Completed, CampaignLevel? Level, string? Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
            FakeDsClient? ds = null;
            var roster = new LocalLobbyCampaignMember[] { new(LeaderXuid, 0, true), new(GuestXuid, 1, false) };
            var req = new MatchLaunchRequest(Guid.NewGuid(), 1, 1, Guid.NewGuid(), new DsServerSelection(manifestPath),
                halsey, null, "campaignnormal", new CampaignVariantOptions(2, 0, false), Campaign(halsey), LeaderXuid, roster, null);

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs"), TmsStore: new TmsStore(Path.Combine(root, "tms")),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(40),
                OnMissionAdvance: (_, _, request, _) => advances.Writer.WriteAsync(request),
                OnMatchEnded: (_, _, won, level, result, _) =>
                {
                    ended.TrySetResult((won, level, result.Code));
                    return ValueTask.CompletedTask;
                },
                ProcessLauncherOverride: (_, _, runDir, bind, _) =>
                {
                    bind(pid, creation, false);
                    ds = new FakeDsClient(pid, creation, halsey.Scenario, runDir);
                    ds.StartPipes();
                    return Task.FromResult<IDsProcessSession>(ds);
                },
                LeaseAcquirerOverride: launch => DsRuntimeLease.AcquireLockOnlyForTest(manifestPath, launch.TargetLevel, standaloneManifest: manifest)));
            var start = runner.StartMatchAsync(req, ct);
            await WaitUntilAsync(() => ds?.PipesConnected == true, ct, "LocalDS test endpoints connected");
            ulong seq = 0;
            while (!start.IsCompleted)
            {
                await SendReportAsync(13, 4, halsey);
                await Task.Delay(20, ct);
            }
            var first = await start;
            var firstId = Guid.Parse(first.LobbyActivityId);
            await SendReportAsync(14, 4, halsey, won: true);
            await SendReportAsync(15, 1, halsey, won: true);
            await WaitUntilAsync(() => runner.LastReportFrame?.Lifecycle == 15, ct, "Wait for HostEndGame");
            TestAssert.True(!ended.Task.IsCompleted && IsWriteLockBlocked(lockFile), "Lifecycle 15 keeps the same process and held lease");
            var firstAdvance = await ApplyNextAsync(firstId, station, 1);
            await runner.UpdateActiveRosterAsync(1, [roster[0]], ct);
            var shrink = DsPlatformExpectation.Decode(ds!.LastPlatformRequest!.ExpectationBytes);
            TestAssert.True(shrink.MatchId == firstAdvance && shrink.Xuids.SequenceEqual([LeaderXuid]),
                "Shrinking after a mission advance keeps the new MatchId");
            await SendReportAsync(14, 4, station, won: true);
            await SendReportAsync(15, 1, station, won: true);
            await WaitUntilAsync(() => runner.LastReportFrame is { Lifecycle: 15, LoadedMap: var map } && map == station.Scenario,
                ct, "Second HostEndGame");
            await SendStateUpdateAsync(pid, creation, firstAdvance, ForgeMatchCodec.GameHostState.InGame, ct, 1, Campaign(station));
            _ = await ApplyNextAsync(firstAdvance, meridian, 2, [roster[0]]);
            await SendReportAsync(12, 1, meridian);
            var terminal = await ended.Task.WaitAsync(ct);
            TestAssert.True(!terminal.Completed && terminal.Level == meridian && terminal.Reason == "MATCH_ENDED_UNCOMPLETED",
                "The prior won flags cannot complete a later mission's early exit");
            TestAssert.Equal(pid, runner.ActivePid, "Terminal report waits for physical cleanup");
            await runner.StopMatchAsync(1, ct);
            TestAssert.True(!IsWriteLockBlocked(lockFile), "Confirmed physical stop released the lease");

            async Task<Guid> ApplyNextAsync(Guid previous, CampaignLevel level, int nonce, LocalLobbyCampaignMember[]? activeRoster = null)
            {
                var state = Campaign(level);
                var invalid = new MissionAdvanceRequest(1, 1, previous, Guid.NewGuid(), nonce, level, state, activeRoster ?? roster);
                try
                {
                    _ = await runner.ApplyMissionAdvanceAsync(invalid, ct);
                    throw new InvalidOperationException("Unobserved advance unexpectedly applied.");
                }
                catch (ForgeOperationException ex) when (ex.Code == "DS_MISSION_ADVANCE_NOT_OBSERVED") { }
                await SendStateUpdateAsync(pid, creation, previous, ForgeMatchCodec.GameHostState.InGame, ct, nonce, state);
                var observed = await advances.Reader.ReadAsync(ct);
                TestAssert.True(observed.MatchId == previous && observed.MissionNonce == nonce, "DSU1 correlated Field 11 with the active match");
                var bytes = await runner.ApplyMissionAdvanceAsync(invalid, ct);
                var game = ForgeGameSessionCodec.DecodeGameSessionState(bytes);
                var exp = DsPlatformExpectation.Decode(ds!.LastPlatformRequest!.ExpectationBytes);
                TestAssert.True(game.State == GameSessionStage.InGame && game.GameSessionActivationNonce == 1 &&
                    game.GameSessionGrainId == first.GameSessionGrainId && exp.Scenario == level.Scenario && exp.MatchId == invalid.MatchId &&
                    runner.LastPlatformAck!.Base.AllFlagsGreen && runner.ActivePid == pid && runner.ActiveCreationFileTime == creation &&
                    ds.LastPlatformRequest.Header.Base.Gsg == FixedGsg,
                    "Green DPC1 and Action 34 preserve the process, GSG, GameId and activation nonce");
                await SendReportAsync(13, 4, level);
                await SendReportAsync(16, 1, level);
                await SendReportAsync(14, 4, level);
                return invalid.MatchId;
            }

            Task SendReportAsync(uint lifecycle, uint world, CampaignLevel level, bool won = false)
            {
                var sequence = ++seq;
                return ds!.SendReportAsync(MakeFrame(pid, creation, sequence, lifecycle, world, sequence * 10, sequence,
                    level.Scenario, won ? 0x300u | DsReportFrame.FlagCampaignWon : 0x300u), ct);
            }
        }
        finally { TryDelete(root); }

        static byte[] Campaign(CampaignLevel level) => ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission,
            LevelOffset = 0,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(2, 0),
        });
    }

    [SupportedOSPlatform("windows")]
    private static async Task SendStateUpdateAsync(int pid, ulong creation, Guid matchId, int state, CancellationToken ct,
        int? nonce = null, byte[]? campaign = null)
    {
        var update = ForgeMatchCodec.DefaultGameHostStateUpdate();
        update["state"] = state;
        update["matchId"] = matchId.ToString("D");
        if (nonce is { } token)
            update["campaignMissionUpdate"] = new WireObject { ["campaignMissionNonce"] = token, ["clientData"] = campaign };
        var body = ForgeMatchCodec.EncodeGameHostStateUpdate(update);
        var header = new DsStateEventHeader((uint)pid, body.Length, creation, FixedGsg, new Guid(Convert.FromHexString(FixedGameId16)));
        var frame = new DsStateEventFrame(header, body);
        var packet = new byte[DsStateEventFrame.HeaderBytes + body.Length];
        TestAssert.True(!frame.TryEncode(packet.AsSpan(1), out _) && frame.TryEncode(packet, out var size) && size == packet.Length &&
            !DsStateEventFrame.TryDecode(packet.AsSpan(1), out _) && DsStateEventFrame.TryDecode(packet, out var decoded) &&
            decoded!.Header == header && decoded.Body.AsSpan().SequenceEqual(body), "DSU1 roundtrip and truncated-frame rejection");
        await using var pipe = new NamedPipeClientStream(".", DsStateEventFrame.PipeName(pid, creation), PipeDirection.Out, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, ct);
        await pipe.WriteAsync(packet, ct);
    }

    [SupportedOSPlatform("windows")]
    private static async Task DtmsPipe9_5MiBChunkedCommitAndNativeMembershipDecode()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        var root = CreateTempDirectory("mr-dtms");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");
            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)targetLevel.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)targetLevel.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });

            var committedTcs = new TaskCompletionSource<CoopTmsBlobMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pid = Random.Shared.Next(40000, 59000);
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 333ul;
            FakeDsClient? fakeDs = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(80),
                OnHostTmsCommitted: (_, _, meta) => committedTcs.TrySetResult(meta),
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pid, creation, false);
                    fakeDs = new FakeDsClient(pid, creation, targetLevel.Scenario, runDir);
                    fakeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(fakeDs);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var startTask = runner.StartMatchAsync(new MatchLaunchRequest(
                Guid.NewGuid(), 1, 1, Guid.NewGuid(), new DsServerSelection(manifestPath), targetLevel, null,
                "campaignnormal", new CampaignVariantOptions(1, 0u, false),
                campaignBytes, LeaderXuid, [new(LeaderXuid, 0, true)], null), ct);
            await WaitUntilAsync(() => fakeDs is not null && fakeDs.PipesConnected, ct, "Fake DS connected");

            ulong seq = 1;
            while (!startTask.IsCompleted)
            {
                await fakeDs!.SendReportAsync(MakeFrame(pid, creation, seq++, 13, 4, updateCount: seq * 5, tickEntries: 0, scenario: targetLevel.Scenario), ct);
                await Task.Delay(25, ct);
            }

            _ = await startTask.WaitAsync(ct);

            // Real DTMS named-pipe 9.5 MiB (4 + 4 + 1.5 MiB) roundtrip over Pipe 3!
            var savePayload = new byte[(9 * 1024 * 1024) + (512 * 1024)];
            RandomNumberGenerator.Fill(savePayload);
            var expectedSha = Convert.ToHexString(SHA256.HashData(savePayload));
            var tmsPath = $"/h5localds/tms/users/xuid({LeaderXuid})/scids/{CoopTmsConstants.ServerScid}/data/Auto/Campaign.gs,binary";

            await using (var tmsPipe = new NamedPipeClientStream(".", CoopTmsConstants.PipeName(pid, creation), PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await tmsPipe.ConnectAsync(5000, ct);

                var (s1, f1, _, b1) = await SendDtmsAsync(tmsPipe, DtmsRequestHeader.OpPutChunk, 0, 0, tmsPath, "", "", savePayload[..(4 * 1024 * 1024)], LeaderXuid, ct);
                TestAssert.Equal((ushort)200, s1, "DTMS chunk 1 HTTP 200");
                TestAssert.True(!f1, "DTMS chunk 1 not finalized");
                using var tokDoc = JsonDocument.Parse(b1);
                var contToken = tokDoc.RootElement.GetProperty("continuationToken").GetString()!;
                TestAssert.True(!string.IsNullOrWhiteSpace(contToken), "DTMS chunk 1 returned continuationToken");

                var (s2, f2, _, _) = await SendDtmsAsync(tmsPipe, DtmsRequestHeader.OpPutChunk, 0, 4u * 1024u * 1024u, tmsPath, "", contToken, savePayload[(4 * 1024 * 1024)..(8 * 1024 * 1024)], LeaderXuid, ct);
                TestAssert.Equal((ushort)200, s2, "DTMS chunk 2 HTTP 200");
                TestAssert.True(!f2, "DTMS chunk 2 not finalized");

                var query = "finalBlock=true&displayName=" + Uri.EscapeDataString("""{"cl":1,"cm":1,"di":3,"is":"1","sv":19,"zi":""}""");
                var (s3, f3, rev3, _) = await SendDtmsAsync(tmsPipe, DtmsRequestHeader.OpPutChunk, 1, 8u * 1024u * 1024u, tmsPath, query, contToken, savePayload[(8 * 1024 * 1024)..], LeaderXuid, ct);
                TestAssert.Equal((ushort)200, s3, "DTMS chunk 3 HTTP 200");
                TestAssert.True(f3 && rev3 == 1ul, "DTMS chunk 3 finalized with SaveRevision=1");

                var committedMeta = await committedTcs.Task.WaitAsync(ct);
                TestAssert.Equal(expectedSha, committedMeta.Sha256Hex, "OnHostTmsCommitted received exact 9.5 MiB SHA-256");

                var (sg, fg, revg, bg) = await SendDtmsAsync(tmsPipe, DtmsRequestHeader.OpGetFile, 0, 0, tmsPath, "", "", [], LeaderXuid, ct);
                TestAssert.Equal((ushort)200, sg, "DTMS OpGetFile HTTP 200");
                TestAssert.True(fg && revg == 1ul && bg.AsSpan().SequenceEqual(savePayload), "DTMS OpGetFile returned exact 9.5 MiB bytes");
            }

            await runner.StopMatchAsync(1, ct);

            // PE header check & 0x6A84A20 native membership layout decode verification.
            var fakePe = new byte[4096];
            BinaryPrimitives.WriteUInt16LittleEndian(fakePe.AsSpan(0, 2), (ushort)0x5A4D);
            BinaryPrimitives.WriteInt32LittleEndian(fakePe.AsSpan(0x3C, 4), 0x80);
            BinaryPrimitives.WriteUInt32LittleEndian(fakePe.AsSpan(0x80, 4), 0x00004550u);
            BinaryPrimitives.WriteUInt16LittleEndian(fakePe.AsSpan(0x84, 2), (ushort)0x8664);
            BinaryPrimitives.WriteUInt32LittleEndian(fakePe.AsSpan(0x88, 4), DsProcessHost.ExpectedLocalDsTimeDateStamp);
            BinaryPrimitives.WriteUInt16LittleEndian(fakePe.AsSpan(0x80 + 24, 2), (ushort)0x020B);
            BinaryPrimitives.WriteUInt32LittleEndian(fakePe.AsSpan(0x80 + 24 + 56, 4), DsProcessHost.ExpectedLocalDsSizeOfImage);
            TestAssert.True(DsProcessHost.MatchesExpectedLocalDsPeHeader(fakePe), "Matches pinned halo5server.exe PE header");
            fakePe[0x88] ^= 0xFF;
            TestAssert.True(!DsProcessHost.MatchesExpectedLocalDsPeHeader(fakePe), "Rejects altered TimeDateStamp");

            var mem = new byte[DsProcessHost.NativeMembershipBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(8, 4), 4u);        // revision
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(68, 4), 0x1u);     // peerMask (peer 0)
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(80, 4), 3u);       // peer 0 state
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(7240, 4), 1u);     // playerCount
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(7244, 4), 0x1u);   // playerMask (player 0)
            const int p0 = 7248;
            BinaryPrimitives.WriteUInt64LittleEndian(mem.AsSpan(p0 + 4, 8), 0x1122334455667788ul);
            BinaryPrimitives.WriteInt32LittleEndian(mem.AsSpan(p0 + 12, 4), 0);    // peerIndex
            BinaryPrimitives.WriteInt32LittleEndian(mem.AsSpan(p0 + 16, 4), 0);    // inputIndex
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(p0 + 20, 4), 1u);  // sequence
            BinaryPrimitives.WriteUInt64LittleEndian(mem.AsSpan(p0 + 56, 8), LeaderXuid);
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(20304, 4), 2u);    // nextSequence

            var snap = DsProcessHost.DecodeNativeMembership(pid, creation, 0x7FF600000000ul, mem);
            TestAssert.Equal(4u, snap.Revision, "Decoded membership revision");
            TestAssert.Equal(1, snap.Players.Count, "Decoded 1 active player");
            TestAssert.Equal(LeaderXuid, snap.Players[0].Xuid, "Decoded exact player+56 XUID");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<(ushort Status, bool Finalized, ulong Rev, byte[] Body)> SendDtmsAsync(
        NamedPipeClientStream pipe, ushort op, uint flags, uint offset, string path, string query, string token, byte[] payload, ulong xuid, CancellationToken ct)
    {
        var pathBytes = Encoding.UTF8.GetBytes(path);
        var queryBytes = Encoding.UTF8.GetBytes(query);
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var hdr = new DtmsRequestHeader(op, flags, offset, (uint)pathBytes.Length, (uint)queryBytes.Length, (uint)tokenBytes.Length, (uint)payload.Length, xuid).Encode();
        await pipe.WriteAsync(hdr, ct);
        if (pathBytes.Length > 0) await pipe.WriteAsync(pathBytes, ct);
        if (queryBytes.Length > 0) await pipe.WriteAsync(queryBytes, ct);
        if (tokenBytes.Length > 0) await pipe.WriteAsync(tokenBytes, ct);
        if (payload.Length > 0) await pipe.WriteAsync(payload, ct);
        await pipe.FlushAsync(ct);

        var respHdrBuf = new byte[DtmsResponseHeader.Size];
        await pipe.ReadExactlyAsync(respHdrBuf, ct);
        var respHdr = DtmsResponseHeader.Decode(respHdrBuf);
        var body = respHdr.BodyBytes == 0 ? [] : new byte[respHdr.BodyBytes];
        if (body.Length > 0) await pipe.ReadExactlyAsync(body, ct);
        return (respHdr.HttpStatus, respHdr.Finalized != 0, respHdr.SaveRevision, body);
    }

    private static DsReportFrame MakeFrame(
        int pid, ulong creation, ulong seq, uint lifecycle, uint worldState, ulong updateCount, ulong tickEntries,
        string scenario, uint flags = 0x300u, ulong gsg = FixedGsg, string gameId16 = FixedGameId16) =>
        new()
        {
            Pid = (uint)pid,
            Flags = flags,
            Creation = creation,
            Sequence = seq,
            Qpc = seq * 100000ul,
            Frequency = 10_000_000ul,
            HostObject = gsg,
            UpdateCount = updateCount,
            TickEntries = tickEntries,
            WorldState = worldState,
            Lifecycle = lifecycle,
            HostState = 4,
            Processed = 1,
            Udp1343 = true,
            ValidMask = DsReportFrame.FullValidMask,
            GameId16 = gameId16,
            LoadedMap = scenario,
        };

    private static string CreateValidStandaloneFixture(string dir)
    {
        var runtimeDir = Path.Combine(dir, "runtime");
        Directory.CreateDirectory(runtimeDir);
        var dummyBytes = new byte[32];
        var dummySha = Convert.ToHexStringLower(SHA256.HashData(dummyBytes));
        File.WriteAllBytes(Path.Combine(runtimeDir, "halo5server.exe"), dummyBytes);

        var records = new List<DsManifestRecordDto> { new("halo5server.exe", dummySha, dummyBytes.Length, "base") };
        var scenes = new List<DsStandaloneSceneDto>();
        foreach (var level in CampaignCatalog.BuiltIn.PlayableLevels)
        {
            var modRel = $"deploy/any/levels/{level.SceneName}.module";
            var metaRel = $"campaign/metadata/{level.SceneName}.mapinfo";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, modRel))!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, metaRel))!);
            File.WriteAllBytes(Path.Combine(runtimeDir, modRel), dummyBytes);
            File.WriteAllBytes(Path.Combine(runtimeDir, metaRel), dummyBytes);
            records.Add(new(modRel, dummySha, dummyBytes.Length, "campaign"));
            records.Add(new(metaRel, dummySha, dummyBytes.Length, "campaign"));
            var variant = $"__cms__/rtx/variants/{level.SceneName}.mvar";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, variant))!);
            File.WriteAllBytes(Path.Combine(runtimeDir, variant), dummyBytes);
            records.Add(new(variant, dummySha, dummyBytes.Length, "campaign"));
            scenes.Add(new(level.SceneName, level.Scenario, level.MapId, "standard", [modRel], metaRel, variant, "ok", dummySha));
        }

        var manifest = new DsStandaloneManifestDto(
            DsStandaloneManifestDto.ExpectedSchema, DateTimeOffset.UtcNow, "97230-1", "standard", dummySha,
            "runtime", "receipts", records.ToArray(), scenes.ToArray(), []);
        var manifestPath = Path.Combine(dir, "runtime-manifest.json");
        File.WriteAllBytes(Path.Combine(dir, DsRuntimeReader.RuntimeLockFileName), []);
        File.WriteAllBytes(Path.Combine(dir, "ok"), dummyBytes);
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, DsWireJsonContext.Default.DsStandaloneManifestDto));
        return manifestPath;
    }

    [SupportedOSPlatform("windows")]
    private static async Task StopTimeoutRetainsLeaseBlocksSecondMatchPropagatesToRoomAndRecoversOnRetry()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        var root = CreateTempDirectory("mr-stop-timeout");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");
            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)targetLevel.Mission,
                GameVariantDefinition = ForgeCampaignCodec.DefaultVariantDefinition,
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(difficulty: 1, skullMask: 0),
                LevelOffset = (int)targetLevel.Sublevel,
                SaveGameVersion = 19,
            });

            FakeDsClient? activeFake = null;
            var launchCount = 0;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(120),
                StartupTimeout: TimeSpan.FromSeconds(10),
                GracefulStopTimeout: TimeSpan.FromMilliseconds(80),
                ForceKillTimeout: TimeSpan.FromMilliseconds(80),
                ProcessLauncherOverride: (_, req, runDir, onPipesBindReady, _) =>
                {
                    var n = Interlocked.Increment(ref launchCount);
                    var pid = 45000 + n;
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + (ulong)n;
                    onPipesBindReady(pid, cre, false);
                    var ds = new FakeDsClient(pid, cre, req.TargetLevel.Scenario, runDir)
                    {
                        RefuseStopUntilReleased = n == 1,
                    };
                    ds.StartPipes();
                    activeFake = ds;
                    return Task.FromResult<IDsProcessSession>(ds);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var roster = new LocalLobbyCampaignMember[] { new(LeaderXuid, 0, true) };
            MatchLaunchRequest MakeLaunchRequest(ulong matchGen) => new(
                RoomId: Guid.NewGuid(),
                RoomGeneration: 1,
                MatchGeneration: matchGen,
                SharedPartyGuid: Guid.NewGuid(),
                DsSelection: new DsServerSelection(manifestPath),
                TargetLevel: targetLevel,
                PreludeLevel: null,
                VariantDefinition: ForgeCampaignCodec.DefaultVariantDefinition,
                VariantOptions: new CampaignVariantOptions(1, 0, true),
                CampaignClientStateBytes: campaignBytes,
                StarterXuid: LeaderXuid,
                StartupRoster: roster,
                VerifiedResume: null);

            // 1) Launch Match 1 and reach Pregame ready.
            var start1 = runner.StartMatchAsync(MakeLaunchRequest(1), ct);
            await WaitUntilAsync(() => activeFake is { PipesConnected: true }, ct, "Match 1 fake DS connected");
            var ds1 = activeFake!;
            for (ulong i = 1; i <= 10 && !start1.IsCompleted; i++)
            {
                await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime, seq: i, lifecycle: 13, worldState: 4, updateCount: i * 10, tickEntries: 0, scenario: targetLevel.Scenario), ct);
                await Task.Delay(30, ct);
            }

            _ = await start1.WaitAsync(ct);
            TestAssert.True(IsWriteLockBlocked(lockPath), "Match 1 holds runtime.lock");

            // 2) First StopMatchAsync times out -> MUST throw DS_STOP_TIMEOUT, retain runtime.lock, not dispose process, and block Match 2!
            ForgeOperationException? stopErr = null;
            try
            {
                await runner.StopMatchAsync(1, ct);
            }
            catch (ForgeOperationException ex)
            {
                stopErr = ex;
            }

            TestAssert.True(stopErr is { Code: "DS_STOP_TIMEOUT" }, "StopMatchAsync propagated DS_STOP_TIMEOUT");
            TestAssert.True(IsWriteLockBlocked(lockPath), "runtime.lock remains held while unexited DS 1 is alive");
            TestAssert.Equal(0, ds1.DisposeCallCount, "Unexited DS 1 process handle was not disposed prematurely");
            TestAssert.True(ds1.ProtocolEnabled && ds1.DisconnectReceiptOrder == 0, "Unexited LocalDS retained its protocol ticket");
            await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime, seq: 11, lifecycle: 17, worldState: 1,
                updateCount: 110, tickEntries: 0, scenario: targetLevel.Scenario), ct);

            ForgeOperationException? blockedStart2 = null;
            try
            {
                _ = await runner.StartMatchAsync(MakeLaunchRequest(2), ct);
            }
            catch (ForgeOperationException ex)
            {
                blockedStart2 = ex;
            }

            TestAssert.True(blockedStart2 is { Code: "DS_MATCH_ALREADY_ACTIVE" }, "Second match launch blocked while DS 1 unconfirmed");

            // 3) DS 1 finally exits -> retry StopMatchAsync releases resources exactly once and unlocks Match 2!
            ds1.ReleaseExit();
            await runner.StopMatchAsync(1, ct);
            TestAssert.Equal(1, ds1.DisposeCallCount, "Confirmed exit disposed DS 1 exactly once");
            TestAssert.True(!IsWriteLockBlocked(lockPath), "runtime.lock released after confirmed DS 1 exit");

            // Match 2 can now start and stop cleanly!
            var start2 = runner.StartMatchAsync(MakeLaunchRequest(2), ct);
            await WaitUntilAsync(() => activeFake is { PipesConnected: true } f && !ReferenceEquals(f, ds1), ct, "Match 2 fake DS connected");
            var ds2 = activeFake!;
            for (ulong i = 1; i <= 10 && !start2.IsCompleted; i++)
            {
                await ds2.SendReportAsync(MakeFrame(ds2.Pid, ds2.CreationFileTime, seq: i, lifecycle: 13, worldState: 4, updateCount: i * 10, tickEntries: 0, scenario: targetLevel.Scenario), ct);
                await Task.Delay(30, ct);
            }

            _ = await start2.WaitAsync(ct);
            ds2.RefuseStopUntilReleased = true;
            await runner.DisposeAsync();
            TestAssert.True(IsWriteLockBlocked(lockPath) && ds2.DisposeCallCount == 0,
                "First disposal timeout retained the active process and runtime lease");
            ds2.ReleaseExit();
            await runner.DisposeAsync();
            TestAssert.True(!IsWriteLockBlocked(lockPath) && ds2.DisposeCallCount == 1,
                "Repeated disposal stopped the retained match and released its lease exactly once");

            // 4) Direct DsProcessHost shared stop attempt, caller CT isolation, retry after timeout, and non-hanging DisposeAsync:
            var procExited = false;
            var gracefulCalls = 0;
            var forceCalls = 0;
            var procHost = DsProcessHost.CreateForTest(
                pid: 49999,
                creationFileTime: 888777666ul,
                hasExited: () => Volatile.Read(ref procExited),
                onGracefulClose: () => Interlocked.Increment(ref gracefulCalls),
                onForceTerminate: () => Interlocked.Increment(ref forceCalls),
                getExitCode: () => Volatile.Read(ref procExited) ? 1 : null,
                out var signalProcExit);

            // Concurrent callers share one bounded stop attempt; cancelling caller A does not abort caller B's bounded attempt.
            using (var callerACts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)))
            {
                var stopA = procHost.StopAsync(TimeSpan.FromMilliseconds(70), TimeSpan.FromMilliseconds(70), callerACts.Token);
                var stopB = procHost.StopAsync(TimeSpan.FromMilliseconds(70), TimeSpan.FromMilliseconds(70), ct);

                var cancelledA = false;
                try { _ = await stopA; }
                catch (OperationCanceledException) { cancelledA = true; }
                TestAssert.True(cancelledA, "Cancelled caller A wait stopped early without cancelling underlying attempt");

                ForgeOperationException? timeoutB = null;
                try { _ = await stopB; }
                catch (ForgeOperationException ex) { timeoutB = ex; }
                TestAssert.True(timeoutB is { Code: "DS_STOP_TIMEOUT" }, "Shared stop attempt boundedly threw DS_STOP_TIMEOUT");
                TestAssert.Equal(1, gracefulCalls, "Shared attempt posted WM_CLOSE once");
                TestAssert.Equal(1, forceCalls, "Shared attempt invoked TerminateProcess once");
            }

            // Process exits -> retry StopAsync returns ForcedKill=true without re-posting close/terminate.
            Volatile.Write(ref procExited, true);
            signalProcExit();
            var confirmedStop = await procHost.StopAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), ct);
            TestAssert.True(confirmedStop.ForcedKill && confirmedStop.ExitCode == 1, "Retry after exit returned cached ForcedKill=true and ExitCode=1");
            TestAssert.Equal(1, gracefulCalls, "Retry after exit did not re-post WM_CLOSE");

            // Stubborn unexited DsProcessHost DisposeAsync MUST finish boundedly and NEVER hang on ExitTask!
            var neverExitsHost = DsProcessHost.CreateForTest(
                pid: 49998,
                creationFileTime: 888777667ul,
                hasExited: static () => false,
                onGracefulClose: static () => { },
                onForceTerminate: static () => { },
                getExitCode: static () => null,
                out _);
            try { _ = await neverExitsHost.StopAsync(TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30), ct); }
            catch (ForgeOperationException) { }
            await neverExitsHost.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8), ct);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ProvisionalActiveSessionBlocksConcurrentLaunchAndCleansUpOnStartupCancel()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = testCts.Token;
        var root = CreateTempDirectory("mr-provisional-slot");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");
            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)targetLevel.Mission,
                GameVariantDefinition = ForgeCampaignCodec.DefaultVariantDefinition,
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(difficulty: 1, skullMask: 0),
                LevelOffset = (int)targetLevel.Sublevel,
                SaveGameVersion = 19,
            });

            var enteredLauncher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLauncher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var launchCalls = 0;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(100),
                StartupTimeout: TimeSpan.FromSeconds(8),
                ProcessLauncherOverride: async (_, req, runDir, onPipesBindReady, cancelToken) =>
                {
                    var call = Interlocked.Increment(ref launchCalls);
                    if (call == 1)
                    {
                        enteredLauncher.TrySetResult();
                        await releaseLauncher.Task.WaitAsync(cancelToken);
                    }

                    var pid = 46000 + call;
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + (ulong)call;
                    onPipesBindReady(pid, cre, false);
                    var ds = new FakeDsClient(pid, cre, req.TargetLevel.Scenario, runDir);
                    ds.StartPipes();
                    return ds;
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var roster = new LocalLobbyCampaignMember[] { new(LeaderXuid, 0, true) };
            MatchLaunchRequest MakeReq(ulong gen) => new(
                Guid.NewGuid(), 1, gen, Guid.NewGuid(), new DsServerSelection(manifestPath), targetLevel, null,
                ForgeCampaignCodec.DefaultVariantDefinition, new CampaignVariantOptions(1, 0, true),
                campaignBytes, LeaderXuid, roster, null);

            using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var firstStart = runner.StartMatchAsync(MakeReq(1), firstCts.Token);
            await enteredLauncher.Task.WaitAsync(ct);

            TestAssert.True(IsWriteLockBlocked(lockPath), "runtime.lock must be held during in-flight launch.");

            ForgeOperationException? concurrentErr = null;
            try
            {
                _ = await runner.StartMatchAsync(MakeReq(2), ct);
            }
            catch (ForgeOperationException ex)
            {
                concurrentErr = ex;
            }
            TestAssert.True(concurrentErr is { Code: "DS_MATCH_ALREADY_ACTIVE" },
                "Concurrent StartMatchAsync must be blocked while first launch occupies provisional ActiveSession.");

            await firstCts.CancelAsync();
            var cancelled = false;
            try { _ = await firstStart.WaitAsync(ct); }
            catch (OperationCanceledException) { cancelled = true; }
            TestAssert.True(cancelled, "Cancelling in-flight StartMatchAsync must raise OperationCanceledException.");
            TestAssert.True(!IsWriteLockBlocked(lockPath), "Cancelling in-flight StartMatchAsync must release runtime.lock.");

            // Next launch starts cleanly using the freed ActiveSession slot.
            var nextStart = runner.StartMatchAsync(MakeReq(3), ct);
            await WaitUntilAsync(() => runner.ActivePid > 0, ct, "Second launch started on freed ActiveSession slot");
            await runner.StopMatchAsync(3, ct);
            try { _ = await nextStart; } catch (Exception ex) when (ex is OperationCanceledException or ForgeOperationException) { }
            TestAssert.True(!IsWriteLockBlocked(lockPath) && runner.ActivePid == 0, "Slot released cleanly after stop.");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task Win32ProbeEnvironmentPolicyAndSanitizedBlock()
    {
        var level = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");
        var runDir = Path.Combine(Path.GetTempPath(), "asarnexus-env-test");

        var soloEnv = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.CoopMatch, realRosterCount: 1);
        TestAssert.Equal("1", soloEnv["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"], "1P CoopMatch enables solo bypass.");

        var duoEnv = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.CoopMatch, realRosterCount: 2);
        TestAssert.Equal("0", duoEnv["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"], "2P CoopMatch preserves character-select gate.");

        ForgeOperationException? zeroErr = null;
        try { _ = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.CoopMatch, realRosterCount: 0); }
        catch (ForgeOperationException ex) { zeroErr = ex; }
        TestAssert.True(zeroErr is { Code: "DS_LAUNCH_ROSTER_INVALID" }, "CoopMatch must reject realRosterCount=0.");

        var bootEnv = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.HeadlessNativeBoot, realRosterCount: 0);
        TestAssert.Equal("1", bootEnv["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"], "HeadlessNativeBoot enables solo bypass without fake roster.");

        var cfg = DsProcessHost.BuildLaunchConfigText(null, null, Path.Combine(runDir, "mutable"), Path.Combine(runDir, "pkg"),
            Path.Combine(runDir, "dsprobe.log"), bootEnv);
        TestAssert.True(cfg.StartsWith("schema_version=2\n", StringComparison.Ordinal) &&
            cfg.Contains("env.ASARNEXUS_DS_REPORT=1\n", StringComparison.Ordinal),
            "BuildLaunchConfigText emits schema_version=2 and probe env entries.");

        var prevDs = Environment.GetEnvironmentVariable("ASARNEXUS_DS_CONTAMINATED_FLAG");
        var prevDsl = Environment.GetEnvironmentVariable("ASARNEXUS_DSL_CONTAMINATED");
        try
        {
            Environment.SetEnvironmentVariable("ASARNEXUS_DS_CONTAMINATED_FLAG", "should-be-stripped");
            Environment.SetEnvironmentVariable("ASARNEXUS_DSL_CONTAMINATED", "answer");
            var block = new string(DsProcessHost.BuildSanitizedUnicodeEnvironmentBlock(runDir));
            TestAssert.True(!block.Contains("ASARNEXUS_DS_CONTAMINATED_FLAG", StringComparison.OrdinalIgnoreCase) &&
                !block.Contains("ASARNEXUS_DSL_CONTAMINATED", StringComparison.OrdinalIgnoreCase),
                "Win32 child environment block strips all inherited ASARNEXUS_DS_* and ASARNEXUS_DSL_* variables.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASARNEXUS_DS_CONTAMINATED_FLAG", prevDs);
            Environment.SetEnvironmentVariable("ASARNEXUS_DSL_CONTAMINATED", prevDsl);
        }

        return Task.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    private static async Task BootAcceptance_RejectsWrongIdentityReplayTamperAndPreservesStopTimeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var root = CreateTempDirectory("mr-boot-accept");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var artifactRoot = Path.GetDirectoryName(manifestPath)!;
            var exePath = Path.Combine(artifactRoot, "runtime", "halo5server.exe");
            var exeBytes = File.ReadAllBytes(exePath);
            var exeSha = Convert.ToHexString(SHA256.HashData(exeBytes));
            var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w2_campsite");
            var selection = new DsServerSelection(manifestPath);

            var callIndex = 0;
            FakeDsClient? activeFake = null;

            var allFixtureEntries = Directory
                .EnumerateFiles(Path.Combine(artifactRoot, "runtime"), "*", new EnumerationOptions { RecurseSubdirectories = true })
                .Select(path =>
                {
                    var bytes = File.ReadAllBytes(path);
                    var rel = Path.GetRelativePath(Path.Combine(artifactRoot, "runtime"), path).Replace('\\', '/');
                    return new DsVerifiedFileEntry("Payload", rel, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, path);
                })
                .ToArray();

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs"),
                GracefulStopTimeout: TimeSpan.FromMilliseconds(50),
                ForceKillTimeout: TimeSpan.FromMilliseconds(50),
                ProcessImagePathQuerierOverride: (_, _) => exePath,
                BootLeaseAcquirerOverride: (_, level) => DsRuntimeLease.AcquireLockOnlyForTest(
                    manifestPath,
                    level,
                    DsRuntimeKind.Standalone,
                    allFixtureEntries),
                BootProcessLauncherOverride: async (_, level, runDir, onPipesReady, _) =>
                {
                    var call = Interlocked.Increment(ref callIndex);
                    var pid = 47100 + call;
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + (ulong)call;
                    onPipesReady(pid, cre, false);
                    var client = new FakeDsClient(pid, cre, level.Scenario, runDir);
                    if (call == 3)
                        client.RefuseStopUntilReleased = true;
                    activeFake = client;
                    client.StartPipes();
                    await WaitUntilAsync(() => client.PipesConnected, ct, "Fake DS pipes connected");
                    return client;
                }));

            // 1. Happy path + negative frame guards (wrong PID, wrong Creation, replayed sequence)
            var bootTask1 = runner.RunBootAcceptanceAsync(
                new DsBootAcceptanceRequest(selection, targetLevel.Scenario, StartupTimeoutSeconds: 15, HoldSeconds: 1, GracefulStopSeconds: 5),
                ct);
            await WaitUntilAsync(() => activeFake is not null && activeFake.PipesConnected, ct, "Run 1 fake connected");
            var ds1 = activeFake!;

            // Wrong PID & wrong Creation must be ignored completely
            await ds1.SendReportAsync(MakeFrame(ds1.Pid + 99, ds1.CreationFileTime, seq: 1, lifecycle: 13, worldState: 4, updateCount: 10, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime + 77, seq: 2, lifecycle: 13, worldState: 4, updateCount: 20, tickEntries: 0, scenario: targetLevel.Scenario), ct);

            // Real frame seq=5 starts steady window; replay seq=5 & lower seq=4 must NOT finish steady hold
            await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime, seq: 5, lifecycle: 13, worldState: 4, updateCount: 50, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            await Task.Delay(1100, ct);
            await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime, seq: 5, lifecycle: 13, worldState: 4, updateCount: 60, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime, seq: 4, lifecycle: 13, worldState: 4, updateCount: 70, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            TestAssert.True(!bootTask1.IsCompleted, "Replayed/stale sequences must NOT advance NativeBoot steady hold.");

            // Strictly advancing sequence after >=1s steady hold passes
            await ds1.SendReportAsync(MakeFrame(ds1.Pid, ds1.CreationFileTime, seq: 6, lifecycle: 13, worldState: 4, updateCount: 80, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            var res1 = await bootTask1.WaitAsync(ct);
            TestAssert.True(res1.Passed && res1.Immutability.Verified && !res1.ForcedKill,
                "Valid boot acceptance must pass cleanly with Verified=true and ForcedKill=false.");
            TestAssert.Equal(2, res1.DsrFrameCount, "Wrong PID/Creation/replayed frames must NOT be counted.");
            TestAssert.True(File.Exists(res1.AcceptanceReportPath) && File.Exists(res1.DsrLogPath),
                "Acceptance report and DSR1 log must be persisted on disk.");

            // 2. Post-run same-length tamper detection (same byte length, altered byte)
            var bootTask2 = runner.RunBootAcceptanceAsync(
                new DsBootAcceptanceRequest(selection, targetLevel.Scenario, StartupTimeoutSeconds: 15, HoldSeconds: 1, GracefulStopSeconds: 5),
                ct);
            await WaitUntilAsync(() => activeFake is not null && activeFake != ds1 && activeFake.PipesConnected, ct, "Run 2 fake connected");
            var ds2 = activeFake!;
            await ds2.SendReportAsync(MakeFrame(ds2.Pid, ds2.CreationFileTime, seq: 1, lifecycle: 13, worldState: 4, updateCount: 10, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            var tampered = (byte[])exeBytes.Clone();
            tampered[0] ^= 0xFF;
            File.WriteAllBytes(exePath, tampered);
            await Task.Delay(1100, ct);
            await ds2.SendReportAsync(MakeFrame(ds2.Pid, ds2.CreationFileTime, seq: 2, lifecycle: 13, worldState: 4, updateCount: 20, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            var res2 = await bootTask2.WaitAsync(ct);
            TestAssert.True(!res2.Passed && res2.ErrorCode == "DS_IMMUTABILITY_VIOLATED" && !res2.Immutability.Verified && res2.Immutability.ChangedEntries == 1,
                "Same-length file tamper must be detected as DS_IMMUTABILITY_VIOLATED.");
            File.WriteAllBytes(exePath, exeBytes);

            // 3. Stop timeout retains ActiveSession & blocks concurrent run until released + stopped
            var bootTask3 = runner.RunBootAcceptanceAsync(
                new DsBootAcceptanceRequest(selection, targetLevel.Scenario, StartupTimeoutSeconds: 15, HoldSeconds: 1, GracefulStopSeconds: 5),
                ct);
            await WaitUntilAsync(() => activeFake is not null && activeFake != ds2 && activeFake.PipesConnected, ct, "Run 3 fake connected");
            var ds3 = activeFake!;
            await ds3.SendReportAsync(MakeFrame(ds3.Pid, ds3.CreationFileTime, seq: 1, lifecycle: 13, worldState: 4, updateCount: 10, tickEntries: 0, scenario: targetLevel.Scenario), ct);
            await Task.Delay(1100, ct);
            await ds3.SendReportAsync(MakeFrame(ds3.Pid, ds3.CreationFileTime, seq: 2, lifecycle: 13, worldState: 4, updateCount: 20, tickEntries: 0, scenario: targetLevel.Scenario), ct);

            ForgeOperationException? stopTimeoutEx = null;
            try { _ = await bootTask3.WaitAsync(ct); }
            catch (ForgeOperationException ex) { stopTimeoutEx = ex; }
            TestAssert.True(stopTimeoutEx is { Code: "DS_STOP_TIMEOUT" }, "Unconfirmed stop must raise DS_STOP_TIMEOUT.");
            TestAssert.Equal(ds3.Pid, runner.ActivePid, "DS_STOP_TIMEOUT must retain ActiveSession occupancy.");

            ForgeOperationException? busyEx = null;
            try
            {
                _ = await runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, targetLevel.Scenario), ct);
            }
            catch (ForgeOperationException ex) { busyEx = ex; }
            TestAssert.True(busyEx is { Code: "DS_BOOT_ACCEPTANCE_BUSY" }, "Occupied slot must reject concurrent boot acceptance.");

            ds3.ReleaseExit();
            await runner.StopMatchAsync(0, ct);
            TestAssert.Equal(0, runner.ActivePid, "Retry StopMatchAsync(0) clears held boot acceptance session cleanly.");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static bool IsWriteLockBlocked(string lockPath)
    {
        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string desc)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {desc}");
            await Task.Delay(15, ct);
        }
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"asarnexus-v2-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private sealed record CapturedPlatformRequest(DsPlatformHeaderV4 Header, byte[] HeaderBytes, byte[] ExpectationBytes, byte[] HeartbeatBytes, byte[] MatchSettingsBytes);

    private sealed class FakeDsClient(int pid, ulong creation, string scenario, string runDir) : IDsProcessSession
    {
        private readonly CancellationTokenSource cts = new();
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim reportWriteGate = new(1, 1);
        private NamedPipeClientStream? reportPipe;
        private NamedPipeClientStream? platformPipe;
        private Task? connectAndLoopsTask;
        private volatile bool pipesConnected;
        private DsProtocolCommandV2? latestProtocol;

        private int disposeCalls;
        private int eventOrder;
        private int stopCallOrder;
        private int disconnectReceiptOrder;

        public int Pid { get; } = pid;
        public ulong CreationFileTime { get; } = creation;
        public bool UwpAcl => false;
        public string RunDirectory { get; } = runDir;
        public bool HasExited => exitTcs.Task.IsCompleted;
        public Task ExitTask => exitTcs.Task;
        public bool PipesConnected => pipesConnected;
        public bool RefuseStopUntilReleased { get; set; }
        public int DisposeCallCount => Volatile.Read(ref disposeCalls);
        public int StopCallOrder => Volatile.Read(ref stopCallOrder);
        public int DisconnectReceiptOrder => Volatile.Read(ref disconnectReceiptOrder);
        public bool ProtocolEnabled => Volatile.Read(ref latestProtocol)?.Enabled == true;
        public List<DsProtocolCommandV2> ReceivedProtocolCommands { get; } = [];
        public List<byte[]> ReceivedProtocolRaw { get; } = [];
        public CapturedPlatformRequest? LastPlatformRequest { get; private set; }

        public void ReleaseExit()
        {
            RefuseStopUntilReleased = false;
            exitTcs.TrySetResult();
        }

        public void StartPipes()
        {
            _ = scenario;
            var token = cts.Token;
            connectAndLoopsTask = Task.Run(async () =>
            {
                reportPipe = new NamedPipeClientStream(".", DsReportFrame.PipeName(Pid, CreationFileTime), PipeDirection.InOut, PipeOptions.Asynchronous);
                platformPipe = new NamedPipeClientStream(".", DsPlatformWire.PipeName(Pid, CreationFileTime), PipeDirection.InOut, PipeOptions.Asynchronous);
                await reportPipe.ConnectAsync(5000, token);
                await platformPipe.ConnectAsync(5000, token);
                pipesConnected = true;

                var protoReader = ReadProtocolLoopAsync(reportPipe, token);
                var platLoop = RunPlatformLoopAsync(platformPipe, token);
                await Task.WhenAll(protoReader, platLoop);
            });
        }

        public async Task SendReportAsync(DsReportFrame frame, CancellationToken ct)
        {
            var bytes = frame.Encode();
            await reportWriteGate.WaitAsync(ct);
            try
            {
                await reportPipe!.WriteAsync(bytes, ct);
                await reportPipe.FlushAsync(ct);
            }
            finally
            {
                reportWriteGate.Release();
            }
        }

        public Task<DsProcessStopResult> StopAsync(TimeSpan gracefulTimeout, TimeSpan forceKillTimeout, CancellationToken cancellationToken)
        {
            Interlocked.CompareExchange(ref stopCallOrder, Interlocked.Increment(ref eventOrder), 0);
            if (RefuseStopUntilReleased && !HasExited)
            {
                throw new ForgeOperationException("DS_STOP_TIMEOUT", $"Fake LocalDS PID {Pid} refused stop.");
            }

            exitTcs.TrySetResult();
            return Task.FromResult(new DsProcessStopResult(false, 0));
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCalls);
            exitTcs.TrySetResult();
            await cts.CancelAsync();
            if (reportPipe is not null) await reportPipe.DisposeAsync();
            if (platformPipe is not null) await platformPipe.DisposeAsync();
            if (connectAndLoopsTask is not null)
            {
                try { await connectAndLoopsTask; } catch { }
            }

            cts.Dispose();
            reportWriteGate.Dispose();
        }

        private async Task ReadProtocolLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
        {
            var buf = new byte[DsProtocolCommandV2.Size];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await pipe.ReadExactlyAsync(buf, ct);
                    var cmd = DsProtocolCommandV2.Decode(buf);
                    if (!cmd.Enabled)
                    {
                        Interlocked.CompareExchange(ref disconnectReceiptOrder, Interlocked.Increment(ref eventOrder), 0);
                    }
                    lock (ReceivedProtocolCommands)
                    {
                        ReceivedProtocolRaw.Add(buf.ToArray());
                        ReceivedProtocolCommands.Add(cmd);
                    }

                    Volatile.Write(ref latestProtocol, cmd);
                }
            }
            catch
            {
            }
        }

        private async Task RunPlatformLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
        {
            var hdrBuf = new byte[DsPlatformHeaderV4.Size];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await pipe.ReadExactlyAsync(hdrBuf, ct);
                    var hdr = DsPlatformHeaderV4.Decode(hdrBuf);
                    var expBuf = new byte[hdr.Base.ExpectationBytes];
                    var hbBuf = new byte[hdr.Base.HeartbeatBytes];
                    var stBuf = new byte[hdr.Base.SettingsBytes];
                    await pipe.ReadExactlyAsync(expBuf, ct);
                    await pipe.ReadExactlyAsync(hbBuf, ct);
                    await pipe.ReadExactlyAsync(stBuf, ct);
                    LastPlatformRequest = new CapturedPlatformRequest(hdr, hdrBuf.ToArray(), expBuf, hbBuf, stBuf);

                    var proto = Volatile.Read(ref latestProtocol);
                    var protoEnabled = proto?.Enabled ?? false;
                    var protoSeq = proto?.Sequence ?? 0ul;
                    var protoPeers = proto?.PeerIpv4s ?? Array.Empty<string>();
                    var matched = hdr.ExpectedProtocolEnabled
                        ? (protoEnabled && protoSeq >= hdr.ExpectedProtocolSequence && protoPeers.SequenceEqual(hdr.ExpectedPeerIpv4s))
                        : !protoEnabled;

                    var ack = new DsPlatformAckV4(
                        new DsPlatformAck(DsPlatformHeader.V4Version, DsPlatformAckV4.Size, (uint)Pid, Flags: 31u, Error: 0u,
                            CreationFileTime, hdr.Base.Gsg, hdr.Base.Revision, hdr.Base.GameId16),
                        ProtocolSequence: protoSeq,
                        ProtocolEnabled: protoEnabled,
                        ProtocolMatchedFlags: matched ? 1u : 0u,
                        ProtocolPeers: protoPeers);
                    await pipe.WriteAsync(ack.Encode(), ct);
                    await pipe.FlushAsync(ct);
                }
            }
            catch
            {
            }
        }
    }
}
