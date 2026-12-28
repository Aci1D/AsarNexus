using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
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
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

[SupportedOSPlatform("windows")]
internal static class NetworkReliabilitySuite
{
    private const ulong LeaderXuid = 2535430000430099;
    private const ulong GuestXuid = 2533270000423508;
    private const string Suite = "Coop.NetworkReliability";

    internal static void Register(TestRegistry registry)
    {
        registry.Add(Suite, nameof(W1_HalfOpenTcpSupersedeRebind), W1_HalfOpenTcpSupersedeRebind);
        registry.Add(Suite, nameof(W2_ReconnectDuringLaunchingAndSwitchingPreservesSeat), W2_ReconnectDuringLaunchingAndSwitchingPreservesSeat);
        registry.Add(Suite, nameof(W3_ReconnectBudgetCapsHungDnsAndConnect), W3_ReconnectBudgetCapsHungDnsAndConnect);
        registry.Add(Suite, nameof(W4_MatchGrace120sProtectsHealthyUdpAndKeepsFtDs05), W4_MatchGrace120sProtectsHealthyUdpAndKeepsFtDs05);
        registry.Add(Suite, nameof(W5_UdpKeepalive5sDoubleShotSurvivesTwoPacketDrops), W5_UdpKeepalive5sDoubleShotSurvivesTwoPacketDrops);
        registry.Add(Suite, nameof(W6_UdpStageReportFailureAutoReconverges), W6_UdpStageReportFailureAutoReconverges);
        registry.Add(Suite, nameof(W6_UdpStageReportReleasesInFlightAcrossKeepaliveRestart), W6_UdpStageReportReleasesInFlightAcrossKeepaliveRestart);
        registry.Add(Suite, nameof(W7_ClientUdpRelayBurstMismatchAndPumpExitDetection), W7_ClientUdpRelayBurstMismatchAndPumpExitDetection);
        registry.Add(Suite, nameof(W8_SoloReuseLoopbackGuardAndDisconnectDiagnostics), W8_SoloReuseLoopbackGuardAndDisconnectDiagnostics);
        registry.Add(Suite, nameof(W9_NonLeaderGuestRenewsAction27AndAdvancesMissionInCampaignWorld), W9_NonLeaderGuestRenewsAction27AndAdvancesMissionInCampaignWorld);
        registry.Add(Suite, nameof(W10_MissionAdvanceAcrossArmingRebindAndDeadRelayFastAckGuard), W10_MissionAdvanceAcrossArmingRebindAndDeadRelayFastAckGuard);
    }

    private static async Task W1_HalfOpenTcpSupersedeRebind()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        await using var room = await TestRoom.StartAsync(ct);
        await using var original = await room.ConnectAsync(room.TcpProxy.Endpoint, ct);
        var seat = await room.RedeemAsync(original, ct);
        var oldHostClosed = room.TcpProxy.DisconnectClientKeepingHostHalfOpen();
        await using var replacement = await room.ConnectAsync(room.HostEndpoint, ct);
        var request = new RebindSeatRequest(room.Id, room.Generation, seat.Slot, seat.RebindSecret, null);
        await ThrowsCodeAsync("REBIND_SECRET_INVALID",
            () => replacement.RebindSeatAsync(request with { RebindSecret = new string('0', seat.RebindSecret.Length) }, ct),
            "A wrong secret cannot supersede the old connection");
        TestAssert.True(!oldHostClosed.IsCompleted && room.Host.Snapshot.Host?.Room?.Seats.Single().TcpConnected == true,
            "Host still sees the original connection after the client is cut off");

