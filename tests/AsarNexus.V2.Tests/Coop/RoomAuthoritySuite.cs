using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json.Serialization.Metadata;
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

public static class RoomAuthoritySuite
{
    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.Networking", "EndpointResolverFiltersIpv4AndRejectsFakeIp", EndpointResolverFiltersIpv4AndRejectsFakeIp);
        registry.Add("Coop.Networking", "UdpProbeClientAndRelayBidirectionalAndPortConflict", UdpProbeClientAndRelayBidirectionalAndPortConflict);
        registry.Add("Coop.Networking", "UdpProbeClientKeepaliveCancelDoesNotTriggerDegradation", UdpProbeClientKeepaliveCancelDoesNotTriggerDegradation);
        registry.Add("Coop.RoomAuthority", "StagingTcpUdpVerificationSpoofRejectionAndReadyGate", StagingTcpUdpVerificationSpoofRejectionAndReadyGate);
        registry.Add("Coop.RoomAuthority", "ParallelColdStartTwoBeatBarrierAndDuplicateXuidGuard", ParallelColdStartTwoBeatBarrierAndDuplicateXuidGuard);
        registry.Add("Coop.RoomAuthority", "InForgeLobbyLateJoinLaunchBlockedAndResumeOptionsProtection", InForgeLobbyLateJoinLaunchBlockedAndResumeOptionsProtection);
        registry.Add("Coop.RoomAuthority", "PortHandoffTwoPhaseAckFtDs05DropOutAndPostMatchBarrier", PortHandoffTwoPhaseAckFtDs05DropOutAndPostMatchBarrier);
        registry.Add("Coop.RoomAuthority", "R1D_AdvanceBroadcastsAfterAppliedAndReconnectUsesCurrentMission", R1D_AdvanceBroadcastsAfterAppliedAndReconnectUsesCurrentMission);
        registry.Add("Coop.RoomAuthority", "LoopbackImpersonationConstantNonceRotateInviteKickAndStopCleanup", LoopbackImpersonationConstantNonceRotateInviteKickAndStopCleanup);
        registry.Add("Coop.RoomAuthority", "DedicatedUnattendedTopologyAndGraceExpiration", DedicatedUnattendedTopologyAndGraceExpiration);
        registry.Add("Coop.RoomAuthority", "TlsPingPongInactivityTimeoutAndHandoffRejectionRollback", TlsPingPongInactivityTimeoutAndHandoffRejectionRollback);
        registry.Add("Coop.RoomAuthority", "Tls12FallbackCompatibleWithWin10AndRetainsFingerprintPinning", Tls12FallbackCompatibleWithWin10AndRetainsFingerprintPinning);
        registry.Add("Coop.RoomAuthority", "HostShutdownWhileStagingReleasesSocketsAndPublishesCleanup", HostShutdownWhileStagingReleasesSocketsAndPublishesCleanup);
        registry.Add("Coop.RoomAuthority", "StopHostDeliversKickedFrameBeforeSocketClose", StopHostDeliversKickedFrameBeforeSocketClose);
        registry.Add("Coop.RoomAuthority", "InterleavedMatchCleanupTeardownAndFailureSurfacing", InterleavedMatchCleanupTeardownAndFailureSurfacing);
        registry.Add("Coop.RoomAuthority", "StaleRoomGenerationMatchCallbacksIgnoredAfterRestart", StaleRoomGenerationMatchCallbacksIgnoredAfterRestart);
        registry.Add("Coop.RoomAuthority", "MailboxKickMemberRejectsLocalLeaderAndHandlesMultipleKicks", MailboxKickMemberRejectsLocalLeaderAndHandlesMultipleKicks);
        registry.Add("Coop.RoomAuthority", "TmsPeerPushPullBroadcastResumeSyncAndCin030Progression", TmsPeerPushPullBroadcastResumeSyncAndCin030Progression);
        registry.Add("Coop.RoomAuthority", "LocalHostSeatUdpReadinessLeaderLeaveLobbyReEntryAndHandoffRejectionError", LocalHostSeatUdpReadinessLeaderLeaveLobbyReEntryAndHandoffRejectionError);
        registry.Add("Coop.RoomAuthority", "RunDsBootAcceptance_RoutesToMatchBackendAndBlocksWhileRoomActive", RunDsBootAcceptance_RoutesToMatchBackendAndBlocksWhileRoomActive);
        registry.Add("Coop.RoomConvergence", "TR1_DeletedFieldsEquivalenceByteSelectionAndManagedProtocolVersionRejection",
            TR1_DeletedFieldsEquivalenceByteSelectionAndManagedProtocolVersionRejection);
        registry.Add("Coop.RoomConvergence", "TR2_AsyncLocalVerifierCannotReplaceNewerProcess",
            TR2_AsyncLocalVerifierCannotReplaceNewerProcess);
        registry.Add("Coop.RoomConvergence", "TR3_FrozenStartupRebindBlocksDropIn",
            TR3_FrozenStartupRebindBlocksDropIn);
        registry.Add("Coop.RoomConvergence", nameof(CrashDetachBeforeMatchCleanupNeverOverwritesToInMatchAndReopenedLeaderStartsImmediatelyWithOnlineMembers),
            CrashDetachBeforeMatchCleanupNeverOverwritesToInMatchAndReopenedLeaderStartsImmediatelyWithOnlineMembers);
        FourPlayerHardeningTests.Register(registry);
    }

    private static async Task EndpointResolverFiltersIpv4AndRejectsFakeIp()
    {
        var resolver = new EndpointResolver((host, _) => host switch
        {
            "frp.example.com" => Task.FromResult(new[]
            {
                IPAddress.Parse("2001:db8::1"),
                IPAddress.Parse("198.18.0.5"),
                IPAddress.Parse("203.0.113.42"),
            }),
            "fakeip.example.com" => Task.FromResult(new[] { IPAddress.Parse("198.18.12.34"), IPAddress.Parse("198.19.255.1") }),
            "loopback.example.com" => Task.FromResult(new[] { IPAddress.Loopback }),
            "multicast.example.com" => Task.FromResult(new[] { IPAddress.Parse("224.0.0.251") }),
            "linklocal.example.com" => Task.FromResult(new[] { IPAddress.Parse("169.254.10.20") }),
            "empty.example.com" => Task.FromResult(Array.Empty<IPAddress>()),
            _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)),
        });

        var literal = await resolver.ResolveAsync("127.0.0.1:1343");
        TestAssert.Equal(IPAddress.Loopback, literal.Address, "Explicit loopback IPv4 literal accepted");
        TestAssert.Equal(1343, literal.Port, "Literal port");
        TestAssert.True(!literal.IsDomain, "Literal is not a domain");
        TestAssert.Equal("asarnexus-coop-host", literal.TlsTargetHost, "Literal uses fixed SNI target");

        var domain = await resolver.ResolveAsync("FRP.Example.Com:13432");
        TestAssert.Equal(IPAddress.Parse("203.0.113.42"), domain.Address, "Filtered out IPv6 and Fake-IP, kept valid IPv4");
        TestAssert.Equal(13432, domain.Port, "Domain port");
        TestAssert.True(domain.IsDomain, "Domain flagged as domain");
        TestAssert.Equal("frp.example.com", domain.TlsTargetHost, "Domain preserves canonical SNI target");

        foreach (var bad in new[] { "fakeip.example.com:1343", "loopback.example.com:1343", "multicast.example.com:1343", "linklocal.example.com:1343" })
        {
            var res = await resolver.TryResolveAsync(bad);
            TestAssert.True(!res.Ok, $"Rejected invalid domain resolution {bad}");
            TestAssert.Equal("ENDPOINT_RESOLVED_FAKE_OR_INVALID_IP", res.ErrorCode, $"Fake/invalid error code for {bad}");
        }

        var missing = await resolver.TryResolveAsync("missing.example.com:1343");
        TestAssert.True(!missing.Ok && missing.ErrorCode == "ENDPOINT_DNS_RESOLUTION_FAILED", "DNS failure reported cleanly");

        var malformed = await resolver.TryResolveAsync("198.18.0.5:1343");
        TestAssert.True(!malformed.Ok && malformed.ErrorCode == "ENDPOINT_HOST_INVALID", "Fake-IP literal rejected at parse");
    }

    private static async Task UdpProbeClientAndRelayBidirectionalAndPortConflict()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        var clock = new TestClock();
        await using var probe = new UdpConnectivityProbe(IPAddress.Loopback, port: 0, timeProvider: clock);
        probe.Start();
        TestAssert.True(probe.IsRunning && probe.BoundPort > 0, "UDP probe bound ephemeral port");

        // Port conflict test: a second probe binding the same port must fail with UDP_1343_PORT_IN_USE.
        await using var conflict = new UdpConnectivityProbe(IPAddress.Loopback, port: probe.BoundPort, timeProvider: clock);
        var conflictCode = string.Empty;
        try { conflict.Start(); }
        catch (AsarNexus.Probe.Core.Platform.ForgeOperationException ex) { conflictCode = ex.Code; }
        TestAssert.Equal("UDP_1343_PORT_IN_USE", conflictCode, "Port conflict reports UDP_1343_PORT_IN_USE");
        TestAssert.True(!conflict.IsRunning, "Failed probe stays stopped");

        var sessionId = Guid.NewGuid();
        var secret = RandomNumberGenerator.GetBytes(32);
        probe.RegisterSession(sessionId, seatSlot: 1, secret);
        TestAssert.True(!probe.HasRecentServerReceipt(sessionId, TimeSpan.FromSeconds(25)), "No receipt before ping");

        // Send forged HMAC packet and truncated packet -> must be silently dropped!
        using (var rawUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            rawUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var forged = UdpProbeWire.Encode(new UdpProbePacket(UdpProbeKind.Ping, 1, 1, 100, sessionId), RandomNumberGenerator.GetBytes(32));
            await rawUdp.SendToAsync(forged, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, probe.BoundPort), ct);
            await rawUdp.SendToAsync(new byte[12], SocketFlags.None, new IPEndPoint(IPAddress.Loopback, probe.BoundPort), ct);
            await WaitUntilAsync(() => probe.DroppedPackets >= 2, ct, "Forged/malformed packets dropped");
            TestAssert.Equal(0L, probe.VerifiedPings, "Forged packets produced zero verified pings");
            TestAssert.True(!probe.HasRecentServerReceipt(sessionId, TimeSpan.FromSeconds(25)), "Forged ping did not record receipt");
        }

        // Real bidirectional burst probe through ClientUdpRelay!
        await using var relay = new ClientUdpRelay(new IPEndPoint(IPAddress.Loopback, probe.BoundPort), localPort: 0);
        relay.Start();
        TestAssert.True(relay.IsRunning && relay.LocalPort > 0, "ClientUdpRelay started");

        var ticket = new UdpProbeTicket($"127.0.0.1:{relay.LocalPort}", sessionId, secret);
        await using var probeClient = new UdpProbeClient(
            ticket, seatSlot: 1,
            burstInterval: TimeSpan.FromMilliseconds(30),
            burstWindow: TimeSpan.FromMilliseconds(500),
            keepaliveInterval: TimeSpan.FromMilliseconds(40),
            maxConsecutiveFailures: 3);

        var burst = await probeClient.BurstProbeAsync(ct);
        TestAssert.True(burst.Succeeded && burst.RttMs is >= 0, "Bidirectional 48B UPRB burst succeeded through ClientUdpRelay");
        TestAssert.True(probe.HasRecentServerReceipt(sessionId, TimeSpan.FromSeconds(25)), "Server recorded verified receipt");
        TestAssert.True(relay.ForwardedToRemote >= 1 && relay.ForwardedToLocal >= 1, "ClientUdpRelay forwarded both directions");

        // Advance clock past 25s -> receipt expires
        clock.Advance(TimeSpan.FromSeconds(26));
        TestAssert.True(!probe.HasRecentServerReceipt(sessionId, TimeSpan.FromSeconds(25)), "Receipt expires after 25s");

        // Stop probe -> socket must be fully released immediately, AND 3 keepalive timeouts degrade UdpProbeClient!
        var releasedPort = probe.BoundPort;
        await probe.StopAsync();
        TestAssert.True(!probe.IsRunning, "Probe stopped cleanly");
        using (var rebindCheck = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            rebindCheck.ExclusiveAddressUse = true;
            rebindCheck.Bind(new IPEndPoint(IPAddress.Loopback, releasedPort));
        }

        // Keepalive degradation after 3 consecutive failures
        var degraded = new TaskCompletionSource<UdpKeepaliveUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var kaCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var failingClient = new UdpProbeClient(
            new UdpProbeTicket($"127.0.0.1:{releasedPort}", sessionId, secret),
            seatSlot: 1,
            burstInterval: TimeSpan.FromMilliseconds(10),
            burstWindow: TimeSpan.FromMilliseconds(60),
            keepaliveInterval: TimeSpan.FromMilliseconds(20),
            maxConsecutiveFailures: 3);
        var kaTask = failingClient.RunKeepaliveAsync(update =>
        {
            if (!update.Verified && update.ConsecutiveFailures >= 3)
            {
                degraded.TrySetResult(update);
                kaCts.Cancel();
            }
        }, kaCts.Token);

        var result = await degraded.Task.WaitAsync(ct);
        TestAssert.True(!result.Verified && result.ConsecutiveFailures == 3, "3 consecutive timeouts triggered UDP degradation");
        await kaTask;
    }

    private static async Task StagingTcpUdpVerificationSpoofRejectionAndReadyGate()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var clock = new TestClock();
        // Verify port conflict leaves host Stopped with UDP_1343_PORT_IN_USE
        using (var blocker = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            blocker.ExclusiveAddressUse = true;
            blocker.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var blockedPort = ((IPEndPoint)blocker.LocalEndPoint!).Port;
            await using var blockedHost = CreateHost(clock, udpPort: blockedPort);
            var blockedReply = await StartHostAsync(blockedHost, ct);
            TestAssert.True(!blockedReply.Ok && blockedReply.Error?.Code == "UDP_1343_PORT_IN_USE",
                "Occupied UDP port fails start-host with UDP_1343_PORT_IN_USE");
            TestAssert.Equal(CoopRoomPhase.Stopped, blockedHost.CurrentRoomPhase, "Failed start-host remains Stopped");
        }

        await using var host = CreateHost(clock, udpPort: 0);
        var startReply = await StartHostAsync(host, ct);
        TestAssert.True(startReply.Ok && startReply.Outcome == CommandOutcomeKind.Applied, "start-host applied");
        TestAssert.True(!string.IsNullOrEmpty(startReply.LocalBootstrapSecret), "ControlReply returns one-time LocalBootstrapSecret");
        TestAssert.Equal("OpenLobby", startReply.Host?.Phase, "Host phase is OpenLobby");
        TestAssert.True(!startReply.Host!.OperationActive, "OpenLobby is resident state, not blocking operations");

        // Secret must NEVER appear in HostSnapshot or ActiveInviteUri!
        var snapshotJson = System.Text.Json.JsonSerializer.Serialize(startReply.Host, ControlJsonContext.Default.HostSnapshot);
        TestAssert.True(!snapshotJson.Contains(startReply.LocalBootstrapSecret!, StringComparison.Ordinal),
            "HostSnapshot never contains LocalBootstrapSecret");
        var invite = CoopInviteWire.ParseInviteUri(startReply.Host.ActiveInviteUri!, clock.GetUtcNow());
        TestAssert.Equal(64, invite.Fingerprint.Length, "Invite has 64-hex SHA-256 fingerprint");
        TestAssert.Equal(host.ActiveTlsFingerprintHex, invite.Fingerprint, "Invite fingerprint matches TLS cert");

        // Connect leader (Slot 0) via LocalBootstrapSecret
        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var leaderStage = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, startReply.LocalBootstrapSecret!, "HostLeader", true, ct);
        TestAssert.Equal(0, leaderStage.Slot, "Leader got Slot 0");
        TestAssert.True(leaderStage.IsLeader, "Slot 0 is leader");

        // Replay of one-time LocalBootstrapSecret must fail!
        await using var replayClient = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var replayErr = await replayClient.ExpectErrorAsync(
            CoopPeerMessageTypes.RedeemLocalBootstrap,
            new RedeemLocalBootstrapRequest(invite.RoomId.ToString("D"), invite.Generation, startReply.LocalBootstrapSecret!, "Replay", true),
            PeerJson.RedeemLocalBootstrapRequest,
            invite.Generation, ct);
        TestAssert.Equal("LOCAL_BOOTSTRAP_REJECTED", replayErr.Code, "One-time bootstrap secret replay rejected");

        // Connect guest (Slot 1) via RedeemInvite over 127.0.0.1
        await using var guest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var guestStage = await guest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "GuestOne", false, ct);
        TestAssert.Equal(1, guestStage.Slot, "Guest got Slot 1");
        TestAssert.True(!guestStage.IsLeader, "Slot 1 is not leader");

        // Spoof check: guest lies UdpEchoObserved=true BEFORE sending real UDP packet -> MUST be rejected!
        var spoofErr = await guest.ExpectErrorAsync(
            CoopPeerMessageTypes.ReportClientStage,
            new ReportClientStageRequest(UdpEchoObserved: true, UdpRttMs: 5, LocalBundleReady: true),
            PeerJson.ReportClientStageRequest,
            invite.Generation, ct);
        TestAssert.Equal("UDP_SERVER_RECEIPT_MISSING", spoofErr.Code, "Spoofed UdpEchoObserved rejected without server receipt");

        // Legacy unified-launch RPCs MUST be rejected with PEER_MESSAGE_UNSUPPORTED!
        var legacyAsmErr = await leader.ExpectErrorAsync(
            "trigger_assemble_in_forge",
            new PeerAckPayload(true),
            PeerJson.PeerAckPayload,
            invite.Generation, ct);
        TestAssert.Equal("PEER_MESSAGE_UNSUPPORTED", legacyAsmErr.Code, "Deleted trigger_assemble_in_forge returns PEER_MESSAGE_UNSUPPORTED");
        var legacyLateErr = await guest.ExpectErrorAsync(
            "request_late_enter_forge",
            new PeerAckPayload(true),
            PeerJson.PeerAckPayload,
            invite.Generation, ct);
        TestAssert.Equal("PEER_MESSAGE_UNSUPPORTED", legacyLateErr.Code, "Deleted request_late_enter_forge returns PEER_MESSAGE_UNSUPPORTED");

        // Leader completes real 48B UPRB UDP probe
        await ProbeUdpAsync(leaderStage.UdpTicket, 0, ct);
        await leader.ReportStageAsync(invite.Generation, true, 2, true, ct: ct);

        // Guest completes real 48B UPRB UDP probe (pointing at host's actual bound UDP port)
        var guestLocalTicket = guestStage.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" };
        await ProbeUdpAsync(guestLocalTicket, 1, ct);
        await guest.ReportStageAsync(invite.Generation, true, 4, true, ct: ct);

        // Before leader binds & confirms native lobby, LeaderLobbyReady MUST be false!
        var snap = (await host.RequestAsync(Guid.NewGuid(), new("q1", ControlCommands.QueryStatus))).Host!;
        TestAssert.True(!snap.Room!.LeaderLobbyReady && snap.Room.LeaderLobbyBlockReason == "LEADER_FORGE_NOT_BOUND",
            $"LeaderLobbyReady false before leader enters native lobby (got ready={snap.Room.LeaderLobbyReady}, reason={snap.Room.LeaderLobbyBlockReason})");

        // DS readiness invariant: StartHost rejects an unready manifest via real validator, and SeatLedger/LobbyProjector
        // enforce DS_RUNTIME_NOT_READY and IsThunderheadCampaignAllowed=false without production test backdoors.
        await using (var unreadyDsHost = new RoomAuthorityActor(new RoomAuthorityOptions(
            OverrideTcpListenPort: 0,
            OverrideUdpProbePort: 0,
            TimeProvider: clock,
            DsManifestValidator: static _ => new DsRuntimeInspection(false, null, null, ErrorCode: "DS_RUNTIME_MANIFEST_INVALID", ErrorMessage: "Invalid test manifest"))))
        {
            var badStart = await StartHostAsync(unreadyDsHost, ct);
            TestAssert.True(!badStart.Ok && badStart.Error?.Code == "DS_RUNTIME_MANIFEST_INVALID",
                "StartHost rejects invalid DS manifest via validator");
        }

        var unreadyLedger = new SeatLedger(
            Guid.NewGuid(), 1, Guid.NewGuid(), RoomTopologyMode.LocalLeaderHosted, reusableInvite: true,
            dsManifestReady: false, nowUtc: clock.GetUtcNow());
        TestAssert.True(unreadyLedger.TryStageLocalLeader(Guid.NewGuid(), "inst-0", "Leader", true, out var unreadyLeader, out _),
            "Stage leader on unready DS ledger");
        unreadyLeader!.UdpVerified = true;
        var (leaderReadyUnready, unreadyReason) = unreadyLedger.EvaluateLeaderLobbyReady(CoopRoomPhase.OpenLobby, lobbyInitialized: true, partyJoinObserved: true);
        TestAssert.True(!leaderReadyUnready && unreadyReason == "DS_RUNTIME_NOT_READY",
            "Unready DS manifest blocks LeaderLobbyReady with DS_RUNTIME_NOT_READY");
        _ = unreadyLedger.BindIdentity(unreadyLeader, 2535430000430099ul, 1, PeerOriginKind.VerifiedLocalProcess);
        var unreadyProjector = new LobbyProjector();
        var unreadyParams = ForgeLobbyCodec.DecodeLobbySessionParameters(
            unreadyProjector.ProjectLobbyParametersBytes(unreadyLedger, unreadyLeader, CoopRoomPhase.OpenLobby));
        TestAssert.True(!unreadyParams.IsThunderheadCampaignAllowed,
            "LobbyProjector suppresses IsThunderheadCampaignAllowed when DS manifest is not ready");

        // Simulated 3x UDP keepalive failure reported as UdpEchoObserved=false clears UdpVerified on guest seat!
        await guest.ReportStageAsync(invite.Generation, UdpEchoObserved: false, null, true, ct: ct);
        var degradedSnap = (await host.RequestAsync(Guid.NewGuid(), new("q2", ControlCommands.QueryStatus))).Host!;
        TestAssert.True(!degradedSnap.Room!.Seats.Single(s => s.Slot == 1).UdpVerified, "Degraded guest seat UdpVerified cleared");
    }

    private static async Task ParallelColdStartTwoBeatBarrierAndDuplicateXuidGuard()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        const ulong guestXuid = 2535430000430100ul;
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(4242, 999999999L, leaderXuid));
        var clock = new TestClock();
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier);

        var start = await StartHostAsync(host, ct);
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        await using var guest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        await using var dupeGuest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);

        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
        var s1 = await guest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "Guest1", true, ct);
        var s2 = await dupeGuest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "Dupe", true, ct);

        await ProbeUdpAsync(s0.UdpTicket, 0, ct);
        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, 1, ct);
        await ProbeUdpAsync(s2.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, 2, ct);

        await leader.ReportStageAsync(invite.Generation, true, 1, true, ct: ct);
        await guest.ReportStageAsync(invite.Generation, true, 5, true, ct: ct);
        await dupeGuest.ReportStageAsync(invite.Generation, true, 6, true, ct: ct);

        // Decoupled room starts in OpenLobby with LeaderLobbyReady == false!
        var initialPush = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        TestAssert.Equal(CoopRoomPhase.OpenLobby, initialPush.RoomPhase, "Room is in OpenLobby");
        TestAssert.True(!initialPush.LeaderLobbyReady, "LeaderLobbyReady is false before leader enters native lobby");

        // Both leader and guest bind real XUIDs concurrently
        var leaderBind = await leader.BindIdentityAsync(invite.Generation, 4242, 999999999L, leaderXuid.ToString(), 1, ct);
        var guestBind = await guest.BindIdentityAsync(invite.Generation, 5555, 888888888L, guestXuid.ToString(), 1, ct);
        TestAssert.Equal(host.ActiveSharedPartyGuid, leaderBind.SharedPartyGuid, "Leader received SharedPartyGuid");
        TestAssert.Equal(host.ActiveSharedPartyGuid, guestBind.SharedPartyGuid, "Guest received SharedPartyGuid");

        // Duplicate XUID in same room MUST be blocked!
        var dupeErr = await dupeGuest.ExpectErrorAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(6666, 777777777L, guestXuid.ToString(), 1, 1UL),
            PeerJson.BindForgeIdentityRequest,
            invite.Generation, ct);
        TestAssert.Equal("DUPLICATE_XUID_IN_ROOM", dupeErr.Code, "Duplicate XUID rejected");
        await dupeGuest.LeaveSessionAsync(invite.Generation, s2.ConnectionInstanceId, ct);

        // Before JoinLobbyRequest, Field 22 ArenaHoppers MUST be omitted (null)!
        var preInitPush = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        TestAssert.True(!preInitPush.LeaderLobbyReady, "LeaderLobbyReady still false before leader InitializeLobby + native evidence");
        var preParams = ForgeLobbyCodec.DecodeLobbySessionParameters(preInitPush.NativeLobbySnapshotBody!);
        TestAssert.True(preParams.IsThunderheadCampaignAllowed, "DS readiness opens campaign navigation before any native roster exists");
        TestAssert.True(preParams.ArenaHoppers is null, "Field 22 ArenaHoppers omitted before JoinLobbyRequest");
        TestAssert.Equal(guestBind.ClientActivationNonce, preParams.LobbyActivationNonce, "Per-seat nonce projected");

        // Leader submits InitializeLobby + JoinLobbyRequest (protocol alone is NOT sufficient for LeaderLobbyReady!)
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 2 });
        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
        {
            Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
            Machine = new LocalMachineInfo(),
        });
        var leaderSubmit = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby", initBody),
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
        TestAssert.True(leaderSubmit.Receipts.All(r => r.Applied), "Leader InitializeLobby + JoinLobbyRequest applied");
        var joinResp = ForgeJoinLobbyResponseCodec.Decode(leaderSubmit.Receipts[1].Body);
        TestAssert.Equal(0, joinResp.Status, "JoinLobbyResponse status 0");
        TestAssert.Equal(leaderBind.ClientActivationNonce, joinResp.Nonce, "JoinLobbyResponse nonce matches leader");

        // Reporting Connected=false MUST NOT unlock LeaderLobbyReady!
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, leaderBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 4242, 999999999L, 1UL, 1u, connected: false, readError: 0u, ct: ct);
        var notConnectedPush = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        TestAssert.True(!notConnectedPush.LeaderLobbyReady, "Connected=false native report MUST NOT unlock LeaderLobbyReady");

        // Reporting Connected=true + ReadError=0 + SharedPartyGuid unlocks LeaderLobbyReady!
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, leaderBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 4242, 999999999L, 1UL, 1u, connected: true, readError: 0u, ct: ct);

        var readyPush = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        TestAssert.True(readyPush.LeaderLobbyReady, "LeaderLobbyReady unlocks after InitializeLobby + verified Action 26 evidence");
        var readyParams = ForgeLobbyCodec.DecodeLobbySessionParameters(readyPush.NativeLobbySnapshotBody!);
        TestAssert.Equal(leaderXuid.ToString(), readyParams.FireteamLeader, "Non-null FireteamLeader projected");
        TestAssert.True(readyParams.ArenaHoppers is { Hoppers.Count: 1 } &&
                        readyParams.ArenaHoppers.Hoppers[0].HopperId == LocalHopperCatalog.HopperId,
            "Field 22 ArenaHoppers populated after real JoinLobbyRequest");

        // Guest switches into SharedPartyGuid (LocalPlayerInfo + ReportNativeLobbyState) -> InCoreLobby!
        var localInfoBody = ForgePlayerCodec.EncodeLocalPlayerInfo(new LocalPlayerInfo { IsOnlineEnabled = true });
        var guestSubmit = await guest.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LocalPlayerInfo", localInfoBody),
        ], ct);
        TestAssert.True(guestSubmit.Receipts[0].Applied, "Guest LocalPlayerInfo applied");
        await guest.ReportNativeLobbyStateAsync(invite.Generation, s1.ConnectionInstanceId, guestBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 5555, 888888888L, 1UL, 1u, connected: true, readError: 0u, ct: ct);
        TestAssert.Equal(CoopRoomPhase.OpenLobby, host.CurrentRoomPhase, "Room stays OpenLobby with both in InCoreLobby");

        // Appearance and team update project cleanly before LeaveLobby.
        var appearBody = ForgePlayerCodec.EncodePlayerAppearanceChanged();
        var teamBody = ForgePlayerCodec.EncodeUpdateMultiplayerTeam(new UpdateMultiplayerTeam { Xuid = guestXuid.ToString(), TeamId = 3 });
        var configSubmit = await guest.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LobbyMessage", appearBody),
            new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LobbyMessage", teamBody),
        ], ct);
        TestAssert.True(configSubmit.Receipts.All(r => r.Applied), "Appearance and team updates applied");
        var afterConfig = ForgeLobbyCodec.DecodeLobbySessionParameters(configSubmit.NativeLobbySnapshotBody!);
        var guestOpts = afterConfig.Players!.Single(p => p.Key == guestXuid.ToString()).Options;
        TestAssert.Equal(1, guestOpts.ProfileChangeCounter, "Appearance incremented ProfileChangeCounter");
        TestAssert.Equal((byte)3, guestOpts.MultiplayerTeam, "MultiplayerTeam updated");
        TestAssert.Equal(2, afterConfig.Players!.Count, "Both leader and guest present before LeaveLobby");

        // LeaveLobby preserves seat & constant nonce without kicking, transitions seat to Staged, and omits ghost from Players.
        var leaveLobbyBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);
        var leaveSubmit = await guest.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(4, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LeaveLobby", leaveLobbyBody),
        ], ct);
        TestAssert.True(leaveSubmit.Receipts[0].Applied, "LeaveLobby applied");
        var afterLeave = ForgeLobbyCodec.DecodeLobbySessionParameters(leaveSubmit.NativeLobbySnapshotBody!);
        TestAssert.Equal(1, afterLeave.Players!.Count, "LeaveLobby omitted departed guest from LobbySessionParameters.Players");
        TestAssert.Equal(leaderXuid.ToString(), afterLeave.Players[0].Key, "Leader remained in LobbySessionParameters.Players");
        var guestSeatAfterLeave = host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 1);
        TestAssert.Equal(CoopSeatLifecycle.Staged, guestSeatAfterLeave.Lifecycle, "LeaveLobby preserved guest seat as Staged without kicking");

        // Guest can re-enter with the exact same constant ClientActivationNonce (no RequestLateEnterForge needed!).
        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, 1, ct);
        var guestRebind = await guest.BindIdentityAsync(invite.Generation, 5555, 888888888L, guestXuid.ToString(), 2, ct);
        TestAssert.Equal(guestBind.ClientActivationNonce, guestRebind.ClientActivationNonce, "Re-entry preserved constant ClientActivationNonce");
        var reEnterSubmit = await guest.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(5, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LocalPlayerInfo", localInfoBody),
        ], ct);
        TestAssert.True(reEnterSubmit.Receipts[0].Applied, "Re-entry LocalPlayerInfo applied");
        await guest.ReportNativeLobbyStateAsync(invite.Generation, s1.ConnectionInstanceId, guestRebind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 5555, 888888888L, 2UL, 2u, connected: true, readError: 0u, ct: ct);
        var afterReEnterPush = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        var afterReEnter = ForgeLobbyCodec.DecodeLobbySessionParameters(afterReEnterPush.NativeLobbySnapshotBody!);
        TestAssert.Equal(2, afterReEnter.Players!.Count, "Re-entered guest returned to LobbySessionParameters.Players");

        // DetachForgeProcess on leader revokes LeaderLobbyReady while preserving leader seat & nonce!
        await leader.DetachForgeProcessAsync(invite.Generation, s0.ConnectionInstanceId, 4242, 999999999L, "FORGE_EXITED", ct);
        var afterDetach = await guest.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        TestAssert.True(!afterDetach.LeaderLobbyReady, "Leader DetachForgeProcess revokes LeaderLobbyReady");
        var leaderSeatAfterDetach = afterDetach.Seats.Single(s => s.Slot == 0);
        TestAssert.Equal(CoopSeatLifecycle.Staged, leaderSeatAfterDetach.Lifecycle, "Leader seat preserved as Staged after Forge exit");
        TestAssert.True(!leaderSeatAfterDetach.ForgeProcessBound && !leaderSeatAfterDetach.NativeLobbyReady,
            "Leader ForgeProcessBound and NativeLobbyReady cleared on DetachForgeProcess");
    }

    private static async Task InForgeLobbyLateJoinLaunchBlockedAndResumeOptionsProtection()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        const ulong lateXuid = 2535430000430201ul;
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(1001, 500000L, leaderXuid));
        var matchBackend = new FakeMatchBackend();
        var clock = new TestClock();
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier, matchBackend: matchBackend);

        var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 1001, 500000L, ct);
        await using var _leader = leader;

        // 1. Score Attack ("campaignarcade") + Legendary + all 16 skulls incl. Blue (0xFFFFu)
        var arcadeState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignarcade",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(3, CampaignCatalog.AllKnownSkullsMask),
            ActiveZoneSet = string.Empty,
            LevelOffset = 0,
            CoreSaveLocalOverride = string.Empty,
        });
        var uiRes = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(10, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "UpdateCampaignUi",
                ForgeGameSessionCodec.EncodeUpdateCampaignUi(arcadeState)),
        ], ct);
        TestAssert.True(uiRes.Receipts[0].Applied, "Score Attack + Legendary + 16 skulls (Blue) accepted");

        // 2. Co-op resume with ActiveZoneSet == "" and VerifiedResume option protection
        var resumeIntent = new CoopTmsResumeIntent(
            leaderXuid.ToString(), SlotId: 5, SlotPath: "Auto/Campaign.gs", SaveRevision: 2, SaveGameVersion: 19,
            MissionId: 0, ActiveZoneSet: "", Difficulty: 3, SkullMask: (ushort)(0x0001u | CampaignCatalog.BlueSkullMask),
            ExpectedSha256Hex: new string('a', 64), IssuedAtUtc: clock.GetUtcNow());
        var (resumeOk, _) = await host.SetVerifiedResumeAsync(resumeIntent, ct);
        TestAssert.True(resumeOk, "VerifiedResume with empty ActiveZoneSet accepted");

        // Leader UI attempts to send Normal / 0 skulls for Slot 5 resume -> projector protects & aligns to save header!
        var conflictingResumeUi = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            CampaignSlotId = 5,
            ActiveZoneSet = "",
            LevelOffset = 0,
            SaveGameVersion = 19,
            CoreSaveLocalOverride = string.Empty,
        });
        var resumeUiRes = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(11, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "UpdateCampaignUi",
                ForgeGameSessionCodec.EncodeUpdateCampaignUi(conflictingResumeUi)),
        ], ct);
        TestAssert.True(resumeUiRes.Receipts[0].Applied, "Empty ActiveZoneSet co-op resume UpdateCampaignUi accepted");
        var projectedParams = ForgeLobbyCodec.DecodeLobbySessionParameters(resumeUiRes.NativeLobbySnapshotBody!);
        var storedCampaign = ForgeCampaignCodec.DecodeCampaignClientState(ForgeMatchCodec.CampaignUiClientData(projectedParams.CampaignUiProperties!)!);
        TestAssert.Equal("", storedCampaign.ActiveZoneSet, "Empty ActiveZoneSet preserved");
        TestAssert.True(CampaignCatalog.TryParseVariantOptions(storedCampaign.GameVariantOptions, out var protectedOpts), "Decode protected options");
        TestAssert.Equal(3, protectedOpts.Difficulty, "VerifiedResume protected Legendary difficulty from overwrite");
        TestAssert.Equal(0x8001u, protectedOpts.SkullMask, "VerifiedResume protected Blue+Iron skull mask from overwrite");

        // 3. Late joiner in OpenLobby: Staged waiting seat does NOT block StartCampaign!
        //    Joining seats mid-transition (IdentityBound) or late-confirming after admission freeze are handled cleanly.
        await using var waitingSeat = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var sWaiting = await waitingSeat.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "WaitingSeat", true, ct);
        await using var late = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var sLate = await late.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "LateJoiner", true, ct);
        var startBody = ForgeGameSessionCodec.EncodeStartCampaign(conflictingResumeUi);

        await ProbeUdpAsync(sLate.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)sLate.Slot, ct);
        await late.ReportStageAsync(invite.Generation, true, 3, true, ct: ct);

        // Late joiner binds and completes LocalPlayerInfo + ReportNativeLobbyState -> enters InCoreLobby, while waitingSeat stays Staged!
        var lateBind = await late.BindIdentityAsync(invite.Generation, 7777, 123456L, lateXuid.ToString(), 1, ct);
        var lateJoin = await late.SubmitMailboxAsync(invite.Generation, sLate.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LocalPlayerInfo",
                ForgePlayerCodec.EncodeLocalPlayerInfo(new LocalPlayerInfo { IsOnlineEnabled = true })),
        ], ct);
        TestAssert.True(lateJoin.Receipts[0].Applied, "Late joiner LocalPlayerInfo applied");
        await late.ReportNativeLobbyStateAsync(invite.Generation, sLate.ConnectionInstanceId, lateBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 7777, 123456L, 1UL, 1u, connected: true, readError: 0u, ct: ct);

        // StartCampaign succeeds EVEN WITH waitingSeat still Staged! WaitingSeat is NOT kicked and excluded from StartupRoster!
        var started = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(14, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign", startBody),
        ], ct);
        TestAssert.True(started.Receipts[0].Applied, "StartCampaign succeeded while waitingSeat remained Staged");
        TestAssert.Equal(CoopRoomPhase.PreparingMatch, host.CurrentRoomPhase, "Entered PreparingMatch");
        var launchReq = await matchBackend.WaitLaunchAsync(ct);
        TestAssert.Equal(2, launchReq.StartupRoster.Count, "StartupRoster froze only InCoreLobby seats (leader + late joiner, NOT waitingSeat)");
        TestAssert.True(host.Snapshot.Host!.Room!.Seats.Any(s => s.Slot == sWaiting.Slot && s.Lifecycle == CoopSeatLifecycle.Staged),
            "WaitingSeat remained Staged in room (never kicked)");
        TestAssert.Equal(3, launchReq.VariantOptions.Difficulty, "DS received protected resume difficulty");
        TestAssert.Equal(0x8001u, launchReq.VariantOptions.SkullMask, "DS received protected resume Blue+Iron skulls");
    }

    private static async Task PortHandoffTwoPhaseAckFtDs05DropOutAndPostMatchBarrier()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        const ulong guestXuid = 2535430000430100ul;
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(2001, 600000L, leaderXuid));
        var clock = new TestClock();

        int capturedUdpPort = 0;
        bool udpPortFreeBeforeDsStart = false;
        RoomAuthorityActor? hostRef = null;
        var matchBackend = new FakeMatchBackend(onBeforeStart: _ =>
        {
            // HARD PORT HANDOFF PROOF: probe MUST be stopped and OS UDP port bindable before LocalDS launches!
            TestAssert.True(!hostRef!.IsUdpProbeRunning, "UDP probe stopped before StartMatchAsync");
            using var dsSim = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            dsSim.ExclusiveAddressUse = true;
            dsSim.Bind(new IPEndPoint(IPAddress.Loopback, capturedUdpPort));
            udpPortFreeBeforeDsStart = true;
        });

        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier, matchBackend: matchBackend);
        hostRef = host;
        var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 2001, 600000L, ct);
        await using var _leader = leader;
        capturedUdpPort = host.ActiveUdpProbePort;

        // Add Guest1 into InForgeLobby
        var (guest, s1, guestNonce) = await JoinGuestToInForgeLobbyAsync(host, invite, "Guest1", guestXuid, ct);
        await using var _guest = guest;

        // Start Match 1 on w3_halsey (mission 0, Score Attack + Legendary + all 16 skulls)
        var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignarcade",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(3, CampaignCatalog.AllKnownSkullsMask),
            ActiveZoneSet = string.Empty,
            LevelOffset = 0,
            CoreSaveLocalOverride = string.Empty,
        });
        var startRes = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(20, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState)),
        ], ct);
        TestAssert.True(startRes.Receipts[0].Applied, "Match 1 StartCampaign accepted");
        var launchReq = await matchBackend.WaitLaunchAsync(ct);
        TestAssert.True(udpPortFreeBeforeDsStart, "OS UDP port was genuinely free before DS start");
        TestAssert.Equal("campaignarcade", launchReq.VariantDefinition, "Score Attack variant forwarded to DS");
        TestAssert.Equal(CampaignCatalog.AllKnownSkullsMask, launchReq.VariantOptions.SkullMask, "All 16 skulls forwarded");

        // Both peers receive PrepareHandoff with localized endpoints (127.0.0.1:1343 vs frp.example.com:13432)
        var leaderHandoff = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        var guestHandoff = await guest.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        TestAssert.Equal("127.0.0.1:1343", leaderHandoff.Handoff.Endpoint, "VerifiedLocalProcess gets 127.0.0.1:1343");
        TestAssert.Equal("frp.example.com:13432", guestHandoff.Handoff.Endpoint, "127.0.0.1 AuthenticatedRemotePeer STILL gets AdvertisedUdpEndpoint");

        // Two-phase invariant: BEFORE both ack, GameSessionGrainId MUST be null!
        var preAckPush = await leader.RequestRoomStateAsync(invite.Generation, s0.ConnectionInstanceId, ct);
        TestAssert.True(ForgeLobbyCodec.DecodeLobbySessionParameters(preAckPush.NativeLobbySnapshotBody!).GameSessionGrainId is null,
            "GameSessionGrainId strictly null before HandoffAck");

        await leader.SendHandoffAckAsync(invite.Generation, launchReq.MatchGeneration, true, s0.ConnectionInstanceId, ct);
        var partialAckPush = await leader.RequestRoomStateAsync(invite.Generation, s0.ConnectionInstanceId, ct);
        TestAssert.Equal(CoopRoomPhase.PreparingMatch, partialAckPush.RoomPhase, "Still PreparingMatch with 1/2 acks");
        TestAssert.True(ForgeLobbyCodec.DecodeLobbySessionParameters(partialAckPush.NativeLobbySnapshotBody!).GameSessionGrainId is null,
            "GameSessionGrainId strictly null while awaiting Guest HandoffAck");

        // Guest sends HandoffAck(Ok: true) -> FINAL STEP publishes GameSessionGrainId!
        await guest.SendHandoffAckAsync(invite.Generation, launchReq.MatchGeneration, true, s1.ConnectionInstanceId, ct);
        var handingOffPush = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
        var handedParams = ForgeLobbyCodec.DecodeLobbySessionParameters(handingOffPush.NativeLobbySnapshotBody!);
        TestAssert.Equal(FakeMatchBackend.FixedGameSessionGrainId, handedParams.GameSessionGrainId,
            "GameSessionGrainId published ONLY after all HandoffAcks received");

        // Enter InGame
        await host.NotifyMatchInGameAsync(launchReq.RoomGeneration, launchReq.MatchGeneration, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);

        // FT-DS-05: New player outside StartupRoster MUST be rejected with MATCH_IN_PROGRESS_NO_DROP_IN!
        await using var intruder = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var noDropIn = await intruder.ExpectErrorAsync(
            CoopPeerMessageTypes.RedeemInvite,
            new RedeemInviteRequest(invite.RoomId.ToString("D"), invite.Generation, invite.InviteToken, "Intruder", true),
            PeerJson.RedeemInviteRequest,
            invite.Generation, ct);
        TestAssert.Equal("MATCH_IN_PROGRESS_NO_DROP_IN", noDropIn.Code, "FT-DS-05 blocks new player drop-in during InGame");

        // Original StartupRoster member disconnects -> enters DisconnectedGrace -> rebinds in-match with SAME Nonce!
        await guest.DisposeAsync();
        _ = await leader.WaitForRoomStateAsync(p => p.Seats.Any(s => s.Slot == 1 && s.Lifecycle == CoopSeatLifecycle.DisconnectedGrace), ct);

        await using var reboundGuest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var reboundStage = await reboundGuest.RebindSeatAsync(invite.RoomId, invite.Generation, s1.Slot, s1.RebindSecret, guestXuid.ToString(), ct);
        TestAssert.Equal(1, reboundStage.Slot, "Rebound original slot 1 during InGame");
        var reboundState = await reboundGuest.RequestRoomStateAsync(invite.Generation, reboundStage.ConnectionInstanceId, ct);
        TestAssert.Equal(guestNonce, reboundState.ClientActivationNonce, "InGame rebind kept constant ClientActivationNonce");

        // Original non-leader member Drop-Out -> UpdateActiveRosterAsync receives strict subset [Leader]!
        await reboundGuest.LeaveSessionAsync(invite.Generation, reboundStage.ConnectionInstanceId, ct);
        var updatedRoster = await matchBackend.WaitRosterUpdateAsync(ct);
        TestAssert.Equal(1, updatedRoster.Count, "Drop-Out shrunk DS roster to 1");
        TestAssert.Equal(leaderXuid, updatedRoster[0].Xuid, "Remaining DS roster contains leader");

        // Match completes on w3_halsey -> StopMatchAsync -> UDP probe AUTOMATICALLY reopens -> selection stays under leader control (zero auto-advance)!
        var w3Halsey = CampaignCatalog.BuiltIn.ResolveByScenario("levels/campaignworld030/w3_halsey/w3_halsey");
        await host.NotifyMatchEndedAsync(launchReq.RoomGeneration, launchReq.MatchGeneration, completed: true, playedLevel: w3Halsey, ct: ct);
        var clearGamePush = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
        TestAssert.True(matchBackend.StoppedGenerations.Contains(launchReq.MatchGeneration), "Match backend stopped");
        TestAssert.True(host.IsUdpProbeRunning, "UDP probe automatically reopened after match CleanupCompleted");
        await ProbeUdpAsync(s0.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, 0, ct);

        // Verify campaign selection was NOT auto-mutated on completion (stays verbatim on w3_halsey in real Bond bytes).
        var clearGameLobby = ForgeLobbyCodec.DecodeLobbySessionParameters(clearGamePush.NativeLobbySnapshotBody!);
        var clearGameCampaignBytes = ForgeMatchCodec.CampaignUiClientData(clearGameLobby.CampaignUiProperties!)!;
        TestAssert.True(startState.AsSpan().SequenceEqual(clearGameCampaignBytes),
            "Match completion must NOT auto-advance CampaignSelectionBytes");
        var returnedState = ForgeCampaignCodec.DecodeCampaignClientState(clearGameCampaignBytes);
        TestAssert.Equal(0, returnedState.MissionId, "MissionId stayed on w3_halsey (0) after completion");
        TestAssert.Equal(0, returnedState.LevelOffset, "LevelOffset stayed on 0 after completion");

        // The next match can start before the previous return report.
        var w4State = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 1,
            GameVariantDefinition = "campaignarcade",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(3, CampaignCatalog.AllKnownSkullsMask),
            ActiveZoneSet = string.Empty,
            LevelOffset = 1,
            CoreSaveLocalOverride = string.Empty,
        });
        var match2Started = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(22, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(w4State)),
        ], ct);
        TestAssert.True(match2Started.Receipts[0].Applied, "Match 2 accepted without a post-match report");
        var launch2 = await matchBackend.WaitLaunchAsync(ct);
        TestAssert.Equal("levels/campaignworld040/w4_station/w4_station", launch2.TargetLevel.Scenario, "Match 2 targets manually selected w4_station");
    }

    private static async Task R1D_AdvanceBroadcastsAfterAppliedAndReconnectUsesCurrentMission()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        const ulong hostXuid = 2535430000806065, guestXuid = 2535430000806066;
        const int pid = 6201;
        const long creation = 928000;
        var clock = new TestClock();
        var applied = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<MissionAdvanceRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCount = 0;
        var backend = new FakeMatchBackend(onAdvanceAsync: (request, token) =>
        {
            Interlocked.Increment(ref applyCount);
            observed.TrySetResult(request);
            return applied.Task.WaitAsync(token);
        });
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: new FakeLocalVerifier(new ForgeProcessIdentity(pid, creation, hostXuid)), matchBackend: backend);
        var (invite, leader, leaderSeat) = await SetupInForgeLobbyLeaderAsync(host, clock, hostXuid, pid, creation, ct);
        await using var leaderLife = leader;
        var (guest, guestSeat, nonce) = await JoinGuestToInForgeLobbyAsync(host, invite, "Guest", guestXuid, ct);
        await using var guestLife = guest;
        var station = CampaignCatalog.BuiltIn.PlayableLevels.Single(l => l.SceneName == "w4_station");
        var meridian = CampaignCatalog.BuiltIn.ResolveNextPlayable(station)!;
        var selection = Campaign(station);
        var start = await leader.SubmitMailboxAsync(invite.Generation, leaderSeat.ConnectionInstanceId,
            [new SubmittedMailboxEntry(20, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(selection))], ct);
        TestAssert.True(start.Receipts[0].Applied, "Normal campaign starts at Station");
        var launch = await backend.WaitLaunchAsync(ct);
        var leaderHandoff = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        var guestHandoff = await guest.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, leaderSeat.ConnectionInstanceId, ct);
        await guest.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, guestSeat.ConnectionInstanceId, ct);
        await host.NotifyMatchInGameAsync(invite.Generation, launch.MatchGeneration, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);

        var native = new DsMissionAdvanceRequest(FakeMatchBackend.FirstMatchId, 1, Campaign(meridian));
        await host.NotifyMissionAdvanceAsync(invite.Generation, launch.MatchGeneration, native, ct);
        var request = await observed.Task.WaitAsync(ct);
        await host.NotifyMissionAdvanceAsync(invite.Generation, launch.MatchGeneration, native, ct);
        var stillOld = await leader.RequestRoomStateAsync(invite.Generation, leaderSeat.ConnectionInstanceId, ct);
        TestAssert.True(stillOld.MissionGeneration == 1 && request.TargetLevel.SceneName == "w1_meridian" &&
            request.MatchId != native.MatchId && request.ActiveRoster.Count == 2 && Volatile.Read(ref applyCount) == 1,
            "An in-flight duplicate does not apply twice, and the public room stays on the old mission until DPC succeeds");
        var settings = ForgeMatchCodec.DefaultMatchSettings();
        settings["matchId"] = request.MatchId.ToString("D");
        settings["campaignUi"] = ForgeMatchCodec.NewCampaignUi(request.CampaignClientStateBytes, null);
        var bytes = ForgeGameSessionCodec.EncodeGameSessionState(new GameSessionState
        {
            State = GameSessionStage.InGame,
            GameSessionGrainId = new Guid(Convert.FromHexString(leaderHandoff.Handoff.GameId16)).ToString("D"),
            GameSessionActivationNonce = 1,
            MatchSettings = ForgeMatchCodec.EncodeMatchSettings(settings),
        });
        applied.TrySetResult(bytes);

        var leaderAdvance = await leader.WaitForMessageAsync(CoopPeerMessageTypes.AdvanceMission, PeerJson.AdvanceMissionPayload, ct);
        var guestAdvance = await guest.WaitForMessageAsync(CoopPeerMessageTypes.AdvanceMission, PeerJson.AdvanceMissionPayload, ct);
        TestAssert.True(leaderAdvance.MissionGeneration == 2 && guestAdvance.MissionGeneration == 2 &&
            leaderAdvance.MatchId == request.MatchId && guestAdvance.MatchId == request.MatchId &&
            leaderAdvance.GameSessionStateBytes.AsSpan().SequenceEqual(guestAdvance.GameSessionStateBytes) &&
            host.CurrentRoomPhase == CoopRoomPhase.InGame && !host.IsUdpProbeRunning,
            "Both startup seats receive the same mission advance while the dedicated run stays active");
        await host.NotifyMissionAdvanceAsync(invite.Generation, launch.MatchGeneration, native, ct);
        await guest.DisposeAsync();
        _ = await leader.WaitForRoomStateAsync(p => p.Seats.Any(s => s.Slot == guestSeat.Slot && s.Lifecycle == CoopSeatLifecycle.DisconnectedGrace), ct);
        await using var reconnect = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        _ = await reconnect.RebindSeatAsync(invite.RoomId, invite.Generation, guestSeat.Slot, guestSeat.RebindSecret, guestXuid.ToString(), ct);
        var recovered = await reconnect.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        TestAssert.True(recovered.Handoff is { MissionGeneration: 2, ActivationNonce: var rebindNonce } && rebindNonce == nonce &&
            recovered.Handoff.GameId16 == guestHandoff.Handoff.GameId16 && recovered.Handoff.RunId == guestHandoff.Handoff.RunId &&
            recovered.Handoff.Scenario == meridian.Scenario && recovered.Handoff.GameSessionStateBytes!.AsSpan().SequenceEqual(bytes) &&
            Volatile.Read(ref applyCount) == 1,
            "Reconnect reads the committed mission snapshot, and a stale prior MatchId never reopens the transaction");

        var invalid = ForgeCampaignCodec.DecodeCampaignClientState(Campaign(CampaignCatalog.BuiltIn.ResolveNextPlayable(meridian)!));
        invalid.CampaignSlotId = 5;
        await host.NotifyMissionAdvanceAsync(invite.Generation, launch.MatchGeneration,
            new DsMissionAdvanceRequest(request.MatchId, 2, ForgeCampaignCodec.EncodeCampaignClientState(invalid)), ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
        TestAssert.True(Volatile.Read(ref applyCount) == 1 && backend.StoppedGenerations.Contains(launch.MatchGeneration),
            "A next mission carrying a resume slot is rejected before DPC and triggers controlled cleanup");

        static byte[] Campaign(CampaignLevel level) => ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0),
            LevelOffset = 0,
        });
    }

    private static async Task LoopbackImpersonationConstantNonceRotateInviteKickAndStopCleanup()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        const ulong guestXuid = 2535430000430300ul;
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(3001, 700000L, leaderXuid));
        var clock = new TestClock();
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier);

        var start = await StartHostAsync(host, ct);
        var invite1 = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        // Leader connects via LocalBootstrap
        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite1.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite1.RoomId, invite1.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);

        // Forged PID on leader -> rejected, stays LocalControlStaged!
        var forgedErr = await leader.ExpectErrorAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(9999, 700000L, leaderXuid.ToString(), 1, 1UL),
            PeerJson.BindForgeIdentityRequest,
            invite1.Generation, ct);
        TestAssert.Equal("LOCAL_PROCESS_VERIFICATION_FAILED", forgedErr.Code, "Forged PID rejected for local bootstrap");

        // Real PID -> elevates LocalControlStaged -> VerifiedLocalProcess!
        var leaderBind1 = await leader.BindIdentityAsync(invite1.Generation, 3001, 700000L, leaderXuid.ToString(), 1, ct);
        var snap1 = (await host.RequestAsync(Guid.NewGuid(), new("q1", ControlCommands.QueryStatus))).Host!;
        TestAssert.Equal(PeerOriginKind.VerifiedLocalProcess, snap1.Room!.Seats.Single(s => s.Slot == 0).Origin,
            "Leader elevated to VerifiedLocalProcess");

        // Same-XUID Forge crash restart (new PID + Creation) -> rebinds cleanly with SAME nonce!
        verifier.ActiveIdentity = new ForgeProcessIdentity(3002, 700099L, leaderXuid);
        var leaderBind2 = await leader.BindIdentityAsync(invite1.Generation, 3002, 700099L, leaderXuid.ToString(), 2, ct);
        TestAssert.Equal(leaderBind1.ClientActivationNonce, leaderBind2.ClientActivationNonce,
            "Same-XUID crash restart kept constant ClientActivationNonce");

        // Swapped XUID on anchored local connection -> rejected!
        verifier.ActiveIdentity = new ForgeProcessIdentity(3003, 700199L, leaderXuid + 1);
        var swapErr = await leader.ExpectErrorAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(3003, 700199L, (leaderXuid + 1).ToString(), 3, 1UL),
            PeerJson.BindForgeIdentityRequest,
            invite1.Generation, ct);
        TestAssert.True(swapErr.Code is "SEAT_XUID_IMMUTABLE" or "LOCAL_PROCESS_VERIFICATION_FAILED",
            "Swapped XUID rejected on anchored local connection");

        // Guest connects from 127.0.0.1 via RedeemInvite and supplies real Forge PID -> permanently AuthenticatedRemotePeer!
        await using var guest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite1.Fingerprint, ct);
        var s1 = await guest.RedeemInviteAsync(invite1.RoomId, invite1.Generation, invite1.InviteToken, "LoopbackFrpcGuest", true, ct);
        var guestBind1 = await guest.BindIdentityAsync(invite1.Generation, 3001, 700000L, guestXuid.ToString(), 1, ct);
        var snap2 = (await host.RequestAsync(Guid.NewGuid(), new("q2", ControlCommands.QueryStatus))).Host!;
        TestAssert.Equal(PeerOriginKind.AuthenticatedRemotePeer, snap2.Room!.Seats.Single(s => s.Slot == 1).Origin,
            "127.0.0.1 RedeemInvite permanently locked to AuthenticatedRemotePeer");

        // LeaveSession + rejoin via reusable invite -> EXACT SAME constant ClientActivationNonce!
        await guest.LeaveSessionAsync(invite1.Generation, s1.ConnectionInstanceId, ct);
        await using var guestRejoin = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite1.Fingerprint, ct);
        var s1Rejoin = await guestRejoin.RedeemInviteAsync(invite1.RoomId, invite1.Generation, invite1.InviteToken, "LoopbackFrpcGuest", true, ct);
        var guestBind2 = await guestRejoin.BindIdentityAsync(invite1.Generation, 8888, 111111L, guestXuid.ToString(), 2, ct);
        TestAssert.Equal(guestBind1.ClientActivationNonce, guestBind2.ClientActivationNonce,
            "Leave + rejoin kept constant ClientActivationNonce");

        // Staging guest WITHOUT XUID kicked by TargetSlot!
        await using var unverifiedGuest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite1.Fingerprint, ct);
        var s2 = await unverifiedGuest.RedeemInviteAsync(invite1.RoomId, invite1.Generation, invite1.InviteToken, "NoXuidGuest", false, ct);
        var kickSlotReply = await host.RequestAsync(Guid.NewGuid(), new("kick-slot", ControlCommands.KickMember, TargetSlot: s2.Slot));
        TestAssert.True(kickSlotReply.Ok, "KickMember by TargetSlot succeeded for unbound Staging seat");
        var kickedMsg = await unverifiedGuest.WaitForMessageAsync(CoopPeerMessageTypes.Kicked, PeerJson.PeerKickedPayload, ct);
        TestAssert.Equal("KICKED_BY_HOST", kickedMsg.Reason, "Kicked guest notified");

        // Kick bound guest by TargetXuid -> adds to blacklist and rejects future re-bind!
        var kickXuidReply = await host.RequestAsync(Guid.NewGuid(), new("kick-xuid", ControlCommands.KickMember, TargetXuid: guestXuid.ToString()));
        TestAssert.True(kickXuidReply.Ok, "KickMember by TargetXuid succeeded");
        _ = await guestRejoin.WaitForMessageAsync(CoopPeerMessageTypes.Kicked, PeerJson.PeerKickedPayload, ct);

        // Rotate invite -> old token rejected, new token works (but kicked XUID stays blacklisted!)
        var rotateReply = await host.RequestAsync(Guid.NewGuid(), new("rotate", ControlCommands.RotateInvite));
        TestAssert.True(rotateReply.Ok, "RotateInvite applied");
        var invite2 = CoopInviteWire.ParseInviteUri(rotateReply.Host!.ActiveInviteUri!, clock.GetUtcNow());
        TestAssert.True(invite2.InviteToken != invite1.InviteToken, "Invite token rotated");

        await using var oldTokenClient = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite2.Fingerprint, ct);
        var oldErr = await oldTokenClient.ExpectErrorAsync(
            CoopPeerMessageTypes.RedeemInvite,
            new RedeemInviteRequest(invite2.RoomId.ToString("D"), invite2.Generation, invite1.InviteToken, "OldToken", true),
            PeerJson.RedeemInviteRequest,
            invite2.Generation, ct);
        TestAssert.Equal("INVITE_TOKEN_INVALID", oldErr.Code, "Rotated-out invite token rejected");

        await using var bannedClient = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite2.Fingerprint, ct);
        _ = await bannedClient.RedeemInviteAsync(invite2.RoomId, invite2.Generation, invite2.InviteToken, "Banned", true, ct);
        var banErr = await bannedClient.ExpectErrorAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(9001, 222222L, guestXuid.ToString(), 1, 1UL),
            PeerJson.BindForgeIdentityRequest,
            invite2.Generation, ct);
        TestAssert.Equal("MEMBER_KICKED_BLACKLISTED", banErr.Code, "Kicked XUID blacklisted across rotate-invite");

        // stop-host releases TCP + UDP immediately and publishes CleanupCompleted!
        var cleanupSeen = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SnapshotChanged += push =>
        {
            if (push.EventKind == "CleanupCompleted")
            {
                cleanupSeen.TrySetResult(push);
            }
        };
        var udpPortBeforeStop = host.ActiveUdpProbePort;
        var stopReply = await host.RequestAsync(Guid.NewGuid(), new("stop", ControlCommands.StopHost));
        TestAssert.True(stopReply.Ok && stopReply.Host is { Phase: "LocalStandby", CleanupInProgress: false, OccupiedSeats: 0 },
            "stop-host returned host to clean LocalStandby");
        var cleanupPush = await cleanupSeen.Task.WaitAsync(ct);
        TestAssert.Equal("CleanupCompleted", cleanupPush.EventKind, "stop-host published CleanupCompleted");
        TestAssert.True(!host.IsUdpProbeRunning, "UDP probe stopped");

        using var verifyUdpFree = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        verifyUdpFree.ExclusiveAddressUse = true;
        verifyUdpFree.Bind(new IPEndPoint(IPAddress.Loopback, udpPortBeforeStop));
    }

    private static async Task DedicatedUnattendedTopologyAndGraceExpiration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        var clock = new TestClock();
        await using var host = CreateHost(
            clock,
            udpPort: 0,
            seatGraceTimeout: TimeSpan.FromMilliseconds(200),
            watchdogInterval: TimeSpan.FromMilliseconds(30));

        var start = await StartHostAsync(host, ct, localLeaderHosted: false);
        TestAssert.True(start.Ok && start.LocalBootstrapSecret is null, "DedicatedUnattended issues no LocalBootstrapSecret");
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        // First invite guest gets Slot 0 and becomes leader!
        await using var first = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await first.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "FirstPlayer", true, ct);
        TestAssert.Equal(0, s0.Slot, "DedicatedUnattended assigns Slot 0 to first guest");
        TestAssert.True(s0.IsLeader, "First guest becomes leader in DedicatedUnattended");

        await using var second = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s1 = await second.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "SecondPlayer", true, ct);
        TestAssert.Equal(1, s1.Slot, "Second guest gets Slot 1");
        TestAssert.True(!s1.IsLeader, "Second guest is not leader yet");

        await ProbeUdpAsync(s0.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, 0, ct);
        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, 1, ct);
        await first.ReportStageAsync(invite.Generation, true, 1, true, ct: ct);
        await second.ReportStageAsync(invite.Generation, true, 1, true, ct: ct);
        var leaderBind = await first.BindIdentityAsync(invite.Generation, 9450, 711000L, "2535430000004801", 1, ct);
        var guestBind = await second.BindIdentityAsync(invite.Generation, 9451, 711001L, "2535430000004802", 1, ct);
        var party = leaderBind.SharedPartyGuid;
        var path = $"/h5pc/lobbies/{party:D}";
        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest());
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby { InitialFireteamJoinabilityStatus = 2 });
        await first.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, path, "InitializeLobby", initBody),
            new SubmittedMailboxEntry(2, 1, 1, 2, path + "/join", "JoinLobbyRequest", joinBody),
        ], ct);
        await first.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, leaderBind.AdmissionGeneration,
            party, 9450, 711000L, 1, 1, connected: true, readError: 0, ct: ct);
        TestAssert.True(host.CurrentLeaderLobbyReady, "Dedicated leader initially entered");

        var leaveBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);
        await first.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(3, 1, 1, 2, path, "LeaveLobby", leaveBody)], ct);
        var entered = await second.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
            [new SubmittedMailboxEntry(1, 1, 1, 2, path + "/join", "JoinLobbyRequest", joinBody)], ct);
        TestAssert.True(entered.Receipts.Single().Applied, "Dedicated guest joined SharedPartyGuid while leader was away");
        await second.ReportNativeLobbyStateAsync(invite.Generation, s1.ConnectionInstanceId, guestBind.AdmissionGeneration,
            party, 9451, 711001L, 1, 1, connected: true, readError: 0, ct: ct);
        var staged = await second.RequestRoomStateAsync(invite.Generation, s1.ConnectionInstanceId, ct);
        TestAssert.True(!staged.LeaderLobbyReady && staged.Seats.Single(s => s.Slot == 1).Lifecycle == CoopSeatLifecycle.InCoreLobby,
            "Guest is in CoreLobby while leader remains unready");
        var startCampaign = ForgeGameSessionCodec.EncodeStartCampaign(
            ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 0 }));
        var blocked = await second.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
            [new SubmittedMailboxEntry(4, 1, 1, 2, path, "StartCampaign", startCampaign)], ct);
        TestAssert.True(blocked.Receipts.Single() is { Applied: false, Code: "CAMPAIGN_LEADER_REQUIRED" } &&
                        host.CurrentRoomPhase == CoopRoomPhase.OpenLobby, "Only the dedicated room leader can start the match");

        await first.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(5, 1, 1, 2, path + "/join", "JoinLobbyRequest", joinBody)], ct);
        await first.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, leaderBind.AdmissionGeneration,
            party, 9450, 711000L, 1, 2, connected: true, readError: 0, ct: ct);
        TestAssert.True(host.CurrentLeaderLobbyReady, "Same Forge binding restored leader readiness");

        // First disconnects -> grace expires -> Slot 0 cleared and Slot 1 promoted to leader!
        await first.DisposeAsync();
        await WaitUntilAsync(() => (host.Snapshot.Host?.PendingSeatHolds ?? 0) == 1, ct, "Seat entered DisconnectedGrace");
        clock.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => (host.Snapshot.Host?.OccupiedSeats ?? 0) == 1, ct, "Grace expired and released slot");
        var after = host.Snapshot.Host!;
        TestAssert.True(after.Room!.Seats.Single().Slot == 1 && after.Room.Seats.Single().IsLeader,
            "DedicatedUnattended promoted remaining seat to leader after grace expiry");
    }

    private static async Task TlsPingPongInactivityTimeoutAndHandoffRejectionRollback()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        // Part A: PeerPing/PeerPong echo + inactivity timeout -> DisconnectedGrace with Staging IsReady=false!
        var clock = new TestClock();
        await using (var idleHost = new RoomAuthorityActor(new RoomAuthorityOptions(
            OverrideTcpListenPort: 0,
            OverrideUdpProbePort: 0,
            TimeProvider: clock,
            DsManifestValidator: static _ => new DsRuntimeInspection(true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0"),
            PeerInactivityTimeout: TimeSpan.FromMilliseconds(250),
            PeerPingInterval: Timeout.InfiniteTimeSpan,
            WatchdogInterval: TimeSpan.FromMilliseconds(40))))
        {
            var start = await StartHostAsync(idleHost, ct);
            var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());
            await using var peer = await TestPeerClient.ConnectAsync(idleHost.ActiveTcpPort, invite.Fingerprint, ct);
            var seat = await peer.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "PingGuest", true, ct);
            await ProbeUdpAsync(seat.UdpTicket with { TargetEndpoint = $"127.0.0.1:{idleHost.ActiveUdpProbePort}" }, (byte)seat.Slot, ct);
            await peer.ReportStageAsync(invite.Generation, true, 2, true, ct: ct);

            // Client sends PeerPing -> server echoes PeerPong directly off-mailbox!
            var pong = await peer.PingAsync(invite.Generation, 12345678L, ct);
            TestAssert.Equal(12345678L, pong.ClientSendTicks, "PeerPing/PeerPong echoed ticks");

            // Go silent past PeerInactivityTimeout (250ms) -> server drops connection and moves seat to DisconnectedGrace!
            await WaitUntilAsync(() =>
                idleHost.Snapshot.Host?.Room?.Seats.FirstOrDefault(s => s.Slot == 1) is { Lifecycle: CoopSeatLifecycle.DisconnectedGrace, TcpConnected: false },
                ct, "Inactivity timeout transitioned seat to DisconnectedGrace");
        }

        // Part B: HandoffAck(Ok: false) immediately aborts PreparingMatch, stops DS, reopens UDP probe, returns to OpenLobby!
        const ulong leaderXuid = 2535430000430099ul;
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(5001, 800000L, leaderXuid));
        var backend = new FakeMatchBackend();
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier, matchBackend: backend);
        var (inv, leader, s0) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 5001, 800000L, ct);
        await using var _leader = leader;

        var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            ActiveZoneSet = string.Empty,
            LevelOffset = 0,
            CoreSaveLocalOverride = string.Empty,
        });
        _ = await leader.SubmitMailboxAsync(inv.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(10, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState)),
        ], ct);
        var launch = await backend.WaitLaunchAsync(ct);
        _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);

        // Client rejects handoff (e.g., Action 2 failed) -> host must NEVER publish GameSessionGrainId, must surface error, stop DS & reopen UDP probe!
        await leader.SendHandoffAckAsync(inv.Generation, launch.MatchGeneration, ok: false, s0.ConnectionInstanceId, ct);
        var rolledBack = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
        TestAssert.Equal("CLIENT_HANDOFF_REJECTED", host.Snapshot.Host?.LastError?.Code, "Rejected HandoffAck surfaced CLIENT_HANDOFF_REJECTED into Host LastError");
        TestAssert.True(ForgeLobbyCodec.DecodeLobbySessionParameters(rolledBack.NativeLobbySnapshotBody!).GameSessionGrainId is null,
            "Aborted handoff never published GameSessionGrainId");
        TestAssert.True(backend.StoppedGenerations.Contains(launch.MatchGeneration), "Aborted handoff stopped DS backend");
        TestAssert.True(host.IsUdpProbeRunning, "Aborted handoff automatically reopened UDP probe");
    }

    private static async Task HostShutdownWhileStagingReleasesSocketsAndPublishesCleanup()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        var clock = new TestClock();
        await using var host = CreateHost(clock, udpPort: 0);
        var start = await StartHostAsync(host, ct);
        TestAssert.True(start.Ok, "Host started into Staging");
        var udpPort = host.ActiveUdpProbePort;
        var tcpPort = host.ActiveTcpPort;

        var events = new List<string>();
        host.SnapshotChanged += push =>
        {
            lock (events) { events.Add(push.EventKind); }
        };

        var shutdownReply = await host.RequestAsync(Guid.NewGuid(), new("shut", ControlCommands.Shutdown)).WaitAsync(ct);
        TestAssert.True(shutdownReply is { Ok: true, Outcome: CommandOutcomeKind.Applied, Host: { Phase: "Stopped", CleanupInProgress: false } },
            "Shutdown while Staging completed cleanly");
        lock (events)
        {
            TestAssert.True(events.Contains("CleanupCompleted") && events.Contains("ShutdownApplied"),
                "Shutdown published CleanupCompleted before ShutdownApplied");
        }

        // Verify both UDP and TCP ports are genuinely free after Shutdown!
        using (var udpCheck = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            udpCheck.ExclusiveAddressUse = true;
            udpCheck.Bind(new IPEndPoint(IPAddress.Loopback, udpPort));
        }
        var tcpCheck = new TcpListener(IPAddress.Loopback, tcpPort);
        tcpCheck.Start();
        tcpCheck.Stop();
    }

    private static async Task UdpProbeClientKeepaliveCancelDoesNotTriggerDegradation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        // Bind a silent blackhole UDP socket so we deterministically observe the in-flight keepalive ping.
        using var blackhole = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        blackhole.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var blackholePort = ((IPEndPoint)blackhole.LocalEndPoint!).Port;

        var pingReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[256];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                _ = await blackhole.ReceiveFromAsync(buf, SocketFlags.None, any, ct);
                pingReceived.TrySetResult();
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }, ct);

        var updates = new List<UdpKeepaliveUpdate>();
        var ticket = new UdpProbeTicket($"127.0.0.1:{blackholePort}", Guid.NewGuid(), RandomNumberGenerator.GetBytes(32));
        await using var client = new UdpProbeClient(
            ticket,
            seatSlot: 0,
            burstInterval: TimeSpan.FromMilliseconds(10),
            burstWindow: TimeSpan.FromSeconds(2),
            keepaliveInterval: TimeSpan.FromMilliseconds(15),
            maxConsecutiveFailures: 1);

        using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keepaliveTask = client.RunKeepaliveAsync(u =>
        {
            lock (updates) { updates.Add(u); }
        }, keepaliveCts.Token);

        await pingReceived.Task.WaitAsync(ct);
        await keepaliveCts.CancelAsync();
        await keepaliveTask.WaitAsync(ct);
        await recvTask.WaitAsync(ct);

        lock (updates)
        {
            TestAssert.Equal(0, updates.Count, "Canceling RunKeepaliveAsync mid-probe must never emit a degradation callback");
        }
    }

    private static async Task StopHostDeliversKickedFrameBeforeSocketClose()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;

        var clock = new TestClock();
        await using var host = CreateHost(clock, udpPort: 0);
        var start = await StartHostAsync(host, ct);
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        await using var guest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        _ = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
        _ = await guest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "Guest", true, ct);

        var stopTask = host.RequestAsync(Guid.NewGuid(), new("stop-kick", ControlCommands.StopHost)).WaitAsync(ct);
        var leaderKick = await leader.WaitForMessageAsync(CoopPeerMessageTypes.Kicked, PeerJson.PeerKickedPayload, ct);
        var guestKick = await guest.WaitForMessageAsync(CoopPeerMessageTypes.Kicked, PeerJson.PeerKickedPayload, ct);

        TestAssert.Equal("HOST_STOPPED", leaderKick.Reason, "Leader received HOST_STOPPED Kicked frame before TLS close");
        TestAssert.Equal("HOST_STOPPED", guestKick.Reason, "Guest received HOST_STOPPED Kicked frame before TLS close");

        var stopReply = await stopTask;
        TestAssert.True(stopReply is { Ok: true, Host: { Phase: "LocalStandby", CleanupInProgress: false } },
            "StopHost completed cleanly after flushing Kicked frames");
    }

    private static async Task InterleavedMatchCleanupTeardownAndFailureSurfacing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(6001, 910000L, leaderXuid));
        var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            ActiveZoneSet = string.Empty,
            LevelOffset = 0,
            CoreSaveLocalOverride = string.Empty,
        });

        // Subtest A: MATCH_STOP_FAILED and UDP probe reopen failure surface cleanly into LastError when room stays open.
        var fixedPortA = ReserveEphemeralUdpPort();
        var failStopOnce = true;
        var backendA = new FakeMatchBackend(onStopAsync: (_, _) =>
        {
            if (failStopOnce)
            {
                failStopOnce = false;
                return Task.FromException(new InvalidOperationException("Simulated DS stop failure"));
            }

            return Task.CompletedTask;
        });

        await using (var hostA = CreateHost(clock, udpPort: fixedPortA, localVerifier: verifier, matchBackend: backendA))
        {
            var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(hostA, clock, leaderXuid, 6001, 910000L, ct);
            await using var _leader = leader;
            var (remoteGuest, s1, _) = await JoinGuestToInForgeLobbyAsync(hostA, invite, "RemoteGuest", 2535430000430601ul, ct);
            await using var _remoteGuest = remoteGuest;

            // Match 1: StopMatchAsync throws -> surfaces MATCH_STOP_FAILED in LastError!
            _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(10, 1, 1, 2, $"/h5pc/lobbies/{hostA.ActiveSharedPartyGuid:D}", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(startState)),
            ], ct);
            var launch1 = await backendA.WaitLaunchAsync(ct);
            _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            _ = await remoteGuest.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);

            // Verify [P1-4]: unverified remote seat cannot spoof UdpEchoObserved=true while probe phase is inactive,
            // whereas IsLocalHostSeat keeps UdpVerified=true without downgrading.
            await leader.ReportStageAsync(invite.Generation, UdpEchoObserved: false, null, true, ct: ct);
            TestAssert.True(hostA.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 0) is { UdpVerified: true, UdpRttMs: null },
                "Local host seat stays UdpVerified=true, UdpRttMs=null even during PreparingMatch");

            await remoteGuest.ReportStageAsync(invite.Generation, UdpEchoObserved: false, null, true, ct: ct);
            var probeInactiveErr = await remoteGuest.ExpectErrorAsync(
                CoopPeerMessageTypes.ReportClientStage,
                new ReportClientStageRequest(UdpEchoObserved: true, UdpRttMs: 1, LocalBundleReady: true),
                PeerJson.ReportClientStageRequest,
                invite.Generation, ct);
            TestAssert.Equal("UDP_PROBE_INACTIVE", probeInactiveErr.Code,
                "Unverified remote seat rejected with UDP_PROBE_INACTIVE when probe phase is inactive");

            await remoteGuest.LeaveSessionAsync(invite.Generation, s1.ConnectionInstanceId, ct);
            await leader.SendHandoffAckAsync(invite.Generation, launch1.MatchGeneration, ok: true, s0.ConnectionInstanceId, ct);
            _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
            await hostA.NotifyMatchInGameAsync(launch1.RoomGeneration, launch1.MatchGeneration, ct);
            _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);

            await hostA.NotifyMatchEndedAsync(launch1.RoomGeneration, launch1.MatchGeneration, completed: false, ct: ct);
            var afterEnd1 = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
            TestAssert.Equal("MATCH_STOP_FAILED", hostA.Snapshot.Host?.LastError?.Code,
                "StopMatchAsync failure surfaced into LastError");
            TestAssert.True(hostA.IsUdpProbeRunning, "UDP probe still reopened after StopMatchAsync failure");

            // Match 2: Hold fixedPortA externally during cleanup so UdpProbe reopen fails -> surfaces error into LastError!
            await ProbeUdpAsync(s0.UdpTicket with { TargetEndpoint = $"127.0.0.1:{hostA.ActiveUdpProbePort}" }, 0, ct);
            await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, afterEnd1.AdmissionGeneration,
                hostA.ActiveSharedPartyGuid, 6001, 910000L, 1UL, 1u, connected: true, readError: 0u, clearPostMatchReturn: true, ct: ct);
            _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(11, 1, 1, 2, $"/h5pc/lobbies/{hostA.ActiveSharedPartyGuid:D}", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(startState)),
            ], ct);
            var launch2 = await backendA.WaitLaunchAsync(ct);
            _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);

            using (var portBlocker = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                portBlocker.ExclusiveAddressUse = true;
                portBlocker.Bind(new IPEndPoint(IPAddress.Loopback, fixedPortA));

                await leader.SendHandoffAckAsync(invite.Generation, launch2.MatchGeneration, ok: false, s0.ConnectionInstanceId, ct);
                _ = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
                TestAssert.True(!hostA.IsUdpProbeRunning, "UDP probe could not reopen while port was blocked");
                TestAssert.Equal("UDP_1343_PORT_IN_USE", hostA.Snapshot.Host?.LastError?.Code,
                    "UDP probe reopen failure surfaced into LastError");
            }
        }

        // Subtest B: Interleaved BeginMatchCleanup + StopHost MUST NOT leak/rebind 1343/udp and throws zero ObjectDisposedException.
        var fixedPortB = ReserveEphemeralUdpPort();
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backendB = new FakeMatchBackend(onStopAsync: async (_, _) =>
        {
            stopEntered.TrySetResult();
            await stopRelease.Task.WaitAsync(ct);
        });

        await using (var hostB = CreateHost(clock, udpPort: fixedPortB, localVerifier: verifier, matchBackend: backendB))
        {
            var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(hostB, clock, leaderXuid, 6001, 910000L, ct);
            await using var _leader = leader;

            _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(20, 1, 1, 2, $"/h5pc/lobbies/{hostB.ActiveSharedPartyGuid:D}", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(startState)),
            ], ct);
            var launch = await backendB.WaitLaunchAsync(ct);
            _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, ok: true, s0.ConnectionInstanceId, ct);
            _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
            await hostB.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
            _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);

            // Start match cleanup; once StopMatchAsync is actively in-flight, trigger StopHost concurrently!
            await hostB.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration, completed: false, ct: ct);
            await stopEntered.Task.WaitAsync(ct);

            var stopHostTask = hostB.RequestAsync(Guid.NewGuid(), new("stop-interleaved", ControlCommands.StopHost)).WaitAsync(ct);
            await WaitUntilAsync(() => hostB.CurrentRoomPhase == CoopRoomPhase.Stopping, ct, "Host entered Stopping while cleanup in flight");

            stopRelease.TrySetResult();
            var stopReply = await stopHostTask;
            TestAssert.True(stopReply is { Ok: true, Host: { Phase: "LocalStandby", CleanupInProgress: false } },
                "Interleaved StopHost settled cleanly");
            TestAssert.True(!hostB.IsUdpProbeRunning, "Interleaved cleanup did NOT reopen UDP probe after StopHost");

            using var verifyFree = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            verifyFree.ExclusiveAddressUse = true;
            verifyFree.Bind(new IPEndPoint(IPAddress.Loopback, fixedPortB));
        }

        // Subtest C: StopHost while StartMatchAsync is in flight cancels MatchPrepCts cleanly before calling StopMatchAsync.
        var fixedPortC = ReserveEphemeralUdpPort();
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startCanceledBeforeStop = false;
        var startSettled = 0;
        var backendC = new FakeMatchBackend(
            onStartAsync: async (_, startToken) =>
            {
                startEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, startToken);
                }
                finally
                {
                    Interlocked.Exchange(ref startSettled, 1);
                }
            },
            onStopAsync: (_, _) =>
            {
                startCanceledBeforeStop = Volatile.Read(ref startSettled) == 1;
                return Task.CompletedTask;
            });

        await using (var hostC = CreateHost(clock, udpPort: fixedPortC, localVerifier: verifier, matchBackend: backendC))
        {
            var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(hostC, clock, leaderXuid, 6001, 910000L, ct);
            await using var _leader = leader;

            _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(30, 1, 1, 2, $"/h5pc/lobbies/{hostC.ActiveSharedPartyGuid:D}", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(startState)),
            ], ct);
            await startEntered.Task.WaitAsync(ct);

            var stopReply = await hostC.RequestAsync(Guid.NewGuid(), new("stop-during-prep", ControlCommands.StopHost)).WaitAsync(ct);
            TestAssert.True(stopReply is { Ok: true, Host: { Phase: "LocalStandby", CleanupInProgress: false } },
                "StopHost during StartMatchAsync settled cleanly");
            TestAssert.True(startCanceledBeforeStop, "MatchPrepCts canceled and awaited cleanly before StopMatchAsync");
            TestAssert.True(!hostC.IsUdpProbeRunning, "UDP probe remains stopped after canceling match prep");

            using var verifyFreeC = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            verifyFreeC.ExclusiveAddressUse = true;
            verifyFreeC.Bind(new IPEndPoint(IPAddress.Loopback, fixedPortC));
        }

        // Cancellation reuses the same teardown snapshot after a timed-out physical stop.
        var port = ReserveEphemeralUdpPort();
        var firstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalls = 0;
        using var dsPort = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var retryBackend = new FakeMatchBackend(onStopAsync: async (_, _) =>
        {
            if (Interlocked.Increment(ref stopCalls) == 1)
            {
                firstStop.TrySetResult();
                await finishFirstStop.Task.WaitAsync(ct);
                throw new ForgeOperationException("DS_STOP_TIMEOUT", "Fake DS process still owns the port.");
            }
            retryStop.TrySetResult();
            await confirmExit.Task.WaitAsync(ct);
            dsPort.Close();
        });
        await using var retryHost = CreateHost(clock, udpPort: port, localVerifier: verifier, matchBackend: retryBackend);
        var (retryInvite, retryLeader, retrySeat) = await SetupInForgeLobbyLeaderAsync(retryHost, clock, leaderXuid, 6001, 910000L, ct);
        await using var retryPeer = retryLeader;
        _ = await retryPeer.SubmitMailboxAsync(retryInvite.Generation, retrySeat.ConnectionInstanceId,
            [new SubmittedMailboxEntry(40, 1, 1, 2, $"/h5pc/lobbies/{retryHost.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState))], ct);
        _ = await retryBackend.WaitLaunchAsync(ct);
        _ = await retryPeer.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        dsPort.ExclusiveAddressUse = true;
        dsPort.Bind(new IPEndPoint(IPAddress.Loopback, port));
        var owner = Guid.NewGuid();
        var stop = retryHost.RequestAsync(owner, new("stop-retry", ControlCommands.StopHost));
        try
        {
            await firstStop.Task.WaitAsync(ct);
            TestAssert.True((await retryHost.CancelAsync(owner, new ControlCancel("stop-retry")).WaitAsync(ct)).Ok,
                "Cancellation redirected the in-flight stop to cleanup");
            finishFirstStop.TrySetResult();
            TestAssert.Equal<Task>(retryStop.Task, await Task.WhenAny(stop, retryStop.Task).WaitAsync(ct),
                "Same-snapshot cleanup called StopMatchAsync again before publishing completion");
            TestAssert.True(retryHost.Snapshot.Host is { Room: not null, CleanupInProgress: true } && dsPort.IsBound,
                "Room cleanup and DS port are retained until physical exit");
            confirmExit.TrySetResult();
            var cancelled = await stop.WaitAsync(ct);
            TestAssert.True(cancelled is { Error.Code: "OPERATION_CANCELLED", Host.Room: null, Host.CleanupInProgress: false },
                "Cancelled StopHost only settles after retry confirms exit");
            TestAssert.Equal(2, stopCalls, "Both stop attempts reached the backend");
        }
        finally
        {
            finishFirstStop.TrySetResult();
            confirmExit.TrySetResult();
        }
    }

    private static async Task StaleRoomGenerationMatchCallbacksIgnoredAfterRestart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(7001, 920000L, leaderXuid));
        var backend = new FakeMatchBackend();
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier, matchBackend: backend);

        var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = 0,
            GameVariantDefinition = "campaignnormal",
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
            ActiveZoneSet = string.Empty,
            LevelOffset = 0,
            CoreSaveLocalOverride = string.Empty,
        });

        // Room Generation 1 -> reach HandingOff -> StopHost!
        var (inv1, leader1, s1) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 7001, 920000L, ct);
        TestAssert.Equal(1ul, inv1.Generation, "First room is generation 1");
        _ = await leader1.SubmitMailboxAsync(inv1.Generation, s1.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(10, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState)),
        ], ct);
        var launch1 = await backend.WaitLaunchAsync(ct);
        _ = await leader1.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader1.SendHandoffAckAsync(inv1.Generation, launch1.MatchGeneration, ok: true, s1.ConnectionInstanceId, ct);
        _ = await leader1.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
        _ = await host.RequestAsync(Guid.NewGuid(), new("stop-gen1", ControlCommands.StopHost)).WaitAsync(ct);
        await leader1.DisposeAsync();

        // Room Generation 2 -> reach HandingOff!
        var (inv2, leader2, s2) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 7001, 920000L, ct);
        await using var _leader2 = leader2;
        TestAssert.Equal(2ul, inv2.Generation, "Restarted room is generation 2");
        _ = await leader2.SubmitMailboxAsync(inv2.Generation, s2.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(11, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState)),
        ], ct);
        var launch2 = await backend.WaitLaunchAsync(ct);
        TestAssert.Equal(2ul, launch2.RoomGeneration, "Launch request carries RoomGeneration 2");
        _ = await leader2.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader2.SendHandoffAckAsync(inv2.Generation, launch2.MatchGeneration, ok: true, s2.ConnectionInstanceId, ct);
        _ = await leader2.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);

        // Stale RoomGeneration 1 callbacks (even with current MatchGeneration) MUST be ignored!
        await host.NotifyMatchInGameAsync(launch1.RoomGeneration, launch2.MatchGeneration, ct);
        await host.NotifyMatchEndedAsync(launch1.RoomGeneration, launch2.MatchGeneration, completed: true, ct: ct);
        var barrier = await host.RequestAsync(Guid.NewGuid(), new("barrier", ControlCommands.QueryStatus)).WaitAsync(ct);
        TestAssert.Equal(CoopRoomPhase.HandingOff, host.CurrentRoomPhase, "Stale RoomGeneration callbacks ignored");
        TestAssert.Equal("HandingOff", barrier.Host?.Phase, "Host snapshot phase remained HandingOff");

        // Current RoomGeneration 2 callbacks succeed cleanly!
        await host.NotifyMatchInGameAsync(launch2.RoomGeneration, launch2.MatchGeneration, ct);
        _ = await leader2.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);
        await host.NotifyMatchEndedAsync(launch2.RoomGeneration, launch2.MatchGeneration, completed: false, ct: ct);
        _ = await leader2.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
    }

    private static async Task MailboxKickMemberRejectsLocalLeaderAndHandlesMultipleKicks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        const ulong guest1Xuid = 2535430000430401ul;
        const ulong guest2Xuid = 2535430000430402ul;
        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(8001, 930000L, leaderXuid));
        await using var host = CreateHost(clock, udpPort: 0, localVerifier: verifier);

        var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 8001, 930000L, ct);
        await using var _leader = leader;
        var (guest1, _, _) = await JoinGuestToInForgeLobbyAsync(host, invite, "Guest1", guest1Xuid, ct);
        await using var _guest1 = guest1;
        var (guest2, _, _) = await JoinGuestToInForgeLobbyAsync(host, invite, "Guest2", guest2Xuid, ct);
        await using var _guest2 = guest2;

        // Submit a single batch trying to kick the local leader plus BOTH guests!
        var batchResult = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(50, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LobbyMessage",
                ForgePlayerCodec.EncodeKickMemberFromFireteam(leaderXuid)),
            new SubmittedMailboxEntry(51, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LobbyMessage",
                ForgePlayerCodec.EncodeKickMemberFromFireteam(guest1Xuid)),
            new SubmittedMailboxEntry(52, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LobbyMessage",
                ForgePlayerCodec.EncodeKickMemberFromFireteam(guest2Xuid)),
        ], ct);

        TestAssert.Equal(3, batchResult.Receipts.Length, "Received all 3 mailbox receipts");
        TestAssert.True(!batchResult.Receipts[0].Applied && batchResult.Receipts[0].Code == "CANNOT_KICK_LOCAL_LEADER",
            "KickMemberFromFireteam targeting local leader returned rejected receipt CANNOT_KICK_LOCAL_LEADER");
        TestAssert.True(batchResult.Receipts[1].Applied && batchResult.Receipts[1].Code == "OK",
            "First guest kick receipt applied");
        TestAssert.True(batchResult.Receipts[2].Applied && batchResult.Receipts[2].Code == "OK",
            "Second guest kick receipt applied");

        var kick1 = await guest1.WaitForMessageAsync(CoopPeerMessageTypes.Kicked, PeerJson.PeerKickedPayload, ct);
        var kick2 = await guest2.WaitForMessageAsync(CoopPeerMessageTypes.Kicked, PeerJson.PeerKickedPayload, ct);
        TestAssert.Equal("KICKED_BY_LEADER", kick1.Reason, "Guest 1 kicked by leader");
        TestAssert.Equal("KICKED_BY_LEADER", kick2.Reason, "Guest 2 kicked by leader");

        var projected = ForgeLobbyCodec.DecodeLobbySessionParameters(batchResult.NativeLobbySnapshotBody!);
        TestAssert.Equal(1, projected.Players!.Count, "Only local leader remains in projected lobby");
        TestAssert.Equal(leaderXuid.ToString(), projected.Players[0].Key, "Local leader remained seated");
    }

    private static async Task TmsPeerPushPullBroadcastResumeSyncAndCin030Progression()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var tmsDir = Path.Combine(Path.GetTempPath(), $"asarnexus-v2-room-tms-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmsDir);
        try
        {
            const ulong leaderXuid = 2535430000430099ul;
            const ulong guestXuid = 2535430000430505ul;
            var clock = new TestClock();
            var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(8801, 940000L, leaderXuid));
            var backend = new FakeMatchBackend();
            await using var host = CreateHost(clock, udpPort: 0, matchBackend: backend, localVerifier: verifier, tmsRootDirectory: tmsDir);

            var (invite, leader, s0) = await SetupInForgeLobbyLeaderAsync(host, clock, leaderXuid, 8801, 940000L, ct);
            await using var _leader = leader;
            var (guest, _, _) = await JoinGuestToInForgeLobbyAsync(host, invite, "TmsGuest", guestXuid, ct);
            await using var _guest = guest;

            // Negative 1: Guest cannot push TMS chunks targeting leader's XUID.
            var crossXuidErr = await guest.ExpectErrorAsync(
                CoopPeerMessageTypes.TmsPushChunk,
                new CoopTmsPeerChunkFrame("tx-bad", leaderXuid.ToString(), CoopTmsConstants.ClientScid, 5, "Auto/Campaign.gs", 0, 0, 16, new string('A', 64), new byte[16], true),
                PeerJson.CoopTmsPeerChunkFrame,
                invite.Generation, ct);
            TestAssert.Equal("TMS_XUID_MISMATCH", crossXuidErr.Code, "Cross-XUID TmsPushChunk rejected");

            // Negative 2: Solo WGS slots 0..4 rejected cleanly.
            var soloSlotErr = await leader.ExpectErrorAsync(
                CoopPeerMessageTypes.TmsPushChunk,
                new CoopTmsPeerChunkFrame("tx-solo", leaderXuid.ToString(), CoopTmsConstants.ClientScid, 0, "Save/Solo0.gs", 0, 0, 16, new string('A', 64), new byte[16], true),
                PeerJson.CoopTmsPeerChunkFrame,
                invite.Generation, ct);
            TestAssert.Equal("TMS_SLOT_NOT_COOP", soloSlotErr.Code, "Solo WGS slot TmsPushChunk rejected");

            // Positive: Leader pushes 70 KiB across 3 x <=32 KiB chunks with full SaveFields (ActiveZoneSet == "").
            var payload = RandomNumberGenerator.GetBytes(70 * 1024);
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload));
            var fields = new CoopTmsSaveFields(1, 1, 3, (ushort)0x000F, 19, string.Empty, """{"cl":1,"cm":1,"di":3,"is":"15","sv":19,"zi":""}""");

            const string transferId = "push-slot5-v1";
            var ack1 = await leader.PushTmsChunkAsync(invite.Generation, new CoopTmsPeerChunkFrame(
                transferId, leaderXuid.ToString(), CoopTmsConstants.ClientScid, 5, "Auto/Campaign.gs", 0,
                0, payload.Length, expectedSha, payload[..(32 * 1024)], false), ct);
            TestAssert.True(ack1.Accepted && !ack1.Completed, "TmsPushChunk 1 accepted");

            var ack2 = await leader.PushTmsChunkAsync(invite.Generation, new CoopTmsPeerChunkFrame(
                transferId, leaderXuid.ToString(), CoopTmsConstants.ClientScid, 5, "Auto/Campaign.gs", 0,
                32 * 1024, payload.Length, expectedSha, payload[(32 * 1024)..(64 * 1024)], false), ct);
            TestAssert.True(ack2.Accepted && !ack2.Completed, "TmsPushChunk 2 accepted");

            var ack3 = await leader.PushTmsChunkAsync(invite.Generation, new CoopTmsPeerChunkFrame(
                transferId, leaderXuid.ToString(), CoopTmsConstants.ClientScid, 5, "Auto/Campaign.gs", 0,
                64 * 1024, payload.Length, expectedSha, payload[(64 * 1024)..], true, fields), ct);
            TestAssert.True(ack3.Accepted && ack3.Completed && ack3.SaveRevision == 1 && ack3.Sha256Hex == expectedSha,
                "TmsPushChunk 3 committed atomically with SaveRevision=1");

            // Leader receives TmsManifestSync broadcast after commit.
            var manifestSync = await leader.WaitForMessageAsync(CoopPeerMessageTypes.TmsManifestSync, PeerJson.CoopTmsPeerManifest, ct);
            TestAssert.Equal(1L, manifestSync.SaveRevision, "TmsManifestSync carries SaveRevision=1");
            TestAssert.Equal(expectedSha, manifestSync.Sha256Hex, "TmsManifestSync carries committed SHA-256");

            // Pull slot 5 from host -> TmsPullSlotReply + 3 streamed TmsChunkFrame frames reassembling exact 70 KiB!
            var pullReply = await leader.PullTmsSlotAsync(invite.Generation,
                new TmsPullSlotRequest(CoopTmsConstants.ClientScid, "Auto/Campaign.gs", 0, null, "pull-v1"), ct);
            TestAssert.True(pullReply.Found && !pullReply.UpToDate && pullReply.Manifest?.TotalBytes == payload.Length,
                "TmsPullSlot returned Found=true, UpToDate=false");
            var reassembled = new MemoryStream(payload.Length);
            while (true)
            {
                var chunk = await leader.WaitForMessageAsync(CoopPeerMessageTypes.TmsChunkFrame, PeerJson.CoopTmsPeerChunkFrame, ct);
                TestAssert.Equal(reassembled.Length, chunk.Offset, "Pulled TmsChunkFrame offset contiguous");
                reassembled.Write(chunk.Data);
                if (chunk.IsLast)
                {
                    TestAssert.Equal(string.Empty, chunk.SaveFields?.ActiveZoneSet, "Pulled final chunk preserved ActiveZoneSet == \"\"");
                    break;
                }
            }

            TestAssert.True(reassembled.ToArray().AsSpan().SequenceEqual(payload), "TmsPullSlot reassembled exact 70 KiB save bytes");

            // Re-pulling with known (SaveRevision=1, Sha256Hex) short-circuits with UpToDate=true.
            var upToDateReply = await leader.PullTmsSlotAsync(invite.Generation,
                new TmsPullSlotRequest(CoopTmsConstants.ClientScid, "Auto/Campaign.gs", 1, expectedSha), ct);
            TestAssert.True(upToDateReply.Found && upToDateReply.UpToDate, "TmsPullSlot returns UpToDate=true when digest matches");

            // Post-match return: complete w3_halsey (Mission 0) -> selection stays under leader's manual control (zero auto-advance)!
            var w3Halsey = CampaignCatalog.BuiltIn.PlayableLevels.First(l => l.SceneName == "w3_halsey");
            var startW3 = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)w3Halsey.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(2, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)w3Halsey.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });

            _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [
                new SubmittedMailboxEntry(70, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(startW3)),
            ], ct);
            var launch = await backend.WaitLaunchAsync(ct);
            TestAssert.Equal("w3_halsey", launch.TargetLevel.SceneName, "Launched w3_halsey");
            _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            var guestHandoff = await guest.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
            await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s0.ConnectionInstanceId, ct);
            await guest.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, guestHandoff.ConnectionInstanceId, ct);
            _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
            await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
            _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);

            await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration, completed: true, playedLevel: w3Halsey, reason: "MATCH_COMPLETED", ct: ct);
            var returned = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
            var returnedLobby = ForgeLobbyCodec.DecodeLobbySessionParameters(returned.NativeLobbySnapshotBody!);
            var returnedCampaignBytes = ForgeMatchCodec.CampaignUiClientData(returnedLobby.CampaignUiProperties!)!;
            TestAssert.True(startW3.AsSpan().SequenceEqual(returnedCampaignBytes),
                "Completed w3_halsey did NOT auto-mutate CampaignSelectionBytes");
            var preserved = ForgeCampaignCodec.DecodeCampaignClientState(returnedCampaignBytes);
            TestAssert.Equal((int)w3Halsey.Mission, preserved.MissionId!.Value, "Completed w3_halsey kept MissionId unchanged");
            TestAssert.Equal((int)w3Halsey.Sublevel, preserved.LevelOffset!.Value, "Completed w3_halsey kept LevelOffset unchanged");
        }
        finally
        {
            try { if (Directory.Exists(tmsDir)) Directory.Delete(tmsDir, recursive: true); } catch { }
        }
    }

    private static async Task LocalHostSeatUdpReadinessLeaderLeaveLobbyReEntryAndHandoffRejectionError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430099ul;
        const ulong guestXuid = 2535430000430701ul;
        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(7101, 950000L, leaderXuid));
        var backend = new FakeMatchBackend();
        await using var host = CreateHost(clock, udpPort: 0, matchBackend: backend, localVerifier: verifier, watchdogInterval: TimeSpan.FromMilliseconds(30));

        var start = await StartHostAsync(host, ct);
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        // 1. Local host leader (Seat 0) starts UdpVerified=true, UdpRttMs=null without ever sending a UDP probe packet!
        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "LocalLeader", true, ct);
        var seat0 = host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 0);
        TestAssert.True(seat0.UdpVerified && seat0.UdpRttMs is null, "Local host Seat 0 starts UdpVerified=true, UdpRttMs=null");

        // Seat 0 survives ReportClientStage(UdpEchoObserved=false) and >25s WatchdogTick without downgrading.
        await leader.ReportStageAsync(invite.Generation, UdpEchoObserved: false, rtt: 99, bundleReady: true, ct: ct);
        seat0 = host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 0);
        TestAssert.True(seat0.UdpVerified && seat0.UdpRttMs is null,
            "Local host Seat 0 stays UdpVerified=true, UdpRttMs=null across ReportClientStage");

        // 2. Remote guest over 127.0.0.1 is locked to AuthenticatedRemotePeer -> starts UdpVerified=false & enforces receipt!
        await using var guest = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s1 = await guest.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "RemoteGuest", true, ct);
        var seat1 = host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 1);
        TestAssert.True(!seat1.UdpVerified, "Remote guest starts UdpVerified=false");
        var spoofErr = await guest.ExpectErrorAsync(
            CoopPeerMessageTypes.ReportClientStage,
            new ReportClientStageRequest(UdpEchoObserved: true, UdpRttMs: 5, LocalBundleReady: true),
            PeerJson.ReportClientStageRequest,
            invite.Generation, ct);
        TestAssert.Equal("UDP_SERVER_RECEIPT_MISSING", spoofErr.Code, "Remote guest still requires server UDP receipt");

        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s1.Slot, ct);
        await guest.ReportStageAsync(invite.Generation, true, 4, true, ct: ct);

        // Advance clock past 25s -> remote guest UDP receipt expires on WatchdogTick, while local host Seat 0 stays UdpVerified=true!
        clock.Advance(TimeSpan.FromSeconds(30));
        await WaitUntilAsync(() => host.Snapshot.Host?.Room?.Seats.Single(s => s.Slot == 1).UdpVerified == false,
            ct, "Watchdog expired stale remote guest UDP receipt");
        seat0 = host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 0);
        TestAssert.True(seat0.UdpVerified && seat0.UdpRttMs is null,
            "Watchdog did NOT expire local host Seat 0");

        // Re-verify guest UDP and enter OpenLobby native CoreLobby (leader never sent a single UDP packet).
        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s1.Slot, ct);
        await guest.ReportStageAsync(invite.Generation, true, 4, true, ct: ct);
        var leaderBind = await leader.BindIdentityAsync(invite.Generation, 7101, 950000L, leaderXuid.ToString(), 1, ct);
        var guestBind = await guest.BindIdentityAsync(invite.Generation, 7102, 950001L, guestXuid.ToString(), 1, ct);
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby());
        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest());
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby", initBody),
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, leaderBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 7101, 950000L, 1UL, 1u, connected: true, readError: 0u, ct: ct);
        _ = await guest.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LocalPlayerInfo",
                ForgePlayerCodec.EncodeLocalPlayerInfo(new LocalPlayerInfo { IsOnlineEnabled = true })),
        ], ct);
        await guest.ReportNativeLobbyStateAsync(invite.Generation, s1.ConnectionInstanceId, guestBind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 7102, 950001L, 1UL, 1u, connected: true, readError: 0u, ct: ct);
        TestAssert.True(host.CurrentRoomPhase == CoopRoomPhase.OpenLobby && host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
            "Entered OpenLobby with LeaderLobbyReady");

        // 3. Leader Seat 0 sends LeaveLobby -> transitions to Staged, omitted from Players, and can re-enter without UDP receipt!
        var leaveBody = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);
        var leaderLeft = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LeaveLobby", leaveBody),
        ], ct);
        TestAssert.True(leaderLeft.Receipts[0].Applied, "Leader LeaveLobby applied");
        var paramsAfterLeaderLeave = ForgeLobbyCodec.DecodeLobbySessionParameters(leaderLeft.NativeLobbySnapshotBody!);
        TestAssert.Equal(1, paramsAfterLeaderLeave.Players!.Count, "Departed leader omitted from Players");
        TestAssert.Equal(guestXuid.ToString(), paramsAfterLeaderLeave.Players[0].Key, "Guest remains in Players");
        TestAssert.Equal(CoopSeatLifecycle.Staged, host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 0).Lifecycle,
            "Leader Seat 0 became Staged after LeaveLobby");

        var leaderRebind = await leader.BindIdentityAsync(invite.Generation, 7101, 950000L, leaderXuid.ToString(), 2, ct);
        TestAssert.Equal(leaderBind.ClientActivationNonce, leaderRebind.ClientActivationNonce,
            "Leader re-entry preserved constant ClientActivationNonce");
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(4, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, leaderRebind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 7101, 950000L, 2UL, 2u, connected: true, readError: 0u, ct: ct);
        TestAssert.Equal(CoopSeatLifecycle.InCoreLobby, host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == 0).Lifecycle,
            "Leader Seat 0 re-entered InCoreLobby");

        // 4. HandoffAck(Ok: false, ErrorCode: "COOP_BRIDGE_ARM_REJECTED") surfaces exact error code into Host LastError!
        var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 0 });
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(5, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState)),
        ], ct);
        var launch = await backend.WaitLaunchAsync(ct);
        _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, ok: false, s0.ConnectionInstanceId, ct,
            errorCode: "COOP_BRIDGE_ARM_REJECTED");
        _ = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
        TestAssert.Equal("COOP_BRIDGE_ARM_REJECTED", host.Snapshot.Host?.LastError?.Code,
            "Host surfaced client HandoffAck ErrorCode into LastError");
    }

    // ---------- Helpers ----------

    private static int ReserveEphemeralUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static RoomAuthorityActor CreateHost(
        TestClock clock,
        int udpPort,
        IMatchBackend? matchBackend = null,
        ILocalForgeIdentityVerifier? localVerifier = null,
        TimeSpan? seatGraceTimeout = null,
        TimeSpan? watchdogInterval = null,
        string? tmsRootDirectory = null) =>
        new(new RoomAuthorityOptions(
            OverrideTcpListenPort: 0,
            OverrideUdpProbePort: udpPort,
            TimeProvider: clock,
            MatchBackend: matchBackend,
            TmsRootDirectory: tmsRootDirectory,
            LocalIdentityVerifier: localVerifier,
            DsManifestValidator: static _ => new DsRuntimeInspection(true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0"),
            HandoffAckTimeout: TimeSpan.FromSeconds(5),
            PeerInactivityTimeout: TimeSpan.FromSeconds(15),
            PeerWriteTimeout: TimeSpan.FromSeconds(5),
            PeerPingInterval: Timeout.InfiniteTimeSpan,
            SeatGraceTimeout: seatGraceTimeout ?? TimeSpan.FromSeconds(60),
            UdpReceiptMaxAge: TimeSpan.FromSeconds(25),
            WatchdogInterval: watchdogInterval ?? TimeSpan.FromMilliseconds(50)));

    private static Task<ControlReply> StartHostAsync(
        RoomAuthorityActor host,
        CancellationToken ct,
        bool localLeaderHosted = true,
        bool reusableInvite = true)
    {
        var network = new CoopNetworkOptions("127.0.0.1", 1343, "frp.example.com:13431", "frp.example.com:13432");
        var options = new CoopRoomOptions(network, DsRuntimeRoot: @"C:\fixture\ds-overlay-manifest.json", LocalLeaderHosted: localLeaderHosted, ReusableInvite: reusableInvite);
        return host.RequestAsync(Guid.NewGuid(), new("start-" + Guid.NewGuid().ToString("N"), ControlCommands.StartHost, RoomOptions: options)).WaitAsync(ct);
    }

    private static async Task<(CoopInvite Invite, TestPeerClient Leader, StageSeatResult Seat)> SetupInForgeLobbyLeaderAsync(
        RoomAuthorityActor host,
        TestClock clock,
        ulong leaderXuid,
        int forgePid,
        long forgeCreation,
        CancellationToken ct)
    {
        var start = await StartHostAsync(host, ct);
        TestAssert.True(start.Ok, "start-host ok");
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());
        var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
        await ProbeUdpAsync(s0.UdpTicket, 0, ct);
        await leader.ReportStageAsync(invite.Generation, true, 1, true, ct: ct);
        var bind = await leader.BindIdentityAsync(invite.Generation, forgePid, forgeCreation, leaderXuid.ToString(), 1, ct);
        var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby());
        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
        {
            Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
            Machine = new LocalMachineInfo(),
        });
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby", initBody),
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, bind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, forgePid, forgeCreation, 1UL, 1u, connected: true, readError: 0u, ct: ct);
        TestAssert.True(host.CurrentRoomPhase == CoopRoomPhase.OpenLobby && host.Snapshot.Host?.Room?.LeaderLobbyReady == true,
            "Leader setup reached OpenLobby with LeaderLobbyReady");
        return (invite, leader, s0);
    }

    private static async Task<(TestPeerClient Client, StageSeatResult Seat, int Nonce)> JoinGuestToInForgeLobbyAsync(
        RoomAuthorityActor host,
        CoopInvite invite,
        string name,
        ulong xuid,
        CancellationToken ct)
    {
        var client = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var seat = await client.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, name, true, ct);
        await ProbeUdpAsync(seat.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)seat.Slot, ct);
        await client.ReportStageAsync(invite.Generation, true, 3, true, ct: ct);
        var pid = 4000 + seat.Slot;
        var creation = 900000L + seat.Slot;
        var bind = await client.BindIdentityAsync(invite.Generation, pid, creation, xuid.ToString(), 1, ct);
        _ = await client.SubmitMailboxAsync(invite.Generation, seat.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "LocalPlayerInfo",
                ForgePlayerCodec.EncodeLocalPlayerInfo(new LocalPlayerInfo { IsOnlineEnabled = true })),
        ], ct);
        await client.ReportNativeLobbyStateAsync(invite.Generation, seat.ConnectionInstanceId, bind.AdmissionGeneration,
            host.ActiveSharedPartyGuid, pid, creation, 1UL, 1u, connected: true, readError: 0u, ct: ct);
        return (client, seat, bind.ClientActivationNonce);
    }

    private static async Task ProbeUdpAsync(UdpProbeTicket ticket, byte slot, CancellationToken ct)
    {
        await using var client = new UdpProbeClient(ticket, slot,
            burstInterval: TimeSpan.FromMilliseconds(20), burstWindow: TimeSpan.FromSeconds(1));
        var res = await client.BurstProbeAsync(ct);
        TestAssert.True(res.Succeeded, $"48B UPRB probe succeeded for slot {slot}");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {description}");
            }

            await Task.Delay(15, ct);
        }
    }

    private static async Task RunDsBootAcceptance_RoutesToMatchBackendAndBlocksWhileRoomActive()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;
        var clock = new TestClock();
        var stubBackend = new BootAcceptanceStubMatchBackend();
        await using var host = CreateHost(clock, matchBackend: stubBackend, udpPort: 0);

        // 1. Active room rejects RunDsBootAcceptance with DS_BOOT_ACCEPTANCE_BUSY
        var startReply = await StartHostAsync(host, ct, localLeaderHosted: false);
        TestAssert.True(startReply.Ok, "Dedicated room started.");
        var bootReq = new DsBootAcceptanceRequest(new DsServerSelection(@"C:\fixture\ds-overlay-manifest.json"));
        var busyReply = await host.RequestAsync(
            Guid.NewGuid(),
            new ControlRequest("boot-busy", ControlCommands.RunDsBootAcceptance, DsBootAcceptance: bootReq)).WaitAsync(ct);
        TestAssert.True(!busyReply.Ok && busyReply.Error?.Code == "DS_BOOT_ACCEPTANCE_BUSY",
            "Active co-op room must block RunDsBootAcceptance with DS_BOOT_ACCEPTANCE_BUSY.");

        // 2. Stopping room allows RunDsBootAcceptance -> routes through RoomAuthorityActor & sets LastBootAcceptance
        var stopReply = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("stop-room", ControlCommands.StopHost)).WaitAsync(ct);
        TestAssert.True(stopReply.Ok, "Room stopped.");

        var acceptDone = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SnapshotChanged += push =>
        {
            if (push.Host is { LastBootAcceptance: not null, OperationActive: false })
                acceptDone.TrySetResult(push);
        };

        var acceptReply = await host.RequestAsync(
            Guid.NewGuid(),
            new ControlRequest("boot-ok", ControlCommands.RunDsBootAcceptance, DsBootAcceptance: bootReq)).WaitAsync(ct);
        TestAssert.True(acceptReply.Ok, "RunDsBootAcceptance accepted when room stopped.");
        var completed = await acceptDone.Task.WaitAsync(ct);
        TestAssert.True(stubBackend.Calls == 1 && completed.Host?.LastBootAcceptance is { Passed: true, RunId: "stub-boot-run" },
            "RoomAuthorityActor must delegate RunDsBootAcceptance to IMatchBackend and expose LastBootAcceptance.");
    }

    // T-R1 (CC-07 / M34 + M36): Deleted Seat fields / outcome / admissionOpen / CampaignSelectionHex equivalence & managed protocol version rejection
    private static async Task TR1_DeletedFieldsEquivalenceByteSelectionAndManagedProtocolVersionRejection()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        // 1. Managed CoopPeerFraming protocol version bumped to v2; v1 frames rejected with explicit version mismatch message.
        TestAssert.Equal(2, CoopPeerFraming.ProtocolVersion, "T-R1 managed peer protocol version bumped to v2");
        var v1Json = """{"protocolVersion":1,"requestId":"old-1","type":"peer_ping","roomGeneration":1,"payload":{"clientSendTicks":1}}"""u8;
        var v1Rejected = false;
        try
        {
            _ = CoopPeerFraming.DecodeFramePayload(v1Json);
        }
        catch (InvalidDataException ex)
        {
            v1Rejected = ex.Message.Contains("PEER_PROTOCOL_VERSION_UNSUPPORTED", StringComparison.Ordinal);
        }
        TestAssert.True(v1Rejected, "T-R1 v1 CoopPeerFrame strictly rejected with PEER_PROTOCOL_VERSION_UNSUPPORTED");

        // 2. LobbyProjector byte comparison & RoomStatePush equivalence without CampaignSelectionHex.
        const ulong leaderXuid = 2535430000430901ul;
        const ulong waitingXuid = 2535430000430902ul;
        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(7201, 960000L, leaderXuid));
        await using var host = CreateHost(clock, udpPort: 0, matchBackend: new FakeMatchBackend(), localVerifier: verifier);
        var start = await StartHostAsync(host, ct);
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
        var b0 = await leader.BindIdentityAsync(invite.Generation, 7201, 960000L, leaderXuid.ToString(), 1, ct, 1UL);

        await using var waiting = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s1 = await waiting.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "WaitingGuest", true, ct);
        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s1.Slot, ct);
        await waiting.ReportStageAsync(invite.Generation, true, 5, true, ct: ct);

        // Protocol InitializeLobby + JoinLobbyRequest alone must NOT make LeaderLobbyReady (native lobby evidence still required!).
        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
        {
            Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
            Machine = new LocalMachineInfo(),
        });
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby",
                ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby())),
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
        TestAssert.True(!host.CurrentLeaderLobbyReady, "T-R1 protocol InitializeLobby alone does NOT elevate LeaderLobbyReady");

        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, b0.AdmissionGeneration,
            host.ActiveSharedPartyGuid, 7201, 960000L, 1, 1, connected: true, readError: 0, ct: ct);
        TestAssert.True(host.CurrentLeaderLobbyReady, "T-R1 LeaderLobbyReady becomes true once native lobby evidence");

        // UpdateCampaignUi identical bytes -> no redundant revision bump; changed bytes -> projected accurately via Bond bytes!
        var stateA = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2, GameVariantDefinition = "campaignnormal" });
        var stateB = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 3, GameVariantDefinition = "campaignarcade" });
        var r1 = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(stateA))], ct);
        var r2 = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(4, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(stateA))], ct);
        TestAssert.Equal(r1.RoomRevision, r2.RoomRevision, "T-R1 identical campaign selection bytes do not bump RoomRevision");

        var r3 = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(5, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "UpdateCampaignUi", ForgeGameSessionCodec.EncodeUpdateCampaignUi(stateB))], ct);
        TestAssert.True(r3.RoomRevision > r2.RoomRevision, "T-R1 changed campaign selection bytes advance RoomRevision");
        var decodedLobby = ForgeLobbyCodec.DecodeLobbySessionParameters(r3.NativeLobbySnapshotBody!);
        TestAssert.True(stateB.AsSpan().SequenceEqual(ForgeMatchCodec.CampaignUiClientData(decodedLobby.CampaignUiProperties!)!),
            "T-R1 real Bond CampaignUiProperties.ClientData bytes match updated selection");
        TestAssert.Equal(waitingXuid > 0, host.Snapshot.Host!.Room!.Seats.Any(s => s.Slot == s1.Slot && s.Lifecycle == CoopSeatLifecycle.Staged),
            "T-R1 waiting guest stays Staged");
    }

    private static async Task TR2_AsyncLocalVerifierCannotReplaceNewerProcess()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430911ul;
        var clock = new TestClock();
        var pausePid = 7302;
        var verifyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = new GatedLocalVerifier(
            initialIdentity: new ForgeProcessIdentity(7301, 970000L, leaderXuid),
            pauseForPid: pausePid,
            onPaused: () => verifyEntered.TrySetResult(),
            releaseGate: releaseVerify.Task);
        var backend = new FakeMatchBackend();
        await using var host = CreateHost(clock, udpPort: 0, matchBackend: backend, localVerifier: verifier);
        var start = await StartHostAsync(host, ct);
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);

        var bound = await leader.BindIdentityAsync(invite.Generation, 7301, 970000L, leaderXuid.ToString(), 1, ct, admissionGeneration: 0);
        TestAssert.Equal(1UL, bound.AdmissionGeneration, "Bind returns the reserved wire constant");
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, 0,
            host.ActiveSharedPartyGuid, 7301, 970000L, 1, 1, true, 0, ct: ct);

        var emptyConnErr = await leader.ExpectErrorAsync(
            CoopPeerMessageTypes.ReportNativeLobbyState,
            new ReportNativeLobbyStateRequest(
                ConnectionInstanceId: "", AdmissionGeneration: 1, 7301, 970000L, 1, 1u, host.ActiveSharedPartyGuid,
                1u, true, 0u, false, false, true, true),
            PeerJson.ReportNativeLobbyStateRequest,
            invite.Generation, ct);
        TestAssert.Equal("CONNECTION_INSTANCE_MISMATCH", emptyConnErr.Code, "T-R2 empty ConnectionInstanceId rejected");

        verifier.ActiveIdentity = new ForgeProcessIdentity(pausePid, 970099L, leaderXuid);
        var staleReqId = await leader.SendRawRequestAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(pausePid, 970099L, leaderXuid.ToString(), 2, AdmissionGeneration: 1),
            PeerJson.BindForgeIdentityRequest,
            invite.Generation, ct);
        await verifyEntered.Task.WaitAsync(ct);

        verifier.ActiveIdentity = new ForgeProcessIdentity(7303, 970199L, leaderXuid);
        _ = await leader.BindIdentityAsync(invite.Generation, 7303, 970199L, leaderXuid.ToString(), 3, ct);
        releaseVerify.TrySetResult();
        var stale = await leader.WaitErrorForRequestIdAsync(staleReqId, CoopPeerMessageTypes.BindForgeIdentity, ct);
        TestAssert.Equal("FORGE_PROCESS_GENERATION_MISMATCH", stale.Code, "Late verification cannot replace a newer process");
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, 0,
            host.ActiveSharedPartyGuid, 7303, 970199L, 3, 1, true, 0, ct: ct);
    }

    private static Task TR3_FrozenStartupRebindBlocksDropIn() => RunFrozenRosterAsync(crashFirst: false);

    private static Task CrashDetachBeforeMatchCleanupNeverOverwritesToInMatchAndReopenedLeaderStartsImmediatelyWithOnlineMembers() => RunFrozenRosterAsync(crashFirst: true);

    private static async Task RunFrozenRosterAsync(bool crashFirst)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        const ulong leaderXuid = 2535430000430921ul;
        const ulong guest1Xuid = 2535430000430922ul;
        const ulong waitingXuid = 2535430000430923ul;
        var clock = new TestClock();
        var verifier = new FakeLocalVerifier(new ForgeProcessIdentity(7401, 980000L, leaderXuid));
        var stopStarted = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeMatchBackend(onStopAsync: (generation, token) =>
        {
            if ((!crashFirst && generation < 2) || releaseStop.Task.IsCompleted) return Task.CompletedTask;
            stopStarted.TrySetResult(generation);
            return releaseStop.Task.WaitAsync(token);
        });
        await using var host = CreateHost(clock, udpPort: 0, matchBackend: backend, localVerifier: verifier);
        var start = await StartHostAsync(host, ct);
        var invite = CoopInviteWire.ParseInviteUri(start.Host!.ActiveInviteUri!, clock.GetUtcNow());

        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest
        {
            Version = new JoinVersion { PartySystemVersion = ForgeJoinCodec.PartySystemVersion.Multiplayer2015 },
            Machine = new LocalMachineInfo(),
        });

        // Seat 0: Leader in CoreLobby
        await using var leader = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s0 = await leader.RedeemLocalBootstrapAsync(invite.RoomId, invite.Generation, start.LocalBootstrapSecret!, "Leader", true, ct);
        _ = await leader.BindIdentityAsync(invite.Generation, 7401, 980000L, leaderXuid.ToString(), 1, ct, 1UL);
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
        [
            new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "InitializeLobby",
                ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby())),
            new SubmittedMailboxEntry(2, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody),
        ], ct);
        await leader.ReportNativeLobbyStateAsync(invite.Generation, s0.ConnectionInstanceId, 1UL,
            host.ActiveSharedPartyGuid, 7401, 980000L, 1, 1, true, 0, ct: ct);

        // Seat 1: Guest1 in CoreLobby (will be frozen into StartupRoster)
        var guest1 = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s1 = await guest1.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "Guest1", true, ct);
        await ProbeUdpAsync(s1.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s1.Slot, ct);
        await guest1.ReportStageAsync(invite.Generation, true, 5, true, ct: ct);
        _ = await guest1.BindIdentityAsync(invite.Generation, 7402, 980001L, guest1Xuid.ToString(), 1, ct, 1UL);
        _ = await guest1.SubmitMailboxAsync(invite.Generation, s1.ConnectionInstanceId,
            [new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}/join", "JoinLobbyRequest", joinBody)], ct);
        await guest1.ReportNativeLobbyStateAsync(invite.Generation, s1.ConnectionInstanceId, 1UL,
            host.ActiveSharedPartyGuid, 7402, 980001L, 1, 1, true, 0, ct: ct);

        // Seat 2: Waiting Guest2 (outside the native party and startup roster)
        await using var waiting = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s2 = await waiting.RedeemInviteAsync(invite.RoomId, invite.Generation, invite.InviteToken, "Waiting", true, ct);
        await ProbeUdpAsync(s2.UdpTicket with { TargetEndpoint = $"127.0.0.1:{host.ActiveUdpProbePort}" }, (byte)s2.Slot, ct);
        await waiting.ReportStageAsync(invite.Generation, true, 5, true, ct: ct);
        if (!crashFirst)
            _ = await waiting.BindIdentityAsync(invite.Generation, 7403, 980002L, waitingXuid.ToString(), 1, ct, 1UL);

        // Start Match 1 -> HandingOff -> InGame (StartupRoster = [Leader, Guest1])
        var startState = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState { MissionId = 2 });
        _ = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(3, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign", ForgeGameSessionCodec.EncodeStartCampaign(startState))], ct);
        var launch = await backend.WaitLaunchAsync(ct);
        TestAssert.Equal(2, launch.StartupRoster.Count, "T-R3 frozen StartupRoster has Leader + Guest1 only");

        _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        _ = await guest1.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s0.ConnectionInstanceId, ct);
        await guest1.SendHandoffAckAsync(invite.Generation, launch.MatchGeneration, true, s1.ConnectionInstanceId, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.HandingOff, ct);
        await host.NotifyMatchInGameAsync(launch.RoomGeneration, launch.MatchGeneration, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);

        if (crashFirst)
        {
            try
            {
                await leader.DetachForgeProcessAsync(invite.Generation, s0.ConnectionInstanceId, 7401, 980000L, "FORGE_EXITED", ct);
                TestAssert.Equal(launch.MatchGeneration, await stopStarted.Task.WaitAsync(ct), "DS stop is pending");
            }
            finally { releaseStop.TrySetResult(); }
            var open = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.OpenLobby && p.ClearGame, ct);
            TestAssert.True(open.Seats.Single(s => s.Slot == s0.Slot) is { ForgeProcessBound: false, Lifecycle: CoopSeatLifecycle.Staged },
                "Delayed cleanup leaves the exited starter staged");

            await leader.ReportStageAsync(invite.Generation, true, null, true, CoopSeatLifecycle.LaunchingForge, ct);
            var unbound = await leader.RequestRoomStateAsync(invite.Generation, s0.ConnectionInstanceId, ct);
            TestAssert.Equal(CoopSeatLifecycle.Staged, unbound.Seats.Single(s => s.Slot == s0.Slot).Lifecycle,
                "An unbound launch progress report cannot promote the host seat");
            verifier.ActiveIdentity = new ForgeProcessIdentity(7501, 990000L, leaderXuid);
            _ = await leader.BindIdentityAsync(invite.Generation, 7501, 990000L, leaderXuid.ToString(), 2, ct);
            await leader.DetachForgeProcessAsync(invite.Generation, s0.ConnectionInstanceId, 7401, 980000L, "LATE_EXIT", ct);
            var reopened = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
                [new SubmittedMailboxEntry(1, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                    ForgeGameSessionCodec.EncodeStartCampaign(startState))], ct);
            TestAssert.True(reopened.Receipts.Single().Applied, "Reopened leader can start directly from its new binding");
            var next = await backend.WaitLaunchAsync(ct);
            TestAssert.True(next.MatchGeneration > launch.MatchGeneration &&
                next.StartupRoster.Select(s => s.Xuid).SequenceEqual([leaderXuid, guest1Xuid]),
                "Only the live leader and joined guest enter match two");
            TestAssert.Equal(CoopSeatLifecycle.Staged, host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == s2.Slot).Lifecycle,
                "Unlaunched guest stays staged");
            await guest1.DisposeAsync();
            return;
        }

        // A frozen member can reconnect during the match.
        await guest1.DisposeAsync();
        await WaitUntilAsync(() => host.Snapshot.Host!.Room!.Seats.First(s => s.Slot == s1.Slot).Lifecycle == CoopSeatLifecycle.DisconnectedGrace,
            ct, "T-R3 Guest1 entered DisconnectedGrace during InGame");

        await using var guest1Rebound = await TestPeerClient.ConnectAsync(host.ActiveTcpPort, invite.Fingerprint, ct);
        var s1Re = await guest1Rebound.RebindSeatAsync(invite.RoomId, invite.Generation, s1.Slot, s1.RebindSecret, guest1Xuid.ToString(), ct);
        var rebindRes = await guest1Rebound.BindIdentityAsync(invite.Generation, 7402, 980001L, guest1Xuid.ToString(), 1, ct, admissionGeneration: 1UL);
        TestAssert.Equal(1UL, rebindRes.AdmissionGeneration, "T-R3 frozen StartupRoster participant rebind succeeded during InGame");

        // Waiting non-participant MUST still be blocked from dropping in during InGame!
        var dropInErr = await waiting.ExpectErrorAsync(
            CoopPeerMessageTypes.BindForgeIdentity,
            new BindForgeIdentityRequest(7403, 980002L, waitingXuid.ToString(), 2, AdmissionGeneration: 1UL),
            PeerJson.BindForgeIdentityRequest,
            invite.Generation, ct);
        TestAssert.Equal("MATCH_IN_PROGRESS_NO_DROP_IN", dropInErr.Code, "T-R3 non-participant drop-in rejected during InGame");

        await host.NotifyMatchEndedAsync(launch.RoomGeneration, launch.MatchGeneration, completed: true, reason: "MATCH_COMPLETED", ct: ct);
        _ = await guest1Rebound.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
        var secondStart = await leader.SubmitMailboxAsync(invite.Generation, s0.ConnectionInstanceId,
            [new SubmittedMailboxEntry(4, 1, 1, 2, $"/h5pc/lobbies/{host.ActiveSharedPartyGuid:D}", "StartCampaign",
                ForgeGameSessionCodec.EncodeStartCampaign(startState))], ct);
        TestAssert.True(secondStart.Receipts.Single().Applied, "The leader can start M2 immediately");
        var second = await backend.WaitLaunchAsync(ct);
        TestAssert.True(second.MatchGeneration > launch.MatchGeneration &&
            second.StartupRoster.Select(s => s.Xuid).SequenceEqual([leaderXuid, guest1Xuid]), "Both joined members start again");
        _ = await leader.WaitForMessageAsync(CoopPeerMessageTypes.PrepareHandoff, PeerJson.PrepareHandoffPayload, ct);
        await leader.SendHandoffAckAsync(invite.Generation, second.MatchGeneration, true, s0.ConnectionInstanceId, ct);
        await guest1Rebound.SendHandoffAckAsync(invite.Generation, second.MatchGeneration, true, s1Re.ConnectionInstanceId, ct);
        var excluded = await waiting.WaitForRoomStateAsync(p => p.MatchGeneration == second.MatchGeneration &&
            p.RoomPhase == CoopRoomPhase.HandingOff, ct);
        TestAssert.True(!excluded.ParticipantInCurrentMatch &&
            ForgeLobbyCodec.DecodeLobbySessionParameters(excluded.NativeLobbySnapshotBody!).GameSessionGrainId is null,
            "Waiting seat receives no game session");

        await host.NotifyMatchInGameAsync(second.RoomGeneration, second.MatchGeneration, ct);
        _ = await leader.WaitForRoomStateAsync(p => p.RoomPhase == CoopRoomPhase.InGame, ct);
        TestAssert.True(host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == s0.Slot).InActiveMatch,
            "The starter projects as in match before exiting.");
        try
        {
            await leader.DetachForgeProcessAsync(invite.Generation, s0.ConnectionInstanceId, 7401, 980000L, "FORGE_EXITED", ct);
            TestAssert.Equal(second.MatchGeneration, await stopStarted.Task.WaitAsync(ct), "Forge exit starts stopping M2 directly.");
            var detached = host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == s0.Slot);
            TestAssert.True(detached is { Lifecycle: CoopSeatLifecycle.Staged, ForgeProcessBound: false, InActiveMatch: false },
                "The seat exits match projection while the backend stop is still pending.");
        }
        finally { releaseStop.TrySetResult(); }
        _ = await leader.WaitForRoomStateAsync(p => p.ClearGame && p.RoomPhase == CoopRoomPhase.OpenLobby, ct);
        TestAssert.True(host.Snapshot.Host!.Room!.Seats.Single(s => s.Slot == s0.Slot) is
            { Lifecycle: CoopSeatLifecycle.Staged, ForgeProcessBound: false }, "Cleanup preserves the detached seat");
    }

    private sealed class GatedLocalVerifier(
        ForgeProcessIdentity initialIdentity,
        int pauseForPid,
        Action onPaused,
        Task releaseGate) : ILocalForgeIdentityVerifier
    {
        public ForgeProcessIdentity ActiveIdentity { get; set; } = initialIdentity;

        public async Task<LocalForgeVerificationResult> VerifyAsync(int pid, long creation, ulong xuid, CancellationToken ct)
        {
            var observed = ActiveIdentity;
            if (pid == pauseForPid)
            {
                onPaused();
                await releaseGate.WaitAsync(ct).ConfigureAwait(false);
            }

            var claimed = new ForgeProcessIdentity(pid, creation, xuid);
            var ok = claimed == observed;
            return new LocalForgeVerificationResult(observed, ok ? observed : null, ok ? null : "MISMATCH");
        }
    }

    private sealed class BootAcceptanceStubMatchBackend : IMatchBackend
    {
        public int Calls { get; private set; }
        public Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task StopMatchAsync(ulong matchGeneration, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task<DsBootAcceptanceResult> RunBootAcceptanceAsync(DsBootAcceptanceRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new DsBootAcceptanceResult(
                RunId: "stub-boot-run",
                Passed: true,
                RuntimeKind: DsRuntimeKind.Standalone,
                ActualTransport: DsLaunchTransport.Win32OverlayVfs,
                ArtifactRoot: @"C:\fixture",
                PayloadRoot: @"C:\fixture\runtime",
                ManifestSha256: new string('a', 64),
                ExpectedProgramExecutablePath: @"C:\fixture\runtime\halo5server.exe",
                ObservedProgramExecutablePath: @"C:\fixture\runtime\halo5server.exe",
                HostedPid: 1234,
                HostedCreation: 5678ul,
                StorePackageFullName: null,
                TargetScenario: request.Scenario,
                LoadedScenario: request.Scenario,
                DsrFrameCount: 5,
                LastDsrSequence: 5,
                FinalFullMask: 0x3FFFFu,
                NativeBootPassed: true,
                IdentityVerified: true,
                CleanExitVerified: true,
                StopExitCode: 0,
                ForcedKill: false,
                Immutability: new DsImmutabilitySummary(
                    Verified: true,
                    ImmutabilityVerificationIncomplete: false,
                    VerifiedCount: 1,
                    EnumeratedUninspectedStoreEntries: 0,
                    UnhashedExistingEntries: 0,
                    ChangedEntries: 0,
                    ChangedRoutes: [],
                    CoveredScopes: ["verified-entries-sha256", "covered-roots-inventory", "covered-roots-acl"],
                    UnknownScopes: ["descendant-file-acls"]),
                AcceptanceReportPath: @"C:\runs\acceptance.json",
                DsrLogPath: @"C:\runs\dsr1.jsonl"));
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private long extraTicks;

        public void Advance(TimeSpan delta) => Interlocked.Add(ref extraTicks, delta.Ticks);

        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero).AddTicks(Interlocked.Read(ref extraTicks));

        public override long GetTimestamp() =>
            TimeProvider.System.GetTimestamp() + (long)((double)Interlocked.Read(ref extraTicks) / TimeSpan.TicksPerSecond * TimestampFrequency);
    }

    private sealed class FakeLocalVerifier(ForgeProcessIdentity initial) : ILocalForgeIdentityVerifier
    {
        public ForgeProcessIdentity ActiveIdentity { get; set; } = initial;

        public Task<LocalForgeVerificationResult> VerifyAsync(int claimedPid, long claimedCreationFileTime, ulong claimedXuid, CancellationToken ct)
        {
            var claimed = new ForgeProcessIdentity(claimedPid, claimedCreationFileTime, claimedXuid);
            var ok = ActiveIdentity.IsValid && claimed == ActiveIdentity;
            return Task.FromResult(new LocalForgeVerificationResult(
                ActiveIdentity,
                ok ? ActiveIdentity : null,
                ok ? null : "LOCAL_CLAIM_MISMATCH"));
        }
    }

    private sealed class FakeMatchBackend(
        Action<MatchLaunchRequest>? onBeforeStart = null,
        Func<MatchLaunchRequest, CancellationToken, Task>? onStartAsync = null,
        Func<ulong, CancellationToken, Task>? onStopAsync = null,
        Func<MissionAdvanceRequest, CancellationToken, Task<byte[]>>? onAdvanceAsync = null) : IMatchBackend
    {
        public const string FixedGameSessionGrainId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        public static Guid FirstMatchId { get; } = Guid.Parse("11111111-2222-3333-4444-555555555555");

        private readonly System.Threading.Channels.Channel<MatchLaunchRequest> launches =
            System.Threading.Channels.Channel.CreateUnbounded<MatchLaunchRequest>();
        private readonly System.Threading.Channels.Channel<IReadOnlyList<LocalLobbyCampaignMember>> rosterUpdates =
            System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<LocalLobbyCampaignMember>>();

        public List<ulong> StoppedGenerations { get; } = [];

        public Task<MatchLaunchRequest> WaitLaunchAsync(CancellationToken ct) => launches.Reader.ReadAsync(ct).AsTask();
        public Task<IReadOnlyList<LocalLobbyCampaignMember>> WaitRosterUpdateAsync(CancellationToken ct) => rosterUpdates.Reader.ReadAsync(ct).AsTask();

        public async Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken ct)
        {
            onBeforeStart?.Invoke(request);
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
                GameSessionGrainId: FixedGameSessionGrainId,
                LobbyActivityId: FirstMatchId.ToString("D"),
                ReadySinceUtc: DateTimeOffset.UtcNow,
                GameSessionStateBytes: ForgeGameSessionCodec.EncodeGameSessionState(ForgeGameSessionCodec.DefaultGameSessionState()));
        }

        public Task<byte[]> ApplyMissionAdvanceAsync(MissionAdvanceRequest request, CancellationToken ct) =>
            onAdvanceAsync?.Invoke(request, ct) ?? Task.FromException<byte[]>(new InvalidOperationException("Unexpected mission advance."));

        public Task UpdateActiveRosterAsync(ulong matchGeneration, IReadOnlyList<LocalLobbyCampaignMember> activeRoster, CancellationToken ct)
        {
            rosterUpdates.Writer.TryWrite(activeRoster);
            return Task.CompletedTask;
        }

        public async Task StopMatchAsync(ulong matchGeneration, CancellationToken ct)
        {
            lock (StoppedGenerations)
            {
                StoppedGenerations.Add(matchGeneration);
            }

            if (onStopAsync is not null)
            {
                await onStopAsync(matchGeneration, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task Tls12FallbackCompatibleWithWin10AndRetainsFingerprintPinning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 1. Win10 guest (TLS 1.2 only) connecting to RoomAuthorityActor (TlsPeerServer).
        int tcpPort;
        using (var probeTcp = new TcpListener(IPAddress.Loopback, 0))
        {
            probeTcp.Start();
            tcpPort = ((IPEndPoint)probeTcp.LocalEndpoint).Port;
        }
        int udpPort;
        using (var probeUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            udpPort = ((IPEndPoint)probeUdp.Client.LocalEndPoint!).Port;
        }
        await using var actor = new RoomAuthorityActor(new RoomAuthorityOptions(
            OverrideTcpListenPort: tcpPort,
            OverrideUdpProbePort: udpPort,
            DsManifestValidator: static _ => new DsRuntimeInspection(
                true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0")));

        var startReply = await actor.RequestAsync(Guid.NewGuid(), new ControlRequest(
            "start-tls12", ControlCommands.StartHost,
            RoomOptions: new CoopRoomOptions(
                new CoopNetworkOptions("127.0.0.1", tcpPort, $"127.0.0.1:{tcpPort}", $"127.0.0.1:{udpPort}"),
                DsRuntimeRoot: @"C:\fixture\ds-overlay-manifest.json",
                LocalLeaderHosted: false,
                ReusableInvite: true))).WaitAsync(cts.Token);
        TestAssert.True(startReply.Ok && startReply.Host?.ActiveInviteUri is not null, "Host started for Win10 TLS 1.2 test.");
        var parsedInvite = CoopInviteWire.ParseInviteUri(startReply.Host!.ActiveInviteUri!, DateTimeOffset.UtcNow);

        await using (var tls12Client = await TestPeerClient.ConnectAsync(tcpPort, parsedInvite.Fingerprint, cts.Token, SslProtocols.Tls12))
        {
            var stage = await tls12Client.RedeemInviteAsync(
                parsedInvite.RoomId, parsedInvite.Generation, parsedInvite.InviteToken, "Win10Guest", bundleReady: true, cts.Token);
            TestAssert.Equal(0, stage.Slot, "TLS 1.2 guest redeemed invite and claimed Seat 0.");
        }

        // 2. PeerSessionClient connecting to a Win10 host (TLS 1.2 only), verifying SHA-256 pinning and mismatch rejection.
        using var serverCert = TlsPeerServer.CreateSchannelCompatibleCertificate("asarnexus-coop-host");
        var expectedFp = Convert.ToHexStringLower(serverCert.GetCertHash(HashAlgorithmName.SHA256));
        var wrongFp = new string(expectedFp[0] == '0' ? 'f' : '0', 64);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serverPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task AcceptOneTls12Async(bool expectSuccess)
        {
            using var accepted = await listener.AcceptTcpClientAsync(cts.Token);
            await using var serverSsl = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12,
                    CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                }, cts.Token);
                if (expectSuccess)
                    await Task.Delay(50, cts.Token);
            }
            catch when (!expectSuccess) { }
        }

        var okServerTask = AcceptOneTls12Async(expectSuccess: true);
        await using (var peerClient = await PeerSessionClient.ConnectAsync(
            rawEndpoint: $"127.0.0.1:{serverPort}",
            expectedFingerprintHex: expectedFp,
            roomGeneration: 1,
            onPushFrame: static (_, _) => ValueTask.CompletedTask,
            onDisconnected: static (_, _) => { },
            cancellationToken: cts.Token))
        {
            await okServerTask;
        }

        var mismatchServerTask = AcceptOneTls12Async(expectSuccess: false);
        ForgeOperationException? mismatchEx = null;
        try
        {
            await using var _ = await PeerSessionClient.ConnectAsync(
                rawEndpoint: $"127.0.0.1:{serverPort}",
                expectedFingerprintHex: wrongFp,
                roomGeneration: 1,
                onPushFrame: static (_, _) => ValueTask.CompletedTask,
                onDisconnected: static (_, _) => { },
                cancellationToken: cts.Token);
        }
        catch (ForgeOperationException ex)
        {
            mismatchEx = ex;
        }
        await mismatchServerTask;
        TestAssert.True(mismatchEx is not null, "Wrong SHA-256 fingerprint on TLS 1.2 must be rejected.");
        TestAssert.Equal("TLS_FINGERPRINT_MISMATCH", mismatchEx!.Code, "Wrong fingerprint error code on TLS 1.2");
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

        public static async Task<TestPeerClient> ConnectAsync(
            int port, string expectedSha256Hex, CancellationToken ct, SslProtocols protocols = SslProtocols.Tls13)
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
                EnabledSslProtocols = protocols,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            }, ct);
            return new TestPeerClient(tcp, ssl);
        }

        public async Task<StageSeatResult> RedeemLocalBootstrapAsync(Guid roomId, ulong gen, string secret, string name, bool bundleReady, CancellationToken ct) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.RedeemLocalBootstrap,
                new RedeemLocalBootstrapRequest(roomId.ToString("D"), gen, secret, name, bundleReady),
                PeerJson.RedeemLocalBootstrapRequest, CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, gen, ct);

        public async Task<StageSeatResult> RedeemInviteAsync(Guid roomId, ulong gen, string token, string name, bool bundleReady, CancellationToken ct) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.RedeemInvite,
                new RedeemInviteRequest(roomId.ToString("D"), gen, token, name, bundleReady),
                PeerJson.RedeemInviteRequest, CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, gen, ct);

        public async Task<StageSeatResult> RebindSeatAsync(Guid roomId, ulong gen, int slot, string rebindSecret, string? knownXuid, CancellationToken ct) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.RebindSeat,
                new RebindSeatRequest(roomId.ToString("D"), gen, slot, rebindSecret, knownXuid),
                PeerJson.RebindSeatRequest, CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, gen, ct);

        public async Task ReportStageAsync(ulong gen, bool UdpEchoObserved, int? rtt, bool bundleReady, CoopSeatLifecycle? stage = null, CancellationToken ct = default) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.ReportClientStage,
                new ReportClientStageRequest(UdpEchoObserved, rtt, bundleReady, stage),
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
                    ProviderKind: 1u,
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

        public async Task<BindForgeIdentityResult> BindIdentityAsync(ulong gen, int pid, long creation, string xuid, ulong rev, CancellationToken ct, ulong admissionGeneration = 1) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.BindForgeIdentity,
                new BindForgeIdentityRequest(pid, creation, xuid, rev, admissionGeneration),
                PeerJson.BindForgeIdentityRequest, CoopPeerMessageTypes.BindForgeIdentityResult, PeerJson.BindForgeIdentityResult, gen, ct);

        public async Task<SubmitMailboxResult> SubmitMailboxAsync(ulong gen, string connInstanceId, SubmittedMailboxEntry[] entries, CancellationToken ct) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.SubmitMailbox,
                new SubmitMailboxRequest(connInstanceId, entries),
                PeerJson.SubmitMailboxRequest, CoopPeerMessageTypes.SubmitMailboxResult, PeerJson.SubmitMailboxResult, gen, ct);

        public async Task<RoomStatePush> RequestRoomStateAsync(ulong gen, string connInstanceId, CancellationToken ct) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.RequestRoomState,
                new RequestRoomStateRequest(connInstanceId),
                PeerJson.RequestRoomStateRequest, CoopPeerMessageTypes.RoomStatePush, PeerJson.RoomStatePush, gen, ct);

        public async Task LeaveSessionAsync(ulong gen, string connInstanceId, CancellationToken ct) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.LeaveSession,
                new LeaveSessionRequest(connInstanceId),
                PeerJson.LeaveSessionRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public async Task SendHandoffAckAsync(ulong gen, ulong matchGen, bool ok, string connInstanceId, CancellationToken ct, string? errorCode = null) =>
            _ = await SendAndWaitReplyAsync(CoopPeerMessageTypes.HandoffAck,
                new HandoffAckRequest(matchGen, ok, errorCode, connInstanceId),
                PeerJson.HandoffAckRequest, CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, gen, ct);

        public async Task<PeerPongPayload> PingAsync(ulong gen, long ticks, CancellationToken ct) =>
            await SendAndWaitReplyAsync(CoopPeerMessageTypes.PeerPing,
                new PeerPingPayload(ticks),
                PeerJson.PeerPingPayload, CoopPeerMessageTypes.PeerPong, PeerJson.PeerPongPayload, gen, ct);

        public async Task<string> SendRawRequestAsync<TReq>(
            string reqType, TReq payload, JsonTypeInfo<TReq> reqInfo, ulong gen, CancellationToken ct)
        {
            var reqId = "req-" + Guid.NewGuid().ToString("N");
            await SendFrameAsync(reqId, reqType, payload, reqInfo, gen, ct);
            return reqId;
        }

        public async Task<PeerErrorPayload> WaitErrorForRequestIdAsync(string reqId, string reqType, CancellationToken ct)
        {
            var frame = await WaitForRequestIdAsync(reqId, ct);
            TestAssert.Equal(CoopPeerMessageTypes.Error, frame.Type, $"Expected error frame for {reqType}");
            return CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerErrorPayload);
        }

        public async Task<PeerErrorPayload> ExpectErrorAsync<TReq>(
            string reqType, TReq payload, JsonTypeInfo<TReq> reqInfo, ulong gen, CancellationToken ct)
        {
            var reqId = await SendRawRequestAsync(reqType, payload, reqInfo, gen, ct);
            return await WaitErrorForRequestIdAsync(reqId, reqType, ct);
        }

        public Task<TmsPushChunkAck> PushTmsChunkAsync(ulong gen, CoopTmsPeerChunkFrame frame, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.TmsPushChunk, frame, PeerJson.CoopTmsPeerChunkFrame,
                CoopPeerMessageTypes.TmsPushChunkAck, PeerJson.TmsPushChunkAck, gen, ct);

        public Task<TmsPullSlotReply> PullTmsSlotAsync(ulong gen, TmsPullSlotRequest req, CancellationToken ct) =>
            SendAndWaitReplyAsync(CoopPeerMessageTypes.TmsPullSlot, req, PeerJson.TmsPullSlotRequest,
                CoopPeerMessageTypes.TmsPullSlotReply, PeerJson.TmsPullSlotReply, gen, ct);

        public async Task<TReply> WaitForMessageAsync<TReply>(string type, JsonTypeInfo<TReply> typeInfo, CancellationToken ct)
        {
            while (buffered.Count > 0)
            {
                var queued = buffered.Dequeue();
                if (queued.Type == type)
                {
                    return CoopPeerFraming.DeserializePayload(queued.Payload, typeInfo);
                }
            }

            while (true)
            {
                var frame = await ReadNextFrameAsync(ct);
                if (frame.Type == type)
                {
                    return CoopPeerFraming.DeserializePayload(frame.Payload, typeInfo);
                }
            }
        }

        public async Task<RoomStatePush> WaitForRoomStateAsync(Func<RoomStatePush, bool> predicate, CancellationToken ct)
        {
            while (buffered.Count > 0)
            {
                var queued = buffered.Dequeue();
                if (queued.Type == CoopPeerMessageTypes.RoomStatePush)
                {
                    var push = CoopPeerFraming.DeserializePayload(queued.Payload, PeerJson.RoomStatePush);
                    if (predicate(push))
                    {
                        return push;
                    }
                }
            }

            while (true)
            {
                var frame = await ReadNextFrameAsync(ct);
                if (frame.Type == CoopPeerMessageTypes.RoomStatePush)
                {
                    var push = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.RoomStatePush);
                    if (predicate(push))
                    {
                        return push;
                    }
                }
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
            var queuedCount = buffered.Count;
            for (var i = 0; i < queuedCount; i++)
            {
                var queued = buffered.Dequeue();
                if (string.Equals(queued.RequestId, reqId, StringComparison.Ordinal))
                {
                    return queued;
                }

                buffered.Enqueue(queued);
            }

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
