using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.V2.Tests.Coop;

public static class FourPlayerHardeningTests
{
    private const ulong LeaderXuid = 2535443667440001ul;
    private const ulong Guest1Xuid = 2535443667440002ul;
    private const ulong Guest2Xuid = 2535443667440003ul;
    private const ulong Guest3Xuid = 2535443667440004ul;
    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.FourPlayer", "SeatTmsSchedulerSerializesPerSeatAndBoundsCrossSeatConcurrency",
            SeatTmsSchedulerSerializesPerSeatAndBoundsCrossSeatConcurrency);
        registry.Add("Coop.FourPlayer", "InGameCheckpointTmsSyncDeferredCoalescedAndFlushedOnLobbyReturn",
            InGameCheckpointTmsSyncDeferredCoalescedAndFlushedOnLobbyReturn);
        registry.Add("Coop.FourPlayer", "DecoupledWaitingSeatAndAdmissionFreezeKeepNonParticipantsSafe",
            DecoupledWaitingSeatAndAdmissionFreezeKeepNonParticipantsSafe);
        registry.Add("Coop.FourPlayer", "PreparingMatchAndHandingOffDropOutsShrinkRosterAndPreventLeakedAcks",
            PreparingMatchAndHandingOffDropOutsShrinkRosterAndPreventLeakedAcks);
        registry.Add("Coop.FourPlayer", "LeaderRebindSeatInStagingTransfersBootstrapGrantForBindIdentity",
            LeaderRebindSeatInStagingTransfersBootstrapGrantForBindIdentity);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        registry.Add("Coop.FourPlayer", "CharSelectAllowSoloPolicyOnlyForSinglePlayer",
            CharSelectAllowSoloPolicyOnlyForSinglePlayer);
        registry.Add("Coop.FourPlayer", "MidMatchOriginalMemberReconnectReEmitsHandoffWhileLateJoinerRejected",
            MidMatchOriginalMemberReconnectReEmitsHandoffWhileLateJoinerRejected);
        registry.Add("Coop.FourPlayer", "GuestMenuPhaseBelowFourDefersPartySwitchAndCampaignSnapshot",
            GuestMenuPhaseBelowFourDefersPartySwitchAndCampaignSnapshot);
        registry.Add("Coop.FourPlayer", "UnconfirmedDsStopBlocksClearGameAndCloseRoomUntilConfirmedExit",
            UnconfirmedDsStopBlocksClearGameAndCloseRoomUntilConfirmedExit);
    }

    [SupportedOSPlatform("windows")]
    private static Task CharSelectAllowSoloPolicyOnlyForSinglePlayer()
    {
        var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
        const string runDir = @"C:\fixture\run-4p-charsel";

        // 1P solo-on-DS defaults to enabled ("1") and honors explicit "0" override.
        var env1Default = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.CoopMatch, realRosterCount: 1, allowSoloOverride: null);
        TestAssert.Equal("1", env1Default["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"], "1P defaults ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1");
        TestAssert.Equal("1", env1Default["ASARNEXUS_DS_PROTOCOL_ANY_UNICAST"], "1P keeps ANY_UNICAST=1");

        var env1ExplicitOff = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.CoopMatch, realRosterCount: 1, allowSoloOverride: "0");
        TestAssert.Equal("0", env1ExplicitOff["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"], "1P honors explicit override=0");

        // 2P-4P MUST NEVER enable solo hero bypass even when allowSoloOverride="1" is passed.
        foreach (var count in new[] { 2, 3, 4 })
        {
            var envMulti = DsProcessHost.BuildProbeEnvironment(level, runDir, DsMatchIntent.CoopMatch, realRosterCount: count, allowSoloOverride: "1");
            TestAssert.Equal("0", envMulti["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"],
                $"{count}P strictly forces ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=0 even with override=1");
            TestAssert.Equal("1", envMulti["ASARNEXUS_DS_PROTOCOL_ANY_UNICAST"],
                $"{count}P keeps ANY_UNICAST=1");
        }

        return Task.CompletedTask;
    }

    private static async Task LeaderRebindSeatInStagingTransfersBootstrapGrantForBindIdentity()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var clock = new TestClock();
        const int leaderPid = 9201;
        const long leaderCreation = 960001L;
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(leaderPid, leaderCreation, LeaderXuid));
        var backend = new FakeMatchBackend();
        await using var host = CreateHost(clock, backend, verifier);

        var start = await StartHostAsync(host, ct);
        TestAssert.True(start.Ok && start.Host?.ActiveInviteUri is not null && !string.IsNullOrEmpty(start.LocalBootstrapSecret),
            "Host started for staging leader rebind test.");
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        // 1) Leader redeems one-time local bootstrap on initial loopback connection C1, then drops in Staging.
        StageSeatResult initialSeat;
        await using (var leader1 = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct))
        {
            initialSeat = await leader1.RedeemLocalBootstrapAsync(
                invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
            TestAssert.Equal(0, initialSeat.Slot, "Leader claimed seat 0 on C1.");
        }

        await WaitUntilAsync(
            () => host.Snapshot.Host?.Room?.Seats.FirstOrDefault(static s => s.Slot == 0)?.Lifecycle == CoopSeatLifecycle.DisconnectedGrace,
            ct, "Leader seat 0 entered DisconnectedGrace after C1 dropped");

        // 2) Leader reconnects via RebindSeat on new loopback connection C2 -> LocalBootstrapGrant transfers to C2.
        await using var leader2 = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var reboundSeat = await leader2.RebindSeatAsync(
            invite.RoomId, invite.Generation, initialSeat.Slot, initialSeat.RebindSecret, null, ct);
        TestAssert.Equal(0, reboundSeat.Slot, "Leader rebound seat 0 on C2.");

        await ProbeUdpAsync(reboundSeat.UdpTicket, 0, ct);
        await leader2.ReportStageAsync(invite.Generation, true, 1, true, ct: ct);

        // 3) BindForgeIdentity over C2 MUST elevate to VerifiedLocalProcess instead of failing LOCAL_PROCESS_VERIFICATION_FAILED.
        var bound = await leader2.BindIdentityAsync(
            invite.Generation, leaderPid, leaderCreation, LeaderXuid.ToString(CultureInfo.InvariantCulture), 1, ct);
        TestAssert.True(bound.Slot == 0 && bound.IsLeader && bound.ClientActivationNonce > 0,
            "Leader BindForgeIdentity succeeded on rebound loopback connection C2.");
        TestAssert.Equal(PeerOriginKind.VerifiedLocalProcess,
            host.Snapshot.Host?.Room?.Seats.FirstOrDefault(static s => s.Slot == 0)?.Origin,
            "Rebound leader seat elevated to VerifiedLocalProcess.");
    }

    private static async Task SeatTmsSchedulerSerializesPerSeatAndBoundsCrossSeatConcurrency()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        var scheduler = new SeatTmsScheduler(maxConcurrentSeats: 2);
        var seatOrder = new List<string>[4];
        for (var i = 0; i < 4; i++) seatOrder[i] = [];

        var twoRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allDone = new CountdownEvent(8);
        var active = 0;

        for (var seat = 0; seat < 4; seat++)
        {
            var seatIndex = seat;
            var xuid = LeaderXuid + (ulong)seat;
            scheduler.Enqueue(xuid, async token =>
            {
                var nowActive = Interlocked.Increment(ref active);
                if (nowActive == 2) twoRunning.TrySetResult();
                try
                {
                    lock (seatOrder[seatIndex]) seatOrder[seatIndex].Add("first-start");
                    await releaseFirstWave.Task.WaitAsync(token).ConfigureAwait(false);
                    lock (seatOrder[seatIndex]) seatOrder[seatIndex].Add("first-end");
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                    allDone.Signal();
                }
            });

            scheduler.Enqueue(xuid, _ =>
            {
                lock (seatOrder[seatIndex]) seatOrder[seatIndex].Add("second");
                allDone.Signal();
                return Task.CompletedTask;
            });
        }

        await twoRunning.Task.WaitAsync(ct);
        TestAssert.Equal(2, scheduler.MaxObservedConcurrency, "Cross-seat concurrency reached bounded limit of 2");
        releaseFirstWave.TrySetResult();

        await WaitUntilAsync(() => allDone.CurrentCount == 0, ct, "All 8 per-seat TMS tasks completed");
        TestAssert.Equal(2, scheduler.MaxObservedConcurrency, "Cross-seat concurrency never exceeded bounded limit of 2");

        for (var seat = 0; seat < 4; seat++)
        {
            TestAssert.Equal(3, seatOrder[seat].Count, $"Seat {seat} ran all steps");
            TestAssert.Equal("first-start", seatOrder[seat][0], $"Seat {seat} step 0");
            TestAssert.Equal("first-end", seatOrder[seat][1], $"Seat {seat} step 1 finished before step 2");
            TestAssert.Equal("second", seatOrder[seat][2], $"Seat {seat} step 2 strictly serialized after step 1");
        }

        await scheduler.BeginTeardown().WaitAsync(ct);
        allDone.Dispose();
    }

    private static async Task InGameCheckpointTmsSyncDeferredCoalescedAndFlushedOnLobbyReturn()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var tmsDir = CreateTempDir("4p-defer-tms");
        try
        {
            var clock = new TestClock();
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(9101, 950001L, LeaderXuid));
            var backend = new FakeMatchBackend();
            await using var host = CreateHost(clock, backend, verifier, tmsRootDirectory: tmsDir);

            var (invite, leader, s0) = await SetupLeaderInLobbyAsync(host, clock, LeaderXuid, 9101, 950001L, ct);
            await using var _leader = leader;
            var (guest, s1, _) = await JoinGuestInLobbyAsync(host, invite, "Guest1", Guest1Xuid, ct);
            await using var _guest = guest;

            // Start match and advance to InGame.
            var launch = await StartMatchToInGameAsync(host, backend, invite.Generation, leader, s0, [(guest, s1)], ct);

            // Commit two InGame checkpoints for Guest1 (rev 1 then rev 2) and one for Leader (rev 1).
            var fields = new CoopTmsSaveFields(1, 1, 2, 0, 19, string.Empty, """{"cl":1,"cm":1,"di":2,"is":"0","sv":19,"zi":""}""");
            var guestRev1 = new CoopTmsBlobMetadata(Guest1Xuid.ToString(CultureInfo.InvariantCulture), CoopTmsConstants.ClientScid,
                5, "Auto/Campaign.gs", SaveRevision: 1, TotalBytes: 4096, Sha256Hex: new string('1', 64), clock.GetUtcNow(), fields);
            var guestRev2 = guestRev1 with { SaveRevision = 2, Sha256Hex = new string('2', 64) };
            var leaderRev1 = new CoopTmsBlobMetadata(LeaderXuid.ToString(CultureInfo.InvariantCulture), CoopTmsConstants.ClientScid,
                5, "Auto/Campaign.gs", SaveRevision: 1, TotalBytes: 4096, Sha256Hex: new string('3', 64), clock.GetUtcNow(), fields);

            await host.NotifyHostTmsCommittedAsync(launch.RoomGeneration, launch.MatchGeneration, guestRev1, ct);
            await host.NotifyHostTmsCommittedAsync(launch.RoomGeneration, launch.MatchGeneration, guestRev2, ct);
            await host.NotifyHostTmsCommittedAsync(launch.RoomGeneration, launch.MatchGeneration, leaderRev1, ct);

            // Control RPC barrier guarantees actor processed all three HostTmsCommitted events.
            var inGamePush = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
            TestAssert.Equal(CoopRoomPhase.InGame, inGamePush.RoomPhase, "Room still InGame");
            TestAssert.Equal(2, host.ActiveDeferredTmsSyncCount, "Deferred map coalesced Guest1 rev1->rev2 + Leader rev1 to 2 entries");
            TestAssert.True(!guest.HasBufferedMessageType(CoopPeerMessageTypes.TmsManifestSync),
                "Zero TmsManifestSync pushed to Guest during live InGame UDP traffic");

            // End match -> return to OpenLobby -> Host flushes ONLY latest coalesced rev 2 to Guest1!
            await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration, completed: false, reason: "ENDED", ct: ct);
            _ = await guest.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);

            var flushedGuest = await guest.WaitForMessageAsync(CoopPeerMessageTypes.TmsManifestSync, PeerJson.CoopTmsPeerManifest, ct);
            TestAssert.Equal(2L, flushedGuest.SaveRevision, "Flushed only coalesced latest SaveRevision=2 on return to lobby");
            TestAssert.Equal(new string('2', 64), flushedGuest.Sha256Hex, "Flushed latest checkpoint SHA-256");

            var flushedLeader = await leader.WaitForMessageAsync(CoopPeerMessageTypes.TmsManifestSync, PeerJson.CoopTmsPeerManifest, ct);
            TestAssert.Equal(1L, flushedLeader.SaveRevision, "Flushed leader deferred checkpoint on return to lobby");
            TestAssert.Equal(0, host.ActiveDeferredTmsSyncCount, "Deferred TMS map drained cleanly after lobby flush");
        }
        finally
        {
            CleanupTempDir(tmsDir);
        }
    }

    private static async Task DecoupledWaitingSeatAndAdmissionFreezeKeepNonParticipantsSafe()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(9201, 950101L, LeaderXuid));
        var backend = new FakeMatchBackend();
        await using var host = CreateHost(clock, backend, verifier);
        var (invite, leader, s0) = await SetupLeaderInLobbyAsync(host, clock, LeaderXuid, 9201, 950101L, ct);
        await using var _leader = leader;

        // Guest1 joins native lobby, Guest2 remains waiting (Staged, no Forge launched yet).
        var (guest1, s1, _) = await JoinGuestInLobbyAsync(host, invite, "G1", Guest1Xuid, ct);
        await using var _guest1 = guest1;

        await using var waitingGuest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s2 = await waitingGuest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "WaitingG2", true, ct);
        await ProbeUdpAsync(s2.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s2.Slot, ct);
        await waitingGuest.ReportStageAsync(invite.Generation, true, 3, true, ct: ct);

        // Guest3 binds identity BEFORE StartCampaign (IdentityBound, not yet InCoreLobby) so it races the admission freeze!
        await using var racingGuest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s3 = await racingGuest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "RacingG3", true, ct);
        await ProbeUdpAsync(s3.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s3.Slot, ct);
        await racingGuest.ReportStageAsync(invite.Generation, true, 3, true, ct: ct);
        var racingBind = await racingGuest.BindIdentityAsync(invite.Generation, 9399, 959999L, Guest3Xuid.ToString(CultureInfo.InvariantCulture), 1, ct);

        var joining = await racingGuest.SubmitMailboxAsync(invite.Generation, s3.ConnectionInstanceId,
            [new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join",
                "JoinLobbyRequest", ForgeJoinCodec.EncodeJoinRequest(new JoinRequest()))], ct);
        TestAssert.True(joining.Receipts.Single().Applied, "Protocol join arrived before native completion");

        // Waiting seats (Staged or IdentityBound) MUST NOT block StartCampaign and MUST NOT be kicked!
        await SubmitStartCampaignAsync(host, leader, invite.Generation, s0.ConnectionInstanceId, ct);
        var launch = await backend.WaitLaunchAsync(ct);
        TestAssert.Equal(2, launch.StartupRoster.Count, "StartupRoster includes only Leader + Guest1, NOT waiting/racing guests");
        TestAssert.True(host.Snapshot.Host!.Room!.Seats.Any(s => s.Slot == s2.Slot && s.Lifecycle == CoopSeatLifecycle.Staged),
            "Waiting Guest2 seat remains intact as Staged (not kicked)");

        // Unbound waiting seat attempting BindForgeIdentity during PreparingMatch is rejected with MATCH_IN_PROGRESS_NO_DROP_IN.
        var lateBindErr = await waitingGuest.ExpectErrorAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(9299, 959999L, Guest2Xuid.ToString(CultureInfo.InvariantCulture), 1UL, 1UL),
            PeerJson.BindForgeIdentityRequest,
            invite.Generation, ct);
        TestAssert.Equal("MATCH_IN_PROGRESS_NO_DROP_IN", lateBindErr.Code, "Late BindForgeIdentity during PreparingMatch rejected with MATCH_IN_PROGRESS_NO_DROP_IN");

        await racingGuest.ReportNativeLobbyStateAsync(invite.Generation, s3.ConnectionInstanceId, racingBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 9399, 959999L, 1, 1, true, 0, ct: ct);
        var racingState = await racingGuest.RequestRoomStateAsync(invite.Generation, s3.ConnectionInstanceId, ct);
        TestAssert.True(!racingState.ParticipantInCurrentMatch &&
            racingState.Seats.Single(s => s.Slot == s3.Slot).Lifecycle == CoopSeatLifecycle.IdentityBound &&
            ForgeLobbyCodec.DecodeLobbySessionParameters(racingState.NativeLobbySnapshotBody!).GameSessionGrainId is null,
            "Acknowledging late evidence preserves the frozen roster and waiting seat projection");

        _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        _ = await guest1.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s0.ConnectionInstanceId, ct);
        await guest1.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s1.ConnectionInstanceId, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);

        var waitingState = await waitingGuest.RequestRoomStateAsync(invite.Generation, s2.ConnectionInstanceId, ct);
        TestAssert.True(!waitingState.ParticipantInCurrentMatch, "Waiting Guest2 marked ParticipantInCurrentMatch=false");
        TestAssert.True(!waitingGuest.HasBufferedMessageType(CoopPeerMessageTypes.PrepareHandoff), "Waiting Guest2 received ZERO PrepareHandoff");
        if (waitingState.NativeLobbySnapshotBody is { Length: > 0 })
        {
            var decoded = ForgeLobbyCodec.DecodeLobbySessionParameters(waitingState.NativeLobbySnapshotBody);
            TestAssert.True(decoded.GameSessionGrainId is null, "Waiting Guest2 receives null GameSessionGrainId during HandingOff");
        }
    }

    private static async Task PreparingMatchAndHandingOffDropOutsShrinkRosterAndPreventLeakedAcks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        // Subtest A: PreparingMatch disconnect clears pending ack -> remaining online acks immediately enter HandingOff;
        // then HandingOff member leave shrinks DS active roster cleanly; starter departure stops DS cleanly.
        {
            var clock = new TestClock();
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(9301, 950201L, LeaderXuid));
            var finishRosterUpdates = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new FakeMatchBackend { RosterUpdateCompletion = finishRosterUpdates.Task };
            await using var host = CreateHost(clock, backend, verifier);

            var (invite, leader, s0) = await SetupLeaderInLobbyAsync(host, clock, LeaderXuid, 9301, 950201L, ct);
            await using var _leader = leader;
            var (guest1, s1, _) = await JoinGuestInLobbyAsync(host, invite, "G1", Guest1Xuid, ct);
            await using var _g1 = guest1;
            var (guest2, s2, _) = await JoinGuestInLobbyAsync(host, invite, "G2", Guest2Xuid, ct);
            var (guest3, s3, _) = await JoinGuestInLobbyAsync(host, invite, "G3", Guest3Xuid, ct);
            await using var _g3 = guest3;

            await SubmitStartCampaignAsync(host, leader, invite.Generation, s0.ConnectionInstanceId, ct);
            var launch = await backend.WaitLaunchAsync(ct);
            TestAssert.Equal(4, launch.StartupRoster.Count, "4P StartupRoster frozen");

            _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            _ = await guest1.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            _ = await guest2.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            _ = await guest3.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);

            await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s0.ConnectionInstanceId, ct);
            await guest1.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s1.ConnectionInstanceId, ct);
            await guest3.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s3.ConnectionInstanceId, ct);
            TestAssert.Equal(CoopRoomPhase.PreparingMatch, host.CurrentRoomPhase, "Waiting on Guest2 ack");

            // Guest2 disconnects during PreparingMatch -> immediately completes HandingOff with zero leaked pending ack!
            await guest2.DisposeAsync();
            var handingOff = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
            TestAssert.Equal(CoopRoomPhase.HandingOff, handingOff.RoomPhase, "PreparingMatch drop-out completed HandingOff immediately");

            try
            {
                await guest1.LeaveSessionAsync(invite.Generation, s1.ConnectionInstanceId, ct);
                var kick = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("kick-handoff", ControlCommands.KickMember, TargetSlot: s3.Slot));
                TestAssert.True(kick.Ok, "Second removal accepted with the first DS update pending");
                var first = await backend.WaitRosterUpdateAsync(ct);
                var second = await backend.WaitRosterUpdateAsync(ct);
                TestAssert.True(first.Select(static m => m.Xuid).SequenceEqual([LeaderXuid, Guest2Xuid, Guest3Xuid]),
                    "First update keeps the grace seat and removes Guest1");
                TestAssert.True(second.Select(static m => m.Xuid).SequenceEqual([LeaderXuid, Guest2Xuid]),
                    "Second update removes Guest3 without resurrecting Guest1");
            }
            finally
            {
                finishRosterUpdates.TrySetResult();
            }

            // Leader (StarterXuid) leaves during HandingOff -> must stop DS and reopen UDP probe cleanly!
            await leader.LeaveSessionAsync(invite.Generation, s0.ConnectionInstanceId, ct);
            await WaitUntilAsync(() => backend.StoppedGenerations.Contains(launch.MatchGeneration) && host.IsUdpProbeRunning,
                ct, "Starter departure during HandingOff stopped DS and reopened UDP probe");
        }

        // Subtest B: PreparingMatch rebind after DS ready MUST re-emit PrepareHandoff so reconnecting seat can ack without timeout!
        {
            var clock = new TestClock();
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(9311, 950211L, LeaderXuid));
            var gateDsReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new FakeMatchBackend(onStartAsync: (_, token) => gateDsReady.Task.WaitAsync(token));
            await using var host = CreateHost(clock, backend, verifier);

            var (invite, leader, s0) = await SetupLeaderInLobbyAsync(host, clock, LeaderXuid, 9311, 950211L, ct);
            await using var _leader = leader;
            var (guest1, s1, _) = await JoinGuestInLobbyAsync(host, invite, "G1", Guest1Xuid, ct);

            await SubmitStartCampaignAsync(host, leader, invite.Generation, s0.ConnectionInstanceId, ct);
            TestAssert.Equal(CoopRoomPhase.PreparingMatch, host.CurrentRoomPhase, "Entered PreparingMatch");

            // Guest1 disconnects BEFORE DS finishes booting.
            await guest1.DisposeAsync();
            _ = await leader.WaitForRoomStateAsync(p => p.Seats.Any(s => s.Slot == 1 && s.Lifecycle == CoopSeatLifecycle.DisconnectedGrace), ct);

            // DS finishes booting -> Leader receives PrepareHandoff (does not ack yet).
            gateDsReady.TrySetResult();
            var launch = await backend.WaitLaunchAsync(ct);
            _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);

            // Guest1 rebinds during PreparingMatch -> Host MUST re-emit PrepareHandoff to Guest1!
            await using var rebound = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
            var reboundStage = await rebound.RebindSeatAsync(invite.RoomId, invite.Generation, s1.Slot, s1.RebindSecret,
                Guest1Xuid.ToString(CultureInfo.InvariantCulture), ct);
            var reEmitted = await rebound.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            TestAssert.Equal(launch.MatchGeneration, reEmitted.MatchGeneration, "RebindSeat during PreparingMatch re-emitted PrepareHandoff");
            TestAssert.Equal(reboundStage.ConnectionInstanceId, reEmitted.ConnectionInstanceId, "Re-emitted PrepareHandoff carries fresh ConnectionInstanceId");

            await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s0.ConnectionInstanceId, ct);
            await rebound.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, reboundStage.ConnectionInstanceId, ct);
            var handed = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
            TestAssert.Equal(CoopRoomPhase.HandingOff, handed.RoomPhase, "Both peers acked after PreparingMatch rebind -> HandingOff");
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task MidMatchOriginalMemberReconnectReEmitsHandoffWhileLateJoinerRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("4p-midmatch-rebind");
        try
        {
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(Guest1Xuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new FakeMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(clock: null, backend, verifier,
                tmsRootDirectory: Path.Combine(tempDir, "host-tms"),
                overrideTcpPort: tcpPort,
                overrideUdpPort: udpPort);

            var start = await StartHostWithFixedPortsAsync(host, tcpPort, udpPort, ct);
            var inviteUri = start.Host!.ActiveInviteUri!;
            var parsedInvite = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            var roomId = start.Host.Room!.RoomId;
            var roomGen = start.Host.RoomGeneration;
            var hostTcp = start.Host.Room.AdvertisedTcpEndpoint;

            await using var leaderAgent = CreateTestAgent(tempDir, "leader", leaderPipe);
            await using var guestAgent = CreateTestAgent(tempDir, "guest", guestPipe,
                reconnectGraceWindow: TimeSpan.FromSeconds(10),
                reconnectRetryInterval: TimeSpan.FromMilliseconds(40));

            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "j0", ControlCommands.JoinCoopRoom, LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: parsedInvite.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)))).Ok,
                "Leader staged");
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "j1", ControlCommands.JoinCoopRoom, InviteUri: inviteUri,
                CoopJoin: new CoopJoinRequest("Guest1")))).Ok, "Guest1 staged");
            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls0", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
            await WaitUntilAsync(() =>
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true &&
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "Leader lobby ready");
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1", ControlCommands.JoinLeaderSquad))).Ok, "Guest1 join squad");

            await WaitUntilAsync(() =>
                host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "2P reached OpenLobby InRoomLobby");

            // Start campaign -> reach InDedicatedMatch / InGame.
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var stateBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)level.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)level.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });
            leaderPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(stateBytes));
            var launch = await backend.WaitLaunchAsync(ct);

            await WaitUntilAsync(() =>
                host.CurrentRoomPhase == CoopRoomPhase.HandingOff &&
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch, ct, "2P handed off");
            await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
            await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "Host entered InGame");

            // FT-DS-05: Brand new 3rd late-joiner MUST be rejected during InGame.
            await using var lateJoiner = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, parsedInvite.Fingerprint, ct);
            var lateErr = await lateJoiner.ExpectErrorAsync(
                CoopPeerMessageTypes.RedeemInvite,
                new RedeemInviteRequest(roomId.ToString("D"), roomGen, parsedInvite.InviteToken, "LateIntruder", true),
                PeerJson.RedeemInviteRequest,
                roomGen, ct);
            TestAssert.Equal("MATCH_IN_PROGRESS_NO_DROP_IN", lateErr.Code, "FT-DS-05 strictly rejected late-joiner during InGame");

            // 4P-P0-2: Simulate unexpected TLS drop on Guest1 during InGame (no Kicked frame!).
            var priorLease = guestPipe.ActiveGameGrantLeaseId;
            TestAssert.True(priorLease != 0 && guestPipe.BridgeEnabled, "Guest1 armed Action 34 + Action 2 before blip");
            var aborted = await host.AbortSeatConnectionAsync(slot: 1, ct);
            TestAssert.True(aborted, "Simulated TLS drop on Guest1 seat 1");

            // Guest1's CoopClientCoordinator automatically reconnects via RebindSeat, receives re-emitted PrepareHandoff,
            // re-acks, and stays seamlessly InDedicatedMatch with live Action 34 + Action 2 preserved!
            await WaitUntilAsync(() =>
                host.Snapshot.Host?.Room?.Seats.FirstOrDefault(s => s.Slot == 1) is
                {
                    Lifecycle: CoopSeatLifecycle.InMatch,
                    TcpConnected: true,
                } &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch,
                ct, "Guest1 automatically rebound mid-match and returned to InMatch");

            TestAssert.True(guestPipe.BridgeEnabled, "Mid-match TLS blip + rebind preserved armed Action 2 bridge");
            TestAssert.Equal(priorLease, guestPipe.ActiveGameGrantLeaseId, "Mid-match TLS blip + rebind preserved Action 34 grant");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task GuestMenuPhaseBelowFourDefersPartySwitchAndCampaignSnapshot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("4p-menuphase-gate");
        try
        {
            var guestInitialParty = Guid.NewGuid();
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(Guest1Xuid, 1, guestInitialParty, isLeader: false, ct: ct);
            guestPipe.Op12MenuPhase = 2; // Simulate guest Forge not yet at menuPhase == 4!

            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var backend = new FakeMatchBackend();
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(clock: null, backend, verifier,
                tmsRootDirectory: Path.Combine(tempDir, "host-tms"),
                overrideTcpPort: tcpPort,
                overrideUdpPort: udpPort);

            var start = await StartHostWithFixedPortsAsync(host, tcpPort, udpPort, ct);
            var inviteUri = start.Host!.ActiveInviteUri!;
            var parsedInvite = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            var roomId = start.Host.Room!.RoomId;
            var roomGen = start.Host.RoomGeneration;
            var hostTcp = start.Host.Room.AdvertisedTcpEndpoint;

            await using var leaderAgent = CreateTestAgent(tempDir, "leader", leaderPipe);
            await using var guestAgent = CreateTestAgent(tempDir, "guest", guestPipe);

            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "j0", ControlCommands.JoinCoopRoom, LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: parsedInvite.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)))).Ok,
                "Leader staged");
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "j1", ControlCommands.JoinCoopRoom, InviteUri: inviteUri,
                CoopJoin: new CoopJoinRequest("Guest1")))).Ok, "Guest1 staged");
            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls0", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Leader InRoomLobby and LeaderLobbyReady");

            // Guest tries JoinLeaderSquad while menuPhase == 2 (< 4) -> MUST fail closed with FRONTEND_NOT_READY_FOR_COOP and ZERO party switch!
            _ = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1-early", ControlCommands.JoinLeaderSquad));
            await WaitUntilAsync(() => guestAgent.Snapshot.Agent?.LastError?.Code == "FRONTEND_NOT_READY_FOR_COOP",
                ct, "Guest failed closed with FRONTEND_NOT_READY_FOR_COOP while menuPhase < 4");
            TestAssert.Equal(guestInitialParty, guestPipe.CurrentPartyGuid,
                "4P-P1-2: Guest refused SwitchNativePartyAsync while menuPhase < 4");
            TestAssert.Equal(CoopClientPhase.StagedWaiting, guestAgent.CurrentCoopPhase,
                "Guest stayed in StagedWaiting after frontend-not-ready rejection");

            // Advance guest menuPhase -> 4 -> retrying JoinLeaderSquad immediately switches into SharedPartyGuid!
            guestPipe.Op12MenuPhase = 4;
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1-ok", ControlCommands.JoinLeaderSquad))).Ok, "Guest join squad after menuPhase=4");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guestPipe.CurrentPartyGuid == host.ActiveSharedPartyGuid,
                ct, "Guest switched to SharedPartyGuid once menuPhase reached 4");

            // Part 2: Drop guest menuPhase to 3 while in SharedPartyGuid, then Leader publishes CurrentActivity=Campaign (3).
            guestPipe.Op12MenuPhase = 3;
            var grantsBefore = guestPipe.SnapshotLobbyGrants().Count;
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var uiBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)level.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)level.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });
            leaderPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "UpdateCampaignUi",
                ForgeGameSessionCodec.EncodeUpdateCampaignUi(uiBytes));

            await WaitUntilAsync(() => host.ActiveCurrentActivity == LobbyMenuActivity.Campaign, ct, "Host applied Campaign activity");
            await Task.Delay(180, ct);
            var campaignGrantsWhileMenuPhase3 = guestPipe.SnapshotLobbyGrants()
                .Skip(grantsBefore)
                .Count(static g => ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot).CurrentActivity == LobbyMenuActivity.Campaign);
            TestAssert.Equal(0, campaignGrantsWhileMenuPhase3,
                "4P-P1-2: Guest deferred uploading CurrentActivity=Campaign Action 27 snapshot while menuPhase == 3");

            // Flip menuPhase back to 4 -> Guest immediately uploads Action 27 with CurrentActivity=Campaign!
            guestPipe.Op12MenuPhase = 4;
            await WaitUntilAsync(() =>
                guestPipe.SnapshotLobbyGrants()
                    .Skip(grantsBefore)
                    .Any(static g => ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot).CurrentActivity == LobbyMenuActivity.Campaign),
                ct, "Guest uploaded CurrentActivity=Campaign snapshot once menuPhase reached 4");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    // ---------- Helpers ----------

    [SupportedOSPlatform("windows")]
    private static ForgeAgentActor CreateTestAgent(
        string tempDir,
        string tag,
        FakeForgeProbePipe pipe,
        TimeSpan? reconnectGraceWindow = null,
        TimeSpan? reconnectRetryInterval = null) =>
        new(new ForgeAgentOptions(
            TmsLocalRoot: Path.Combine(tempDir, $"{tag}-tms"),
            ApplyTmsForgeAcl: false,
            RelayLocalPort: 0,
            LocalBundleReadyOverride: true,
            UdpBurstInterval: TimeSpan.FromMilliseconds(30),
            UdpBurstWindow: TimeSpan.FromMilliseconds(250),
            UdpKeepaliveInterval: TimeSpan.FromMilliseconds(80),
            UdpMaxConsecutiveFailures: 3,
            NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
            NativeLoopMatchInterval: TimeSpan.FromMilliseconds(50),
            ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult()),
            ReconnectGraceWindow: reconnectGraceWindow,
            ReconnectRetryInterval: reconnectRetryInterval));

    private static RoomAuthorityActor CreateHost(
        TimeProvider? clock,
        IMatchBackend backend,
        ILocalForgeIdentityVerifier verifier,
        string? tmsRootDirectory = null,
        int overrideTcpPort = 0,
        int overrideUdpPort = 0) =>
        new(new RoomAuthorityOptions(
            OverrideTcpListenPort: overrideTcpPort,
            OverrideUdpProbePort: overrideUdpPort,
            TimeProvider: clock,
            MatchBackend: backend,
            TmsRootDirectory: tmsRootDirectory,
            LocalIdentityVerifier: verifier,
            DsManifestValidator: static _ => new DsRuntimeInspection(
                true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0"),
            HandoffAckTimeout: TimeSpan.FromSeconds(5),
            PeerInactivityTimeout: TimeSpan.FromSeconds(15),
            PeerWriteTimeout: TimeSpan.FromSeconds(5),
            PeerPingInterval: Timeout.InfiniteTimeSpan,
            SeatGraceTimeout: TimeSpan.FromSeconds(60),
            UdpReceiptMaxAge: TimeSpan.FromSeconds(25),
            WatchdogInterval: TimeSpan.FromMilliseconds(50)));

    private static Task<ControlReply> StartHostAsync(RoomAuthorityActor host, CancellationToken ct)
    {
        var network = new CoopNetworkOptions("127.0.0.1", 1343, "frp.example.com:13431", "frp.example.com:13432");
        var options = new CoopRoomOptions(network, @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: true, ReusableInvite: true);
        return host.RequestAsync(Guid.NewGuid(), new("start-" + Guid.NewGuid().ToString("N"), ControlCommands.StartHost, RoomOptions: options)).WaitAsync(ct);
    }

    private static async Task<ControlReply> StartHostWithFixedPortsAsync(RoomAuthorityActor host, int tcpPort, int udpPort, CancellationToken ct)
    {
        var net = new CoopNetworkOptions("127.0.0.1", tcpPort, $"127.0.0.1:{tcpPort}", $"127.0.0.1:{udpPort}");
        var opts = new CoopRoomOptions(net, @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: true, ReusableInvite: true);
        var reply = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("start-host", ControlCommands.StartHost, RoomOptions: opts)).WaitAsync(ct);
        TestAssert.True(reply.Ok && reply.Host?.ActiveInviteUri is not null, $"Host started: {reply.Error?.Code}");
        return reply;
    }

    private static async Task<(CoopInvite Invite, TestPeerClient Leader, StageSeatResult Seat)> SetupLeaderInLobbyAsync(
        RoomAuthorityActor host, TestClock clock, ulong xuid, int pid, long creation, CancellationToken ct)
    {
        var start = await StartHostAsync(host, ct);
        TestAssert.True(start.Ok, "start-host ok");
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());
        var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
        await ProbeUdpAsync(s0.UdpTicket, 0, ct);
        await leader.ReportStageAsync(invite.Generation, true, 1, true, ct: ct);
        var bind = await leader.BindIdentityAsync(invite.Generation, pid, creation, xuid.ToString(CultureInfo.InvariantCulture), 1, ct);
        await SubmitLeaderInitAndJoinAsync(host, leader, invite.Generation, s0.ConnectionInstanceId, ct);
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, bind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, pid, creation, 1UL, 1u, true, 0u, ct: ct);
        TestAssert.True(host.CurrentRoomPhase == CoopRoomPhase.OpenLobby && host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
            "Leader reached OpenLobby with LeaderLobbyReady");
        return (invite, leader, s0);
    }

    private static async Task<(TestPeerClient Client, StageSeatResult Seat, int Nonce)> JoinGuestInLobbyAsync(
        RoomAuthorityActor host, CoopInvite invite, string name, ulong xuid, CancellationToken ct)
    {
        var client = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var seat = await client.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, name, true, ct);
        await ProbeUdpAsync(seat.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)seat.Slot, ct);
        await client.ReportStageAsync(invite.Generation, true, 2, true, ct: ct);
        var pid = 4100 + seat.Slot;
        var creation = 960000L + seat.Slot;
        var bind = await client.BindIdentityAsync(invite.Generation, pid, creation, xuid.ToString(CultureInfo.InvariantCulture), 1, ct);
        await SubmitGuestJoinAsync(host, client, invite.Generation, seat.ConnectionInstanceId, ct);
        await client.ReportNativeLobbyStateAsync(invite.Generation, seat.ConnectionInstanceId, bind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, pid, creation, 1UL, 1u, true, 0u, ct: ct);
        return (client, seat, bind.ClientActivationNonce);
    }

    private static async Task SubmitLeaderInitAndJoinAsync(
        RoomAuthorityActor host, TestPeerClient leader, ulong gen, string connInstanceId, CancellationToken ct)
    {
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby());
        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
        {
            Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
            Machine = new LocalMachineInfo(),
        });
        _ = await leader.SubmitMailboxAsync(gen, connInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby", initBody),
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
    }

    private static async Task SubmitGuestJoinAsync(
        RoomAuthorityActor host, TestPeerClient guest, ulong gen, string connInstanceId, CancellationToken ct)
    {
        _ = await guest.SubmitMailboxAsync(gen, connInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LocalPlayerInfo",
                ForgePlayerCodec.EncodeLocalPlayerInfo(new LocalPlayerInfo { IsOnlineEnabled = true })),
        ], ct);
    }

    private static async Task SubmitStartCampaignAsync(
        RoomAuthorityActor host, TestPeerClient leader, ulong gen, string connInstanceId, CancellationToken ct)
    {
        var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
        var startBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            ActiveZoneSet = string.Empty,
            LevelOffset = (int)level.Sublevel,
            CoreSaveLocalOverride = string.Empty,
        });
        _ = await leader.SubmitMailboxAsync(gen, connInstanceId,
        [
            new SubmittedMailboxEntry(20, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startBytes)),
        ], ct);
    }

    private static async Task<MatchLaunchRequest> StartMatchToInGameAsync(
        RoomAuthorityActor host,
        FakeMatchBackend backend,
        ulong roomGen,
        TestPeerClient leader,
        StageSeatResult leaderSeat,
        IReadOnlyList<(TestPeerClient Client, StageSeatResult Seat)> guests,
        CancellationToken ct)
    {
        await SubmitStartCampaignAsync(host, leader, roomGen, leaderSeat.ConnectionInstanceId, ct);
        var launch = await backend.WaitLaunchAsync(ct);
        _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader.SendHandoffAckAsync(roomGen, launch.MatchGeneration, true, leaderSeat.ConnectionInstanceId, ct);
        foreach (var (g, seat) in guests)
        {
            _ = await g.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            await g.SendHandoffAckAsync(roomGen, launch.MatchGeneration, true, seat.ConnectionInstanceId, ct);
        }

        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
        await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);
        return launch;
    }

    private static async Task ProbeUdpAsync(UdpProbeTicket ticket, byte slot, CancellationToken ct)
    {
        await using var client = new UdpProbeClient(ticket, slot,
            burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromSeconds(1));
        var res = await client.BurstProbeAsync(ct);
        TestAssert.True(res.Succeeded, $"48B UPRB probe succeeded for slot {slot}");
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
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {description}");
            }

            await Task.Delay(20, ct);
        }
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-4p-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { }
    }

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

        public override long GetTimestamp() =>
            TimeProvider.System.GetTimestamp();
    }

    private sealed class FakeLocalVerifier(ForgeProcessIdentity initial) : ILocalForgeIdentityVerifier
    {
        public Task<LocalForgeVerificationResult> VerifyAsync(int pid, long creation, ulong xuid, CancellationToken ct)
        {
            var claimed = new ForgeProcessIdentity(pid, creation, xuid);
            var ok = initial.IsValid && claimed == initial;
            return Task.FromResult(new LocalForgeVerificationResult(initial, ok ? initial : null, ok ? null : "LOCAL_CLAIM_MISMATCH"));
        }
    }

    private sealed class FakeMatchBackend(Func<MatchLaunchRequest, CancellationToken, Task>? onStartAsync = null) : IMatchBackend
    {
        private readonly Channel<MatchLaunchRequest> launches = Channel.CreateUnbounded<MatchLaunchRequest>();
        private readonly Channel<IReadOnlyList<LocalLobbyCampaignMember>> rosterUpdates = Channel.CreateUnbounded<IReadOnlyList<LocalLobbyCampaignMember>>();

        public List<ulong> StoppedGenerations { get; } = [];
        public bool FailStopWithTimeout { get; set; }
        public Task RosterUpdateCompletion { get; init; } = Task.CompletedTask;

        public Task<MatchLaunchRequest> WaitLaunchAsync(CancellationToken ct) => launches.Reader.ReadAsync(ct).AsTask();
        public Task<IReadOnlyList<LocalLobbyCampaignMember>> WaitRosterUpdateAsync(CancellationToken ct) => rosterUpdates.Reader.ReadAsync(ct).AsTask();

        public async Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            if (onStartAsync is not null)
            {
                await onStartAsync(request, ct).ConfigureAwait(false);
            }

            launches.Writer.TryWrite(request);
            return new MatchReadyTicket(
                MatchGeneration: request.MatchGeneration,
                SelectionRevision: 1,
                RunId: $"run-{request.MatchGeneration}",
                DsCreation: 123456789ul,
                GameId16: new string('a', 32),
                GameSessionGrainId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                LobbyActivityId: "11111111-2222-3333-4444-555555555555",
                ReadySinceUtc: DateTimeOffset.UtcNow,
                GameSessionStateBytes: ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState()));
        }

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct)
        {
            rosterUpdates.Writer.TryWrite(activeRoster);
            return RosterUpdateCompletion;
        }

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct)
        {
            if (FailStopWithTimeout)
            {
                throw new ForgeOperationException("DS_STOP_TIMEOUT", $"Stubborn DS for match {matchGeneration} did not exit.");
            }

            lock (StoppedGenerations) StoppedGenerations.Add(matchGeneration);
            return Task.CompletedTask;
        }
    }

    private static async Task UnconfirmedDsStopBlocksClearGameAndCloseRoomUntilConfirmedExit()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;

        // Subtest A: Mid-room match cleanup failure keeps room in InGame without clearGame/reopen, then retry returns to lobby & unlocks Match 2.
        {
            var clock = new TestClock();
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(9401, 970001L, LeaderXuid));
            var backend = new FakeMatchBackend { FailStopWithTimeout = true };
            await using var host = CreateHost(clock, backend, verifier);

            var (invite, leader, s0) = await SetupLeaderInLobbyAsync(host, clock, LeaderXuid, 9401, 970001L, ct);
            await using var _leader = leader;
            var launch1 = await StartMatchToInGameAsync(host, backend, invite.Generation, leader, s0, [], ct);

            var cause = new ControlError("DS_LIVENESS_STALLED", "LocalDS \"TickEntries\" stalled at 40 for 5.000s.",
                "source=DSR1 dsrSeq=75 lifecycle=14 world=4 paused=False tickEntries=40");
            var traces = Channel.CreateUnbounded<string>();
            host.MatchTrace += line => traces.Writer.TryWrite(line);
            var lifecycleFailure = new TaskCompletionSource<ControlError>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.SnapshotChanged += snapshot =>
            {
                if (snapshot is { EventKind: "MatchLifecycleFailed", Host.LastError: { } failure })
                    lifecycleFailure.TrySetResult(failure);
            };
            await host.NotifyLocalDsMatchEndedAsync(launch1.RoomGeneration, launch1.MatchGeneration, completed: false,
                launch1.TargetLevel, cause, ct);
            await WaitUntilAsync(() => host.Snapshot.Host?.LastError?.Code == "DS_STOP_TIMEOUT", ct, "Room surfaced DS_STOP_TIMEOUT");
            var publishedBeforeStopFailure = lifecycleFailure.Task.IsCompletedSuccessfully &&
                lifecycleFailure.Task.Result == cause;
            var stopFailureDetail = host.Snapshot.Host?.LastError?.Detail;

            // Room MUST remain InGame (no premature InForgeLobby, no clearGame, no reopened UDP 1343 probe).
            var snapDuringTimeout = await leader.RequestRoomStateAsync(invite.Generation, s0.ConnectionInstanceId, ct);
            TestAssert.Equal(CoopRoomPhase.InGame, snapDuringTimeout.RoomPhase, "Room stayed InGame while DS stop unconfirmed");
            TestAssert.True(!snapDuringTimeout.ClearGame, "No premature ClearGame while DS stop unconfirmed");

            // Once DS exits, retrying NotifyMatchEndedAsync completes cleanup, returns to OpenLobby, and allows Match 2!
            backend.FailStopWithTimeout = false;
            await host.NotifyMatchEndedAsync(launch1.RoomGeneration, launch1.MatchGeneration, completed: false, reason: "ABORT_RETRY", ct: ct);
            var afterReturn = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
            TestAssert.True(publishedBeforeStopFailure, "LocalDS liveness cause was published before the separate stop failure");
            await WaitUntilAsync(() => host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.OpenLobby, ct, "Room published OpenLobby");
            TestAssert.Equal(cause, host.Snapshot.Host?.LastError,
                "Successful cleanup retry preserved the original match failure");
            TestAssert.True(stopFailureDetail?.Contains(cause.Detail!, StringComparison.Ordinal) == true,
                "The stop failure retains the original supervisor evidence");
            using var requested = JsonDocument.Parse(await traces.Reader.ReadAsync(ct));
            using var unconfirmed = JsonDocument.Parse(await traces.Reader.ReadAsync(ct));
            TestAssert.Equal("requested", requested.RootElement.GetProperty("stage").GetString(), "Trace recorded the initiating decision");
            TestAssert.Equal(cause.Message, requested.RootElement.GetProperty("message").GetString(), "Trace retained the raw watchdog message");
            TestAssert.Equal("DS_STOP_TIMEOUT", unconfirmed.RootElement.GetProperty("cleanupCode").GetString(), "Trace recorded the separate stop failure");
            while (true)
            {
                using var trace = JsonDocument.Parse(await traces.Reader.ReadAsync(ct));
                TestAssert.Equal(cause.Code, trace.RootElement.GetProperty("reason").GetString(), "Retry did not replace the first cause");
                if (trace.RootElement.GetProperty("stage").GetString() == "completed")
                    break;
            }

            // Ack post-match lobby return (ClearPostMatchReturn: true) and launch Match 2!
            await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, afterReturn.AdmissionGeneration,
                host.ActiveSharedPartyGuid, 9401, 970001L, 1UL, 1u, true, 0u, clearPostMatchReturn: true, ct: ct);
            var launch2 = await StartMatchToInGameAsync(host, backend, invite.Generation, leader, s0, [], ct);
            TestAssert.Equal(2ul, launch2.MatchGeneration, "Match 2 launched cleanly after confirmed DS 1 exit");
        }

        // Subtest B: StopHost fails with DS_STOP_TIMEOUT instead of fake Applied when DS refuses exit, then succeeds on retry.
        {
            var clock = new TestClock();
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(9402, 970002L, LeaderXuid));
            var backend = new FakeMatchBackend { FailStopWithTimeout = true };
            await using var host = CreateHost(clock, backend, verifier);

            var (invite, leader, s0) = await SetupLeaderInLobbyAsync(host, clock, LeaderXuid, 9402, 970002L, ct);
            await using (leader)
            {
                _ = await StartMatchToInGameAsync(host, backend, invite.Generation, leader, s0, [], ct);
                var failedStop = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("stop-host-1", ControlCommands.StopHost));
                TestAssert.Equal(CommandOutcomeKind.Failed, failedStop.Outcome, "StopHost failed when DS stop unconfirmed");
                TestAssert.Equal("DS_STOP_TIMEOUT", failedStop.Error?.Code, "StopHost returned DS_STOP_TIMEOUT");
            }

            backend.FailStopWithTimeout = false;
            var okStop = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("stop-host-2", ControlCommands.StopHost));
            TestAssert.Equal(CommandOutcomeKind.Applied, okStop.Outcome, "Retry StopHost succeeded once DS exited");
            TestAssert.Equal(CoopRoomPhase.Stopped, host.CurrentRoomPhase, "Room reached Stopped after retry");
        }
    }

    private sealed class TestPeerClient : IAsyncDisposable
    {
        private readonly TcpClient tcp;
        private readonly SslStream ssl;
        private readonly Queue<CoopPeerFrame> buffered = new();

        private TestPeerClient(TcpClient tcp, SslStream ssl)
        {
            this.tcp = tcp;
            this.ssl = ssl;
        }

        public bool HasBufferedMessageType(string type) => buffered.Any(f => f.Type == type);

        public static async Task<TestPeerClient> ConnectAsync(int port, string expectedSha256Hex, CancellationToken ct)
        {
            var expectedBytes = Convert.FromHexString(expectedSha256Hex);
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
            var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                cert is not null && CryptographicOperations.FixedTimeEquals(
                    cert.GetCertHash(HashAlgorithmName.SHA256), expectedBytes));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "asarnexus-coop-host",
                EnabledSslProtocols = SslProtocols.Tls13,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            }, ct);
            return new TestPeerClient(tcp, ssl);
        }

        public Task<StageSeatResult> RedeemLocalBootstrapAsync(Guid roomId, ulong gen, string secret, string name, bool bundleReady, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.RedeemLocalBootstrap,
                new RedeemLocalBootstrapRequest(roomId.ToString("D"), gen, secret, name, bundleReady),
                PeerJson.RedeemLocalBootstrapRequest, CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, gen, ct);

        public Task<StageSeatResult> RedeemInviteAsync(Guid roomId, ulong gen, string token, string name, bool bundleReady, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.RedeemInvite,
                new RedeemInviteRequest(roomId.ToString("D"), gen, token, name, bundleReady),
                PeerJson.RedeemInviteRequest, CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, gen, ct);

        public Task<StageSeatResult> RebindSeatAsync(Guid roomId, ulong gen, int slot, string rebindSecret, string? knownXuid, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.RebindSeat,
                new RebindSeatRequest(roomId.ToString("D"), gen, slot, rebindSecret, knownXuid),
                PeerJson.RebindSeatRequest, CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, gen, ct);

        public async Task ReportStageAsync(ulong gen, bool udpEchoObserved, int? rtt, bool bundleReady, CoopSeatLifecycle? stage = null, CancellationToken ct = default) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.ReportClientStage,
                new ReportClientStageRequest(udpEchoObserved, rtt, bundleReady, stage),
                PeerJson.ReportClientStageRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public async Task ReportNativeLobbyStateAsync(
            ulong gen, string connInstanceId, ulong admissionGen, Guid partyGuid,
            int pid, long creation, ulong idRev, uint coreLobbyGen, bool connected, uint readError,
            bool clearPostMatchReturn = false, CancellationToken ct = default) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.ReportNativeLobbyState,
                new ReportNativeLobbyStateRequest(
                    ConnectionInstanceId: connInstanceId,
                    AdmissionGeneration: admissionGen,
                    ForgePid: pid,
                    ForgeCreationFileTime: creation,
                    IdentityRevision: idRev,
                    ProviderKind: CoopNativeFrames.LobbyProviderCore,
                    PartyGuid: partyGuid,
                    CoreLobbyGeneration: coreLobbyGen,
                    Connected: connected,
                    ReadError: readError,
                    Connecting: false,
                    Recovery: false,
                    FrontendSafe: true,
                    InCoreLobbyReady: connected && readError == 0,
                    ClearPostMatchReturn: clearPostMatchReturn),
                PeerJson.ReportNativeLobbyStateRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public async Task DetachForgeProcessAsync(ulong gen, string connInstanceId, int pid, long creation, string reason, CancellationToken ct = default) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.DetachForgeProcess,
                new DetachForgeProcessRequest(connInstanceId, pid, creation, reason),
                PeerJson.DetachForgeProcessRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public Task<BindForgeIdentityResult> BindIdentityAsync(ulong gen, int pid, long creation, string xuid, ulong rev, CancellationToken ct, ulong admissionGeneration = 1) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.BindForgeIdentity,
                new BindForgeIdentityRequest(pid, creation, xuid, rev, admissionGeneration),
                PeerJson.BindForgeIdentityRequest, CoopPeerMessageTypes.BindForgeIdentityResult, PeerJson.BindForgeIdentityResult, gen, ct);

        public Task<SubmitMailboxResult> SubmitMailboxAsync(ulong gen, string connInstanceId, SubmittedMailboxEntry[] entries, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.SubmitMailbox,
                new SubmitMailboxRequest(connInstanceId, entries),
                PeerJson.SubmitMailboxRequest, CoopPeerMessageTypes.SubmitMailboxResult, PeerJson.SubmitMailboxResult, gen, ct);

        public Task<RoomStatePush> RequestRoomStateAsync(ulong gen, string connInstanceId, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.RequestRoomState,
                new RequestRoomStateRequest(connInstanceId),
                PeerJson.RequestRoomStateRequest, CoopPeerMessageTypes.RoomStatePush, PeerJson.RoomStatePush, gen, ct);

        public async Task LeaveSessionAsync(ulong gen, string connInstanceId, CancellationToken ct) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.LeaveSession,
                new LeaveSessionRequest(connInstanceId),
                PeerJson.LeaveSessionRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public async Task SendHandoffAckAsync(ulong gen, ulong matchGen, bool ok, string connInstanceId, CancellationToken ct) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.HandoffAck,
                new HandoffAckRequest(matchGen, ok, null, connInstanceId),
                PeerJson.HandoffAckRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public async Task<PeerErrorPayload> ExpectErrorAsync<TReq>(
            string reqType, TReq payload, JsonTypeInfo<TReq> reqInfo, ulong gen, CancellationToken ct)
        {
            var reqId = "req-" + Guid.NewGuid().ToString("N");
            await SendFrameAsync(reqId, reqType, payload, reqInfo, gen, ct);
            var frame = await WaitForRequestIdAsync(reqId, ct);
            TestAssert.Equal(CoopPeerMessageTypes.Error, frame.Type, $"Expected error frame for {reqType}");
            return CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerErrorPayload);
        }

        public async Task<TReply> WaitForMessageAsync<TReply>(string type, JsonTypeInfo<TReply> typeInfo, CancellationToken ct)
        {
            var deferred = new List<CoopPeerFrame>();
            try
            {
                while (buffered.Count > 0)
                {
                    var queued = buffered.Dequeue();
                    if (queued.Type == type)
                    {
                        return CoopPeerFraming.DeserializePayload(queued.Payload, typeInfo);
                    }

                    deferred.Add(queued);
                }

                while (true)
                {
                    var frame = await ReadNextFrameAsync(ct);
                    if (frame.Type == type)
                    {
                        return CoopPeerFraming.DeserializePayload(frame.Payload, typeInfo);
                    }

                    deferred.Add(frame);
                }
            }
            finally
            {
                foreach (var frame in deferred) buffered.Enqueue(frame);
            }
        }

        public async Task<RoomStatePush> WaitForRoomStateAsync(Func<RoomStatePush, bool> predicate, CancellationToken ct)
        {
            var deferred = new List<CoopPeerFrame>();
            try
            {
                while (buffered.Count > 0)
                {
                    var queued = buffered.Dequeue();
                    if (queued.Type == CoopPeerMessageTypes.RoomStatePush)
                    {
                        var push = CoopPeerFraming.DeserializePayload(queued.Payload, PeerJson.RoomStatePush);
                        if (predicate(push)) return push;
                    }
                    else
                    {
                        deferred.Add(queued);
                    }
                }

                while (true)
                {
                    var frame = await ReadNextFrameAsync(ct);
                    if (frame.Type == CoopPeerMessageTypes.RoomStatePush)
                    {
                        var push = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.RoomStatePush);
                        if (predicate(push)) return push;
                    }
                    else
                    {
                        deferred.Add(frame);
                    }
                }
            }
            finally
            {
                foreach (var frame in deferred) buffered.Enqueue(frame);
            }
        }

        private async Task<TReply> SendAndWaitReplyAsync<TReq, TReply>(
            string reqType, TReq payload, JsonTypeInfo<TReq> reqInfo,
            string expectedType, JsonTypeInfo<TReply> replyInfo, ulong gen, CancellationToken ct)
        {
            var reqId = "req-" + Guid.NewGuid().ToString("N");
            await SendFrameAsync(reqId, reqType, payload, reqInfo, gen, ct);
            var frame = await WaitForRequestIdAsync(reqId, ct);
            if (frame.Type == CoopPeerMessageTypes.Error)
            {
                var err = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerErrorPayload);
                throw new InvalidOperationException($"Unexpected peer error for {reqType}: {err.Code} ({err.Message})");
            }

            TestAssert.Equal(expectedType, frame.Type, $"Expected reply {expectedType} for {reqType}");
            return CoopPeerFraming.DeserializePayload(frame.Payload, replyInfo);
        }

        private async Task SendFrameAsync<T>(string reqId, string type, T payload, JsonTypeInfo<T> typeInfo, ulong gen, CancellationToken ct)
        {
            var frame = CoopPeerFraming.BuildFrame(reqId, type, gen, payload, typeInfo);
            var bytes = CoopPeerFraming.EncodeFrame(frame);
            await ssl.WriteAsync(bytes, ct);
            await ssl.FlushAsync(ct);
        }

        private async Task<CoopPeerFrame> WaitForRequestIdAsync(string reqId, CancellationToken ct)
        {
            while (true)
            {
                var frame = await ReadNextFrameAsync(ct);
                if (string.Equals(frame.RequestId, reqId, StringComparison.Ordinal))
                {
                    return frame;
                }

                buffered.Enqueue(frame);
            }
        }

        private async Task<CoopPeerFrame> ReadNextFrameAsync(CancellationToken ct)
        {
            var header = new byte[CoopPeerFraming.LengthPrefixBytes];
            await ssl.ReadExactlyAsync(header, ct);
            TestAssert.True(CoopPeerFraming.TryReadFrameLength(header, out var len), "Valid peer frame length");
            var payload = new byte[len];
            await ssl.ReadExactlyAsync(payload, ct);
            return CoopPeerFraming.DecodeFramePayload(payload);
        }

        public async ValueTask DisposeAsync()
        {
            await ssl.DisposeAsync();
            tcp.Dispose();
        }
    }
}