        var elapsed = Stopwatch.StartNew();
        var rebound = await replacement.RebindSeatAsync(request, ct);
        TestAssert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), "Half-open takeover takes less than one second");
        TestAssert.Equal(seat.Slot, rebound.Slot, "The seat was transferred");
        TestAssert.Equal(seat.RebindSecret, rebound.RebindSecret, "Takeover preserves the original credential");
        TestAssert.True(seat.ConnectionInstanceId != rebound.ConnectionInstanceId, "New instance owns the seat");
        await oldHostClosed.WaitAsync(TimeSpan.FromSeconds(1), ct);
        var push = await replacement.RequestRoomStateAsync(new(rebound.ConnectionInstanceId), ct);
        TestAssert.True(push.Seats.Single() is { Lifecycle: CoopSeatLifecycle.Staged, TcpConnected: true },
            "Old socket abort and disconnect notice leave the replacement online");
    }

    private static async Task W2_ReconnectDuringLaunchingAndSwitchingPreservesSeat()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var ct = budget.Token;
        foreach (var interruptSwitch in new[] { false, true })
        {
            await using var room = await TestRoom.StartAsync(ct);
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            var blocked = NewSignal();
            var launchCount = 0;
            pipe.HoldAction36Completion = interruptSwitch;
            pipe.OnAction36Held = () => blocked.TrySetResult();
            await using var agent = room.Agent(async (_, token) =>
            {
                if (Interlocked.Increment(ref launchCount) == 1 && !interruptSwitch)
                {
                    blocked.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return pipe.CreateLaunchResult();
            });
            var slot = await room.StageAsync(agent, ct);
            var joining = CommandAsync(agent, ControlCommands.JoinLeaderSquad, ct);
            await blocked.Task.WaitAsync(ct);
            TestAssert.Equal(interruptSwitch ? CoopClientPhase.SwitchingToRoom : CoopClientPhase.LaunchingForge,
                agent.CurrentCoopPhase, "Disconnected at the requested join stage");
            room.TcpProxy.SetBlackhole(true);
            var oldHostClosed = room.TcpProxy.DisconnectClientKeepingHostHalfOpen();
            await UntilAsync(() => agent.IsCoopReconnecting, ct, "join-stage reconnect starts");
            if (interruptSwitch)
                pipe.CompleteHeldAction36(executed: true);
            room.TcpProxy.SetBlackhole(false);
            await oldHostClosed.WaitAsync(ct);
            TestAssert.True(!(await joining).Ok, "The interrupted join operation settled");
            await UntilAsync(() => !agent.IsCoopReconnecting && agent.CurrentCoopPhase == CoopClientPhase.StagedWaiting,
                ct, $"join drained and seat rebound ({interruptSwitch})");
            TestAssert.Equal(slot, agent.Snapshot.Agent?.LocalSeatSlot, "The agent kept its original seat");
            TestAssert.True(room.Host.Snapshot.Host?.Room?.Seats.Single().TcpConnected == true, "Host kept the same seat online");
            if (interruptSwitch)
                TestAssert.True(agent.HasLiveForgeSession && !pipe.Transport.ProcessHasExited, "The adopted fake Forge remains alive");
            await JoinSquadAsync(agent, ct);
            TestAssert.Equal(interruptSwitch ? 1 : 2, launchCount, "Retry reuses the already adopted Forge");
        }
    }

    private static async Task W3_ReconnectBudgetCapsHungDnsAndConnect()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var dnsCancelled = NewSignal();
        var resolver = new EndpointResolver(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) dnsCancelled.TrySetResult(); }
            return [];
        });
        await ThrowsCodeAsync("PEER_CONNECT_TIMEOUT", () => PeerSessionClient.ConnectAsync(
            "held-dns.example:443", new string('a', 64), 1, IgnorePush, IgnoreDisconnect, resolver: resolver,
            connectTimeout: TimeSpan.FromMilliseconds(100), cancellationToken: ct), "Hung DNS obeys the dial timeout");
        await dnsCancelled.Task.WaitAsync(ct);

        await using var room = await TestRoom.StartAsync(ct);
        await using var agent = room.Agent(reconnectGrace: TimeSpan.FromSeconds(2));
        await room.StageAsync(agent, ct);
        room.TcpProxy.SetBlackhole(true);
        var elapsed = Stopwatch.StartNew();
        _ = room.TcpProxy.DisconnectClientKeepingHostHalfOpen();
        await UntilAsync(() => room.TcpProxy.BlackholedTcpConnections > 0, ct, "retry hung in TLS");
        await UntilAsync(() => agent.Snapshot.Agent?.LastError?.Code == "PEER_RECONNECT_TIMEOUT", ct, "reconnect budget expiry");
        TestAssert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3), "Total reconnect budget was capped at grace plus one second");
        TestAssert.True(agent.Snapshot.Agent?.LastError?.Message.Contains("initialReason=", StringComparison.Ordinal) == true,
            "Timeout retains the original reason");
    }

    private static async Task W4_MatchGrace120sProtectsHealthyUdpAndKeepsFtDs05()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var ct = budget.Token;
        var clock = new TestClock();
        var backend = new RecordingMatch();
        await using var room = await TestRoom.StartAsync(ct, clock: clock, match: backend);
        await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
        await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
        await using var leader = room.Agent((_, _) => Task.FromResult(leaderPipe.CreateLaunchResult()), clock);
        await using var guest = room.Agent((_, _) => Task.FromResult(guestPipe.CreateLaunchResult()));
        var starterSlot = await room.StageAsync(leader, ct);
        await room.StageAsync(guest, ct, tcpProxy: false);
        await JoinSquadAsync(leader, ct);
        await JoinSquadAsync(guest, ct);
        var party = room.Host.ActiveSharedPartyGuid;
        var selection = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 });
        leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{party:D}/start", "StartCampaign",
            ForgeGameSessionCodec.EncodeStartCampaign(selection));
        var launch = await backend.Launched.Task.WaitAsync(ct);
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.HandingOff &&
            leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && guest.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch,
            ct, "both fake Forge processes completed handoff");
        await room.Host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "host enters InGame");
        var relayPort = leader.ActiveRelayLocalPort ?? throw new InvalidOperationException("Missing game Relay");
        var relayEndpoint = new IPEndPoint(IPAddress.Loopback, relayPort);
        using (var echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, room.UdpPort)))
        using (var local = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            _ = await RoundTripAsync(local, echo, relayEndpoint, 11, ct);
            room.TcpProxy.SetBlackhole(true);
            _ = room.TcpProxy.DisconnectClientKeepingHostHalfOpen();
            TestAssert.True(await room.Host.AbortSeatConnectionAsync(starterSlot, ct), "Host detected the dead TCP leg");
            await UntilAsync(() => room.TcpProxy.BlackholedTcpConnections > 0 &&
                room.Host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == starterSlot).Lifecycle == CoopSeatLifecycle.DisconnectedGrace,
                ct, "starter has a held reconnect and Host grace");
            clock.Advance(TimeSpan.FromSeconds(75));
            // Include a real watchdog turn after advancing beyond the old 60s deadline.
            await Task.Delay(80, ct);
            TestAssert.Equal(CoopRoomPhase.InGame, room.Host.CurrentRoomPhase, "75 seconds of TCP loss kept the match alive");
            TestAssert.True(!backend.Stopped.Task.IsCompleted && leader.IsCoopReconnecting, "Starter still has a healthy game and reconnect budget");
            TestAssert.Equal(relayPort, leader.ActiveRelayLocalPort, "The Actor retained the same live UDP relay");
            _ = await RoundTripAsync(local, echo, relayEndpoint, 12, ct);
            room.TcpProxy.SetBlackhole(false);
            using var rebind = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var rebindBudget = CancellationTokenSource.CreateLinkedTokenSource(ct, rebind.Token);
            await UntilAsync(() => !leader.IsCoopReconnecting && room.Host.Snapshot.Host?.Room?.Seats
                .Single(s => s.Slot == starterSlot) is { Lifecycle: CoopSeatLifecycle.InMatch, TcpConnected: true },
                rebindBudget.Token, "starter rebound to the frozen roster at 75s");
            _ = await RoundTripAsync(local, echo, relayEndpoint, 13, ct);
        }

        var leave = await CommandAsync(leader, ControlCommands.LeaveCoopRoom, ct);
        TestAssert.True(leave.Ok, $"Starter left explicitly ({leave.Error?.Code})");
        TestAssert.Equal(launch.MatchGeneration, await backend.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(1), ct),
            "Explicit LeaveSession immediately stops the active match");
    }

    private static async Task W5_UdpKeepalive5sDoubleShotSurvivesTwoPacketDrops()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var clock = new TestClock(rate: 12);
        await using var room = await TestRoom.StartAsync(ct, clock: clock);
        var dropTwo = 0;
        var dropped = 0;
        await using var proxy = LoopbackFaultProxy.Udp(room.UdpPort, (down, _) =>
            !down && Volatile.Read(ref dropTwo) != 0 && Interlocked.Increment(ref dropped) <= 2);
        await using var peer = await room.ConnectAsync(room.HostEndpoint, ct);
        var seat = await room.RedeemAsync(peer, ct);
        await using var probe = new UdpProbeClient(seat.UdpTicket with { TargetEndpoint = proxy.Endpoint.ToString() },
            (byte)seat.Slot, timeProvider: clock);
        var staged = await probe.BurstProbeAsync(ct);
        TestAssert.True(staged.Succeeded, "Initial probe crosses passthrough UDP");
        _ = await peer.ReportClientStageAsync(new(true, staged.RttMs, true), ct);
        var firstSuccess = NewSignal();
        var degraded = NewSignal();
        var start = clock.GetTimestamp();
        Volatile.Write(ref dropTwo, 1);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keepalive = probe.RunKeepaliveAsync(update =>
        {
            if (update.Verified) firstSuccess.TrySetResult();
            else if (update.ConsecutiveFailures == 3) degraded.TrySetResult();
        }, run.Token);
        TestAssert.True(room.Host.Snapshot.Host?.Room?.Seats.Single().UdpVerified == true, "Host verified before dropping packets");
        await firstSuccess.Task.WaitAsync(ct);
        TestAssert.True(dropped >= 3 && clock.GetElapsedTime(start) < TimeSpan.FromSeconds(25), "The next round recovers two losses before expiry");
        TestAssert.True(room.Host.Snapshot.Host?.Room?.Seats.Single().UdpVerified == true, "Host never needed to expire the seat");
        proxy.SetBlackhole(true);
        start = clock.GetTimestamp();
        await degraded.Task.WaitAsync(ct);
        TestAssert.True(clock.GetElapsedTime(start) < TimeSpan.FromSeconds(25), "Three fully lost rounds degrade within the Host receipt limit");
        await run.CancelAsync();
        await keepalive;
    }

    private static async Task W6_UdpStageReportFailureAutoReconverges()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var hostClock = new TestClock();
        var fault = 0;
        var holdAfterFirstPong = NewSignal();
        await using var room = await TestRoom.StartAsync(ct, clock: hostClock, udpDrop: (down, _) =>
        {
            if (!down)
                return Volatile.Read(ref fault) == 2;
            if (Interlocked.CompareExchange(ref fault, 2, 1) != 1)
                return Volatile.Read(ref fault) == 2;
            hostClock.Advance(TimeSpan.FromSeconds(26));
            holdAfterFirstPong.TrySetResult();
            return false;
        });
        await using var agent = room.Agent(keepalive: TimeSpan.FromMilliseconds(130));
        await room.StageAsync(agent, ct);
        room.UdpProxy!.SetBlackhole(true);
        hostClock.Advance(TimeSpan.FromSeconds(26));
        await UntilAsync(() => room.Host.Snapshot.Host?.Room?.Seats.Single().UdpVerified == false &&
            agent.Snapshot.Agent?.JoinedRoom?.Seats.Single().UdpVerified == false, ct, "both projections observe expiry");
        var expiredRevision = room.Host.Snapshot.Host!.Room!.RoomRevision;
        Volatile.Write(ref fault, 1);
        room.UdpProxy.SetBlackhole(false);
        await holdAfterFirstPong.Task.WaitAsync(ct);
        await UntilAsync(() => room.Host.Snapshot.Host!.Room!.RoomRevision > expiredRevision &&
            room.Host.Snapshot.Host!.Room!.Seats.Single().UdpVerified == false, ct, "first recovery stage report is rejected");
        Volatile.Write(ref fault, 0);
        await UntilAsync(() => room.Host.Snapshot.Host?.Room?.Seats.Single().UdpVerified == true &&
            agent.Snapshot.Agent?.JoinedRoom?.Seats.Single().UdpVerified == true, ct, "next keepalive automatically converges");
    }

    private static async Task W6_UdpStageReportReleasesInFlightAcrossKeepaliveRestart()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = budget.Token;
        var reportBlocked = NewSignal();
        using var releaseReport = new ManualResetEventSlim();
        var reports = 0;
        var guestClock = new TestClock
        {
            BeforeStageReportTimer = () =>
            {
                if (Interlocked.Increment(ref reports) != 1)
                    return;
                reportBlocked.TrySetResult();
                releaseReport.Wait(ct);
                throw new InvalidOperationException("Fixture fault while preparing the old keepalive report");
            },
        };
        var hostClock = new TestClock();
        var backend = new RecordingMatch();
        await using var room = await TestRoom.StartAsync(ct, clock: hostClock, match: backend, udpDrop: static (_, _) => false);
        await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
        await using var leader = room.Agent((_, _) => Task.FromResult(pipe.CreateLaunchResult()));
        await using var guest = room.Agent(clock: guestClock, keepalive: TimeSpan.FromMilliseconds(130));
        try
        {
            await room.StageAsync(leader, ct);
            await JoinSquadAsync(leader, ct);
            var guestSlot = await room.StageAsync(guest, ct);
            guestClock.Advance(TimeSpan.FromSeconds(31));
            await reportBlocked.Task.WaitAsync(ct);

            var selection = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 });
            pipe.EnqueueMailboxEntry(2, $"/lobbies/{room.Host.ActiveSharedPartyGuid:D}/start", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(selection));
            var launch = await backend.Launched.Task.WaitAsync(ct);
            await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.HandingOff &&
                guest.Snapshot.Agent?.JoinedRoom?.Phase == CoopRoomPhase.HandingOff, ct, "match stops guest keepalive");
            await guest.WaitForCoopBackgroundCleanupAsync().WaitAsync(ct);

            room.UdpProxy!.SetBlackhole(true);
            hostClock.Advance(TimeSpan.FromSeconds(26));
            await room.Host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration,
                completed: false, playedLevel: launch.TargetLevel, reason: "MATCH_ENDED_UNCOMPLETED", ct: ct);
            await UntilAsync(() => guest.Snapshot.Agent?.JoinedRoom?.Phase == CoopRoomPhase.OpenLobby &&
                guest.Snapshot.Agent.JoinedRoom.Seats.Single(s => s.Slot == guestSlot).UdpVerified == false,
                ct, "guest restarts keepalive without a valid UDP receipt");
            releaseReport.Set();
            room.UdpProxy.SetBlackhole(false);
            await UntilAsync(() => Volatile.Read(ref reports) >= 2 && room.Host.Snapshot.Host?.Room?.Seats
                .Single(s => s.Slot == guestSlot) is { TcpConnected: true, UdpVerified: true },
                ct, "new keepalive reports after the old worker has been disposed");
        }
        finally
        {
            releaseReport.Set();
        }
    }

    private static async Task W7_ClientUdpRelayBurstMismatchAndPumpExitDetection()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        using var echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var reply = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var local = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        // Give the test sockets more headroom than either relay socket.
        const int testBufferBytes = 8 * 1024 * 1024;
        echo.Client.ReceiveBufferSize = local.Client.ReceiveBufferSize = testBufferBytes;
        local.Client.SendBufferSize = reply.Client.SendBufferSize = testBufferBytes;
        await using var relay = new ClientUdpRelay((IPEndPoint)echo.Client.LocalEndPoint!, localPort: 0);
        relay.Start();
        var endpoint = new IPEndPoint(IPAddress.Loopback, relay.LocalPort);
        var relayPeer = await RoundTripAsync(local, echo, endpoint, -1, ct);

        byte[] alternateReply = [1, 2, 3, 4];
        await reply.SendAsync(alternateReply, relayPeer, ct);
        await UntilAsync(() => relay.ForwardedToLocal >= 2 || relay.DroppedSourceMismatch > 0, ct,
            "reply from another port on the configured IP was processed");
        TestAssert.Equal(0L, relay.DroppedSourceMismatch, "Another source port on the configured IP is accepted");
        var receivedReply = await local.ReceiveAsync(ct);
        TestAssert.True(receivedReply.Buffer.AsSpan().SequenceEqual(alternateReply), "Alternate-port reply preserved its payload");

        const int count = 2048;
        var payloads = new byte[count][];
        var random = new Random(7);
        for (var i = 0; i < count; i++)
        {
            var payload = new byte[i == count - 1 ? 65507 : 1200];
            random.NextBytes(payload);
            BinaryPrimitives.WriteInt32LittleEndian(payload, i);
            payloads[i] = payload;
        }

        var echoTask = EchoBurstAsync();
        var receiveTask = ReceiveBurstAsync();
        foreach (var payload in payloads)
            await local.SendAsync(payload, endpoint, ct);
        await Task.WhenAll(echoTask, receiveTask);
        await UntilAsync(() => relay.ForwardedToRemote == count + 1 && relay.ForwardedToLocal == count + 2,
            ct, "both directions counted every forwarded datagram");
        TestAssert.Equal(0L, relay.SendErrors, "Burst had no send errors");

        using var wrong = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        await wrong.SendAsync(new byte[] { 255 }, relayPeer, ct);
        await UntilAsync(() => relay.DroppedSourceMismatch == 1, ct, "foreign IP counted");
        // A new valid exchange also proves a foreign packet did not reach the head of the local receive queue.
        _ = await RoundTripAsync(local, echo, endpoint, -2, ct);
        relay.ForceCloseRemoteSocketForTesting();
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        using var exitBudget = CancellationTokenSource.CreateLinkedTokenSource(exit.Token, ct);
        await UntilAsync(() => !relay.IsRunning && relay.ReceiveErrors > 0, exitBudget.Token, "broken pump stops advertising running");

        async Task EchoBurstAsync()
        {
            for (var i = 0; i < count; i++)
            {
                var packet = await echo.ReceiveAsync(ct);
                await reply.SendAsync(packet.Buffer, packet.RemoteEndPoint, ct);
            }
        }

        async Task ReceiveBurstAsync()
        {
            var seen = new HashSet<int>();
            for (var i = 0; i < count; i++)
            {
                var packet = await local.ReceiveAsync(ct);
                TestAssert.True(packet.Buffer.Length >= sizeof(int), "Burst packet included its identifier");
                var id = BinaryPrimitives.ReadInt32LittleEndian(packet.Buffer);
                TestAssert.True(id >= 0 && id < count && seen.Add(id), "Burst packet identifier is valid and unique");
                TestAssert.True(packet.Buffer.AsSpan().SequenceEqual(payloads[id]), $"Burst packet {id} preserved every byte");
            }
        }
    }

    private static async Task W8_SoloReuseLoopbackGuardAndDisconnectDiagnostics()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        await using (var room = await TestRoom.StartAsync(ct))
        await using (var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct))
        {
            var checkedIntents = new ConcurrentQueue<LaunchIntentMode>();
            await using var agent = room.Agent((launch, _) =>
            {
                TestAssert.Equal(LaunchIntentMode.MainMenu, launch.Intent, "Fixture only launches for MainMenu");
                return Task.FromResult(pipe.CreateLaunchResult());
            }, ensureLoopback: intent =>
            {
                checkedIntents.Enqueue(intent);
                throw new ForgeOperationException("FORGE_LOOPBACK_EXEMPTION_REQUIRED", "Fixture denied loopback");
            });
            var launch = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("main-menu", ControlCommands.LaunchCampaign,
                LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu))).WaitAsync(ct);
            TestAssert.True(launch.Ok, $"MainMenu launch accepted ({launch.Error?.Code})");
            await UntilAsync(() => agent.HasLiveForgeSession && agent.Snapshot.Agent?.LocalServiceReady == true, ct, "MainMenu Forge was adopted");
            await room.StageAsync(agent, ct);
            var denied = await CommandAsync(agent, ControlCommands.JoinLeaderSquad, ct);
            TestAssert.Equal("FORGE_LOOPBACK_EXEMPTION_REQUIRED", denied.Error?.Code, "MainMenu reuse returned the loopback gate error");
            TestAssert.Equal(LaunchIntentMode.StandbyLocal, checkedIntents.Single(), "Co-op reuse validates the stricter intent");
            TestAssert.True(agent.HasLiveForgeSession, "Failed reuse does not terminate the existing Forge session");
        }

        var hostReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var tls = new TlsPeerServer(IPAddress.Loopback, 0, 1, null, (_, _) => ValueTask.CompletedTask,
            notice => hostReason.TrySetResult(notice.Reason), _ => { }, inactivityTimeout: TimeSpan.FromMilliseconds(150),
            pingInterval: TimeSpan.Zero))
        {
            tls.Start();
            await using var peer = await PeerSessionClient.ConnectAsync($"127.0.0.1:{tls.BoundPort}", tls.FingerprintHex, 1,
                IgnorePush, IgnoreDisconnect, pingInterval: TimeSpan.Zero, cancellationToken: ct);
            TestAssert.Equal("PEER_INACTIVITY_TIMEOUT", await hostReason.Task.WaitAsync(ct), "Host retained read inactivity cause");
        }

        var resetReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var room = await TestRoom.StartAsync(ct))
        {
            await using var peer = await room.ConnectAsync(room.TcpProxy.Endpoint, ct, (_, reason) => resetReason.TrySetResult(reason));
            _ = await room.RedeemAsync(peer, ct);
            _ = room.TcpProxy.DisconnectClientKeepingHostHalfOpen(reset: true);
            TestAssert.Equal("SocketError:ConnectionReset", await resetReason.Task.WaitAsync(ct),
                "A real TCP reset through TLS retains its socket error");
        }

        await AssertWriterDisconnectAsync(null, "PEER_WRITE_TIMEOUT");
        await AssertWriterDisconnectAsync(new IOException("Network reset", new SocketException((int)SocketError.ConnectionReset)),
            "SocketError:ConnectionReset");
        await AssertWriterDisconnectAsync(new InvalidOperationException("Unexpected writer failure"), "InvalidOperationException");

        var stream = new GatedPeerStream();
        var queueReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queuedPeer = CreateGatedPeer(stream, queueReason, TimeSpan.FromSeconds(3));
        var pending = new List<Task> { queuedPeer.ReportClientStageAsync(new(true, 1, true), ct) };
        await stream.EnteredWrite.Task.WaitAsync(ct);
        for (var i = 0; i < PeerSessionClient.OutboundChannelCapacity; i++)
            pending.Add(queuedPeer.ReportClientStageAsync(new(true, 1, true), ct));
        stream.FeedPing();
        TestAssert.Equal("PEER_CONTROL_QUEUE_FULL", await queueReason.Task.WaitAsync(ct), "Queue overflow keeps its exact reason");
        await ThrowsCodeAsync("PEER_DISCONNECTED", () => Task.WhenAll(pending), "Overflow completes queued RPCs");
        TestAssert.True(pending.All(task => task.IsFaulted), "All RPCs were settled");

        async Task AssertWriterDisconnectAsync(Exception? failure, string expected)
        {
            var gated = new GatedPeerStream();
            var reason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var peer = CreateGatedPeer(gated, reason, failure is null ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(2));
            var first = peer.ReportClientStageAsync(new(true, 1, true), ct);
            await gated.EnteredWrite.Task.WaitAsync(ct);
            var second = peer.ReportClientStageAsync(new(true, 2, true), ct);
            if (failure is not null)
                gated.WriteRelease.SetException(failure);
            TestAssert.Equal(expected, await reason.Task.WaitAsync(TimeSpan.FromSeconds(1), ct), "Writer disconnect reason");
            await ThrowsCodeAsync("PEER_DISCONNECTED", () => Task.WhenAll(first, second), "Writer failure settles pending RPCs");
            TestAssert.True(first.IsFaulted && second.IsFaulted && peer.IsClosed, "No outstanding requests remain");
        }
    }

    private static async Task W9_NonLeaderGuestRenewsAction27AndAdvancesMissionInCampaignWorld()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = budget.Token;
        var guestClock = new TestClock();
        var backend = new RecordingMatch();
        await using var room = await TestRoom.StartAsync(ct, match: backend);
        await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
        await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);
        await using var leader = room.Agent((_, _) => Task.FromResult(leaderPipe.CreateLaunchResult()));
        await using var guest = room.Agent((_, _) => Task.FromResult(guestPipe.CreateLaunchResult()), clock: guestClock);
        var (launch, level1, mission1) = await StartTwoPlayerMatchAsync(room, backend, leader, leaderPipe, guest, ct);
        var level2 = CampaignCatalog.BuiltIn.ResolveNextPlayable(level1)!;
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.HandingOff &&
            leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch && guest.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch,
            ct, "leader and guest entered InDedicatedMatch");
        await room.Host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.InGame &&
            guestPipe.SnapshotLobbyGrants().Any(g => !string.IsNullOrEmpty(ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot).GameSessionGrainId)),
            ct, "guest uploaded initial in-match Action 27");

        // Real campaign world state on a non-leader guest must still renew Action 27 past the 60s grant lifetime.
        guestPipe.Op12InCampaignWorld = true;
        guestPipe.Op12LifecycleState = 3;
        var lobbyGrantsBefore = guestPipe.SnapshotLobbyGrants().Count;
        var relayPortBefore = guest.ActiveRelayLocalPort ?? throw new InvalidOperationException("Missing guest relay");
        guestClock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => guestPipe.SnapshotLobbyGrants().Count > lobbyGrantsBefore, ct, "guest renewed Action 27 at +20s");
        var lobbyGrantsAfterFirst = guestPipe.SnapshotLobbyGrants().Count;
        guestClock.Advance(TimeSpan.FromSeconds(50));
        await UntilAsync(() => guestPipe.SnapshotLobbyGrants().Count > lobbyGrantsAfterFirst, ct, "guest renewed Action 27 past 60s");

        var mission2 = ForgeCampaignCodec.AdvanceToMission(mission1, (int)level2.Mission, levelOffset: 0);
        await room.Host.NotifyMissionAdvanceAsync(launch.RoomGeneration, launch.MatchGeneration,
            new DsMissionAdvanceRequest(RecordingMatch.FirstMatchId, 1, mission2), ct);
        var mission2Id = await backend.WaitMissionAdvancedAsync(ct);
        await UntilAsync(() => guestPipe.SnapshotGameGrants().Any(g => ExtractMatchId(g.Snapshot) == mission2Id),
            ct, "guest uploaded Action 34 for Mission 2");
        TestAssert.Equal(relayPortBefore, guest.ActiveRelayLocalPort, "Mission advance preserved the guest UDP relay");
        TestAssert.True(guestPipe.BridgeEnabled, "Mission advance kept Action 2 armed");

        // Post-match ClearGame must also upload once LifecycleState leaves 3 even while InCampaignWorld/ReturnLatched stay set.
        var grantsBeforeEnd = guestPipe.SnapshotLobbyGrants().Count;
        guestPipe.Op12ReturnLatched = true;
        await room.Host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration,
            completed: true, playedLevel: level2, reason: "MATCH_COMPLETED", ct: ct);
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.OpenLobby, ct, "host returned to OpenLobby");
        guestPipe.Op12LifecycleState = 1;
        await UntilAsync(() => guestPipe.SnapshotLobbyGrants().Skip(grantsBeforeEnd).Any(g =>
            ForgeLobbyCodec.DecodeLobbySessionParameters(g.Snapshot) is { SessionGameStartStatus: SessionGameStartStatus.Ready, GameSessionGrainId: null }),
            ct, "non-leader guest uploaded ClearGame Action 27");
    }

    private static async Task W10_MissionAdvanceAcrossArmingRebindAndDeadRelayFastAckGuard()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var backend = new RecordingMatch();
        await using var room = await TestRoom.StartAsync(ct, match: backend);
        await using var leaderPipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
        await using var guestPipe = await FakeForgeProbePipe.CreateAsync(GuestXuid, 1, Guid.NewGuid(), isLeader: false, ct: ct);

        var guestBeforeAdopt = NewSignal();
        var releaseGuestAdopt = NewSignal();
        await using var leader = room.Agent((_, _) => Task.FromResult(leaderPipe.CreateLaunchResult()));
        await using var guest = room.Agent((_, _) => Task.FromResult(guestPipe.CreateLaunchResult()),
            onHandoffBeforeAdopt: async (_, token) =>
            {
                guestBeforeAdopt.TrySetResult();
                await releaseGuestAdopt.Task.WaitAsync(token);
            });
        var (launch, level1, mission1, leaderSlot, guestSlot) = await StartTwoPlayerMatchWithSlotsAsync(room, backend, leader, leaderPipe, guest, ct);
        var level2 = CampaignCatalog.BuiltIn.ResolveNextPlayable(level1)!;

        // 1. Guest armed Mission 1 in ArmingHandoff, TLS drops before HandoffAck, Host advances to Mission 2 while guest is offline.
        await guestBeforeAdopt.Task.WaitAsync(ct);
        room.TcpProxy.SetBlackhole(true);
        _ = room.TcpProxy.DisconnectClientKeepingHostHalfOpen();
        TestAssert.True(await room.Host.AbortSeatConnectionAsync(guestSlot, ct), "Host dropped guest TCP during PreparingMatch");
        releaseGuestAdopt.TrySetResult();
        await UntilAsync(() => guest.IsCoopReconnecting && guest.CurrentCoopPhase == CoopClientPhase.ArmingHandoff &&
            guest.ActiveRelayLocalPort is not null, ct, "guest held armed transport in ArmingHandoff while reconnecting");
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.HandingOff &&
            leader.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch, ct, "leader proceeded to HandingOff");
        await room.Host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
        await UntilAsync(() => room.Host.CurrentRoomPhase == CoopRoomPhase.InGame, ct, "host entered InGame");

        var mission2 = ForgeCampaignCodec.AdvanceToMission(mission1, (int)level2.Mission, levelOffset: 0);
        await room.Host.NotifyMissionAdvanceAsync(launch.RoomGeneration, launch.MatchGeneration,
            new DsMissionAdvanceRequest(RecordingMatch.FirstMatchId, 1, mission2), ct);
        var mission2Id = await backend.WaitMissionAdvancedAsync(ct);
        var relayPort = guest.ActiveRelayLocalPort!.Value;

        room.TcpProxy.SetBlackhole(false);
        await UntilAsync(() => !guest.IsCoopReconnecting && guest.CurrentCoopPhase == CoopClientPhase.InDedicatedMatch &&
            guestPipe.SnapshotGameGrants().Any(g => ExtractMatchId(g.Snapshot) == mission2Id),
            ct, "guest converged from ArmingHandoff to Mission 2 on rebind");
        TestAssert.Equal(relayPort, guest.ActiveRelayLocalPort, "Rebind preserved the armed UDP relay");

        // 2. Kill leader's ClientUdpRelay in InDedicatedMatch, then force direct TLS rebind -> fast-ACK rejects dead relay without aborting guest.
        leader.ForceCloseActiveRelayRemoteSocketForTesting();
        await Task.Delay(50, ct);
        TestAssert.True(await room.Host.AbortSeatConnectionAsync(leaderSlot, ct), "Host aborted leader TCP after relay death");
        await UntilAsync(() => !leader.IsCoopReconnecting &&
            leader.Snapshot.Agent?.LastError?.Code == "CLIENT_UDP_RELAY_STOPPED",
            ct, "rebind detected dead ClientUdpRelay instead of blindly fast-acking");
        TestAssert.Equal(CoopRoomPhase.InGame, room.Host.CurrentRoomPhase, "Dead relay did not abort the live match");
        TestAssert.Equal(CoopClientPhase.InDedicatedMatch, guest.CurrentCoopPhase, "Teammate stayed in match");
        TestAssert.True(!backend.Stopped.Task.IsCompleted, "LocalDS was not stopped");
    }

    private static async Task<(MatchLaunchRequest Launch, CampaignLevel Level, byte[] Mission)> StartTwoPlayerMatchAsync(
        TestRoom room, RecordingMatch backend, ForgeAgentActor leader, FakeForgeProbePipe leaderPipe, ForgeAgentActor guest, CancellationToken ct)
    {
        var (launch, level, mission, _, _) = await StartTwoPlayerMatchWithSlotsAsync(room, backend, leader, leaderPipe, guest, ct);
        return (launch, level, mission);
    }

    private static async Task<(MatchLaunchRequest Launch, CampaignLevel Level, byte[] Mission, int LeaderSlot, int GuestSlot)> StartTwoPlayerMatchWithSlotsAsync(
        TestRoom room, RecordingMatch backend, ForgeAgentActor leader, FakeForgeProbePipe leaderPipe, ForgeAgentActor guest, CancellationToken ct)
    {
        var leaderSlot = await room.StageAsync(leader, ct, tcpProxy: false);
        var guestSlot = await room.StageAsync(guest, ct);
        await JoinSquadAsync(leader, ct);
        await JoinSquadAsync(guest, ct);
        var level1 = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w3_halsey");
        var mission1 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level1.Mission,
            GameVariantDefinition = ForgeCampaignCodec.DefaultVariantDefinition,
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(2, 0u),
            ActiveZoneSet = string.Empty,
            LevelOffset = (int)level1.Sublevel,
            CoreSaveLocalOverride = string.Empty,
        });
        leaderPipe.EnqueueMailboxEntry(2, $"/lobbies/{room.Host.ActiveSharedPartyGuid:D}/start", "StartCampaign",
            ForgeGameSessionCodec.EncodeStartCampaign(mission1));
        var launch = await backend.Launched.Task.WaitAsync(ct);
        return (launch, level1, mission1, leaderSlot, guestSlot);
    }

    private static Guid ExtractMatchId(byte[] gameSessionStateBytes)
    {
        var state = ForgeGameSessionCodec.DecodeGameSessionState(gameSessionStateBytes);
        if (state.MatchSettings is not { Length: > 0 } settings)
            return Guid.Empty;
        return Guid.TryParse(ForgeMatchCodec.DecodeMatchSettings(settings)["matchId"] as string, out var parsed)
            ? parsed
            : Guid.Empty;
    }

    private static async Task<IPEndPoint> RoundTripAsync(UdpClient local, UdpClient echo, IPEndPoint endpoint, int marker, CancellationToken ct)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, marker);
        await local.SendAsync(payload, endpoint, ct);
        var uplink = await echo.ReceiveAsync(ct);
        TestAssert.True(uplink.Buffer.AsSpan().SequenceEqual(payload), "Relay uplink preserved the payload");
        await echo.SendAsync(uplink.Buffer, uplink.RemoteEndPoint, ct);
        var downlink = await local.ReceiveAsync(ct);
        TestAssert.True(downlink.Buffer.AsSpan().SequenceEqual(payload), "Relay downlink preserved the payload");
        return uplink.RemoteEndPoint;
    }

    private static async Task JoinSquadAsync(ForgeAgentActor agent, CancellationToken ct)
    {
        var result = await CommandAsync(agent, ControlCommands.JoinLeaderSquad, ct);
        TestAssert.True(result.Ok, $"Joined the squad ({result.Error?.Code}: {result.Error?.Message})");
        await UntilAsync(() => agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct, "native lobby joined");
    }

    private static Task<ControlReply> CommandAsync(ForgeAgentActor agent, string command, CancellationToken ct) =>
        agent.RequestAsync(Guid.NewGuid(), new ControlRequest(Guid.NewGuid().ToString("N"), command, WaitForJoinCompletion: true)).WaitAsync(ct);

    private static async Task UntilAsync(Func<bool> condition, CancellationToken ct, string description)
    {
        try
        {
            while (!condition())
                await Task.Delay(10, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {description}.");
        }
    }

    private static async Task ThrowsCodeAsync(string code, Func<Task> call, string description)
    {
        try { await call(); }
        catch (ForgeOperationException ex)
        {
            TestAssert.Equal(code, ex.Code, description);
            return;
        }
        throw new InvalidOperationException($"{description}. Expected {code}.");
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ValueTask IgnorePush(string connection, CoopPeerFrame frame) => ValueTask.CompletedTask;
    private static void IgnoreDisconnect(string connection, string reason) { }

    private static PeerSessionClient CreateGatedPeer(GatedPeerStream stream, TaskCompletionSource<string> disconnected, TimeSpan writeTimeout) =>
        new("gated", 1, default, new TcpClient(), stream, IgnorePush, (_, reason) => disconnected.TrySetResult(reason),
            TimeProvider.System, writeTimeout, TimeSpan.FromSeconds(5), TimeSpan.Zero, TimeSpan.FromSeconds(5));

    private sealed class GatedPeerStream : Stream
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private ReadOnlyMemory<byte> unread;
        internal TaskCompletionSource EnteredWrite { get; } = NewSignal();
        internal TaskCompletionSource WriteRelease { get; } = NewSignal();

        internal void FeedPing() => inbound.Writer.TryWrite(CoopPeerFraming.EncodeFrame(CoopPeerFraming.BuildFrame(
            "ping", CoopPeerMessageTypes.PeerPing, 1, new PeerPingPayload(1), CoopPeerJsonContext.Default.PeerPingPayload)));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (unread.IsEmpty)
                unread = await inbound.Reader.ReadAsync(ct);
            var length = Math.Min(unread.Length, buffer.Length);
            unread[..length].CopyTo(buffer);
            unread = unread[length..];
            return length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            EnteredWrite.TrySetResult();
            await WriteRelease.Task.WaitAsync(ct);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TestClock(int rate = 1) : TimeProvider
    {
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
        private readonly long realStart = Stopwatch.GetTimestamp();
        private long offset;

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref offset, elapsed.Ticks);
        public override DateTimeOffset GetUtcNow() => start.AddTicks(GetTimestamp());
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Stopwatch.GetElapsedTime(realStart).Ticks * rate + Interlocked.Read(ref offset);
        internal Action? BeforeStageReportTimer { get; init; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(5) && period == Timeout.InfiniteTimeSpan)
                BeforeStageReportTimer?.Invoke();
            return TimeProvider.System.CreateTimer(callback, state, Scale(dueTime), Scale(period));
        }

        private TimeSpan Scale(TimeSpan time) => time <= TimeSpan.Zero
            ? time
            : TimeSpan.FromMilliseconds(Math.Max(1, time.TotalMilliseconds / rate));
    }

    private sealed class RecordingMatch : IMatchBackend
    {
        public static Guid FirstMatchId { get; } = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private static readonly Guid GameId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        private readonly Channel<Guid> advancedMatchIds = Channel.CreateUnbounded<Guid>();

        internal TaskCompletionSource<MatchLaunchRequest> Launched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ulong> Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ValueTask<Guid> WaitMissionAdvancedAsync(CancellationToken ct) => advancedMatchIds.Reader.ReadAsync(ct);

        public Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            Launched.TrySetResult(request);
            return Task.FromResult(new MatchReadyTicket(request.MatchGeneration, 1, "loopback-fixture", 987654321UL,
                Convert.ToHexString(GameId.ToByteArray()), GameId.ToString("D"),
                FirstMatchId.ToString("D"), DateTimeOffset.UtcNow,
                ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState())));
        }

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> roster, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<byte[]> ApplyMissionAdvanceAsync(MissionAdvanceRequest request, CancellationToken ct)
        {
            var match = ForgeMatchCodec.DefaultMatchSettings();
            match["matchId"] = request.MatchId.ToString("D");
            match["campaignUi"] = ForgeMatchCodec.NewCampaignUi(request.CampaignClientStateBytes, null);
            var bytes = ForgeGameSessionCodec.EncodeGameSessionState(new GameSessionState
            {
                State = GameSessionStage.InGame,
                GameSessionGrainId = GameId.ToString("D"),
                GameSessionActivationNonce = 1,
                MatchSettings = ForgeMatchCodec.EncodeMatchSettings(match),
            });
            advancedMatchIds.Writer.TryWrite(request.MatchId);
            return Task.FromResult(bytes);
        }

        public Task StopMatchAsync(ulong matchGeneration, CancellationToken ct)
        {
            Stopped.TrySetResult(matchGeneration);
            return Task.CompletedTask;
        }
    }

    private sealed class TestRoom : IAsyncDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("network-reliability-").FullName;
        private readonly CoopNetworkOptions network;
        private CoopInvite invite = null!;
        private string inviteUri = null!;

        private TestRoom(TimeProvider? clock, RecordingMatch? match, Func<bool, int, bool>? udpDrop)
        {
            using var listen = new TcpListener(IPAddress.Loopback, 0);
            listen.Start();
            HostEndpoint = (IPEndPoint)listen.LocalEndpoint;
            listen.Stop();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            UdpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            TcpProxy = LoopbackFaultProxy.Tcp(HostEndpoint.Port);
            UdpProxy = udpDrop is null ? null : LoopbackFaultProxy.Udp(UdpPort, udpDrop);
            network = new CoopNetworkOptions("127.0.0.1", HostEndpoint.Port, TcpProxy.Endpoint.ToString(),
                (UdpProxy?.Endpoint ?? new IPEndPoint(IPAddress.Loopback, UdpPort)).ToString());
            Host = new RoomAuthorityActor(new RoomAuthorityOptions(OverrideTcpListenPort: HostEndpoint.Port,
                OverrideUdpProbePort: UdpPort, TimeProvider: clock, MatchBackend: match ?? new RecordingMatch(),
                TmsStore: new TmsStore(Path.Combine(root, "host")), WatchdogInterval: TimeSpan.FromMilliseconds(20),
                PeerPingInterval: TimeSpan.Zero,
                DsManifestValidator: _ => new DsRuntimeInspection(true, root, Path.Combine(root, "ds.json"), DsRuntimeKind.Overlay, "fixture")));
        }

        internal IPEndPoint HostEndpoint { get; }
        internal int UdpPort { get; }
        internal RoomAuthorityActor Host { get; }
        internal LoopbackFaultProxy TcpProxy { get; }
        internal LoopbackFaultProxy? UdpProxy { get; }
        internal string Id => invite.RoomId.ToString("D");
        internal ulong Generation => invite.Generation;

        internal static async Task<TestRoom> StartAsync(CancellationToken ct, TimeProvider? clock = null,
            RecordingMatch? match = null, Func<bool, int, bool>? udpDrop = null)
        {
            var room = new TestRoom(clock, match, udpDrop);
            try
            {
                var opts = new CoopRoomOptions(room.network, Path.Combine(room.root, "ds.json"), LocalLeaderHosted: false, ReusableInvite: true);
                var started = await room.Host.RequestAsync(Guid.NewGuid(),
                    new ControlRequest("host", ControlCommands.StartHost, RoomOptions: opts)).WaitAsync(ct);
                TestAssert.True(started.Ok, $"Managed-only room starts ({started.Error?.Code}: {started.Error?.Message})");
                room.inviteUri = started.Host!.ActiveInviteUri!;
                room.invite = CoopInviteWire.ParseInviteUri(room.inviteUri, DateTimeOffset.UtcNow);
                return room;
            }
            catch
            {
                await room.DisposeAsync();
                throw;
            }
        }

        internal ForgeAgentActor Agent(Func<ForgeLaunchRequest, CancellationToken, Task<CoopLaunchResult>>? launch = null,
            TimeProvider? clock = null, TimeSpan? reconnectGrace = null, TimeSpan? keepalive = null,
            Action<LaunchIntentMode>? ensureLoopback = null,
            Func<ulong, CancellationToken, Task>? onHandoffBeforeAdopt = null) =>
            new(new ForgeAgentOptions(TimeProvider: clock, TmsLocalRoot: Path.Combine(root, Guid.NewGuid().ToString("N")),
                ApplyTmsForgeAcl: false, LocalBundleReadyOverride: true, RelayLocalPort: 0,
                UdpBurstInterval: TimeSpan.FromMilliseconds(20), UdpBurstWindow: TimeSpan.FromMilliseconds(150),
                UdpKeepaliveInterval: keepalive, NativeLoopLobbyInterval: TimeSpan.FromMilliseconds(20),
                NativeLoopMatchInterval: TimeSpan.FromMilliseconds(20), ReconnectGraceWindow: reconnectGrace,
                ReconnectRetryInterval: TimeSpan.FromMilliseconds(25), PeerPingInterval: TimeSpan.Zero,
                ForgeSessionLauncher: launch ?? ((_, _) => throw new InvalidOperationException("This fixture does not launch Forge")),
                OnHandoffBeforeAdopt: onHandoffBeforeAdopt,
                EnsureForgeLoopback: ensureLoopback));

        internal async Task<int> StageAsync(ForgeAgentActor agent, CancellationToken ct, bool tcpProxy = true)
        {
            var uri = tcpProxy ? inviteUri : CoopInviteWire.CreateInviteUri(
                network with { AdvertisedTcpEndpoint = HostEndpoint.ToString() }, invite.RoomId, invite.Generation,
                invite.InviteToken, Convert.FromHexString(invite.Fingerprint), DateTimeOffset.FromUnixTimeSeconds(invite.ExpiresUnixSeconds),
                DateTimeOffset.UtcNow);
            var staged = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("stage", ControlCommands.JoinCoopRoom,
                CoopJoin: new CoopJoinRequest("Spartan", InviteUri: uri))).WaitAsync(ct);
            TestAssert.True(staged.Ok, $"Agent staged ({staged.Error?.Code}: {staged.Error?.Message})");
            return staged.Agent?.LocalSeatSlot ?? throw new InvalidOperationException("No local seat slot");
        }

        internal Task<PeerSessionClient> ConnectAsync(IPEndPoint endpoint, CancellationToken ct, Action<string, string>? onDisconnected = null) =>
            PeerSessionClient.ConnectAsync(endpoint.ToString(), invite.Fingerprint, Generation, IgnorePush, onDisconnected ?? IgnoreDisconnect,
                pingInterval: TimeSpan.Zero, cancellationToken: ct);

        internal Task<StageSeatResult> RedeemAsync(PeerSessionClient peer, CancellationToken ct) =>
            peer.RedeemInviteAsync(new RedeemInviteRequest(Id, Generation, invite.InviteToken, "Spartan", true), ct);

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await TcpProxy.DisposeAsync();
            if (UdpProxy is not null)
                await UdpProxy.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
