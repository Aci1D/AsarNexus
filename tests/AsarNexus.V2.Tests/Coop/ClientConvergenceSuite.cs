using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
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

/// <summary>
/// Deterministic convergence regression tests for Complexity-Convergence CC-05 (T-C1..T-C3)
/// and CC-06 (T-H1..T-H2).
/// </summary>
public static class ClientConvergenceSuite
{
    private const ulong LeaderXuid = 2535430000003001UL;
    private const ulong GuestXuid = 2535430000003002UL;

    public static void Register(TestRegistry registry)
    {
        if (!OperatingSystem.IsWindows()) return;
        registry.Add("Coop.ClientConvergence", "U3B_PendingPartyKeepsMailboxState", U3B_PendingPartyKeepsMailboxState);
        registry.Add("Coop.ClientConvergence", "U3B_TransientRoomSwitchPreservesBinding", U3B_TransientRoomSwitchPreservesBinding);
        registry.Add("Coop.ClientConvergence", "U3B_GameCampaignFocusBindsAndJoinsRoom", U3B_GameCampaignFocusBindsAndJoinsRoom);
        foreach (var scenario in new[] { "staged", "offline", "departed", "rejoin", "match", "match_exit" })
            registry.Add("Coop.ClientConvergence", $"U1_Leave_{scenario}",
                () => OperatingSystem.IsWindows() ? U1LeaveAsync(scenario) : Task.CompletedTask);
        registry.Add("Coop.ClientConvergence", "R02O1_JoinAndLaunchShareOperationThroughCancellation",
            R02O1_JoinAndLaunchShareOperationThroughCancellation);
        registry.Add("Coop.ClientConvergence", "R02O1_LaunchFirstReusesSessionAndFencesPidReuse",
            R02O1_LaunchFirstReusesSessionAndFencesPidReuse);
        registry.Add("Coop.ClientConvergence", "R02L2_CancelsUnconsumedHandleAndSettlesSubmittedSwitch",
            R02L2_CancelsUnconsumedHandleAndSettlesSubmittedSwitch);
        registry.Add("Coop.ClientConvergence", "ShutdownRechecksOriginalLeaveWithoutReplayingNativeSwitch",
            ShutdownRechecksOriginalLeaveWithoutReplayingNativeSwitch);
        registry.Add("Coop.ClientConvergence", "TC1_ProcessScopedExecutorSurvivesLeaveRejoinRenewsLeaseAndReplacesOnExit",
            TC1_ProcessScopedExecutorSurvivesLeaveRejoinRenewsLeaseAndReplacesOnExit);
        registry.Add("Coop.ClientConvergence", "TC2_FiniteRoomSwitchPumpsUntilConnectedRetriesSameAdmissionAndCancelsCleanly",
            TC2_FiniteRoomSwitchPumpsUntilConnectedRetriesSameAdmissionAndCancelsCleanly);
        registry.Add("Coop.ClientConvergence", "TC3_TlsReconnectGraceEarlyBootstrapRetiredLeaveAndUncertainSubmit",
            TC3_TlsReconnectGraceEarlyBootstrapRetiredLeaveAndUncertainSubmit);
        registry.Add("Coop.ClientConvergence", "TH1_HandoffResourceGroupOwnershipAcrossLeaveNewMatchFailedPostAndShutdown",
            TH1_HandoffResourceGroupOwnershipAcrossLeaveNewMatchFailedPostAndShutdown);
        registry.Add("Coop.ClientConvergence", "TH2_PostMatchReturnBarrierFinallyDisarmsCapturedTupleOnCancelAndOp12FaultWithoutTouchingNewMatch",
            TH2_PostMatchReturnBarrierFinallyDisarmsCapturedTupleOnCancelAndOp12FaultWithoutTouchingNewMatch);
    }

    [SupportedOSPlatform("windows")]
    private static Task U3B_PendingPartyKeepsMailboxState() => ExerciseU3BLobbyAsync("pending-party");

    [SupportedOSPlatform("windows")]
    private static async Task U3B_TransientRoomSwitchPreservesBinding()
    {
        await ExerciseU3BLobbyAsync("transient-switch");
        await ExerciseU3BLobbyAsync("connected-standby");
    }

    [SupportedOSPlatform("windows")]
    private static Task U3B_GameCampaignFocusBindsAndJoinsRoom() => ExerciseU3BLobbyAsync("campaign-focus");

