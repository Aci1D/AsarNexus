using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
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

public static class CoopClientCoordinatorSuite
{
    private const ulong LeaderXuid = 2535430000001001UL;
    private const ulong GuestXuid = 2535430000002002UL;

    public static void Register(TestRegistry registry)
    {
        if (!OperatingSystem.IsWindows()) return;
        registry.Add("Coop.ClientCoordinator", "StagingZeroForgeLaunchUdpDegradationTwoBeatAssemblyAndMonotonicFence",
            StagingZeroForgeLaunchUdpDegradationTwoBeatAssemblyAndMonotonicFence);
        registry.Add("Coop.ClientCoordinator", "FourStepHandoffFailureRollbackAndLongDomainRelayStrictOrdering",
            FourStepHandoffFailureRollbackAndLongDomainRelayStrictOrdering);
        registry.Add("Coop.ClientCoordinator", "TrueLeaveSwitchesOffSharedPartyAndRejoinSameInviteSucceeds",
            TrueLeaveSwitchesOffSharedPartyAndRejoinSameInviteSucceeds);
        registry.Add("Coop.ClientCoordinator", "PostMatchClearGameDisarmAndPgcrReturnBarrierBlocksUntilClear",
            PostMatchClearGameDisarmAndPgcrReturnBarrierBlocksUntilClear);
        registry.Add("Coop.ClientCoordinator", nameof(ConsecutiveStartCampaignWhilePostMatchReturnBarrierActiveDrainsPriorDisarmAndArmsCleanly),
            ConsecutiveStartCampaignWhilePostMatchReturnBarrierActiveDrainsPriorDisarmAndArmsCleanly);
        registry.Add("Coop.ClientCoordinator", "TmsClientSyncLarge9_5MiBPullLocalOnlyRecheckAndDirtyPushBack",
            TmsClientSyncLarge9_5MiBPullLocalOnlyRecheckAndDirtyPushBack);
        registry.Add("Coop.ClientCoordinator", "DisarmMatchTransportIsIdempotentAcrossRepeatedAndPartialCalls",
            DisarmMatchTransportIsIdempotentAcrossRepeatedAndPartialCalls);
        registry.Add("Coop.ClientCoordinator", "ForgeRestartResetsBridgeSequenceAndAction1ObserveUsesOffsetZero",
            ForgeRestartResetsBridgeSequenceAndAction1ObserveUsesOffsetZero);
        registry.Add("Coop.ClientCoordinator", "PersistentSquadRestoresThreeDeparturesAndOfflineRoundTrip",
            PersistentSquadRestoresThreeDeparturesAndOfflineRoundTrip);
        registry.Add("Coop.ClientCoordinator", "DecoupledLocalStandbyPersistentLoopIndependentLaunchForgeExitKeepSeatAndStaleClearGameRejected",
            DecoupledLocalStandbyPersistentLoopIndependentLaunchForgeExitKeepSeatAndStaleClearGameRejected);
    }

    [SupportedOSPlatform("windows")]
    private static async Task StagingZeroForgeLaunchUdpDegradationTwoBeatAssemblyAndMonotonicFence()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("staging-assembly");
        try
        {
            var leaderInitialParty = Guid.NewGuid();
            var guestInitialParty = Guid.NewGuid();
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, leaderInitialParty, isLeader: true, offlineReadsBeforeCore: 2, ct: ct);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, guestInitialParty, isLeader: false, offlineReadsBeforeCore: 0, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var startReply = await StartHostAsync(host, tcpPort, udpPort, ct);
            var inviteUri = startReply.Host!.ActiveInviteUri!;
            var parsedInvite = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            var roomId = startReply.Host.Room!.RoomId;
            var roomGen = startReply.Host.RoomGeneration;
            var hostTcp = startReply.Host.Room.AdvertisedTcpEndpoint;