    [SupportedOSPlatform("windows")]
    private static async Task ExerciseU3BLobbyAsync(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var ct = timeout.Token;
        var temp = CreateTempDir($"u3b-{scenario}");
        try
        {
            var localParty = Guid.NewGuid();
            var clock = new LeaveTestClock();
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct);
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(temp, "agent"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                LobbyLeaseRenewalInterval: TimeSpan.FromSeconds(1),
                TimeProvider: clock, ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult())));
            var localClears = 0;
            agent.SnapshotChanged += push =>
            {
                if (push.EventKind == "LocalLobbyCleared") Interlocked.Increment(ref localClears);
            };

            if (scenario == "pending-party")
            {
                pipe.SimulatePendingPartyCreation();
                pipe.EnqueueMailboxEntry(2, $"/lobbies/{localParty:D}/members", "JoinLobbyRequest", ForgeJoinCodec.EncodeJoinRequest(new JoinRequest()));
            }
            var launch = new ControlRequest("u3b-forge", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu));
            try
            {
                TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), launch).WaitAsync(ct)).Ok, "Independent Forge launch accepted");
                if (scenario == "pending-party")
                {
                    await WaitUntilAsync(() => pipe.SnapshotLobbyGrants().Any(g => g.PartyGuid == localParty && g.Revision >= 2),
                        ct, "Early JoinLobbyRequest projected the new party at revision 2");
                    var pendingSamples = pipe.PendingPartyObservations;
                    clock.Advance(TimeSpan.FromSeconds(2));
                    await WaitUntilAsync(() => pipe.PendingPartyObservations > pendingSamples, ct, "Sampled the empty Requested CoreLobby again");
                    pipe.SimulateReturnFromOfflineToNewLocalParty(localParty);
                    clock.Advance(TimeSpan.FromSeconds(2));
                    await WaitUntilAsync(() => pipe.CoreLobbyConnected || Volatile.Read(ref localClears) != 0, ct,
                        "Native room connected without clearing the early party");
                    TestAssert.True(Volatile.Read(ref localClears) == 0 && agent.LocalLobby.JoinObserved && pipe.CoreLobbyConnected,
                        "An empty Requested CoreLobby must retain mailbox state and converge");
                    TestAssert.True(!pipe.SnapshotEvents().Any(e => e == $"Action27:UploadRejected:{localParty:D}:err=1306"),
                        "The rebuilt local party did not hit a revision mismatch");
                    return;
                }

                await WaitUntilAsync(() => agent.Snapshot.Agent?.LocalServiceReady == true, ct, "Local standby is ready");
                var (tcp, udp) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), new TmsStore(Path.Combine(temp, "host")),
                    new FakeVerifier(new(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid)));
                var refreshedBeforeBind = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                host.SnapshotChanged += push =>
                {
                    if (push.Host?.Room?.Seats.Any(seat => seat.ForgeProcessBound) == true)
                        refreshedBeforeBind.TrySetResult(pipe.SnapshotEvents().Contains("Op49:ConfigureRecheck"));
                };
                var started = await StartHostAsync(host, tcp, udp, ct, localLeaderHosted: false);
                var roomParty = host.ActiveSharedPartyGuid;
                TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("u3b-seat", ControlCommands.JoinCoopRoom,
                    InviteUri: started.Host!.ActiveInviteUri!, CoopJoin: new CoopJoinRequest("Leader"))).WaitAsync(ct)).Ok, "Room seat staged");
                TestAssert.True(host.Snapshot.Host?.Room?.Seats.Single().ForgeProcessBound == false,
                    "Staging with a running Forge alone did not bind the seat");

                if (scenario is "transient-switch" or "connected-standby")
                {
                    pipe.OnAction35Issued = () => pipe.Op12MenuPhase = 3;
                    var join = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("u3b-join", ControlCommands.JoinLeaderSquad,
                        WaitForJoinCompletion: true)).WaitAsync(ct);
                    TestAssert.Equal("COOP_NATIVE_LOBBY_NOT_CONNECTED", join.Error?.Code,
                        "Explicit join reported the transient unsafe frontend after switching");
                    TestAssert.True(host.Snapshot.Host?.Room?.Seats.Single().ForgeProcessBound == true && pipe.CurrentPartyGuid == roomParty,
                        "Transient failure retained both Host binding and native shared party");
                    pipe.OnAction35Issued = null;
                    if (scenario == "connected-standby")
                    {
                        pipe.SimulateEnterOfflineLobby();
                        clock.Advance(TimeSpan.FromSeconds(2));
                        await WaitUntilAsync(() => Volatile.Read(ref localClears) > 0 && !agent.LocalLobby.HasActiveParty,
                            ct, "OfflineLobby retired the old managed standby");

                        var standbyParty = Guid.NewGuid();
                        var local = new LocalLobbyState();
                        _ = local.BindLocalParty(standbyParty, LeaderXuid, 1);
                        pipe.SimulateReturnFromOfflineToNewLocalParty(standbyParty, connected: true);
                        var grant = CoopNativeFrames.EncodeAction27Upload(LeaderXuid, 1,
                            pipe.Transport.NextGrantLease(gameSession: false), local.LocalActivationNonce, local.LocalRevision,
                            standbyParty, clock.GetUtcNow().AddMinutes(1).ToUnixTimeMilliseconds(), local.ProjectSnapshotBytes(),
                            CoopNativeFrames.CoopLobbyGrantScope.LocalStandby);
                        var granted = await pipe.Transport.ExchangeAsync(CoopNativeFrames.ToOp39Frame(grant), TimeSpan.FromSeconds(2), ct);
                        TestAssert.True(granted.Error == 0 && pipe.CoreLobbyConnected && !agent.LocalLobby.HasActiveParty,
                            "Action 27 alone proved ownership of the connected native standby");
                    }
                    pipe.Op12MenuPhase = 4;
                }
                else
                {
                    var focus = BondCompact.EncodeStruct([
                        [BondCompact.Field(0, BondType.String, "LobbyMenuActivityFocus"u8.ToArray())],
                        [BondCompact.Field(0, BondType.Int32, (int)LobbyMenuActivity.Campaign)]]);
                    pipe.EnqueueMailboxEntry(2, $"/lobbies/{localParty:D}/activity", "LobbyMenuActivityFocus", focus);
                }

                clock.Advance(TimeSpan.FromSeconds(2));
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    pipe.CurrentPartyGuid == roomParty && host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                    ct, "Game joined the shared party without a second launcher command");
                TestAssert.True(agent.ActiveTmsSync?.IsConfigured == true && pipe.TmsConfigureCalls == 1,
                    "Local TMS was configured for the bound identity");
                TestAssert.True(await refreshedBeforeBind.Task.WaitAsync(ct), "The first identity bind saw TMS initialization and refresh already requested");
                TriggerStartCampaignFromPipe(pipe, roomParty);
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch,
                    ct, "Subsequent native StartCampaign applied and triggered match handoff");
            }
            finally { pipe.SimulateProcessExit(); }
        }
        finally { CleanupTempDir(temp); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task U1LeaveAsync(string scenario)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var temp = CreateTempDir($"u1-{scenario}");
        var inMatch = scenario is "match" or "match_exit";
        try
        {
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var replacement = scenario == "match_exit"
                ? await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct, simulatedPid: 44010)
                : null;
            var (tcp, udp) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), new TmsStore(Path.Combine(temp, "host")),
                new FakeVerifier(new(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid)));
            var started = await StartHostAsync(host, tcp, udp, ct, localLeaderHosted: false);
            var roomParty = host.ActiveSharedPartyGuid;
            var clock = new LeaveTestClock();
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(temp, "agent"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                HandoffEventTimeout: TimeSpan.FromSeconds(2), TimeProvider: clock,
                ForgeSessionLauncher: (_, _) => Task.FromResult(
                    (pipe.Transport.ProcessHasExited && replacement is not null ? replacement : pipe).CreateLaunchResult())));
            var solo = new ControlRequest("solo", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu));
            var invite = started.Host!.ActiveInviteUri!;
            try
            {
                if (scenario == "staged")
                {
                    TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), solo).WaitAsync(ct)).Ok, "Fake Forge launch accepted");
                    await WaitUntilAsync(() => agent.Snapshot.Agent?.LocalServiceReady == true, ct, "Local standby available");
                    TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("join", ControlCommands.JoinCoopRoom,
                        InviteUri: invite, CoopJoin: new CoopJoinRequest("Leader"))).WaitAsync(ct)).Ok, "Staged seat accepted");
                    pipe.Action26ReadError = CoopNativeFrames.ErrorNotReady;
                }
                else
                {
                    await JoinAndEnterRoomLobbyAsync(agent, host, pipe, invite, scenario, ct);
                }

                var rejoinHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int? relayPort = null;
                if (scenario == "offline")
                    pipe.SimulateEnterOfflineLobby();
                if (scenario is "departed" or "rejoin")
                {
                    if (scenario == "departed")
                        pipe.Op12InCampaignWorld = true;
                    else
                    {
                        pipe.HoldAction36Completion = true;
                        pipe.OnAction36Held = () => rejoinHeld.TrySetResult();
                    }
                    pipe.SimulateInGameLeaveToSoloParty(Guid.NewGuid());
                    await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.StagedWaiting, ct, "Engine left the room party");
                    if (scenario == "rejoin")
                        await rejoinHeld.Task.WaitAsync(ct);
                    else
                        pipe.SimulateInGameLeaveToSoloParty(Guid.NewGuid(), emitLeaveLobbyMailbox: false);
                }
                if (inMatch)
                {
                    TriggerStartCampaignFromPipe(pipe, roomParty);
                    await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && agent.ActiveRelayLocalPort is > 0,
                        ct, "Match transport armed");
                    relayPort = agent.ActiveRelayLocalPort!.Value;
                    pipe.Op12InCampaignWorld = true;
                    pipe.Op12LifecycleState = 3;
                    pipe.DedicatedGate = true;
                    pipe.HoldAction3Completion = true;
                    pipe.HoldStandbyConnect = true;
                }

                var before = pipe.SnapshotLobbyGrantDetails().Count(g => g.PartyGuid == roomParty);
                var leave = agent.RequestAsync(Guid.NewGuid(), new ControlRequest("leave", ControlCommands.LeaveCoopRoom));
                if (inMatch)
                    await WaitUntilAsync(() => pipe.SnapshotEvents().Contains("Action3:Held"), ct, "Action 3 queued without applied event");

                var reply = await leave.WaitAsync(ct);
                TestAssert.True(reply is { Ok: true, Agent.JoinedRoom: null, Agent.CleanupInProgress: false },
                    $"Leave cleared the room: {reply.Error}");
                await WaitUntilAsync(() => host.Snapshot.Host?.Room?.Seats.Count == 0, ct, "Host seat released");
                if (!inMatch)
                {
                    pipe.Action26ReadError = 0;
                    TestAssert.True(pipe.CurrentPartyGuid != roomParty && pipe.ActiveLobbyGrantParty != roomParty,
                        "Old party and lease retired");
                    TestAssert.Equal(0, pipe.SnapshotEvents().Count(e => e == $"Action36:Join:{roomParty:D}"),
                        "Already-departed or unbound Forge did not submit a leave switch");
                    if (scenario == "rejoin")
                    {
                        TestAssert.Equal(before, pipe.SnapshotLobbyGrantDetails().Count(g => g.PartyGuid == roomParty),
                            "Superseded rejoin did not upload a RoomBound grant while its native result was pending");
                        pipe.CompleteHeldAction36(executed: true);
                        pipe.SimulateReturnFromOfflineToNewLocalParty(roomParty);
                        clock.Advance(TimeSpan.FromSeconds(2));
                        await WaitUntilAsync(() => pipe.CurrentPartyGuid != roomParty && pipe.ActiveLobbyGrantParty != roomParty,
                            ct, "A late native return to the retired room was cut by the persistent loop");
                    }
                }
                else
                {
                    TestAssert.True(pipe.BridgeEnabled && pipe.ActiveGameGrantLeaseId != 0, "Pending Action 3 retained the bridge and game grant");
                    await TestAssert.ThrowsAsync<SocketException>(() =>
                    {
                        using var occupied = new UdpClient(new IPEndPoint(IPAddress.Loopback, relayPort!.Value));
                        return Task.CompletedTask;
                    }, "Pending Action 3 retained the UDP listener");
                    var observed = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                        "observe", ControlCommands.QueryEnvironment, Environment: new())).WaitAsync(ct);
                    TestAssert.True(observed is { Outcome: CommandOutcomeKind.Applied, Agent.OperationActive: false, Agent.LastError: null },
                        "The existing read-only query can observe Forge while Action 3 is pending");
                    _ = await agent.RequestAsync(Guid.NewGuid(), solo with { RequestId = "rewrite" }).WaitAsync(ct);
                    await WaitUntilAsync(() => agent.Snapshot.Agent is { OperationActive: false, LastError.Code: "CLEANUP_IN_PROGRESS" },
                        ct, "A request to rewrite the same Forge conflicted with its pending transport");
                    var oldLease = pipe.ActiveGameGrantLeaseId;
                    if (replacement is not null)
                    {
                        pipe.SimulateProcessExit();
                        await WaitUntilAsync(() => agent.Snapshot.Agent?.AttachedForgePid == 0, ct, "Old Forge exited with Action 3 pending");
                    }
                    else
                    {
                        pipe.PublishUnrelatedAction3Completion();
                        clock.Advance(TimeSpan.FromSeconds(121));
                        await WaitUntilAsync(() => pipe.ActiveGameGrantLeaseId > oldLease, ct, "Pending game grant renewed past an unrelated Action 3 event");
                        pipe.CompleteHeldAction3();
                        await WaitUntilAsync(() => !pipe.BridgeEnabled && pipe.ActiveGameGrantLeaseId == 0, ct, "Applied Action 3 retired the renewed grant");
                    }
                    await WaitUntilAsync(() =>
                    {
                        try { using var released = new UdpClient(new IPEndPoint(IPAddress.Loopback, relayPort!.Value)); return true; }
                        catch (SocketException) { return false; }
                    }, ct, "Transport retirement released the UDP listener");

                    if (replacement is null)
                    {
                        TestAssert.Equal(roomParty, pipe.CurrentPartyGuid, "Unsafe frontend retained the retired party");
                        pipe.Op12InCampaignWorld = false;
                        pipe.Op12LifecycleState = null;
                        clock.Advance(TimeSpan.FromSeconds(2));
                        await WaitUntilAsync(() => pipe.SnapshotEvents().Contains("Action36:ObservedDedicatedGate"),
                            ct, "Native loop observed the dedicated gate after the frontend recovered");
                        TestAssert.Equal(roomParty, pipe.CurrentPartyGuid, "Dedicated gate still forbids the physical switch");
                        pipe.DedicatedGate = false;
                        clock.Advance(TimeSpan.FromSeconds(2));
                        await WaitUntilAsync(() => pipe.CurrentPartyGuid != roomParty && pipe.ActiveLobbyGrantParty != roomParty,
                            ct, "Native loop retired the old party when the frontend became safe");
                        TestAssert.True(!pipe.CoreLobbyConnected, "Physical departure did not require standby Connected");
                    }
                }

                var launch = await agent.RequestAsync(Guid.NewGuid(), solo with { RequestId = "solo-after-leave" }).WaitAsync(ct);
                TestAssert.True(launch.Ok, $"Single-player launch accepted after leaving: {launch.Error}");
                await WaitUntilAsync(() => agent.Snapshot.Agent is { OperationActive: false, LastError: null },
                    ct, "Single-player launch applied after leaving");
                if (replacement is not null)
                    TestAssert.Equal(replacement.SimulatedPid, agent.Snapshot.Agent!.AttachedForgePid,
                        "The pending release did not block a different Forge process");
            }
            finally
            {
                pipe.SimulateProcessExit();
                replacement?.SimulateProcessExit();
            }
        }
        finally { CleanupTempDir(temp); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task R02L2_CancelsUnconsumedHandleAndSettlesSubmittedSwitch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var sourceParty = Guid.NewGuid();
        var standbyParty = Guid.NewGuid();
        var standby = new LocalLobbyState();
        _ = standby.BindLocalParty(standbyParty, LeaderXuid, 1);
        var standbySnapshot = standby.ProjectSnapshotBytes();
        await using var agent = new ForgeAgentActor();
        var coordinator = new CoopClientCoordinator(agent, null);
        await using var probe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, sourceParty, isLeader: true, ct: ct);

        Task<CoopLobbyCoreSampleRecord> SwitchAsync(CancellationToken requestCancellation) =>
            coordinator.SwitchNativePartyAsync(probe.Transport, LeaderXuid, 1,
                CoopNativeFrames.CoopLobbyGrantScope.RoomBound, sourceNonce: 1, sourceRevision: 1,
                sourceSnapshotBytes: null, CoopNativeFrames.CoopLobbyGrantScope.LocalStandby,
                standby.LocalActivationNonce, standbyParty, standbySnapshot, targetLobbyRevision: 1,
                ct, requireSafeFrontend: false, requestCancellation: requestCancellation, requiredSourceParty: sourceParty);

        await TestAssert.ThrowsAsync<OperationCanceledException>(
            () => SwitchAsync(new CancellationToken(canceled: true)), "A canceled request cannot issue a handle");
        TestAssert.Equal(0, probe.SnapshotEvents().Count, "Cancellation before Action 35 cannot touch the party");

        using var handleCancellation = new CancellationTokenSource();
        probe.OnAction35Issued = handleCancellation.Cancel;
        await TestAssert.ThrowsAsync<OperationCanceledException>(
            () => SwitchAsync(handleCancellation.Token).WaitAsync(ct), "The issued handle can still be revoked");
        probe.OnAction35Issued = null;
        var cancelledEvents = probe.SnapshotEvents();
        var issue = FindIndex(cancelledEvents, e => e == $"Action35:Issue:{sourceParty:D}->{standbyParty:D}");
        var revoke = FindIndex(cancelledEvents, e => e == $"Action35:Revoke:{sourceParty:D}");
        TestAssert.True(issue >= 0 && revoke > issue, "The revoke must use the same source lease and handle");
        TestAssert.True(!cancelledEvents.Any(static e => e.StartsWith("Action36:", StringComparison.Ordinal)),
            "A revoked handle cannot be submitted to Action 36");
        TestAssert.Equal(sourceParty, probe.CurrentPartyGuid, "Canceled switch leaves the source party in place");

        using var submittedCancellation = new CancellationTokenSource();
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.HoldAction36Completion = true;
        probe.OnAction36Held = submitted.SetResult;
        var pending = SwitchAsync(submittedCancellation.Token);
        await submitted.Task.WaitAsync(ct);
        submittedCancellation.Cancel();
        TestAssert.True(!pending.IsCompleted, "A canceled request must still track the submitted switch");
        TestAssert.True(probe.SnapshotLobbyGrantDetails().All(g => g.PartyGuid == sourceParty),
            "The source lease must remain active while the handle consumer is pending");
        probe.CompleteHeldAction36(executed: true);
        var settled = await pending.WaitAsync(ct);
        TestAssert.True(!settled.Connected && settled.LobbyGuid == standbyParty,
            "The moved party is confirmed after submission even while the new standby is connecting");
        TestAssert.Equal(1, probe.SnapshotLobbyGrantDetails().Count(g => g.PartyGuid == standbyParty),
            "Only the confirmed switch consumes the local standby grant");
    }

    [SupportedOSPlatform("windows")]
    private static async Task R02O1_LaunchFirstReusesSessionAndFencesPidReuse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var temp = CreateTempDir("r02-o1-pid");
        try
        {
            const int pid = 42101;
            var creation = DateTime.UtcNow.ToFileTimeUtc();
            await using var original = await FakeForgeProbePipe.CreateAsync(
                LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct, simulatedPid: pid, simulatedCreation: creation);
            await using var replacement = await FakeForgeProbePipe.CreateAsync(
                LeaderXuid, 2, Guid.NewGuid(), isLeader: true, ct: ct, simulatedPid: pid, simulatedCreation: creation + 1);
            var activePipe = original;
            var verifier = new MutableFakeVerifier(() => new(pid, activePipe.SimulatedCreation, LeaderXuid));
            var (tcp, udp) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), new TmsStore(Path.Combine(temp, "host")), verifier);
            var opened = await StartHostAsync(host, tcp, udp, ct, localLeaderHosted: false);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var launchApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actionHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attaches = 0;
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(temp, "client"), ApplyTmsForgeAcl: false, LocalBundleReadyOverride: true,
                ForgeSessionLauncher: async (_, _) =>
                {
                    Interlocked.Increment(ref attaches);
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    return activePipe.CreateLaunchResult();
                }));
            agent.SnapshotChanged += push =>
            {
                if (push.OperationRequestId == "solo" && push.EventKind == "OperationApplied")
                    launchApplied.TrySetResult();
            };
            var owner = Guid.NewGuid();
            var launch = new ControlRequest("solo", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu));
            var join = new ControlRequest("join-old", ControlCommands.JoinLeaderSquad, WaitForJoinCompletion: true);
            try
            {
                var staged = await agent.RequestAsync(owner, new ControlRequest("stage", ControlCommands.JoinCoopRoom,
                    InviteUri: opened.Host!.ActiveInviteUri, CoopJoin: new CoopJoinRequest("Leader"))).WaitAsync(ct);
                TestAssert.True(staged.Ok, $"Staging failed: {staged.Error?.Code}");
                TestAssert.Equal(CommandOutcomeKind.AcceptedPending,
                    (await agent.RequestAsync(owner, launch).WaitAsync(ct)).Outcome, "Solo launch owns the slot first.");
                await entered.Task.WaitAsync(ct);
                TestAssert.Equal("OPERATION_IN_PROGRESS", (await agent.RequestAsync(owner, join).WaitAsync(ct)).Error?.Code,
                    "Join cannot launch while the solo Attach is outstanding.");
                release.TrySetResult();
                await launchApplied.Task.WaitAsync(ct);

                original.HoldAction36Completion = true;
                original.OnAction36Held = () => actionHeld.TrySetResult();
                var joining = agent.RequestAsync(owner, join);
                await actionHeld.Task.WaitAsync(ct);
                TestAssert.True(!joining.IsCompleted && Volatile.Read(ref attaches) == 1,
                    "Join reuses the bootstrapped pipe and waits for native completion.");
                TestAssert.Equal("CANCEL_TARGET_NOT_ACTIVE",
                    (await agent.CancelAsync(Guid.NewGuid(), new ControlCancel(join.RequestId)).WaitAsync(ct)).Error?.Code,
                    "Another connection cannot cancel the operation.");
                TestAssert.Equal(CommandOutcomeKind.CancelAccepted,
                    (await agent.CancelAsync(owner, new ControlCancel(join.RequestId)).WaitAsync(ct)).Outcome,
                    "The operation owner can cancel while the native command is outstanding.");
                TestAssert.True(!joining.IsCompleted && agent.Snapshot.Agent is { CleanupInProgress: true, OperationActive: true },
                    "A pending Action 36 keeps ownership and the original terminal reply outstanding.");
                original.SimulateProcessExit();
                TestAssert.Equal("OPERATION_CANCELLED", (await joining.WaitAsync(ct)).Error?.Code,
                    "Confirmed process exit settles the old operation without reporting Applied.");

                activePipe = replacement;
                var joined = await agent.RequestAsync(owner, join with { RequestId = "join-reused-pid" }).WaitAsync(ct);
                TestAssert.True(joined is { Outcome: CommandOutcomeKind.Applied, Agent.OperationActive: false } &&
                    joined.Agent.AttachedForgePid == pid && joined.Agent.AttachedForgeCreation == creation + 1 &&
                    replacement.CurrentPartyGuid == host.ActiveSharedPartyGuid,
                    $"Only the replacement creation time can publish Applied ({joined.Error?.Code}).");
                TestAssert.Equal(2, Volatile.Read(ref attaches), "One physical Attach per process identity.");
                TestAssert.Equal(2, agent.NativeLoopStartCount, "One native executor per process identity.");
            }
            finally { release.TrySetResult(); }
        }
        finally { CleanupTempDir(temp); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task R02O1_JoinAndLaunchShareOperationThroughCancellation()
    {
        await VerifyCancelledAttachAsync(lateFailure: false);
        await VerifyCancelledAttachAsync(lateFailure: true);
    }

    [SupportedOSPlatform("windows")]
    private static async Task VerifyCancelledAttachAsync(bool lateFailure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var temp = CreateTempDir("r02-o1");
        try
        {
            await using var pipe = await FakeForgeProbePipe.CreateAsync(
                LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new MutableFakeVerifier(() => new(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid));
            var (tcp, udp) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), new TmsStore(Path.Combine(temp, "host")), verifier);
            var opened = await StartHostAsync(host, tcp, udp, ct, localLeaderHosted: false);
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attaches = 0;
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(temp, "client"), ApplyTmsForgeAcl: false, LocalBundleReadyOverride: true,
                ForgeSessionLauncher: async (_, token) =>
                {
                    Interlocked.Increment(ref attaches);
                    entered.TrySetResult(token);
                    await release.Task.WaitAsync(ct);
                    if (lateFailure)
                        throw new ForgeOperationException("FIXTURE_ATTACH_FAILED", "A late Attach error.");
                    return pipe.CreateLaunchResult();
                }));
            var owner = Guid.NewGuid();
            var other = Guid.NewGuid();
            var launch = new ControlRequest("solo", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu));
            var settled = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
            agent.SnapshotChanged += push =>
            {
                if (push.OperationRequestId == "join" && push.EventKind == "CleanupCompleted")
                    settled.TrySetResult(push);
            };
            try
            {
                var staged = await agent.RequestAsync(owner, new ControlRequest("stage", ControlCommands.JoinCoopRoom,
                    InviteUri: opened.Host!.ActiveInviteUri, CoopJoin: new CoopJoinRequest("Leader"))).WaitAsync(ct);
                TestAssert.True(staged.Ok, $"Staging failed: {staged.Error?.Code}");
                var accepted = await agent.RequestAsync(owner, new ControlRequest("join", ControlCommands.JoinLeaderSquad)).WaitAsync(ct);
                var launchToken = await entered.Task.WaitAsync(ct);
                TestAssert.True(accepted is { Outcome: CommandOutcomeKind.AcceptedPending, Agent.OperationActive: true },
                    "Join reserves the shared control operation before the launch factory begins.");
                var duplicate = await agent.RequestAsync(owner, new ControlRequest("repeat", ControlCommands.JoinLeaderSquad)).WaitAsync(ct);
                TestAssert.Equal(CommandOutcomeKind.AcceptedPending, duplicate.Outcome, "Repeat Join reuses the accepted operation.");
                var competing = await agent.RequestAsync(other, launch).WaitAsync(ct);
                TestAssert.Equal("OPERATION_IN_PROGRESS", competing.Error?.Code, "Launch cannot create a second Attach.");
                var cancel = await agent.CancelAsync(owner, new ControlCancel("join")).WaitAsync(ct);
                TestAssert.Equal(CommandOutcomeKind.CancelAccepted, cancel.Outcome, "Original request owns cancellation.");
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = launchToken.Register(() => cancelled.TrySetResult());
                await cancelled.Task.WaitAsync(ct);
                TestAssert.Equal("CLEANUP_IN_PROGRESS",
                    (await agent.RequestAsync(other, launch).WaitAsync(ct)).Error?.Code,
                    "Cancellation cannot release the slot while Attach can still return a result.");
                release.TrySetResult();
                var terminal = await settled.Task.WaitAsync(ct);
                TestAssert.True(terminal.Agent is { OperationActive: false, AttachedForgePid: 0, LastError.Code: "OPERATION_CANCELLED" },
                    "Cleanup completed without adopting the late Attach result.");
                TestAssert.Equal(1, Volatile.Read(ref attaches), "Exactly one physical launch/Attach factory was invoked.");
                TestAssert.Equal(0, agent.NativeLoopStartCount, "Late result did not start the native executor.");
            }
            finally { release.TrySetResult(); }
        }
        finally { CleanupTempDir(temp); }
    }

    // T-C1: Process-scoped single executor + lease renewal + Leave->Rejoin reuse + process exit replacement
    [SupportedOSPlatform("windows")]
    private static async Task TC1_ProcessScopedExecutorSurvivesLeaveRejoinRenewsLeaseAndReplacesOnExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("tc1");
        try
        {
            var localParty1 = Guid.NewGuid();
            var localParty2 = Guid.NewGuid();
            var creation1 = DateTime.UtcNow.ToFileTimeUtc() - 20_000_000L;
            var creation2 = DateTime.UtcNow.ToFileTimeUtc() - 5_000_000L;
            await using var pipe1 = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty1, isLeader: true, ct: ct, simulatedPid: 41001, simulatedCreation: creation1);
            await using var pipe2 = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 2, localParty2, isLeader: true, ct: ct, simulatedPid: pipe1.SimulatedPid, simulatedCreation: creation2);

            var activeIdentity = new ForgeProcessIdentity(pipe1.SimulatedPid, pipe1.SimulatedCreation, LeaderXuid);
            var verifier = new MutableFakeVerifier(() => activeIdentity);
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);
            var inviteUri = start.Host!.ActiveInviteUri!;

            var usePipe2 = false;
            var clock = new LeaveTestClock();
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TimeProvider: clock,
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(200),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                LobbyLeaseRenewalInterval: TimeSpan.FromMilliseconds(80),
                ForgeSessionLauncher: (_, _) => Task.FromResult(usePipe2 ? pipe2.CreateLaunchResult() : pipe1.CreateLaunchResult())));

            // 1. Launch Solo Forge -> single process-scoped executor starts ONCE (controller N1, StartCount == 1)
            var solo = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "tc1-solo", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu)));
            TestAssert.True(solo.Ok, $"Solo launch ok: {solo.Error?.Code}");

            await WaitUntilAsync(() =>
                agent.Snapshot.Agent?.LocalServiceReady == true &&
                agent.NativeLoopControllerInstanceId > 0, ct, "Solo LocalServiceReady");
            var controller1 = agent.NativeLoopControllerInstanceId;
            TestAssert.Equal(1, agent.NativeLoopStartCount, "Native loop started exactly once on Solo launch");

            // Advance pipe1 mailbox cursor before joining room to prove process2 will NOT inherit pipe1's cursor.
            pipe1.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{localParty1:D}/join", "JoinLobbyRequest",
                ForgeJoinCodec.EncodeJoinRequest(new JoinRequest()));
            await WaitUntilAsync(() => agent.NativeLoopMailboxCursor >= 1, ct, "pipe1 mailbox cursor advanced");
            var pipe1CursorBeforeRoom = agent.NativeLoopMailboxCursor;

            // 2. Join room + enter lobby -> SAME controller N1, StartCount STILL 1, lease renews while idle!
            var j1 = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-j1", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri, CoopJoin: new CoopJoinRequest("Leader")));
            TestAssert.True(j1.Ok, $"Join 1 failed: {j1.Error?.Code} {j1.Error?.Message}");
            var ls1 = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-ls1", ControlCommands.JoinLeaderSquad));
            TestAssert.True(ls1.Ok, $"JoinLeaderSquad 1 failed: {ls1.Error?.Code} {ls1.Error?.Message}");

            await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "Entered InRoomLobby 1");
            TestAssert.Equal(controller1, agent.NativeLoopControllerInstanceId, "Same process-scoped controller across room join");
            TestAssert.Equal(1, agent.NativeLoopStartCount, "Single executor NOT restarted on room join");

            var sharedParty = host.ActiveSharedPartyGuid;
            var roomUploadsAtEntry = pipe1.SnapshotLobbyGrantDetails().Count(g => g.PartyGuid == sharedParty && g.Scope == CoopNativeFrames.LobbyGrantUploadFlag);
            await WaitUntilAsync(() =>
                pipe1.SnapshotLobbyGrantDetails().Count(g => g.PartyGuid == sharedParty && g.Scope == CoopNativeFrames.LobbyGrantUploadFlag) >= roomUploadsAtEntry + 2,
                ct, "Action 27 RoomBound lease renewed periodically on single executor");

            // 3. LeaveCoopRoom -> transitions to LocalStandby WITHOUT restarting nativeLoopWorker!
            var uploadsBeforeLeave = pipe1.SnapshotLobbyGrantDetails().Count;
            var nativeSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipe1.HoldAction36Completion = true;
            pipe1.OnAction36Held = () => nativeSubmitted.TrySetResult();
            var leaveTask = agent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-leave", ControlCommands.LeaveCoopRoom));
            await nativeSubmitted.Task.WaitAsync(ct);
            var stopped = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-stop-room-a", ControlCommands.StopHost)).WaitAsync(ct);
            TestAssert.True(stopped.Ok, $"Room A stopped while its native leave was still in flight: {stopped.Error?.Code}");
            var next = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);
            var nextInvite = next.Host!.ActiveInviteUri!;
            var nextRoom = next.Host.Room!;
            TestAssert.True(nextRoom.RoomId != start.Host!.Room!.RoomId && nextRoom.RoomGeneration > start.Host.Room.RoomGeneration,
                "Room B has a distinct, later host identity before room A's native action finishes");
            TestAssert.True(host.ActiveSharedPartyGuid != sharedParty, "Room B has its own shared party");
            var nextSharedParty = host.ActiveSharedPartyGuid;
            var rejoinRequest = new ControlRequest("tc1-j2", ControlCommands.JoinCoopRoom,
                InviteUri: nextInvite, CoopJoin: new CoopJoinRequest("Leader"));
            var staleLeaveBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);
            pipe1.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{sharedParty:D}", "LeaveLobby", staleLeaveBody);
            var staleLeaveSequence = pipe1.CurrentMailboxSequence;
            clock.Advance(TimeSpan.FromSeconds(15));
            TestAssert.True(clock.DeadlineFired, "The leave's 15-second request token really expired");
            var duplicate = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-duplicate-leave", ControlCommands.LeaveCoopRoom));
            TestAssert.Equal("CLEANUP_IN_PROGRESS", duplicate.Error?.Code, "A submitted native leave owns cleanup past the request deadline");
            TestAssert.True(!leaveTask.IsCompleted && agent.Snapshot.Agent?.CleanupInProgress == true,
                "No cleanup completion while Action 36 is pending");
            var rejectsNewRoom = await agent.RequestAsync(Guid.NewGuid(), rejoinRequest with { RequestId = "tc1-j2-early" }).WaitAsync(ct);
            TestAssert.Equal("COOP_SESSION_ACTIVE", rejectsNewRoom.Error?.Code, "Room B cannot stage against room A's pending native leave");
            TestAssert.True(agent.NativeLoopMailboxCursor < staleLeaveSequence,
                "Room A's Action 28 packet stays queued while its native teardown owns the executor");
            clock.Advance(TimeSpan.FromSeconds(29));
            pipe1.CompleteHeldAction36(executed: true);
            var leave = await leaveTask.WaitAsync(ct);
            TestAssert.True(leave.Ok, $"Leave accepted: {leave.Error?.Code}");
            await WaitUntilAsync(() =>
                agent.CurrentCoopPhase == CoopClientPhase.LocalStandby &&
                agent.Snapshot.Agent?.CleanupInProgress == false &&
                pipe1.CurrentPartyGuid != sharedParty,
                ct, "Returned to fresh LocalStandby party");

            TestAssert.Equal(controller1, agent.NativeLoopControllerInstanceId, "Same process-scoped controller survived LeaveCoopRoom");
            TestAssert.Equal(1, agent.NativeLoopStartCount, "Single executor NOT restarted on LeaveCoopRoom");
            var leaveUploads = pipe1.SnapshotLobbyGrantDetails().Skip(uploadsBeforeLeave).ToArray();
            TestAssert.True(!leaveUploads.Any(u => u.PartyGuid == sharedParty && u.Scope == CoopNativeFrames.LobbyGrantLocalStandbyFlag),
                "No stale LocalStandby grant ever uploaded onto retired SharedPartyGuid");
            var standbyUploads = leaveUploads.Where(u => u.PartyGuid == pipe1.CurrentPartyGuid &&
                u.Scope == CoopNativeFrames.LobbyGrantLocalStandbyFlag).ToArray();
            TestAssert.True(standbyUploads.Length != 0, "The completed leave published the new local standby identity");

            // 4. Enter the next host generation on the same process-scoped executor.
            var rejoin = await agent.RequestAsync(Guid.NewGuid(), rejoinRequest);
            TestAssert.True(rejoin.Ok, $"Rejoin failed: {rejoin.Error?.Code} {rejoin.Error?.Message}");
            var ls2 = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-ls2", ControlCommands.JoinLeaderSquad));
            TestAssert.True(ls2.Ok, $"JoinLeaderSquad 2 failed: {ls2.Error?.Code} {ls2.Error?.Message}");
            await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                agent.NativeLoopMailboxCursor >= staleLeaveSequence, ct, "Entered Room B and drained the retired packet");
            pipe1.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{sharedParty:D}", "LeaveLobby", staleLeaveBody);
            var staleAfterJoinSequence = pipe1.CurrentMailboxSequence;
            await WaitUntilAsync(() => agent.NativeLoopMailboxCursor >= staleAfterJoinSequence, ct,
                "Drained another room A packet after room B became active");
            TestAssert.True(agent.Snapshot.Agent?.JoinedRoom?.RoomId == nextRoom.RoomId &&
                agent.Snapshot.Agent?.JoinedRoom?.RoomGeneration == nextRoom.RoomGeneration && pipe1.CurrentPartyGuid == nextSharedParty,
                "The packet from retired room A cannot evict or change room B");
            TestAssert.Equal(controller1, agent.NativeLoopControllerInstanceId, "Same process-scoped controller across Leave->Rejoin");
            TestAssert.Equal(1, agent.NativeLoopStartCount, "Single executor NOT restarted on Rejoin");

            // 5. A new creation reuses the old PID after exit, but gets a new controller and a fresh mailbox cursor.
            pipe1.SimulateProcessExit();
            await WaitUntilAsync(() =>
                agent.CurrentCoopPhase == CoopClientPhase.StagedWaiting &&
                agent.NativeLoopControllerInstanceId == 0,
                ct, "Process exit tore down controller N1");

            usePipe2 = true;
            activeIdentity = new ForgeProcessIdentity(pipe2.SimulatedPid, pipe2.SimulatedCreation, LeaderXuid);
            TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc1-ls3", ControlCommands.JoinLeaderSquad))).Ok, "Relaunch JoinLeaderSquad");
            await WaitUntilAsync(() =>
                agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                pipe2.CurrentPartyGuid == nextSharedParty,
                ct, "Process 2 entered InRoomLobby");

            TestAssert.True(agent.NativeLoopControllerInstanceId != 0 && agent.NativeLoopControllerInstanceId != controller1,
                $"Process 2 allocated a brand-new NativeLoopController (old={controller1}, new={agent.NativeLoopControllerInstanceId})");
            TestAssert.Equal(2, agent.NativeLoopStartCount, "Native loop started once per distinct Forge process");
            var pipe2Offsets = pipe2.SnapshotAction28AfterOffsets();
            TestAssert.True(pipe2Offsets.Count > 0 && pipe2Offsets[0] == 0,
                $"Process 2 started Action 28 reads from fresh cursor 0 (first={pipe2Offsets.FirstOrDefault()}, pipe1Cursor={pipe1CursorBeforeRoom})");

            var secondLeaveSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipe2.HoldAction36Completion = true;
            pipe2.OnAction36Held = secondLeaveSubmitted.SetResult;
            var leaveOnDisconnectedPipe = agent.RequestAsync(Guid.NewGuid(),
                new ControlRequest("tc1-leave-pipe-disconnect", ControlCommands.LeaveCoopRoom));
            await secondLeaveSubmitted.Task.WaitAsync(ct);
            pipe2.DisconnectNativePipe();
            var left = await leaveOnDisconnectedPipe.WaitAsync(ct);
            TestAssert.True(left is { Ok: true, Agent.JoinedRoom: null, Agent.CleanupInProgress: false },
                "The control room closes despite an unconfirmed physical return");

            var shutdown = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "tc1-shutdown-before-exit", ControlCommands.Shutdown)).WaitAsync(ct);
            TestAssert.Equal("CLEANUP_FAILED", shutdown.Error?.Code,
                "Shutdown cannot complete while the original Forge process is still alive and leave is unconfirmed");
            var cleanupAfterExit = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
            agent.SnapshotChanged += push =>
            {
                if (push.OperationRequestId == "tc1-shutdown-before-exit" && push.Agent?.AttachedForgePid == 0 &&
                    push.EventKind is "CleanupFailed" or "CleanupCompleted")
                    cleanupAfterExit.TrySetResult(push);
            };
            pipe2.SimulateProcessExit();
            var retriedCleanup = await cleanupAfterExit.Task.WaitAsync(ct);
            TestAssert.Equal("CleanupCompleted", retriedCleanup.EventKind,
                "The exact process exit must replace the stale shutdown guard with actual cleanup");
            await WaitUntilAsync(() => agent.Snapshot.Agent is
                { AttachedForgePid: 0, OperationActive: false, CleanupInProgress: false, ActivePartyGuid: null }, ct,
                "Shutdown retry released the exclusive slot after physical exit and resource drain");
            var stoppedAgent = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "tc1-shutdown-after-exit", ControlCommands.Shutdown)).WaitAsync(ct);
            TestAssert.True(stoppedAgent is { Ok: true, Agent.Phase: "Stopped" },
                "A subsequent Shutdown can reach Stopped after the observed Forge exit");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ShutdownRechecksOriginalLeaveWithoutReplayingNativeSwitch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var temp = CreateTempDir("shutdown-leave");
        try
        {
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var identity = new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid);
            var (tcp, udp) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcp, udp, new FakeMatchBackend(), new TmsStore(Path.Combine(temp, "host")),
                new MutableFakeVerifier(() => identity));
            var started = await StartHostAsync(host, tcp, udp, ct, localLeaderHosted: false);
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(temp, "agent"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult())));
            try
            {
                await JoinAndEnterRoomLobbyAsync(agent, host, pipe, started.Host!.ActiveInviteUri!, "shutdown-leave", ct);
                var roomParty = host.ActiveSharedPartyGuid;
                pipe.FailObservationOfGrantedStandby = true;
                var reportedKick = false;
                agent.SnapshotChanged += push => reportedKick |= push.Agent?.LastError?.Code == "COOP_KICKED";
                var hostStopped = await host.RequestAsync(Guid.NewGuid(), new("stop-host", ControlCommands.Shutdown)).WaitAsync(ct);
                TestAssert.True(hostStopped is { Ok: true, Host.Phase: "Stopped" }, "Host shutdown triggered auto-leave");
                await WaitUntilAsync(() => agent.Snapshot.Agent is { JoinedRoom: null, CleanupInProgress: false },
                    ct, "The logical room closed despite the failed native observation");
                TestAssert.True(!reportedKick && !agent.IsCoopReconnecting, "Orderly host shutdown cleared the room without a kick or reconnect");
                TestAssert.True(pipe.CurrentPartyGuid != roomParty, "Native leave already switched parties");

                var first = await agent.RequestAsync(Guid.NewGuid(), new("stop-agent-first", ControlCommands.Shutdown)).WaitAsync(ct);
                TestAssert.True(first is { Error.Code: "CLEANUP_FAILED", Agent.CleanupInProgress: true },
                    "A live process with unavailable native confirmation must retain its cleanup slot");
                var submittedBeforeRetry = pipe.SnapshotEvents().Count(e => e == $"Action36:Join:{roomParty:D}");
                TestAssert.Equal(1, submittedBeforeRetry, "Exactly one native leave was submitted");

                pipe.FailObservationOfGrantedStandby = false;
                var stopped = await agent.RequestAsync(Guid.NewGuid(), new("stop-agent-retry", ControlCommands.Shutdown)).WaitAsync(ct);
                TestAssert.True(stopped is { Ok: true, Agent.Phase: "Stopped", Agent.CleanupInProgress: false },
                    $"Shutdown must confirm the original leave while Forge is live: {stopped.Error}");
                TestAssert.Equal(submittedBeforeRetry, pipe.SnapshotEvents().Count(e => e == $"Action36:Join:{roomParty:D}"),
                    "Reconciliation must not submit a second Action 36");
            }
            finally
            {
                pipe.SimulateProcessExit();
            }
        }
        finally { CleanupTempDir(temp); }
    }

    // T-C2: Finite switch action + continuous pump + Action 35 source lease + same-admission retry + mid-switch cancel
    [SupportedOSPlatform("windows")]
    private static async Task TC2_FiniteRoomSwitchPumpsUntilConnectedRetriesSameAdmissionAndCancelsCleanly()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("tc2");
        try
        {
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct, simulatedPid: 42001);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct, simulatedPid: 42002);
            leaderPipe.RequirePopulatedRosterToConnectOnSwitch = true;
            guestPipe.RequirePopulatedRosterToConnectOnSwitch = true;

            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var inviteUri = start.Host!.ActiveInviteUri!;
            var parsed = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            var roomId = start.Host.Room!.RoomId;
            var roomGen = start.Host.RoomGeneration;
            var hostTcp = start.Host.Room.AdvertisedTcpEndpoint;

            await using var leaderAgent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(200),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            await using var guestAgent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "guest-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(200),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(guestPipe.CreateLaunchResult())));

            // 1. Leader joins with RequirePopulatedRosterToConnectOnSwitch=true -> finite switch action keeps Action 35 source lease
            //    and continuously pumps Action 28/27 until CoreLobby flips Connected=true on the SINGLE executor!
            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-jl", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: parsed.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)))).Ok, "Leader staged");
            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-lsl", ControlCommands.JoinLeaderSquad))).Ok, "Leader join squad");
            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                leaderPipe.CoreLobbyConnected &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Leader converged via finite switch action + continuous Action 28/27 pump");
            TestAssert.Equal(1, leaderAgent.NativeLoopStartCount, "Leader ran switch and continuous pump on single executor");

            var leaderEvents = leaderPipe.SnapshotEvents();
            var idxA35 = FindIndex(leaderEvents, static e => e.StartsWith("Action35:Issue:", StringComparison.Ordinal));
            var idxA36 = FindIndex(leaderEvents, static e => e.StartsWith("Action36:Join:", StringComparison.Ordinal));
            var idxSwitched = FindIndex(leaderEvents, static e => e.StartsWith("CoreLobby:Switched:", StringComparison.Ordinal));
            TestAssert.True(idxA35 >= 0 && idxA36 > idxA35 && idxSwitched > idxA36,
                $"Action 35 source lease held through Action 36 answer before target switch (events={string.Join(",", leaderEvents)})");

            // 2. Guest joins staging, then encounters Action 35 failure mid-switch -> reverts to StagedWaiting ->
            //    retries JoinLeaderSquad under the EXACT SAME AdmissionGeneration and succeeds!
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-jg", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri, CoopJoin: new CoopJoinRequest("Guest")))).Ok, "Guest staged");
            var admissionBeforeRetry = host.Snapshot.Host!.Room!.AdmissionGeneration;

            guestPipe.FailNextAction35Issue = true;
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-lsg-fail", ControlCommands.JoinLeaderSquad))).Ok, "Guest attempt 1 accepted");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.StagedWaiting &&
                guestAgent.Snapshot.Agent?.LastError?.Code == "COOP_JOIN_HANDLE_ISSUE_FAILED",
                ct, () => $"Guest reverted to StagedWaiting on Action 35 failure (phase={guestAgent.CurrentCoopPhase}, err={guestAgent.Snapshot.Agent?.LastError?.Code})");

            var guestController = guestAgent.NativeLoopControllerInstanceId;
            TestAssert.True(guestController > 0 && guestAgent.NativeLoopStartCount == 1, "Guest single executor active after failed switch");
            TestAssert.Equal(admissionBeforeRetry, host.Snapshot.Host!.Room!.AdmissionGeneration, "Same AdmissionGeneration before retry");

            // Retry under the SAME AdmissionGeneration -> succeeds!
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-lsg-retry", ControlCommands.JoinLeaderSquad))).Ok, "Guest retry accepted");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guestPipe.CoreLobbyConnected &&
                guestPipe.CurrentPartyGuid == host.ActiveSharedPartyGuid,
                ct, "Guest retry under SAME AdmissionGeneration converged into InRoomLobby");
            TestAssert.Equal(admissionBeforeRetry, host.Snapshot.Host!.Room!.AdmissionGeneration, "AdmissionGeneration remained unchanged");
            TestAssert.Equal(guestController, guestAgent.NativeLoopControllerInstanceId, "Guest kept same process-scoped controller");
            TestAssert.Equal(1, guestAgent.NativeLoopStartCount, "Guest never restarted executor on retry");

            // 3. Mid-switch cancellation: Leave -> Rejoin -> HoldAction36Completion so switch is mid-flight -> LeaveCoopRoom aborts cleanly!
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-leave1", ControlCommands.LeaveCoopRoom))).Ok, "Guest leave 1");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.LocalStandby &&
                guestAgent.Snapshot.Agent?.CleanupInProgress == false,
                ct, "Guest returned to LocalStandby before mid-switch cancel test");

            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-jg2", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri, CoopJoin: new CoopJoinRequest("Guest")))).Ok, "Guest staged 2");
            guestPipe.HoldAction36Completion = true;
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-lsg-held", ControlCommands.JoinLeaderSquad))).Ok, "Guest switch started");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.SwitchingToRoom &&
                guestPipe.SnapshotEvents().Any(static e => e.StartsWith("Action36:Held:", StringComparison.Ordinal)),
                ct, "Guest entered mid-flight Action 36 switch");

            // A voluntary leave cancels the owner, but cannot release it while Action 36 is pending.
            var leavePending = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc2-leave-cancel", ControlCommands.LeaveCoopRoom));
            TestAssert.Equal(CommandOutcomeKind.AcceptedPending, leavePending.Outcome, "Mid-switch leave accepted");
            TestAssert.True(guestAgent.Snapshot.Agent is { CleanupInProgress: true, OperationActive: true },
                "The join still owns the switch while native Action 36 can complete.");
            guestPipe.CompleteHeldAction36(executed: true);
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.LocalStandby &&
                guestAgent.Snapshot.Agent?.CleanupInProgress == false,
                ct, "Mid-switch cancel completed cleanly to LocalStandby");

            TestAssert.Equal(guestController, guestAgent.NativeLoopControllerInstanceId, "Mid-switch cancel preserved process-scoped controller");
            TestAssert.Equal(1, guestAgent.NativeLoopStartCount, "Mid-switch cancel never restarted process-scoped executor");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    // T-C3: Early bootstrap handoff + TLS brief reconnect grace window + retired room LeaveLobby + uncertain submit
    [SupportedOSPlatform("windows")]
    private static async Task TC3_TlsReconnectGraceEarlyBootstrapRetiredLeaveAndUncertainSubmit()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("tc3");
        try
        {
            var leaderLocalParty = Guid.NewGuid();
            var guestLocalParty = Guid.NewGuid();
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, leaderLocalParty, isLeader: true, ct: ct, simulatedPid: 43001);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, guestLocalParty, isLeader: false, ct: ct, simulatedPid: 43002);

            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var localLanIp = FindLocalUnicastIpv4()
                ?? throw new InvalidOperationException("No active non-loopback IPv4 interface available for domain reconnect test.");
            var net = new CoopNetworkOptions("0.0.0.0", tcpPort, $"coop-tc3.test:{tcpPort}", $"{localLanIp}:{udpPort}");
            var opts = new CoopRoomOptions(net, @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: true, ReusableInvite: true);
            var start = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("tc3-host", ControlCommands.StartHost, RoomOptions: opts)).WaitAsync(ct);
            TestAssert.True(start.Ok && start.Host?.ActiveInviteUri is not null, $"Host started: {start.Error?.Code}");

            var inviteUri = start.Host!.ActiveInviteUri!;
            var parsed = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            var roomId = start.Host.Room!.RoomId;
            var roomGen = start.Host.RoomGeneration;

            // Controllable DNS resolver for guest reconnect gating (resolves to valid unicast IPv4).
            var allowGuestConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            allowGuestConnect.TrySetResult(true);
            var leaderResolver = new EndpointResolver((_, _) => Task.FromResult(new[] { localLanIp }));
            var guestResolver = new EndpointResolver(async (_, token) =>
            {
                await Volatile.Read(ref allowGuestConnect).Task.WaitAsync(token).ConfigureAwait(false);
                return [localLanIp];
            });

            // 1. Early bootstrap Action 28 entries handoff: seq=1 delivered once via InitialMailboxEntries, cursor starts at 1!
            var earlyJoinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest());
            var earlyEntry = new SubmittedMailboxEntry(
                1, 1, 100, 2, $"/h5pc/lobbies/{guestLocalParty:D}/join", "JoinLobbyRequest", earlyJoinBody);
            // Also seed seq=1 in guestPipe so if cursor wrongly started at 0, Action 28 would re-read it!
            guestPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{guestLocalParty:D}/join", "JoinLobbyRequest", earlyJoinBody);

            await using var leaderAgent = new ForgeAgentActor(new ForgeAgentOptions(
                EndpointResolver: leaderResolver,
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(200),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            await using var guestAgent = new ForgeAgentActor(new ForgeAgentOptions(
                EndpointResolver: guestResolver,
                TmsLocalRoot: Path.Combine(tempDir, "guest-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(200),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                LobbyLeaseRenewalInterval: TimeSpan.FromMilliseconds(70),
                ReconnectGraceWindow: TimeSpan.FromSeconds(10),
                ReconnectRetryInterval: TimeSpan.FromMilliseconds(35),
                ForgeSessionLauncher: (_, _) => Task.FromResult(guestPipe.CreateLaunchResult(
                    initialMailboxCursor: 1,
                    initialMailboxEntries: [earlyEntry]))));

            var guestSolo = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "tc3-guest-solo", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu)));
            TestAssert.True(guestSolo.Ok, $"Guest solo launch ok: {guestSolo.Error?.Code}");

            await WaitUntilAsync(() =>
                guestAgent.Snapshot.Agent?.LocalServiceReady == true &&
                guestPipe.SnapshotAction28AfterOffsets().Count > 0,
                ct, "Guest LocalStandby ready with early bootstrap entries");

            TestAssert.Equal(1UL, guestAgent.NativeLoopMailboxCursor, "Bootstrap MailboxCursor=1 preserved");
            TestAssert.True(guestPipe.SnapshotAction28AfterOffsets().All(static off => off >= 1),
                $"Action 28 reads started at >= 1 (never double-read seq 1; first={guestPipe.SnapshotAction28AfterOffsets().FirstOrDefault()})");
            var localSnapAfterBootstrap = ForgeLobbyCodec.DecodeLobbySessionParameters(guestAgent.LocalLobby.ProjectSnapshotBytes());
            TestAssert.True(localSnapAfterBootstrap.ArenaHoppers is { Hoppers.Count: 1 },
                "Early bootstrap JoinLobbyRequest applied once to LocalLobbyState");

            // Bring both Leader and Guest into InRoomLobby.
            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc3-jl", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: $"127.0.0.1:{tcpPort}", LocalHostFingerprint: parsed.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)))).Ok, "Leader staged");
            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc3-lsl", ControlCommands.JoinLeaderSquad))).Ok, "Leader join squad");
            await WaitUntilAsync(() => leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby && host.Snapshot.Host?.Room?.LeaderLobbyReady == true, ct, "Leader ready");

            var guestJoinReply = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc3-jg", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri, CoopJoin: new CoopJoinRequest("Guest")));
            TestAssert.True(guestJoinReply.Ok, $"Guest staged failed: {guestJoinReply.Error?.Code} {guestJoinReply.Error?.Message}");
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc3-lsg", ControlCommands.JoinLeaderSquad))).Ok, "Guest join squad");
            await WaitUntilAsync(() => guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "Guest InRoomLobby");

            var sharedParty = host.ActiveSharedPartyGuid;

            // 2. TLS brief reconnect grace window:
            //    Hold reconnect gate -> abort Guest TLS -> verify RoomBound Action 27 renewal continues WITHOUT LocalStandby overwrite,
            //    and SharedParty mailbox command is HELD (never misrouted to LocalLobbyState), then drained after TLS rebinds!
            var reconnectGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref allowGuestConnect, reconnectGate);

            var uploadsBeforeDrop = guestPipe.SnapshotLobbyGrantDetails().Count;
            var cursorBeforeDrop = guestAgent.NativeLoopMailboxCursor;
            TestAssert.True(await host.AbortSeatConnectionAsync(slot: 1, ct), "Aborted guest TLS for reconnect grace test");
            await WaitUntilAsync(() => guestAgent.IsCoopReconnecting, ct, "Guest entered TLS reconnect grace window");

            // Enqueue a SharedParty command while TLS is reconnecting!
            var duringReconnectBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest());
            guestPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{sharedParty:D}/members", "i343.NetProtocol.LobbyService.JoinLobbyRequest", duringReconnectBody);
            var queuedDuringReconnectSeq = guestPipe.CurrentMailboxSequence;

            // Wait for at least 2 Action 27 lease renewals DURING reconnect grace!
            await WaitUntilAsync(() =>
                guestPipe.SnapshotLobbyGrantDetails().Skip(uploadsBeforeDrop).Count() >= 2,
                ct, "Action 27 lease renewed while TLS reconnecting");

            var uploadsDuringReconnect = guestPipe.SnapshotLobbyGrantDetails().Skip(uploadsBeforeDrop).ToArray();
            TestAssert.True(uploadsDuringReconnect.All(u =>
                    u.PartyGuid == sharedParty && u.Scope == CoopNativeFrames.LobbyGrantUploadFlag),
                $"All Action 27 uploads during TLS reconnect kept RoomBound scope on SharedPartyGuid (count={uploadsDuringReconnect.Length})");
            TestAssert.True(guestAgent.NativeLoopMailboxCursor < queuedDuringReconnectSeq,
                $"Action 28 held during TLS reconnect (cursor={guestAgent.NativeLoopMailboxCursor}, queued={queuedDuringReconnectSeq})");
            TestAssert.Equal(guestLocalParty, guestAgent.LocalLobby.PartyGuid, "LocalLobbyState untouched by SharedParty command during reconnect");

            // Release reconnect gate -> TLS rebinds -> held SharedParty mailbox command drains cleanly!
            reconnectGate.TrySetResult(true);
            await WaitUntilAsync(() =>
                !guestAgent.IsCoopReconnecting &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guestAgent.NativeLoopMailboxCursor >= queuedDuringReconnectSeq,
                ct, "Guest TLS rebound and drained held SharedParty mailbox entry");

            // 3. Uncertain submit (lost ACK):
            //    When Action 28 returns a batch and TLS drops before SubmitMailboxAsync receives ACK,
            //    controller.MailboxCursor MUST already have advanced to batch.NextSequence and MUST NOT rewind/replay after rebind!
            var abortedOnBatch = 0;
            guestPipe.OnAction28BatchReturned = seq =>
            {
                if (Interlocked.Exchange(ref abortedOnBatch, 1) == 0)
                {
                    _ = host.AbortSeatConnectionAsync(slot: 1, CancellationToken.None);
                }
            };
            guestPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{sharedParty:D}/members", "i343.NetProtocol.LobbyService.JoinLobbyRequest", duringReconnectBody);
            var uncertainSeq = guestPipe.CurrentMailboxSequence;

            await WaitUntilAsync(() => Volatile.Read(ref abortedOnBatch) == 1 && guestAgent.NativeLoopMailboxCursor >= uncertainSeq,
                ct, "Cursor advanced before SubmitMailbox RPC on lost-ACK disconnect");
            guestPipe.OnAction28BatchReturned = null;

            await WaitUntilAsync(() =>
                !guestAgent.IsCoopReconnecting &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Seats.FirstOrDefault(s => s.Slot == 1)?.TcpConnected == true,
                ct, "Guest recovered after uncertain-submit TLS drop");
            var a28CountAfterRebind = guestPipe.SnapshotAction28AfterOffsets().Count;
            await WaitUntilAsync(() => guestPipe.SnapshotAction28AfterOffsets().Count > a28CountAfterRebind,
                ct, "Native loop executed post-rebind Action 28 poll");
            TestAssert.True(guestAgent.NativeLoopMailboxCursor >= uncertainSeq,
                $"Uncertain submit cursor never rewound after reconnect (cursor={guestAgent.NativeLoopMailboxCursor}, seq={uncertainSeq})");
            var offsetsAfterUncertain = guestPipe.SnapshotAction28AfterOffsets();
            TestAssert.True(offsetsAfterUncertain.Last() >= uncertainSeq,
                $"Subsequent Action 28 reads did NOT replay seq={uncertainSeq} (lastAfter={offsetsAfterUncertain.Last()})");

            // 4. Retired room LeaveLobby never replays into new LocalStandby scope!
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("tc3-leave", ControlCommands.LeaveCoopRoom))).Ok, "Guest leave");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.LocalStandby &&
                guestAgent.Snapshot.Agent?.CleanupInProgress == false &&
                guestAgent.LocalLobby.HasActiveParty,
                ct, "Guest back in LocalStandby");

            var standbyParty = guestAgent.LocalLobby.PartyGuid;
            TestAssert.True(standbyParty != Guid.Empty && standbyParty != sharedParty, "Guest holds fresh LocalStandby party");
            var staleLeaveBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);
            guestPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{sharedParty:D}", "LeaveLobby", staleLeaveBody);
            var staleLeaveSeq = guestPipe.CurrentMailboxSequence;
            await WaitUntilAsync(() => guestAgent.NativeLoopMailboxCursor >= staleLeaveSeq, ct, "Drained stale retired room LeaveLobby");

            TestAssert.True(guestAgent.LocalLobby.HasActiveParty && guestAgent.LocalLobby.PartyGuid == standbyParty,
                "Retired room LeaveLobby ignored by LocalLobbyState");
            TestAssert.True(!guestAgent.LocalLobby.LeaveObserved,
                "Retired room LeaveLobby did NOT mark LocalLobbyState.LeaveObserved");

            guestPipe.SimulateEnterOfflineLobby();
            await WaitUntilAsync(() => !guestAgent.LocalLobby.HasActiveParty, ct, "OfflineLobby cleared the local Party");
            var grantsBeforeLateLeave = guestPipe.SnapshotLobbyGrantDetails().Count;
            guestPipe.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{standbyParty:D}",
                "i343.NetProtocol.LobbyService.LeaveLobby", staleLeaveBody);
            var lateLocalLeaveSeq = guestPipe.CurrentMailboxSequence;
            await WaitUntilAsync(() => guestPipe.SnapshotAction28AfterOffsets().LastOrDefault() >= lateLocalLeaveSeq,
                ct, "Advanced Action 28 beyond the stale local LeaveLobby");
            TestAssert.True(!guestAgent.LocalLobby.HasActiveParty && guestPipe.SnapshotLobbyGrantDetails().Count == grantsBeforeLateLeave,
                "Late local LeaveLobby did not bind the retired local Party or upload a grant");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static int FindIndex<T>(IReadOnlyList<T> items, Predicate<T> match)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (match(items[i])) return i;
        }
        return -1;
    }

    // T-H1 (CC-06 / M31): Complete resource-group handoff ownership across Leave, new match, failed delivery, and shutdown
    [SupportedOSPlatform("windows")]
    private static async Task TH1_HandoffResourceGroupOwnershipAcrossLeaveNewMatchFailedPostAndShutdown()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var tempDir = CreateTempDir("th1");
        try
        {
            // --- Sub-case A: Post-ACK Leave -> HandoffArmedEvent rejected by Actor -> FULL exact tuple disarmed (Endpoint + Grant + Relay) ---
            {
                var localParty = Guid.NewGuid();
                await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct, simulatedPid: 44001);
                var identity = new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid);
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts(); // udpPort != 1343 forces a real ClientUdpRelay!
                await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "tms-a")), new FakeVerifier(identity));
                var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);

                var beforeAdoption = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releasePostGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                    TmsLocalRoot: Path.Combine(tempDir, "agent-tms-a"),
                    ApplyTmsForgeAcl: false,
                    RelayLocalPort: 0,
                    LocalBundleReadyOverride: true,
                    UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                    UdpBurstWindow: TimeSpan.FromMilliseconds(150),
                    NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                    ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult()),
                    OnHandoffBeforeAdopt: async (_, _) =>
                    {
                        // Ignore worker ct so we specifically exercise the pre-ACK late-enqueue -> Actor rejection path!
                        beforeAdoption.TrySetResult();
                        await releasePostGate.Task.ConfigureAwait(false);
                    }));

                await JoinAndEnterRoomLobbyAsync(agent, host, pipe, start.Host!.ActiveInviteUri!, "th1-a", ct);
                TriggerStartCampaignFromPipe(pipe, host.ActiveSharedPartyGuid);

                await beforeAdoption.Task.WaitAsync(ct);
                var phaseBeforeAdoption = host.CurrentRoomPhase;
                TestAssert.True(pipe.BridgeEnabled, "T-H1A: Action 2 bridge armed before Leave");
                TestAssert.True(pipe.ActiveGameGrantLeaseId > 0, "T-H1A: Action 34 grant uploaded before Leave");

                // Trigger LeaveCoopRoom while handoff worker is paused after Action 2 and before Actor ownership acknowledgement.
                var leaveTask = agent.RequestAsync(Guid.NewGuid(), new ControlRequest("th1-a-leave", ControlCommands.LeaveCoopRoom));
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.LeavingToStandby, ct, "T-H1A entered LeavingToStandby");
                releasePostGate.TrySetResult();

                var leaveReply = await leaveTask.WaitAsync(ct);
                TestAssert.True(leaveReply.Ok, $"T-H1A Leave ok: {leaveReply.Error?.Code}");
                TestAssert.Equal(CoopRoomPhase.PreparingMatch, phaseBeforeAdoption, "Host waits for the Actor to accept the armed transport");
                await agent.WaitForCoopBackgroundCleanupAsync().WaitAsync(ct);

                await WaitUntilAsync(() => !pipe.BridgeEnabled && pipe.ActiveGameGrantLeaseId == 0, ct,
                    "T-H1A rejected HandoffArmedEvent disarmed FULL tuple (Action 3 + Action 34 + Relay)");
                TestAssert.True(agent.ActiveRelayLocalPort is null, "T-H1A relay cleared");
                var eventsA = pipe.SnapshotEvents();
                TestAssert.True(eventsA.Any(static e => e.StartsWith("Action3:Disarmed:err=0", StringComparison.Ordinal)),
                    "T-H1A Action 3 exact-tuple disarm executed");
                TestAssert.True(eventsA.Any(static e => e.StartsWith("Action34:Revoke:lease=", StringComparison.Ordinal)),
                    "T-H1A Action 34 exact-lease revoke executed");
            }

            // --- Sub-case B: Stale Match 1 HandoffArmedEvent arrives while Match 2 is active -> ONLY Match 1 disarmed, Match 2 stays 100% intact ---
            {
                var localParty = Guid.NewGuid();
                await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct, simulatedPid: 44002);
                var identity = new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid);
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "tms-b")), new FakeVerifier(identity));
                var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);

                await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                    TmsLocalRoot: Path.Combine(tempDir, "agent-tms-b"),
                    ApplyTmsForgeAcl: false,
                    RelayLocalPort: 0,
                    LocalBundleReadyOverride: true,
                    UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                    UdpBurstWindow: TimeSpan.FromMilliseconds(150),
                    NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                    ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult())));

                await JoinAndEnterRoomLobbyAsync(agent, host, pipe, start.Host!.ActiveInviteUri!, "th1-b", ct);
                TriggerStartCampaignFromPipe(pipe, host.ActiveSharedPartyGuid);
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && agent.ActiveRelayLocalPort is > 0, ct,
                    "T-H1B active match armed");

                var activeLease = pipe.ActiveGameGrantLeaseId;
                var activeRelayPort = agent.ActiveRelayLocalPort!.Value;
                TestAssert.True(pipe.BridgeEnabled && activeLease > 0 && activeRelayPort > 0, "T-H1B active match resources live");

                // Inject a stale Match 99 HandoffArmedEvent carrying its own exact tuple + live ClientUdpRelay.
                var staleRelay = new ClientUdpRelay(new IPEndPoint(IPAddress.Loopback, udpPort), localPort: 0);
                staleRelay.Start();
                var stalePort = staleRelay.LocalPort;
                TestAssert.True(stalePort > 0 && stalePort != activeRelayPort, "T-H1B stale relay started on distinct UDP port");

                var staleResources = new CoopClientCoordinator.ArmedMatchTransport(
                    pipe.Transport,
                    LeaderXuid,
                    pipe.IdentityRevision,
                    new CoopClientCoordinator.ActiveGameGrantState(99UL, activeLease + 500UL, Guid.NewGuid(), 1, "scid", "tpl", "sess", [1, 2, 3]),
                    new CoopClientCoordinator.ArmedBridgeEndpoint(99UL, 555555UL, 777UL, 99),
                    staleRelay,
                    BridgeSequence: 0);
                var stale = new CoopClientCoordinator.HandoffArmedEvent(999UL, 99UL, staleResources, 777UL);
                TestAssert.True(await agent.TryPostCoopEventAsync(stale, ct), "T-H1B stale event enqueued");
                TestAssert.True(!await stale.Adopted.Task.WaitAsync(ct), "T-H1B Actor rejects ownership of stale resources");
                await staleRelay.DisposeAsync();

                // Verify stale relay socket was actually released (can rebind same port immediately) and active match is 100% untouched!
                using (var probeBind = new UdpClient(new IPEndPoint(IPAddress.Loopback, stalePort))) { }
                TestAssert.True(pipe.BridgeEnabled, "T-H1B active match bridge stayed armed");
                TestAssert.Equal(activeLease, pipe.ActiveGameGrantLeaseId, "T-H1B active match grant lease untouched");
                TestAssert.Equal(activeRelayPort, agent.ActiveRelayLocalPort, "T-H1B active match relay untouched");
            }

            // --- Sub-case C: Actor shutdown during pre-ACK handoff + closed-mailbox delivery failure (TryPostCoopEventAsync == false) ---
            {
                var localParty = Guid.NewGuid();
                await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct, simulatedPid: 44003);
                var identity = new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid);
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "tms-c")), new FakeVerifier(identity));
                var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);

                var ackGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var agent = new ForgeAgentActor(new ForgeAgentOptions(
                    TmsLocalRoot: Path.Combine(tempDir, "agent-tms-c"),
                    ApplyTmsForgeAcl: false,
                    RelayLocalPort: 0,
                    LocalBundleReadyOverride: true,
                    UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                    UdpBurstWindow: TimeSpan.FromMilliseconds(150),
                    NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                    ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult()),
                    OnHandoffBeforeAdopt: async (_, _) =>
                    {
                        ackGate.TrySetResult();
                        await releaseGate.Task.ConfigureAwait(false);
                    }));

                await JoinAndEnterRoomLobbyAsync(agent, host, pipe, start.Host!.ActiveInviteUri!, "th1-c", ct);
                TriggerStartCampaignFromPipe(pipe, host.ActiveSharedPartyGuid);
                await ackGate.Task.WaitAsync(ct);

                var disposeTask = agent.DisposeAsync().AsTask();
                releaseGate.TrySetResult();
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(10), ct);

                TestAssert.True(!pipe.BridgeEnabled, "T-H1C bridge disarmed cleanly on shutdown without adoption-TCS deadlock");
                TestAssert.Equal(0UL, pipe.ActiveGameGrantLeaseId, "T-H1C grant revoked cleanly on shutdown");

                // Verify TryPostCoopEventAsync returns false (never silently swallowed!) after actor mailbox is closed.
                var closedProbeRelay = new ClientUdpRelay(new IPEndPoint(IPAddress.Loopback, udpPort), localPort: 0);
                closedProbeRelay.Start();
                try
                {
                    var dummyRes = new CoopClientCoordinator.ArmedMatchTransport(
                        pipe.Transport, LeaderXuid, pipe.IdentityRevision,
                        new CoopClientCoordinator.ActiveGameGrantState(1, 1, Guid.NewGuid(), 1, "s", "t", "n", [1]),
                        new CoopClientCoordinator.ArmedBridgeEndpoint(1, 1, 1, 1),
                        closedProbeRelay, 0);
                    var deliveredAfterClose = await agent.TryPostCoopEventAsync(
                        new CoopClientCoordinator.HandoffArmedEvent(1, 1, dummyRes, 1), ct);
                    TestAssert.True(!deliveredAfterClose, "T-H1C TryPostCoopEventAsync distinguishes ChannelClosed (returns false)");
                }
                finally
                {
                    await closedProbeRelay.DisposeAsync();
                }
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    // T-H2 (CC-06 / M32): Return barrier finally disarms captured old tuple on Leave cancel AND on op 12 fault without touching new match
    [SupportedOSPlatform("windows")]
    private static async Task TH2_PostMatchReturnBarrierFinallyDisarmsCapturedTupleOnCancelAndOp12FaultWithoutTouchingNewMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var tempDir = CreateTempDir("th2");
        try
        {
            // --- Sub-case A: Return barrier latched inside op 12 await -> LeaveCoopRoom cancels -> finally disarms captured old tuple ---
            {
                var localParty = Guid.NewGuid();
                await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct, simulatedPid: 44101);
                var identity = new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid);
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "tms-2a")), new FakeVerifier(identity));
                var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);

                await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                    TmsLocalRoot: Path.Combine(tempDir, "agent-tms-2a"),
                    ApplyTmsForgeAcl: false,
                    RelayLocalPort: 0,
                    LocalBundleReadyOverride: true,
                    UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                    UdpBurstWindow: TimeSpan.FromMilliseconds(150),
                    NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                    PostMatchPollInterval: TimeSpan.FromMilliseconds(25),
                    ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult())));

                await JoinAndEnterRoomLobbyAsync(agent, host, pipe, start.Host!.ActiveInviteUri!, "th2-a", ct);
                TriggerStartCampaignFromPipe(pipe, host.ActiveSharedPartyGuid);
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && agent.ActiveRelayLocalPort is > 0, ct,
                    "T-H2A armed in dedicated match");
                var relayPort = agent.ActiveRelayLocalPort!.Value;

                // Keep op 12 reporting LifecycleState == 3 (in game) and latch the return barrier task inside op 12 polling.
                pipe.Op12LifecycleState = 3;
                var returnEnteredOp12 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var holdOp12Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var latchActive = 1;
                pipe.OnOp12GateAsync = async gateCt =>
                {
                    if (Interlocked.CompareExchange(ref latchActive, 0, 1) == 1)
                    {
                        returnEnteredOp12.TrySetResult();
                        await holdOp12Gate.Task.WaitAsync(gateCt).ConfigureAwait(false);
                    }
                };

                // End match on Host so ClearGame triggers BeginPostMatchReturnBarrierOnActor (which clears actor fields BEFORE return task runs).
                await host.NotifyMatchEndedAsync(start.Host!.RoomGeneration, 1UL, completed: false, reason: "PLAYER_LEFT_MATCH", ct: ct);
                await returnEnteredOp12.Task.WaitAsync(ct);

                // Prove we are genuinely inside the target window: actor fields are already cleared, while native bridge/grant are STILL armed!
                TestAssert.True(agent.ActiveRelayLocalPort is null, "T-H2A actor field cleared before disarm");
                TestAssert.True(pipe.BridgeEnabled && pipe.ActiveGameGrantLeaseId > 0,
                    "T-H2A captured tuple still armed while return task is latched in op 12 await");

                // Now cancel via LeaveCoopRoom (CaptureTeardownSnapshot sees activeMatchTransport == null, so ONLY returnBarrier finally can disarm!)
                var leaveTask = agent.RequestAsync(Guid.NewGuid(), new ControlRequest("th2-a-leave", ControlCommands.LeaveCoopRoom));
                // Release the fake pipe op 12 gate so the cancelled read unwinds immediately into returnBarrier finally.
                holdOp12Gate.TrySetResult();
                var leaveReply = await leaveTask.WaitAsync(ct);
                TestAssert.True(leaveReply.Ok, $"T-H2A Leave completed: {leaveReply.Error?.Code}");

                TestAssert.True(!pipe.BridgeEnabled, "T-H2A finally disarmed captured bridge endpoint despite cleared actor fields");
                TestAssert.Equal(0UL, pipe.ActiveGameGrantLeaseId, "T-H2A finally revoked captured Action 34 grant");
                using (var probeBind = new UdpClient(new IPEndPoint(IPAddress.Loopback, relayPort))) { }
            }

            // --- Sub-case B: Return barrier op 12 throws fault -> finally disarms captured Match 1 tuple cleanly and returns to lobby for Match 2 ---
            {
                var localParty = Guid.NewGuid();
                await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct, simulatedPid: 44102);
                var identity = new ForgeProcessIdentity(pipe.SimulatedPid, pipe.SimulatedCreation, LeaderXuid);
                var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
                await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "tms-2b")), new FakeVerifier(identity));
                var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);

                await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                    TmsLocalRoot: Path.Combine(tempDir, "agent-tms-2b"),
                    ApplyTmsForgeAcl: false,
                    RelayLocalPort: 0,
                    LocalBundleReadyOverride: true,
                    UdpBurstInterval: TimeSpan.FromMilliseconds(25),
                    UdpBurstWindow: TimeSpan.FromMilliseconds(150),
                    NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                    PostMatchPollInterval: TimeSpan.FromMilliseconds(25),
                    ForgeSessionLauncher: (_, _) => Task.FromResult(pipe.CreateLaunchResult())));

                await JoinAndEnterRoomLobbyAsync(agent, host, pipe, start.Host!.ActiveInviteUri!, "th2-b", ct);
                TriggerStartCampaignFromPipe(pipe, host.ActiveSharedPartyGuid);
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && agent.ActiveRelayLocalPort is > 0, ct,
                    "T-H2B Match 1 armed");
                var match1RelayPort = agent.ActiveRelayLocalPort!.Value;

                // Inject an op 12 native error (Error=31) so ReadOp12StatusAsync throws ForgeOperationException BEFORE disarm!
                pipe.Op12LifecycleState = 3;
                pipe.FailNextOp12 = true;
                await host.NotifyMatchEndedAsync(start.Host!.RoomGeneration, 1UL, completed: false, reason: "PLAYER_LEFT_MATCH", ct: ct);

                await WaitUntilAsync(() =>
                    agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                    !pipe.BridgeEnabled &&
                    pipe.ActiveGameGrantLeaseId == 0,
                    ct, "T-H2B op 12 fault still disarmed captured Match 1 tuple via finally and returned to InRoomLobby");
                using (var probeBind = new UdpClient(new IPEndPoint(IPAddress.Loopback, match1RelayPort))) { }
                pipe.Op12LifecycleState = null;
                _ = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("retry-return", ControlCommands.RotateInvite)).WaitAsync(ct);
                await WaitUntilAsync(() => host.Snapshot.Host?.Room?.LeaderLobbyReady == true, ct,
                    "The failed return report was retried after Forge returned");
                TriggerStartCampaignFromPipe(pipe, host.ActiveSharedPartyGuid);
                await WaitUntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && pipe.BridgeEnabled,
                    ct, "M2 is armed before the late M1 completion");
                await agent.PostCoopEventAsync(new CoopClientCoordinator.PostMatchReturnedEvent(1, 1, false, null, 0,
                    new ControlError("LATE_M1", "Late M1 return"), ReportedToHost: false), ct);
                _ = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("read-after-late-return", ControlCommands.QueryStatus))
                    .WaitAsync(ct);
                TestAssert.True(agent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && pipe.BridgeEnabled &&
                    agent.Snapshot.Agent?.LastError?.Code != "LATE_M1", "Late M1 return did not change M2 phase or error");
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task JoinAndEnterRoomLobbyAsync(
        ForgeAgentActor agent, RoomAuthorityActor host, FakeForgeProbePipe pipe, string inviteUri, string tag, CancellationToken ct)
    {
        var j = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest($"{tag}-join", ControlCommands.JoinCoopRoom,
            InviteUri: inviteUri, CoopJoin: new CoopJoinRequest("Leader")));
        TestAssert.True(j.Ok, $"{tag} join ok: {j.Error?.Code}");
        var ls = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest($"{tag}-squad", ControlCommands.JoinLeaderSquad));
        TestAssert.True(ls.Ok, $"{tag} join squad ok: {ls.Error?.Code}");
        await WaitUntilAsync(() =>
            agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
            host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
            ct, $"{tag} InRoomLobby & LeaderLobbyReady");
    }

    [SupportedOSPlatform("windows")]
    private static void TriggerStartCampaignFromPipe(FakeForgeProbePipe pipe, Guid sharedPartyGuid)
    {
        var selectionBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 });
        var startBody = ForgeGameSessionCodec.EncodeStartCampaign(selectionBytes);
        pipe.EnqueueMailboxEntry(2, $"/lobbies/{sharedPartyGuid:D}/start", "StartCampaign", startBody);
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

    private static async Task<ControlReply> StartHostAsync(
        RoomAuthorityActor host, int tcpPort, int udpPort, CancellationToken ct, bool localLeaderHosted = true)
    {
        var net = new CoopNetworkOptions("127.0.0.1", tcpPort, $"127.0.0.1:{tcpPort}", $"127.0.0.1:{udpPort}");
        var opts = new CoopRoomOptions(net, @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: localLeaderHosted, ReusableInvite: true);
        var reply = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("start-host", ControlCommands.StartHost, RoomOptions: opts)).WaitAsync(ct);
        TestAssert.True(reply.Ok && reply.Host?.ActiveInviteUri is not null, $"Host started: {reply.Error?.Code}");
        return reply;
    }

    private static IPAddress? FindLocalUnicastIpv4()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                var ip = ua.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ip.GetAddressBytes();
                if (b[0] is 127 or 0 or >= 224) continue;
                if (b[0] == 169 && b[1] == 254) continue;
                if (b[0] == 198 && b[1] is 18 or 19) continue;
                return ip;
            }
        }
        return null;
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
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-cc-{tag}-{Guid.NewGuid():N}");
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

    private sealed class MutableFakeVerifier(Func<ForgeProcessIdentity> getIdentity) : ILocalForgeIdentityVerifier
    {
        public Task<LocalForgeVerificationResult> VerifyAsync(int pid, long creation, ulong xuid, CancellationToken ct)
        {
            var expected = getIdentity();
            var claimed = new ForgeProcessIdentity(pid, creation, xuid);
            var ok = claimed == expected;
            return Task.FromResult(new LocalForgeVerificationResult(expected, ok ? expected : null, ok ? null : "MISMATCH"));
        }
    }

    private sealed class LeaveTestClock : TimeProvider
    {
        private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(15);
        private long elapsedTimestamp;
        private DeadlineTimer? deadlineTimer;
        internal bool DeadlineFired { get; private set; }

        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref elapsedTimestamp);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != RequestDeadline || period != Timeout.InfiniteTimeSpan)
                return base.CreateTimer(callback, state, dueTime, period);

            var timer = new DeadlineTimer(() => callback(state), GetTimestamp());
            Volatile.Write(ref deadlineTimer, timer);
            return timer;
        }

        internal void Advance(TimeSpan elapsed)
        {
            Interlocked.Add(ref elapsedTimestamp, (long)(elapsed.TotalSeconds * TimestampFrequency));
            var timer = Volatile.Read(ref deadlineTimer);
            if (timer is not null && GetElapsedTime(timer.Start) >= RequestDeadline)
                DeadlineFired |= timer.Fire();
        }

        private sealed class DeadlineTimer(Action expire, long start) : ITimer
        {
            private Action? callback = expire;
            internal long Start { get; } = start;

            internal bool Fire()
            {
                var action = Interlocked.Exchange(ref callback, null);
                action?.Invoke();
                return action is not null;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref callback, null);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeMatchBackend : IMatchBackend
    {
        public Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct) =>
            Task.FromResult(new MatchReadyTicket(
                MatchGeneration: request.MatchGeneration,
                SelectionRevision: 1,
                RunId: $"run-{request.MatchGeneration}",
                DsCreation: 987654321UL,
                GameId16: new string('a', 32),
                GameSessionGrainId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                LobbyActivityId: "11111111-2222-3333-4444-555555555555",
                ReadySinceUtc: DateTimeOffset.UtcNow,
                GameSessionStateBytes: ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState())));

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct) =>
            Task.CompletedTask;

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct) => Task.CompletedTask;
    }
}