            var leaderLaunches = 0;
            var guestLaunches = 0;
            await using var leaderAgent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(40),
                UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                UdpKeepaliveInterval: TimeSpan.FromMilliseconds(80),
                UdpMaxConsecutiveFailures: 3,
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(30),
                ForgeSessionLauncher: (_, _) => { Interlocked.Increment(ref leaderLaunches); return Task.FromResult(leaderPipe.CreateLaunchResult()); }));

            await using var guestAgent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "guest-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(40),
                UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                UdpKeepaliveInterval: TimeSpan.FromMilliseconds(80),
                UdpMaxConsecutiveFailures: 3,
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(30),
                ForgeSessionLauncher: (_, _) => { Interlocked.Increment(ref guestLaunches); return Task.FromResult(guestPipe.CreateLaunchResult()); }));

            // 0. Verify TLS 1.3 256-bit SHA-256 certificate fingerprint pinning rejects tampered fingerprint!
            var badJoin = await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-bad-fp", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: startReply.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: new string('0', 64), RoomId: roomId, RoomGeneration: roomGen)));
            TestAssert.True(!badJoin.Ok, "TLS 1.3 pinning rejected mismatched 256-bit SHA-256 fingerprint");
            TestAssert.Equal(CoopClientPhase.LocalStandby, leaderAgent.CurrentCoopPhase, "Failed TLS pin cleanly reverted to LocalStandby");

            // 1. Both Leader (LocalBootstrapSecret) and Guest (InviteUri) join in Staging -> ZERO Forge launches!
            var leaderJoin = await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-leader", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: startReply.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: parsedInvite.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)));
            TestAssert.True(leaderJoin.Ok, $"Leader joined staging: {leaderJoin.Error?.Code}");

            var guestJoin = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-guest", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri,
                CoopJoin: new CoopJoinRequest("Guest")));
            TestAssert.True(guestJoin.Ok, $"Guest joined staging: {guestJoin.Error?.Code}");

            TestAssert.Equal(CoopClientPhase.StagedWaiting, leaderAgent.CurrentCoopPhase, "Leader in StagedWaiting");
            TestAssert.Equal(CoopClientPhase.StagedWaiting, guestAgent.CurrentCoopPhase, "Guest in StagedWaiting");
            TestAssert.Equal(0, leaderLaunches, "ZERO Forge launch during Leader Staging");
            TestAssert.Equal(0, guestLaunches, "ZERO Forge launch during Guest Staging");
            TestAssert.True(leaderAgent.Snapshot.Agent?.JoinedRoom?.Seats.First(s => s.Slot == 0).UdpVerified == true, "Leader UDP verified in Staging");
            TestAssert.True(guestAgent.Snapshot.Agent?.JoinedRoom?.Seats.First(s => s.Slot == 1).UdpVerified == true, "Guest UDP verified in Staging");

            // Guest can enter independently while the leader is still staged.
            var earlyGuest = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("early-guest", ControlCommands.JoinLeaderSquad));
            TestAssert.True(earlyGuest.Ok, $"Guest JoinLeaderSquad accepted: {earlyGuest.Error?.Code}");
            await WaitUntilAsync(() =>
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == 1).Lifecycle == CoopSeatLifecycle.InCoreLobby,
                ct, "Guest entered native lobby before the leader");
            TestAssert.True(host.Snapshot.Host?.Room?.LeaderLobbyReady == false, "Guest entry did not make the leader ready");

            // Leader can also enter after the provider leaves OfflineLobby.
            var leaderEnter = await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("enter-0", ControlCommands.JoinLeaderSquad));
            TestAssert.True(leaderEnter.Ok, $"Leader JoinLeaderSquad accepted: {leaderEnter.Error?.Code}");

            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, () => $"Leader converged into InRoomLobby (leader={leaderAgent.CurrentCoopPhase}, hostReady={host.Snapshot.Host?.Room?.LeaderLobbyReady}, leaderErr={leaderAgent.Snapshot.Agent?.LastError?.Code}, leaderEv={string.Join(",", leaderPipe.SnapshotEvents())})");

            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.OpenLobby,
                ct, () => $"Both clients converged into InRoomLobby (leader={leaderAgent.CurrentCoopPhase}, guest={guestAgent.CurrentCoopPhase}, host={host.Snapshot.Host?.Room?.Phase}, leaderErr={leaderAgent.Snapshot.Agent?.LastError?.Code}, guestErr={guestAgent.Snapshot.Agent?.LastError?.Code}, leaderEv={string.Join(",", leaderPipe.SnapshotEvents())}, guestEv={string.Join(",", guestPipe.SnapshotEvents())})");

            TestAssert.Equal(1, leaderLaunches, "Leader launched Forge once");
            TestAssert.Equal(1, guestLaunches, "Guest launched Forge once");
            TestAssert.True(leaderPipe.CurrentPartyGuid != leaderInitialParty && leaderPipe.CurrentPartyGuid == guestPipe.CurrentPartyGuid,
                "Leader and Guest both switched onto identical SharedPartyGuid");
            TestAssert.True(leaderAgent.Snapshot.Agent?.ActivePartyGuid == leaderPipe.CurrentPartyGuid, "Leader snapshot tracks ActivePartyGuid");

            // 4. Verify 3-timeout UDP keepalive degradation immediately reports Verified=false
            using var deadSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            deadSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var deadPort = ((IPEndPoint)deadSock.LocalEndPoint!).Port;
            deadSock.Dispose();
            var badTicket = new UdpProbeTicket($"127.0.0.1:{deadPort}", Guid.NewGuid(), RandomNumberGenerator.GetBytes(32));
            await using var degradingProbe = new UdpProbeClient(badTicket, 1,
                burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromMilliseconds(60),
                keepaliveInterval: TimeSpan.FromMilliseconds(25), maxConsecutiveFailures: 3);
            var degraded = new TaskCompletionSource<UdpKeepaliveUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var keepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var keepTask = degradingProbe.RunKeepaliveAsync(u => { if (!u.Verified) degraded.TrySetResult(u); }, keepCts.Token);
            var update = await degraded.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            TestAssert.True(!update.Verified && update.ConsecutiveFailures == 3, "3 consecutive UDP timeouts immediately report Verified=false");
            await keepCts.CancelAsync();
            try { await keepTask; } catch (OperationCanceledException) { }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task FourStepHandoffFailureRollbackAndLongDomainRelayStrictOrdering()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("handoff-relay");
        try
        {
            var localLanIp = FindLocalUnicastIpv4();
            var useDomain = localLanIp is not null;
            var targetIp = localLanIp ?? IPAddress.Loopback;
            var domainResolver = new EndpointResolver((host, _) =>
                string.Equals(host, "coop-relay.example.com", StringComparison.OrdinalIgnoreCase) && localLanIp is not null
                    ? Task.FromResult(new[] { IPAddress.Parse("198.18.0.1"), localLanIp })
                    : Task.FromResult(Array.Empty<IPAddress>()));

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, sharedUdpPort) = AllocateTcpAndUdpPorts();

            UdpClient? matchDsUdp = null;
            CancellationTokenSource? matchDsCts = null;
            Task? matchDsTask = null;
            var matchDsGotPacket = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            var backend = new FakeMatchBackend(
                onStartAsync: (_, _) =>
                {
                    matchDsUdp = new UdpClient(new IPEndPoint(IPAddress.Any, sharedUdpPort));
                    matchDsCts = new CancellationTokenSource();
                    var token = matchDsCts.Token;
                    var sock = matchDsUdp;
                    matchDsTask = Task.Run(async () =>
                    {
                        try
                        {
                            while (!token.IsCancellationRequested)
                            {
                                var r = await sock.ReceiveAsync(token).ConfigureAwait(false);
                                matchDsGotPacket.TrySetResult(r.Buffer);
                                await sock.SendAsync(r.Buffer, r.RemoteEndPoint, token).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    });
                    return Task.CompletedTask;
                },
                onStopAsync: async (_, _) =>
                {
                    if (matchDsCts is not null) await matchDsCts.CancelAsync().ConfigureAwait(false);
                    matchDsUdp?.Dispose();
                    if (matchDsTask is not null) { try { await matchDsTask.ConfigureAwait(false); } catch { } }
                    matchDsCts?.Dispose();
                    matchDsUdp = null; matchDsCts = null; matchDsTask = null;
                });

            await using var host = CreateHost(tcpPort, sharedUdpPort, backend, new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);
            var advUdp = useDomain ? $"coop-relay.example.com:{sharedUdpPort}" : $"{targetIp}:{sharedUdpPort}";
            var start = await StartHostAsync(host, tcpPort, sharedUdpPort, ct, advertisedUdp: advUdp, listenAddress: "0.0.0.0");
            var inviteUri = start.Host!.ActiveInviteUri!;
            var inv = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            var roomId = start.Host.Room!.RoomId;
            var roomGen = start.Host.RoomGeneration;
            var hostTcp = start.Host.Room.AdvertisedTcpEndpoint;

            await using var leaderAgent = new ForgeAgentActor(new ForgeAgentOptions(
                EndpointResolver: domainResolver,
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(40),
                UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            await using var guestAgent = new ForgeAgentActor(new ForgeAgentOptions(
                EndpointResolver: domainResolver,
                TmsLocalRoot: Path.Combine(tempDir, "guest-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(40),
                UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(guestPipe.CreateLaunchResult())));

            var join = await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-leader", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest("Leader", LocalHostEndpoint: hostTcp, LocalHostFingerprint: inv.Fingerprint, RoomId: roomId, RoomGeneration: roomGen)));
            TestAssert.True(join.Ok, $"Leader staged: {join.Error?.Code}");

            var guestJoin = await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-guest", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri,
                CoopJoin: new CoopJoinRequest("Guest")));
            TestAssert.True(guestJoin.Ok, $"Remote Guest staged via domain UDP endpoint: {guestJoin.Error?.Code}");

            TestAssert.True((await leaderAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls0", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Leader entered InRoomLobby and unlocked LeaderLobbyReady");
            TestAssert.True((await guestAgent.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1", ControlCommands.JoinLeaderSquad))).Ok, "Guest join squad");
            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.OpenLobby,
                ct, "Leader and Guest entered InRoomLobby");

            // --- NEGATIVE TEST: Action 2 enqueue returns 0, main-thread CoopBridgeEvent returns ERROR_NOT_READY (21) ---
            var startCampaignBody = ForgeGameSessionCodec.EncodeStartCampaign(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 }));
            guestPipe.FailAction2WithNotReady = true;
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);

            await WaitUntilAsync(() =>
                guestPipe.SnapshotEvents().Any(e => e.StartsWith("Action34:Revoke:", StringComparison.Ordinal)) &&
                host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.OpenLobby &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InRoomLobby,
                ct, () => $"Failed Action 2 rollback (guest={guestAgent.CurrentCoopPhase}, leader={leaderAgent.CurrentCoopPhase}, host={host.Snapshot.Host?.Room?.Phase}, ev={string.Join("|", guestPipe.SnapshotEvents())})");

            var negEvents = guestPipe.SnapshotEvents();
            TestAssert.True(negEvents.Any(e => e.StartsWith("Action2:Enqueued:WillFailNotReady:", StringComparison.Ordinal)),
                $"Action 2 failed with ERROR_NOT_READY (err={guestAgent.Snapshot.Agent?.LastError?.Code}:{guestAgent.Snapshot.Agent?.LastError?.Message}, ev={string.Join("|", negEvents)})");
            TestAssert.True(negEvents.Any(e => e.StartsWith("Action3:Disarmed:", StringComparison.Ordinal)), "Rollback disarmed Action 3");
            TestAssert.True(negEvents.Any(e => e.StartsWith("Action34:Revoke:", StringComparison.Ordinal)), "Rollback revoked Action 34");
            TestAssert.Equal(0UL, guestPipe.ActiveGameGrantLeaseId, "Zero residual Action 34 grant after rollback");
            TestAssert.True(!negEvents.Any(e => e.Contains("StartingWithGameSessionGrainId", StringComparison.Ordinal)),
                "NEVER emitted Action 27 Starting snapshot when Action 2 failed");

            // --- POSITIVE TEST: Long domain -> EndpointResolver -> ClientUdpRelay -> Action 34 -> Action 2 Applied -> HandoffAck -> Action 27(Starting) ---
            guestPipe.FailAction2WithNotReady = false;
            var eventCountBeforePos = guestPipe.SnapshotEvents().Count;
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);

            await WaitUntilAsync(() =>
                leaderAgent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                guestAgent.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
                host.Snapshot.Host?.Room?.Phase is CoopRoomPhase.HandingOff or CoopRoomPhase.InGame &&
                guestPipe.SnapshotEvents().Skip(eventCountBeforePos).Any(e => e.Contains("StartingWithGameSessionGrainId", StringComparison.Ordinal)),
                ct, "Positive handoff armed Relay + Action 34 + Action 2 Applied + HandoffAck + Action 27 Starting");

            var posEvents = guestPipe.SnapshotEvents().Skip(eventCountBeforePos).ToList();
            var idx34 = posEvents.FindIndex(e => e.StartsWith("Action34:Upload:", StringComparison.Ordinal));
            var idxA2 = posEvents.FindIndex(e => e.StartsWith("Action2:Applied:127.0.0.1:", StringComparison.Ordinal));
            var idx27Starting = posEvents.FindIndex(e => e.Contains("StartingWithGameSessionGrainId", StringComparison.Ordinal));
            TestAssert.True(idx34 >= 0 && idxA2 > idx34 && idx27Starting > idxA2,
                $"Strict ordering violated: idx34={idx34}, idxA2={idxA2}, idx27Starting={idx27Starting} ({string.Join(" | ", posEvents)})");

            // Verify Action 2 strictly targeted 127.0.0.1:1343 and real ClientUdpRelay forwards bidirectionally to DS!
            TestAssert.Equal("127.0.0.1:1343", guestPipe.BridgeAddress, "Action 2 strictly encodes 127.0.0.1:1343");
            var relayPort = guestAgent.ActiveRelayLocalPort ?? throw new InvalidOperationException("Guest ClientUdpRelay was not active.");
            TestAssert.True(relayPort != sharedUdpPort, "Guest ClientUdpRelay bound distinct local loopback relay port");
            using (var forgeUdpSim = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var pingBytes = Encoding.ASCII.GetBytes("HELLO-DS-VIA-RELAY");
                await forgeUdpSim.SendAsync(pingBytes, new IPEndPoint(IPAddress.Loopback, relayPort), ct);
                var receivedAtDs = await matchDsGotPacket.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                TestAssert.True(receivedAtDs.SequenceEqual(pingBytes), "DS received packet forwarded by ClientUdpRelay");
                var echoedToForge = await forgeUdpSim.ReceiveAsync(ct);
                TestAssert.True(echoedToForge.Buffer.SequenceEqual(pingBytes), "Forge received DS reply back through ClientUdpRelay");
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TrueLeaveSwitchesOffSharedPartyAndRejoinSameInviteSucceeds()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("leave-rejoin");
        try
        {
            var leaderInit = Guid.NewGuid();
            var guestInit = Guid.NewGuid();
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, leaderInit, isLeader: true, ct: ct);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, guestInit, isLeader: false, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var inviteUri = start.Host!.ActiveInviteUri!;
            var parsed = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);

            await using var leader = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            await using var guest = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "guest-tms"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(guestPipe.CreateLaunchResult())));

            var pushedEvents = new List<string>();
            guest.SnapshotChanged += p => { lock (pushedEvents) pushedEvents.Add(p.EventKind); };

            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new("Leader", LocalHostEndpoint: start.Host.Room!.AdvertisedTcpEndpoint, LocalHostFingerprint: parsed.Fingerprint, RoomId: start.Host.Room.RoomId, RoomGeneration: start.Host.RoomGeneration)))).Ok, "Leader join");
            TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("j1", ControlCommands.JoinCoopRoom, InviteUri: inviteUri, CoopJoin: new("Guest")))).Ok, "Guest join");
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("ls0", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true, ct, "Leader lobby ready");
            TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1", ControlCommands.JoinLeaderSquad))).Ok, "Guest join squad");

            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.OpenLobby,
                ct, "Both in lobby and Host in OpenLobby");
            var sharedParty = guestPipe.CurrentPartyGuid;

            // Guest performs TRUE LEAVE -> switches Forge off SharedPartyGuid to a fresh random LocalStandbyPartyGuid!
            var leaveReply = await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("leave-guest", ControlCommands.LeaveCoopRoom));
            TestAssert.True(leaveReply.Ok, $"Guest LeaveCoopRoom ok: {leaveReply.Error?.Code}");
            TestAssert.Equal(CoopClientPhase.LocalStandby, guest.CurrentCoopPhase, "Guest returned to LocalStandby");
            TestAssert.True(guestPipe.CurrentPartyGuid != sharedParty && guestPipe.CurrentPartyGuid != Guid.Empty,
                $"Guest switched off SharedPartyGuid ({sharedParty:D}) to fresh LocalStandbyPartyGuid ({guestPipe.CurrentPartyGuid:D})");
            TestAssert.Equal(guestPipe.CurrentPartyGuid, guest.Snapshot.Agent?.ActivePartyGuid, "AgentSnapshot reflects fresh standby party GUID");
            TestAssert.True(guest.Snapshot.Agent?.JoinedRoom is null, "JoinedRoom cleared after leave");
            lock (pushedEvents) TestAssert.True(pushedEvents.Contains("CleanupCompleted"), "Leave emitted CleanupCompleted");

            // Rejoin immediately via the exact same reusable invite URI!
            var rejoin = await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("rejoin-guest", ControlCommands.JoinCoopRoom, InviteUri: inviteUri, CoopJoin: new("Guest")));
            TestAssert.True(rejoin.Ok, $"Rejoin with same reusable invite succeeded: {rejoin.Error?.Code}");
            var lateEnter = await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("late-enter", ControlCommands.JoinLeaderSquad));
            TestAssert.True(lateEnter.Ok, $"Guest late-entered Forge lobby: {lateEnter.Error?.Code}");
            await WaitUntilAsync(() => guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby && guestPipe.CurrentPartyGuid == sharedParty, ct, "Guest rejoined SharedPartyGuid");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task PostMatchClearGameDisarmAndPgcrReturnBarrierBlocksUntilClear() => RunPostMatchBarrierAsync(startAgain: false);

    [SupportedOSPlatform("windows")]
    private static Task ConsecutiveStartCampaignWhilePostMatchReturnBarrierActiveDrainsPriorDisarmAndArmsCleanly() => RunPostMatchBarrierAsync(startAgain: true);

    [SupportedOSPlatform("windows")]
    private static async Task RunPostMatchBarrierAsync(bool startAgain)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("pgcr-barrier");
        try
        {
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            await using var leader = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25), PostMatchPollInterval: TimeSpan.FromMilliseconds(30),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new("Leader", LocalHostEndpoint: start.Host.Room!.AdvertisedTcpEndpoint, LocalHostFingerprint: parsed.Fingerprint, RoomId: start.Host.Room.RoomId, RoomGeneration: start.Host.RoomGeneration)))).Ok, "Join");
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("asm", ControlCommands.JoinLeaderSquad))).Ok, "Enter lobby");
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "InRoomLobby");

            // Enter match
            var startCampaignBody = ForgeGameSessionCodec.EncodeStartCampaign(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 }));
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.HandingOff,
                ct, () => $"InDedicatedMatch (agent={leader.CurrentCoopPhase}, host={host.Snapshot.Host?.Room?.Phase}, err={leader.Snapshot.Agent?.LastError?.Code}, ev={string.Join("|", leaderPipe.SnapshotEvents())})");
            await host.NotifyMatchInGameAsync(start.Host.RoomGeneration, targetMatchGeneration: 1, ct);
            await WaitUntilAsync(() => host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.InGame, ct, "Host transitioned HandingOff -> InGame");

            // Simulate PGCR open (real native postgameUi == 4 from 0x6415D98) + LAN/DedicatedGate active on ClearGame!
            leaderPipe.Op12PostgameUi = 4u;
            leaderPipe.Op12CoopPgcr = false;
            leaderPipe.LanFlag = true;
            leaderPipe.DedicatedGate = true;
            leaderPipe.RouteInitializingGate = 1;
            var grantsBeforeEnd = leaderPipe.SnapshotLobbyGrants().Count;
            if (startAgain)
                leaderPipe.Op12LifecycleState = 3; // Hold the old endpoint until the return worker is cancelled.

            await host.NotifyMatchEndedAsync(start.Host.RoomGeneration, targetMatchGeneration: 1, completed: true, reason: "MATCH_COMPLETED", ct: ct);

            if (startAgain)
            {
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
                    leader.Snapshot.Agent?.JoinedRoom?.Phase == CoopRoomPhase.OpenLobby, ct, "Client received the match-one return");
                TestAssert.True(leaderPipe.BridgeEnabled && leaderPipe.ActiveGameGrantLeaseId != 0, "Previous transport is still active");
                var before = leaderPipe.SnapshotEvents().Count;
                leaderPipe.HoldAction3Completion = true;
                leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{leaderPipe.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);
                try
                {
                    await WaitUntilAsync(() => leaderPipe.SnapshotEvents().Skip(before).Any(e => e.StartsWith("Action3:Held", StringComparison.Ordinal)),
                        ct, "Previous endpoint release awaiting Action 3");
                    TestAssert.True(!leaderPipe.SnapshotEvents().Skip(before).Any(e => e.StartsWith("Action34:Upload:", StringComparison.Ordinal)),
                        "New grant waits for the old Action 3 acknowledgement");
                }
                finally
                {
                    if (leaderPipe.SnapshotEvents().Skip(before).Any(e => e.StartsWith("Action3:Held", StringComparison.Ordinal)))
                        leaderPipe.CompleteHeldAction3();
                    else
                        leaderPipe.HoldAction3Completion = false;
                }
                await WaitUntilAsync(() => host.CurrentRoomPhase == CoopRoomPhase.HandingOff &&
                    leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch, ct, "Match two positively acknowledged with PGCR held");
                var events = leaderPipe.SnapshotEvents().Skip(before).ToList();
                var disarm = events.FindIndex(e => e.StartsWith("Action3:Disarmed:err=0:", StringComparison.Ordinal));
                var revoke = events.FindIndex(e => e.StartsWith("Action34:Revoke:", StringComparison.Ordinal));
                var upload = events.FindIndex(e => e.StartsWith("Action34:Upload:", StringComparison.Ordinal));
                var arm = events.FindIndex(e => e.StartsWith("Action2:Applied:", StringComparison.Ordinal));
                TestAssert.True(disarm >= 0 && revoke > disarm && upload > revoke && arm > upload,
                    "Old endpoint and grant retired before second grant and endpoint applied");
                TestAssert.True(leader.Snapshot.Agent?.LastError?.Code != "CLEANUP_IN_PROGRESS", "No handoff cleanup race");
                return;
            }

            // Client MUST immediately disarm Action 3 and revoke Action 34, yet hold ClearGame Action 27 Ready upload AND stay BLOCKED from reporting InCoreLobby!
            await WaitUntilAsync(() => !leaderPipe.BridgeEnabled && leaderPipe.ActiveGameGrantLeaseId == 0,
                ct, "Client immediately disarmed Action 3 and revoked Action 34 on ClearGame");
            await Task.Delay(150, ct);
            TestAssert.Equal(CoopClientPhase.InDedicatedMatch, leader.CurrentCoopPhase, "Client stays blocked from InRoomLobby while postgameUi==4 and LAN gate active");
            TestAssert.True(host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle != CoopSeatLifecycle.InCoreLobby,
                "Host does NOT mark seat InCoreLobby while PGCR barrier is closed");
            TestAssert.True(!HasClearGameReadyUpload(leaderPipe, grantsBeforeEnd),
                "Action 27 ClearGame Ready upload MUST be held while postgameUi == 4");

            // Clear LAN/DedicatedGate + RouteInitializingGate while leaving postgameUi == 4 -> MUST STILL BLOCK BOTH Action 27 AND InCoreLobby!
            leaderPipe.LanFlag = false;
            leaderPipe.DedicatedGate = false;
            leaderPipe.RouteInitializingGate = 0;
            await Task.Delay(150, ct);
            TestAssert.Equal(CoopClientPhase.InDedicatedMatch, leader.CurrentCoopPhase, "postgameUi == 4 alone MUST keep return barrier blocked");
            TestAssert.True(host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle != CoopSeatLifecycle.InCoreLobby,
                "Host does NOT mark seat InCoreLobby while postgameUi == 4");
            TestAssert.True(!HasClearGameReadyUpload(leaderPipe, grantsBeforeEnd),
                "postgameUi == 4 alone MUST keep ClearGame Action 27 Ready upload held");

            // Dismiss PGCR (postgameUi == 0) -> held ClearGame Action 27 uploads AND return barrier unblocks immediately!
            leaderPipe.Op12PostgameUi = 0u;

            await WaitUntilAsync(() =>
                HasClearGameReadyUpload(leaderPipe, grantsBeforeEnd) &&
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.Seats.First(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.InCoreLobby,
                ct, "Client released ClearGame Action 27 Ready upload and cleared postgameUi == 0 barrier to InCoreLobby");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TmsClientSyncLarge9_5MiBPullLocalOnlyRecheckAndDirtyPushBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var tempDir = CreateTempDir("tms-9_5mib");
        try
        {
            var hostTmsDir = Path.Combine(tempDir, "host-tms");
            var clientTmsDir = Path.Combine(tempDir, "client-tms");
            var hostTms = new TmsStore(hostTmsDir);
            var leaderXuidStr = LeaderXuid.ToString();
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5Rel), "Slot 5 path");
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(6, out var slot6Rel), "Slot 6 path");

            // Seed a real 9.5 MiB save in Slot 5 of Host TmsStore!
            var largeBlob = RandomNumberGenerator.GetBytes((9 * 1024 + 512) * 1024);
            var largeSha = Convert.ToHexString(SHA256.HashData(largeBlob));
            var canonicalDisplay = CoopTmsMetadataJson.SynthesizeDisplayNameJson(2, 1, 2, 1);
            CommitBlob(hostTms, leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel, largeBlob, largeSha, canonicalDisplay);

            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var verifier = new FakeVerifier(new ForgeProcessIdentity(leaderPipe.SimulatedPid, leaderPipe.SimulatedCreation, LeaderXuid));
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), hostTms, verifier);

            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            await using var leader = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: clientTmsDir, ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(30), TmsPollInterval: TimeSpan.FromMilliseconds(60),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new("Leader", LocalHostEndpoint: start.Host.Room!.AdvertisedTcpEndpoint, LocalHostFingerprint: parsed.Fingerprint, RoomId: start.Host.Room.RoomId, RoomGeneration: start.Host.RoomGeneration)))).Ok, "Join");
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("asm", ControlCommands.JoinLeaderSquad))).Ok, "Enter lobby");

            // Wait for 9.5 MiB slot 5 to pull over TLS 1.3 (304 x 32 KiB chunks) and trigger op 49 Action 4 ForceRecheck!
            await WaitUntilAsync(() => leaderPipe.TmsForceRecheckCalls >= 1,
                ct, () => $"9.5 MiB save pulled (phase={leader.CurrentCoopPhase}, cfgCalls={leaderPipe.TmsConfigureCalls}, tmsCfg={leader.ActiveTmsSync?.IsConfigured}, mode={leader.ActiveTmsSync?.LockedMode}, ev={string.Join("|", leaderPipe.SnapshotEvents())})");

            TestAssert.Equal(1, leaderPipe.TmsConfigureCalls, "Single op 49 Action 3 ConfigureBridge call on init");
            TestAssert.Equal(TmsClientMode.LocalOnly, leaderPipe.TmsConfiguredMode, "Configured op 49 Action 3 in LocalOnly mode");
            TestAssert.Equal(TmsClientMode.LocalOnly, leader.ActiveTmsSync!.LockedMode, "TmsClientSync locked to LocalOnly");

            var clientStore = new TmsStore(clientTmsDir);
            var clientRead = clientStore.ReadNativeOrCommittedSlot(leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel);
            TestAssert.True(clientRead.Found && clientRead.Payload.Length == largeBlob.Length &&
                string.Equals(clientRead.Sha256Hex, largeSha, StringComparison.OrdinalIgnoreCase),
                "Client TmsStore holds exact 9.5 MiB SHA-256-verified save");
            var displayPath = clientStore.GetCommittedDataPath(leaderXuidStr, CoopTmsConstants.ServerScid, slot5Rel) + ".display.txt";
            TestAssert.True(File.Exists(displayPath), "Client TmsStore wrote companion .display.txt");
            TestAssert.Equal(canonicalDisplay, await File.ReadAllTextAsync(displayPath, ct), "Companion .display.txt preserved cl=1 canonical JSON");

            // Dirty push-back: write slot 6 directly into client localRoot and signal dirtySlotMask in op 49 Action 6!
            var slot6Blob = RandomNumberGenerator.GetBytes(96 * 1024);
            var slot6Sha = Convert.ToHexString(SHA256.HashData(slot6Blob));
            var slot6Display = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 1, 3, 2);
            var slot6Path = clientStore.GetCommittedDataPath(leaderXuidStr, CoopTmsConstants.ServerScid, slot6Rel);
            Directory.CreateDirectory(Path.GetDirectoryName(slot6Path)!);
            await File.WriteAllBytesAsync(slot6Path, slot6Blob, ct);
            await File.WriteAllTextAsync(slot6Path + ".display.txt", slot6Display, new UTF8Encoding(false), ct);
            leaderPipe.TmsDirtySlotMask = 1u << (6 - CoopTmsConstants.FirstCoopSlotId);

            await WaitUntilAsync(() =>
            {
                var read = hostTms.GetFile(leaderXuidStr, CoopTmsConstants.ServerScid, slot6Rel);
                return read.Found && read.Metadata is not null &&
                    string.Equals(read.Metadata.Sha256Hex, slot6Sha, StringComparison.OrdinalIgnoreCase);
            }, ct, "op 49 Action 6 dirtySlotMask pushed slot 6 back to Host TmsStore in 32 KiB chunks");
            var hostSlot6 = hostTms.GetFile(leaderXuidStr, CoopTmsConstants.ServerScid, slot6Rel);
            TestAssert.Equal(slot6Display, hostSlot6.Metadata!.SaveFields!.ClientMetadataJson, "Host TmsStore preserved canonical displayJson on dirty push-back");

            // Guest LocalOnly pull path: seed a Host TMS slot for GuestXuid and verify LocalOnly + Action 4 ForceRecheck!
            var guestBlob = RandomNumberGenerator.GetBytes(64 * 1024);
            var guestSha = Convert.ToHexString(SHA256.HashData(guestBlob));
            CommitBlob(hostTms, GuestXuid.ToString(), CoopTmsConstants.ServerScid, slot5Rel, guestBlob, guestSha, canonicalDisplay);
            var guestTmsDir = Path.Combine(tempDir, "guest-local-tms");
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
            await using var guest = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: guestTmsDir, ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(30),
                ForgeSessionLauncher: (_, _) => Task.FromResult(guestPipe.CreateLaunchResult())));

            TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("gj", ControlCommands.JoinCoopRoom, InviteUri: start.Host.ActiveInviteUri!, CoopJoin: new("Guest")))).Ok, "Guest join");
            await WaitUntilAsync(() => host.Snapshot.Host?.Room?.LeaderLobbyReady == true, ct, "Leader lobby ready before guest join");
            TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("ga", ControlCommands.JoinLeaderSquad))).Ok, "Guest late enter");

            await WaitUntilAsync(() => guestPipe.TmsForceRecheckCalls >= 1, ct, "Guest LocalOnly called op 49 Action 4 ForceRecheck after pulling Host manifest");
            TestAssert.Equal(TmsClientMode.LocalOnly, guestPipe.TmsConfiguredMode, "Configured Guest op 49 Action 3 in LocalOnly mode");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task DisarmMatchTransportIsIdempotentAcrossRepeatedAndPartialCalls()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
        var opts = new ForgeAgentOptions(LocalBundleReadyOverride: true, HandoffEventTimeout: TimeSpan.FromSeconds(5));
        await using var agent = new ForgeAgentActor(opts);
        var coordinator = new CoopClientCoordinator(agent, opts);
        await using var relay = new ClientUdpRelay(new IPEndPoint(IPAddress.Loopback, 45678), localPort: 0);
        relay.Start();
        TestAssert.True(relay.IsRunning, "ClientUdpRelay started");

        const ulong leaseId = 42UL;
        var gameId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var a34 = CoopNativeFrames.EncodeAction34Upload(
            LeaderXuid, 1UL, leaseId, gameId, 1u,
            DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
            CoopTmsConstants.ServerScid, "asarnexus-local-campaign", gameId.ToString("D"),
            ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState()));
        var a34Reply = await pipe.Transport.ExchangeAsync(CoopNativeFrames.ToOp39Frame(a34), TimeSpan.FromSeconds(5), ct);
        TestAssert.Equal(0u, a34Reply.Error, "Action 34 armed");

        var a2 = CoopNativeFrames.EncodeAction2Enable("127.0.0.1", 1343, 9001UL, 1UL, 7, LeaderXuid, 1UL);
        var a2Reply = await pipe.Transport.ExchangeAsync(CoopNativeFrames.ToOp39Frame(a2), TimeSpan.FromSeconds(5), ct);
        TestAssert.Equal(0u, a2Reply.Error, "Action 2 armed");
        TestAssert.True(pipe.BridgeEnabled && pipe.ActiveGameGrantLeaseId == leaseId, "Bridge and Action 34 armed before disarm");

        var endpoint = new CoopClientCoordinator.ArmedBridgeEndpoint(
            MatchGeneration: 1UL, InstanceGeneration: 9001UL, CommandGeneration: 1UL, ActivationNonce: 7);

        // 1st disarm (with tryCancelQueuedFirst=true -> falls through Action 4 ERROR_NOT_FOUND to Action 3 -> Action 34 revoke -> stop relay).
        var seq1 = await coordinator.DisarmMatchTransportAsync(
            pipe.Transport, LeaderXuid, 1UL, endpoint, leaseId, relay,
            afterBridgeSequence: 0UL, tryCancelQueuedFirst: true, CancellationToken.None);
        TestAssert.True(!pipe.BridgeEnabled, "1st disarm disabled CoopBridge");
        TestAssert.Equal(0UL, pipe.ActiveGameGrantLeaseId, "1st disarm revoked Action 34 grant");
        TestAssert.True(!relay.IsRunning, "1st disarm stopped ClientUdpRelay");
        TestAssert.True(seq1 > 0UL, "1st disarm advanced bridge sequence");

        // 2nd identical disarm must be completely idempotent without throwing.
        var seq2 = await coordinator.DisarmMatchTransportAsync(
            pipe.Transport, LeaderXuid, 1UL, endpoint, leaseId, relay,
            afterBridgeSequence: seq1, tryCancelQueuedFirst: false, CancellationToken.None);
        TestAssert.True(!pipe.BridgeEnabled && pipe.ActiveGameGrantLeaseId == 0UL && !relay.IsRunning,
            "2nd disarm kept match transport cleanly disarmed");
        TestAssert.True(seq2 >= seq1, "2nd disarm preserved monotonic bridge sequence");

        // 3rd partial/null disarm (e.g. post-Forge-exit) must be a clean no-op.
        var seq3 = await coordinator.DisarmMatchTransportAsync(
            transport: null, xuid: 0UL, idRev: 0UL, endpoint: null, gameLeaseId: null, relay: null,
            afterBridgeSequence: seq2, tryCancelQueuedFirst: false, CancellationToken.None);
        TestAssert.Equal(seq2, seq3, "Null/partial disarm returned unchanged sequence");
        await coordinator.DisposeAsync();
    }

    [SupportedOSPlatform("windows")]
    private static async Task ForgeRestartResetsBridgeSequenceAndAction1ObserveUsesOffsetZero()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("forge-restart-seq");
        try
        {
            var baseCreation = DateTime.UtcNow.ToFileTimeUtc() - 20_000_000L;
            await using var pipe1 = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct,
                simulatedPid: 41001, simulatedCreation: baseCreation);
            await using var pipe2 = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct,
                simulatedPid: 41002, simulatedCreation: baseCreation + 50_000_000L);

            var activeIdentity = new ForgeProcessIdentity(pipe1.SimulatedPid, pipe1.SimulatedCreation, LeaderXuid);
            var verifier = new MutableFakeVerifier(() => activeIdentity);
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var lan = FindLocalUnicastIpv4() ?? throw new InvalidOperationException("IPv4 interface required for held TLS rebind.");
            var start = await StartHostAsync(host, tcpPort, udpPort, ct, advertisedUdp: $"{lan}:{udpPort}",
                listenAddress: "0.0.0.0", localLeaderHosted: false, advertisedTcp: $"coop-rebind.test:{tcpPort}");
            var useSecondPipe = false;
            var allowReconnect = Task.CompletedTask;

            await using var leader = new ForgeAgentActor(new ForgeAgentOptions(
                EndpointResolver: new EndpointResolver(async (_, token) =>
                {
                    await Volatile.Read(ref allowReconnect).WaitAsync(token);
                    return [lan];
                }),
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25), PostMatchPollInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult((useSecondPipe ? pipe2 : pipe1).CreateLaunchResult())));

            // 1. Join, enter lobby, and run Match 1 on pipe1 -> advances bridgeSeq >= 2.
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                InviteUri: start.Host!.ActiveInviteUri, CoopJoin: new("Leader")))).Ok, "Leader join");
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("asm", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "Pipe1 reached InRoomLobby");

            var startCampaignBody = ForgeGameSessionCodec.EncodeStartCampaign(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 }));
            pipe1.EnqueueMailboxEntry(2, $"/lobbies/{pipe1.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.HandingOff,
                ct, "Match 1 armed on pipe1");
            await host.NotifyMatchEndedAsync(start.Host.RoomGeneration, targetMatchGeneration: 1, completed: true, reason: "DONE", ct: ct);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby && host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.InCoreLobby,
                ct, "Returned to InRoomLobby after Match 1 (lastBridgeSequence >= 2)");

            // Hold TLS rebind while the old Forge exits.
            var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref allowReconnect, reconnectGate.Task);
            try
            {
                TestAssert.True(await host.AbortSeatConnectionAsync(0, ct), "Drop TLS while Forge is active");
                await WaitUntilAsync(() => leader.IsCoopReconnecting, ct, "TLS rebind held");
                pipe1.SimulateProcessExit();
                await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.StagedWaiting, ct, "Agent observed Forge exit");
            }
            finally { reconnectGate.TrySetResult(); }
            await WaitUntilAsync(() => !leader.IsCoopReconnecting && host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == 0) is
                { TcpConnected: true, ForgeProcessBound: false, Lifecycle: CoopSeatLifecycle.Staged }, ct,
                "Rebound original seat after replaying the old process detach");
            activeIdentity = new ForgeProcessIdentity(pipe2.SimulatedPid, pipe2.SimulatedCreation, LeaderXuid);
            useSecondPipe = true;

            // Direct check for OnForgeExited + DisarmBridgeEndpointAsync offset:0 with stale afterBridgeSequence=99 on a bridgeSeq==0 pipe.
            await using var pipeFreshDisarm = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct,
                simulatedPid: 41003, simulatedCreation: baseCreation + 90_000_000L);
            var unitOpts = new ForgeAgentOptions(LocalBundleReadyOverride: true, HandoffEventTimeout: TimeSpan.FromSeconds(5));
            await using var unitAgent = new ForgeAgentActor(unitOpts);
            var unitCoord = new CoopClientCoordinator(unitAgent, unitOpts);
            unitCoord.OnForgeExited();
            var disarmEndpoint = new CoopClientCoordinator.ArmedBridgeEndpoint(1UL, 100UL, 1UL, 1);
            var disarmedSeq = await unitCoord.DisarmMatchTransportAsync(
                pipeFreshDisarm.Transport, LeaderXuid, 1UL, disarmEndpoint, gameLeaseId: null, relay: null,
                afterBridgeSequence: 99UL, tryCancelQueuedFirst: false, ct);
            TestAssert.True(pipeFreshDisarm.SnapshotAction1ObserveOffsets().First() == 0UL,
                "DisarmBridgeEndpointAsync pre-observe passed offset: 0 (no Win32 87 on fresh Forge)");
            TestAssert.True(disarmedSeq >= 1UL, "DisarmBridgeEndpointAsync observed live bridge event after offset: 0 resync");
            await unitCoord.DisposeAsync();

            // Launch the new Forge against the original seat and room.
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("asm2", ControlCommands.JoinLeaderSquad))).Ok, "Leader re-enters original room");
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct,
                () => $"Same leader adopted pipe2 and reached InRoomLobby (phase={leader.CurrentCoopPhase}, err={leader.Snapshot.Agent?.LastError?.Code}:{leader.Snapshot.Agent?.LastError?.Message}, hostPhase={host.CurrentRoomPhase}, hostErr={host.Snapshot.Host?.LastError?.Code}:{host.Snapshot.Host?.LastError?.Message})");

            pipe2.EnqueueMailboxEntry(2, $"/lobbies/{pipe2.CurrentPartyGuid:D}/start", "StartCampaign", startCampaignBody);
            await WaitUntilAsync(() => leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.HandingOff,
                ct, () => $"Match 2 armed on pipe2 without Win32 87 (err={leader.Snapshot.Agent?.LastError?.Code}:{leader.Snapshot.Agent?.LastError?.Message})");
            TestAssert.True(pipe2.SnapshotAction1ObserveOffsets().First() == 0UL,
                "ExecuteFourStepHandoffAsync pre-observe passed offset: 0");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task PersistentSquadRestoresThreeDeparturesAndOfflineRoundTrip()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("leave-lobby-keepalive");
        try
        {
            await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();

            var failFirstMatchStart = true;
            var backend = new FakeMatchBackend(onStartAsync: (_, _) =>
            {
                if (failFirstMatchStart)
                {
                    failFirstMatchStart = false;
                    throw new ForgeOperationException("DS_PLATFORM_REJECTED", "Simulated pre-handoff DS startup failure");
                }
                return Task.CompletedTask;
            });

            await using var host = new RoomAuthorityActor(new RoomAuthorityOptions(
                OverrideTcpListenPort: tcpPort,
                OverrideUdpProbePort: udpPort,
                MatchBackend: backend,
                TmsStore: new TmsStore(Path.Combine(tempDir, "host-tms")),
                DsManifestValidator: static _ => new DsRuntimeInspection(
                    true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0"),
                HandoffAckTimeout: TimeSpan.FromSeconds(5),
                PeerInactivityTimeout: TimeSpan.FromSeconds(15),
                PeerWriteTimeout: TimeSpan.FromSeconds(5),
                UdpReceiptMaxAge: TimeSpan.FromMilliseconds(800),
                WatchdogInterval: TimeSpan.FromMilliseconds(40)));
            var start = await StartHostAsync(host, tcpPort, udpPort, ct, localLeaderHosted: false);
            var inviteUri = start.Host!.ActiveInviteUri!;
            TestAssert.True(start.LocalBootstrapSecret is null, "Dedicated host issues no local bootstrap secret");

            await using var leader = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "leader-tms"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                UdpKeepaliveInterval: TimeSpan.FromMilliseconds(60), NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(leaderPipe.CreateLaunchResult())));

            await using var guest = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "guest-tms"), ApplyTmsForgeAcl: false, RelayLocalPort: 0,
                LocalBundleReadyOverride: true, UdpBurstInterval: TimeSpan.FromMilliseconds(40), UdpBurstWindow: TimeSpan.FromMilliseconds(300),
                UdpKeepaliveInterval: TimeSpan.FromMilliseconds(60), NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) => Task.FromResult(guestPipe.CreateLaunchResult())));

            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri, CoopJoin: new("Leader")))).Ok, "First remote seat joined as leader");
            TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("j1", ControlCommands.JoinCoopRoom,
                InviteUri: inviteUri, CoopJoin: new("Guest")))).Ok, "Guest join");
            TestAssert.Equal(CoopClientPhase.StagedWaiting, leader.CurrentCoopPhase, "Room staging alone did not arm leader binding");
            TestAssert.Equal(CoopClientPhase.StagedWaiting, guest.CurrentCoopPhase, "Room staging alone did not arm guest binding");
            TestAssert.True((await leader.RequestAsync(Guid.NewGuid(), new ControlRequest("ls0", ControlCommands.JoinLeaderSquad))).Ok, "Leader enter lobby");
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true, ct, "Leader lobby ready");
            var sharedParty = leaderPipe.CurrentPartyGuid;
            var leaderLoop = leader.NativeLoopControllerInstanceId;
            var switchesBeforeOffline = leaderPipe.SnapshotEvents().Count(e => e.StartsWith("Action36:Join:", StringComparison.Ordinal));
            leaderPipe.Op12MenuPhase = 1;
            leaderPipe.SimulateEnterOfflineLobby();
            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.StagedWaiting &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == false,
                ct, "OfflineLobby revoked leader readiness");

            TestAssert.True((await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("ls1", ControlCommands.JoinLeaderSquad))).Ok,
                "Guest can join while the dedicated room's leader is in OfflineLobby");
            await WaitUntilAsync(() =>
                guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby && guestPipe.CurrentPartyGuid == sharedParty,
                ct, "Guest entered the same shared Party while leader was offline");
            TestAssert.Equal(switchesBeforeOffline, leaderPipe.SnapshotEvents().Count(e => e.StartsWith("Action36:Join:", StringComparison.Ordinal)),
                "No Action 36 ran in OfflineLobby");
            leaderPipe.SimulateReturnFromOfflineToNewLocalParty(Guid.NewGuid());
            leaderPipe.Op12MenuPhase = 4;

            await WaitUntilAsync(() =>
                leader.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                leaderPipe.CurrentPartyGuid == sharedParty && leaderPipe.CoreLobbyConnected &&
                guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Leader automatically recovered the shared lobby after OfflineLobby");
            var guestLoop = guest.NativeLoopControllerInstanceId;

            // 2. RetestCoopUdp works while in InRoomLobby (does NOT throw COOP_NOT_STAGED).
            var retestReply = await guest.RequestAsync(Guid.NewGuid(), new ControlRequest("retest", ControlCommands.RetestCoopUdp));
            TestAssert.True(retestReply.Ok, $"RetestCoopUdp succeeded in InRoomLobby (err={retestReply.Error?.Code})");

            // 3. Aborted PreparingMatch (DS fails before PrepareHandoff) -> Host returns to OpenLobby -> Guest recovers UDP keepalive!
            var startCampaignBody = ForgeGameSessionCodec.EncodeStartCampaign(
                ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 }));
            leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{sharedParty:D}/start", "StartCampaign", startCampaignBody);
            await WaitUntilAsync(() =>
                host.Snapshot.Host?.LastError?.Code == "DS_PLATFORM_REJECTED" &&
                host.Snapshot.Host?.Room?.Phase == CoopRoomPhase.OpenLobby &&
                guest.CurrentCoopPhase == CoopClientPhase.InRoomLobby,
                ct, "Aborted PreparingMatch returned Host to OpenLobby");
            // Wait past UdpReceiptMaxAge (800ms): without automatic keepalive restart, Host watchdog would expire Seat 1!
            await Task.Delay(950, ct);
            TestAssert.True(host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 1).UdpVerified,
                "Remote guest UDP keepalive automatically recovered after aborted PreparingMatch and survived UdpReceiptMaxAge");

            foreach (var (client, pipe, slot) in new[] { (leader, leaderPipe, 0), (guest, guestPipe, 1), (leader, leaderPipe, 0) })
            {
                var soloParty = Guid.NewGuid();
                var switchesBeforeLeave = pipe.SnapshotEvents().Count(e => e.StartsWith("Action36:Join:", StringComparison.Ordinal));
                pipe.Op12MenuPhase = 1;
                pipe.SimulateInGameLeaveToSoloParty(soloParty);
                await WaitUntilAsync(() =>
                    client.CurrentCoopPhase == CoopClientPhase.StagedWaiting &&
                    host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == slot).Lifecycle == CoopSeatLifecycle.Staged &&
                    pipe.SnapshotLobbyGrantDetails().Any(g => g.PartyGuid == soloParty && g.Scope == CoopNativeFrames.LobbyGrantLocalStandbyFlag),
                    ct, $"Slot {slot} served its transitional party while the frontend was unsafe");
                TestAssert.Equal(switchesBeforeLeave, pipe.SnapshotEvents().Count(e => e.StartsWith("Action36:Join:", StringComparison.Ordinal)),
                    "Unsafe frontend did not run Action 36");
                pipe.Op12MenuPhase = 4;
                await WaitUntilAsync(() =>
                    client.CurrentCoopPhase == CoopClientPhase.InRoomLobby && pipe.CurrentPartyGuid == sharedParty && pipe.CoreLobbyConnected &&
                    host.Snapshot.Host?.Room is { LeaderLobbyReady: true } room &&
                    room.Seats.All(s => s is { Lifecycle: CoopSeatLifecycle.InCoreLobby, NativeLobbyReady: true }),
                    ct, () => $"Slot {slot} automatically restored the room after {soloParty:D}: {string.Join(",", pipe.SnapshotEvents().TakeLast(20))}");
            }
            TestAssert.Equal(leaderLoop, leader.NativeLoopControllerInstanceId, "Leader reused its process executor");
            TestAssert.Equal(guestLoop, guest.NativeLoopControllerInstanceId, "Guest reused its process executor");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task DecoupledLocalStandbyPersistentLoopIndependentLaunchForgeExitKeepSeatAndStaleClearGameRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
        var tempDir = CreateTempDir("decoupled-e");
        try
        {
            // 1. Standalone Forge launch (ZERO room/peer) -> persistent nativeLoopWorker runs in LocalStandby (0x100),
            //    processes LocalLobbyState (JoinLobbyRequest, InitializeLobby, UpdateCampaignUi), rejects StartCampaign!
            var localParty = Guid.NewGuid();
            await using var pipe1 = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, localParty, isLeader: true, ct: ct,
                simulatedPid: 52001, simulatedCreation: DateTime.UtcNow.ToFileTimeUtc() - 10_000_000L);
            await using var pipe2 = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct,
                simulatedPid: 52002, simulatedCreation: DateTime.UtcNow.ToFileTimeUtc() - 5_000_000L);

            var activeIdentity = new ForgeProcessIdentity(pipe1.SimulatedPid, pipe1.SimulatedCreation, LeaderXuid);
            var verifier = new MutableFakeVerifier(() => activeIdentity);
            var (tcpPort, udpPort) = AllocateTcpAndUdpPorts();
            await using var host = CreateHost(tcpPort, udpPort, new FakeMatchBackend(), new TmsStore(Path.Combine(tempDir, "host-tms")), verifier);

            var usePipe2 = false;
            var launchCalls = 0;
            var lobbyTrace = new ConcurrentQueue<string>();
            await using var agent = new ForgeAgentActor(new ForgeAgentOptions(
                TmsLocalRoot: Path.Combine(tempDir, "agent-tms"),
                ApplyTmsForgeAcl: false,
                RelayLocalPort: 0,
                LocalBundleReadyOverride: true,
                UdpBurstInterval: TimeSpan.FromMilliseconds(30),
                UdpBurstWindow: TimeSpan.FromMilliseconds(250),
                NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(25),
                ForgeSessionLauncher: (_, _) =>
                {
                    Interlocked.Increment(ref launchCalls);
                    var chosen = usePipe2 ? pipe2 : pipe1;
                    return Task.FromResult(chosen.CreateLaunchResult());
                })) { NativeLobbyTrace = lobbyTrace.Enqueue };

            // Direct pure LocalLobbyState unit checks (ArenaHoppers omitted until JoinLobbyRequest,
            // IsThunderheadCampaignAllowed=true so native Co-op UI entry isn't blocked by thunderheadAtCapacity,
            // StartCampaign strictly rejected with LOCAL_ROOM_REQUIRED)
            var localState = new LocalLobbyState();
            localState.BindLocalParty(localParty, LeaderXuid, 1UL);
            var preJoinLocal = ForgeLobbyCodec.DecodeLobbySessionParameters(localState.ProjectSnapshotBytes());
            TestAssert.True(preJoinLocal.ArenaHoppers is null, "LocalLobbyState omits ArenaHoppers before JoinLobbyRequest");
            TestAssert.True(preJoinLocal.IsThunderheadCampaignAllowed,
                "LocalLobbyState enables IsThunderheadCampaignAllowed so native Co-op Campaign menu is accessible in LocalStandby");
            var startLocal = localState.ProcessMailboxEntry(new SubmittedMailboxEntry(
                1, 1, 1, 2, $"/h5pc/lobbies/{localParty:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 0 }))));
            TestAssert.True(!startLocal.StateChanged && startLocal.RejectedCode == "LOCAL_ROOM_REQUIRED",
                $"LocalLobbyState rejects StartCampaign with LOCAL_ROOM_REQUIRED (got {startLocal.RejectedCode})");
            var joinLocal = localState.ProcessMailboxEntry(new SubmittedMailboxEntry(
                2, 1, 1, 2, $"/h5pc/lobbies/{localParty:D}/join", "JoinLobbyRequest",
                ForgeJoinCodec.EncodeJoinRequest(new JoinRequest())));
            TestAssert.True(joinLocal.StateChanged && joinLocal.RejectedCode is null, "LocalLobbyState accepts JoinLobbyRequest");
            var postJoinLocal = ForgeLobbyCodec.DecodeLobbySessionParameters(localState.ProjectSnapshotBytes());
            TestAssert.True(postJoinLocal.ArenaHoppers is { Hoppers.Count: 1 }, "LocalLobbyState populates ArenaHoppers after JoinLobbyRequest");
            TestAssert.True(postJoinLocal.IsThunderheadCampaignAllowed, "LocalLobbyState keeps IsThunderheadCampaignAllowed=true after JoinLobbyRequest");

            // Launch Forge independently BEFORE any room exists -> LocalServiceReady + LocalStandby Action 27 upload!
            var soloLaunch = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "launch-1", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu)));
            TestAssert.True(soloLaunch.Ok, $"Independent LaunchCampaign succeeded: {soloLaunch.Error?.Code}");
            await WaitUntilAsync(() =>
                pipe1.CoreLobbyConnected &&
                pipe1.SnapshotLobbyGrants().Any(g => g.PartyGuid == localParty) &&
                agent.Snapshot.Agent?.LocalServiceReady == true,
                ct, "Independent Forge launch served LocalStandby (0x100) without any room or peer");

            // Run 1 regression: entering Solo OfflineLobby revokes stale Party_Local_1 so returning to MainMenu
            // with a fresh unconnected Party_Local_2 seamlessly binds LocalStandby without self-lockout!
            var rotatedLocalParty = Guid.NewGuid();
            pipe1.SimulateEnterOfflineLobby();
            await WaitUntilAsync(() => agent.Snapshot.Agent?.LocalServiceReady == false,
                ct, "Entering OfflineLobby cleared stale LocalStandby party and revoked LocalServiceReady");
            TestAssert.True(lobbyTrace.Any(line => line.Contains("\"event\":\"action26.clearing-local\"", StringComparison.Ordinal) &&
                line.Contains($"\"grantParty\":\"{localParty:D}\"", StringComparison.Ordinal)),
                "The exact native sample that triggers clearance is retained with its previous authorized party");
            pipe1.SimulateReturnFromOfflineToNewLocalParty(rotatedLocalParty);
            await WaitUntilAsync(() =>
                pipe1.CoreLobbyConnected &&
                pipe1.SnapshotLobbyGrants().Any(g => g.PartyGuid == rotatedLocalParty) &&
                agent.Snapshot.Agent?.LocalServiceReady == true,
                ct, "Returning from OfflineLobby cleanly bound fresh Party_Local_2 in LocalStandby");
            pipe1.EnqueueMailboxEntry(2, $"/h5pc/lobbies/{rotatedLocalParty:D}/join", "JoinLobbyRequest",
                ForgeJoinCodec.EncodeJoinRequest(new JoinRequest()));
            await WaitUntilAsync(() => lobbyTrace.Any(line =>
                line.Contains("\"event\":\"action28.local\"", StringComparison.Ordinal) &&
                line.Contains($"\"party\":\"{rotatedLocalParty:D}\"", StringComparison.Ordinal) &&
                line.Contains("\"command\":\"JoinLobbyRequest\",\"outcome\":\"processed\"", StringComparison.Ordinal)),
                ct, "Local mailbox trace proves the fresh Party received JoinLobbyRequest");
            localParty = rotatedLocalParty;

            // 2. Start room & join while Forge is ALREADY running; clicking LaunchCampaign again MUST NOT fail with COOP_SESSION_ACTIVE!
            var start = await StartHostAsync(host, tcpPort, udpPort, ct);
            var parsed = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);
            var join = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("j0", ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: start.LocalBootstrapSecret,
                CoopJoin: new("Leader", LocalHostEndpoint: start.Host.Room!.AdvertisedTcpEndpoint, LocalHostFingerprint: parsed.Fingerprint,
                    RoomId: start.Host.Room.RoomId, RoomGeneration: start.Host.RoomGeneration)));
            TestAssert.True(join.Ok, $"Joined room while Forge running: {join.Error?.Code}");

            var launchInRoom = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "launch-in-room", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu)));
            TestAssert.True(launchInRoom.Ok && launchInRoom.Error?.Code != "COOP_SESSION_ACTIVE",
                $"LaunchCampaign inside active room must NOT be blocked by COOP_SESSION_ACTIVE (got ok={launchInRoom.Ok}, code={launchInRoom.Error?.Code})");
            await WaitUntilAsync(() => agent.Snapshot.Agent?.OperationActive == false,
                ct, "Hot-reuse LaunchCampaign inside room settled");

            // 3. Empty op12 blocks JoinLeaderSquad with FRONTEND_NOT_READY_FOR_COOP and ZERO party switch!
            pipe1.ReturnEmptyOp12Payload = true;
            _ = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("enter-empty-op12", ControlCommands.JoinLeaderSquad));
            await WaitUntilAsync(() => agent.Snapshot.Agent?.LastError?.Code == "FRONTEND_NOT_READY_FOR_COOP",
                ct, "Empty op12 blocked JoinLeaderSquad with FRONTEND_NOT_READY_FOR_COOP");
            TestAssert.Equal(localParty, pipe1.CurrentPartyGuid, "Empty op12 caused ZERO party switch");

            // Restore op12 & require real-Forge post-Join populated roster snapshot to flip Connected=1 (Run 2 regression!):
            // JoinLeaderSquad hot-reuses running Forge (launchCalls stays 1), pumps JoinLobbyRequest/InitializeLobby to Host,
            // uploads the updated RoomBound snapshot with Players=[leader] + IsThunderheadCampaignAllowed=true, and converges!
            pipe1.ReturnEmptyOp12Payload = false;
            pipe1.RequirePopulatedRosterToConnectOnSwitch = true;
            TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("enter-ok", ControlCommands.JoinLeaderSquad))).Ok,
                "JoinLeaderSquad succeeded with valid op12");
            await WaitUntilAsync(() =>
                agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                pipe1.CurrentPartyGuid == host.ActiveSharedPartyGuid &&
                pipe1.CoreLobbyConnected &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Hot-reused running Forge converged to Connected=true on SharedPartyGuid and unlocked LeaderLobbyReady");
            TestAssert.Equal(1, Volatile.Read(ref launchCalls), "Hot-reused already-running Forge without relaunching");

            // 4. Forge exits -> seat & room membership PRESERVED (NO auto-leave), LeaderLobbyReady REVOKED!
            pipe1.SimulateProcessExit();
            await WaitUntilAsync(() =>
                agent.CurrentCoopPhase == CoopClientPhase.StagedWaiting &&
                agent.Snapshot.Agent?.JoinedRoom is not null &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == false &&
                host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == 0).Lifecycle == CoopSeatLifecycle.Staged,
                ct, () => $"Forge exit preserved seat and revoked LeaderLobbyReady (phase={agent.CurrentCoopPhase}, joined={agent.Snapshot.Agent?.JoinedRoom is not null}, ready={host.Snapshot.Host?.Room?.LeaderLobbyReady})");

            // Relaunch Forge (pipe2) and rejoin lobby -> binds new PID cleanly!
            usePipe2 = true;
            activeIdentity = new ForgeProcessIdentity(pipe2.SimulatedPid, pipe2.SimulatedCreation, LeaderXuid);
            TestAssert.True((await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("re-enter", ControlCommands.JoinLeaderSquad))).Ok,
                "Relaunch + JoinLeaderSquad after Forge exit accepted");
            await WaitUntilAsync(() =>
                agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby &&
                pipe2.CurrentPartyGuid == host.ActiveSharedPartyGuid &&
                host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
                ct, "Relaunched Forge rebound seat and restored LeaderLobbyReady");

            // 5. Stale ClearGame push with lower RoomRevision MUST be rejected (strict monotonicity, no bypass!).
            TestAssert.True(CoopClientCoordinator.ShouldIgnoreRoomStatePushRevision(incomingRevision: 4, lastAppliedRevision: 5),
                "Lower revision must be ignored even when ClearGame is true");
            TestAssert.True(!CoopClientCoordinator.ShouldIgnoreRoomStatePushRevision(incomingRevision: 5, lastAppliedRevision: 5),
                "Equal revision allowed for idempotent refresh");
            TestAssert.True(!CoopClientCoordinator.ShouldIgnoreRoomStatePushRevision(incomingRevision: 6, lastAppliedRevision: 5),
                "Higher revision accepted");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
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
        RoomAuthorityActor host, int tcpPort, int udpPort, CancellationToken ct, string? advertisedUdp = null,
        string listenAddress = "127.0.0.1", bool localLeaderHosted = true, string? advertisedTcp = null)
    {
        var net = new CoopNetworkOptions(listenAddress, tcpPort, advertisedTcp ?? $"127.0.0.1:{tcpPort}", advertisedUdp ?? $"127.0.0.1:{udpPort}");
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

    [SupportedOSPlatform("windows")]
    private static bool HasClearGameReadyUpload(FakeForgeProbePipe pipe, int skipCount) =>
        pipe.SnapshotLobbyGrants().Skip(skipCount).Any(static g =>
        {
            var p = ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot);
            return p.SessionGameStartStatus == SessionGameStartStatus.Ready && p.GameSessionGrainId is null;
        });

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

    private static void CommitBlob(TmsStore store, string xuid, string scid, string slotRel, byte[] blob, string sha, string displayJson)
    {
        string? txId = null;
        for (var off = 0; off < blob.Length; off += CoopTmsConstants.MaxChunkBytes)
        {
            var count = Math.Min(CoopTmsConstants.MaxChunkBytes, blob.Length - off);
            var final = off + count == blob.Length;
            var res = store.PutChunk(new CoopTmsPutChunkRequest(
                xuid, scid, slotRel, txId, off, blob.AsSpan(off, count).ToArray(),
                final, final ? sha : null, displayJson));
            txId ??= res.ContinuationToken;
        }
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
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-s44-{tag}-{Guid.NewGuid():N}");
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

    private sealed class FakeMatchBackend(
        Func<MatchLaunchRequest, CancellationToken, Task>? onStartAsync = null,
        Func<ulong, CancellationToken, Task>? onStopAsync = null) : IMatchBackend
    {
        public async Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            if (onStartAsync is not null) await onStartAsync(request, ct).ConfigureAwait(false);
            return new MatchReadyTicket(
                MatchGeneration: request.MatchGeneration,
                SelectionRevision: 1,
                RunId: $"run-{request.MatchGeneration}",
                DsCreation: 987654321UL,
                GameId16: new string('a', 32),
                GameSessionGrainId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                LobbyActivityId: "11111111-2222-3333-4444-555555555555",
                ReadySinceUtc: DateTimeOffset.UtcNow,
                GameSessionStateBytes: ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState()));
        }

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct) =>
            Task.CompletedTask;

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct) =>
            onStopAsync is not null ? onStopAsync(matchGeneration, ct) : Task.CompletedTask;
    }
}
