using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.V2.Tests.Coop;

public static class CoopPeerProtocolSuite
{
    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;
    private static readonly ControlJsonContext ControlJson = ControlJsonContext.Default;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.PeerProtocol", "RoomStatePushHasNoHandoffAndRoundtrips", RoomStatePushHasNoHandoffAndRoundtrips);
        registry.Add("Coop.PeerProtocol", "AuthSeparationAndPeerFramesRoundtrip", AuthSeparationAndPeerFramesRoundtrip);
        registry.Add("Coop.PeerProtocol", "EightCoopControlCommandsRoundtrip", EightCoopControlCommandsRoundtrip);
        registry.Add("Coop.PeerProtocol", "UdpProbeWireLayoutAndTamperRejection", UdpProbeWireLayoutAndTamperRejection);
        registry.Add("Coop.PeerProtocol", "NativeBinaryFingerprintsMatchPinnedSevenPeTable", NativeBinaryFingerprintsMatchPinnedSevenPeTable);
        registry.Add("Coop.PeerProtocol", "TlsPeerServerPriorityQueuePreservesControlFramesDuringBulkFlood", TlsPeerServerPriorityQueuePreservesControlFramesDuringBulkFlood);
        registry.Add("Coop.PeerProtocol", "PeerClientReportsHandshakeFailureWithoutCertificate", PeerClientReportsHandshakeFailureWithoutCertificate);
        registry.Add("Coop.PeerProtocol", "PeerClientPrioritizesPongAndControlWithBoundedBulkProgress", PeerClientPrioritizesPongAndControlWithBoundedBulkProgress);
        registry.Add("Coop.PeerProtocol", "PeerClientDisconnectsWhenPongCannotQueue", PeerClientDisconnectsWhenPongCannotQueue);
    }

    private static void RoomStatePushHasNoHandoffAndRoundtrips()
    {
        // Structural contract: RoomStatePush must NEVER expose a Handoff property or campaign setup fields.
        var pushProps = typeof(RoomStatePush).GetProperties();
        TestAssert.True(pushProps.All(static p => !p.Name.Contains("Handoff", StringComparison.OrdinalIgnoreCase)),
            "RoomStatePush must never contain a Handoff property");
        TestAssert.True(pushProps.All(static p =>
                !p.Name.Contains("Difficulty", StringComparison.OrdinalIgnoreCase) &&
                !p.Name.Contains("Skull", StringComparison.OrdinalIgnoreCase) &&
                (p.Name == nameof(RoomStatePush.MissionGeneration) ||
                    !p.Name.Contains("Mission", StringComparison.Ordinal))),
            "RoomStatePush must never carry launcher campaign configuration fields");

        var joinProps = typeof(CoopJoinRequest).GetProperties();
        TestAssert.True(joinProps.All(static p =>
                !p.Name.Contains("Difficulty", StringComparison.OrdinalIgnoreCase) &&
                !p.Name.Contains("Skull", StringComparison.OrdinalIgnoreCase) &&
                !p.Name.Contains("Mission", StringComparison.OrdinalIgnoreCase)),
            "CoopJoinRequest must never carry launcher campaign configuration fields");

        var seats = new[]
        {
            new CoopSeatView(0, true, "Leader", 2535430000430099ul, PeerOriginKind.VerifiedLocalProcess,
                CoopSeatLifecycle.InCoreLobby, true, 1, true, 1, true, true, true, false),
            new CoopSeatView(1, false, "Guest1", null, PeerOriginKind.AuthenticatedRemotePeer,
                CoopSeatLifecycle.Staged, true, 24, true, 28, true, false, false, false),
        };
        var push = new RoomStatePush(
            ConnectionInstanceId: "conn-01",
            RoomId: "83161dee-777e-4d65-b1ef-b7a6a552b217",
            RoomGeneration: 3,
            RoomRevision: 12,
            RoomPhase: CoopRoomPhase.OpenLobby,
            LeaderLobbyReady: true,
            LeaderLobbyBlockReason: null,
            AdmissionGeneration: 1,
            MatchGeneration: 5,
            MissionGeneration: 2,
            ParticipantInCurrentMatch: false,
            SharedPartyGuid: new Guid("12345678-1234-5678-abcd-123456789abc"),
            Seats: seats,
            ClientActivationNonce: 42,
            NativeLobbySnapshotBody: [0x22, 0x09, 0x01, 0x00],
            FocusActivity: 3,
            ClearGame: false);

        var frame = CoopPeerFraming.BuildFrame("req-push", CoopPeerMessageTypes.RoomStatePush, 3, push, PeerJson.RoomStatePush, revision: 12);
        var wire = CoopPeerFraming.EncodeFrame(frame);
        TestAssert.True(CoopPeerFraming.TryReadFrameLength(wire, out var payloadLen), "Read 4B LE frame length");
        TestAssert.Equal(wire.Length - CoopPeerFraming.LengthPrefixBytes, payloadLen, "Exact frame length");

        var decodedFrame = CoopPeerFraming.DecodeFrame(wire);
        TestAssert.Equal(CoopPeerMessageTypes.RoomStatePush, decodedFrame.Type, "Decoded push type");
        TestAssert.Equal(3ul, decodedFrame.RoomGeneration, "Decoded RoomGeneration");
        TestAssert.Equal(12L, decodedFrame.Revision, "Decoded Revision");
        TestAssert.True(!decodedFrame.Payload.TryGetProperty("handoff", out _), "Serialized RoomStatePush JSON contains no handoff key");
        TestAssert.True(!decodedFrame.Payload.TryGetProperty("campaignSelectionHex", out _), "Serialized RoomStatePush JSON contains no deleted campaignSelectionHex key");

        var decodedPush = CoopPeerFraming.DeserializePayload(decodedFrame.Payload, PeerJson.RoomStatePush);
        TestAssert.Equal(push.RoomId, decodedPush.RoomId, "RoomStatePush RoomId");
        TestAssert.Equal(push.RoomPhase, decodedPush.RoomPhase, "RoomStatePush Phase");
        TestAssert.Equal(2ul, decodedPush.MissionGeneration, "RoomStatePush carries the cleanup generation without campaign setup");
        TestAssert.Equal(2, decodedPush.Seats.Count, "RoomStatePush Seats count");
        TestAssert.True(push.NativeLobbySnapshotBody!.SequenceEqual(decodedPush.NativeLobbySnapshotBody!), "NativeLobbySnapshotBody roundtrip");

        // OpenLobby push before leader enters lobby keeps native snapshot/nonce/activity null
        var openRoomPush = new RoomStatePush(
            "conn-01", push.RoomId, 3, 1, CoopRoomPhase.OpenLobby, false, "LEADER_NOT_IN_LOBBY",
            push.SharedPartyGuid, seats, ClientActivationNonce: null, NativeLobbySnapshotBody: null,
            FocusActivity: null, AdmissionGeneration: 1, MatchGeneration: 0, ParticipantInCurrentMatch: false);
        var openRoomFrame = CoopPeerFraming.DecodeFrame(CoopPeerFraming.EncodeFrame(
            CoopPeerFraming.BuildFrame("req-stage", CoopPeerMessageTypes.RoomStatePush, 3, openRoomPush, PeerJson.RoomStatePush, 1)));
        var decodedOpenRoom = CoopPeerFraming.DeserializePayload(openRoomFrame.Payload, PeerJson.RoomStatePush);
        TestAssert.Equal(CoopRoomPhase.OpenLobby, decodedOpenRoom.RoomPhase, "OpenLobby push phase");
        TestAssert.True(decodedOpenRoom.NativeLobbySnapshotBody is null,
            $"OpenLobby push keeps native snapshot null (actual len={decodedOpenRoom.NativeLobbySnapshotBody?.Length}, raw={openRoomFrame.Payload.GetRawText()})");
        TestAssert.True(decodedOpenRoom.ClientActivationNonce is null,
            $"OpenLobby push keeps nonce null (actual={decodedOpenRoom.ClientActivationNonce}, raw={openRoomFrame.Payload.GetRawText()})");
        TestAssert.True(decodedOpenRoom.FocusActivity is null,
            "OpenLobby push keeps focus activity null");

        // Distinguish null byte[]? from empty byte[0]
        var emptySnapshotPush = openRoomPush with { NativeLobbySnapshotBody = [] };
        var emptyFrame = CoopPeerFraming.DecodeFrame(CoopPeerFraming.EncodeFrame(
            CoopPeerFraming.BuildFrame("req-empty", CoopPeerMessageTypes.RoomStatePush, 3, emptySnapshotPush, PeerJson.RoomStatePush, 2)));
        var decodedEmpty = CoopPeerFraming.DeserializePayload(emptyFrame.Payload, PeerJson.RoomStatePush);
        TestAssert.True(decodedEmpty.NativeLobbySnapshotBody is { Length: 0 },
            "Non-null empty NativeLobbySnapshotBody preserved distinctly from null");
    }

    private static void AuthSeparationAndPeerFramesRoundtrip()
    {
        // Physical type & message separation between remote invite and local bootstrap redemption
        TestAssert.True(typeof(RedeemInviteRequest) != typeof(RedeemLocalBootstrapRequest),
            "RedeemInviteRequest and RedeemLocalBootstrapRequest are distinct types");
        TestAssert.True(CoopPeerMessageTypes.RedeemInvite != CoopPeerMessageTypes.RedeemLocalBootstrap,
            "Distinct message types for remote invite vs local bootstrap");
        TestAssert.Equal(0, (int)RoomTopologyMode.LocalLeaderHosted, "LocalLeaderHosted = 0");
        TestAssert.Equal(1, (int)RoomTopologyMode.DedicatedUnattended, "DedicatedUnattended = 1");

        var inviteReq = new RedeemInviteRequest("room-1", 2, new string('a', 32), "RemotePlayer", true);
        var localReq = new RedeemLocalBootstrapRequest("room-1", 2, "local-" + new string('b', 64), "HostPlayer", true);
        var secret32 = Enumerable.Range(0, 32).Select(static i => (byte)(i + 1)).ToArray();
        var stageResult = new StageSeatResult(0, true, new string('c', 64),
            new UdpProbeTicket("127.0.0.1:1343", new Guid("11111111-2222-3333-4444-555555555555"), secret32),
            "conn-local");
        var rebind = new RebindSeatRequest("room-1", 2, 1, new string('d', 64), "2535430000430099");
        var stageReport = new ReportClientStageRequest(true, 18, true, CoopSeatLifecycle.Staged);
        var nativeLobbyState = new ReportNativeLobbyStateRequest(
            ConnectionInstanceId: "conn-local",
            AdmissionGeneration: 1,
            ForgePid: 4242,
            ForgeCreationFileTime: 134397361524118290L,
            IdentityRevision: 1,
            ProviderKind: CoopNativeFrames.LobbyProviderCore,
            PartyGuid: new Guid("12345678-1234-5678-abcd-123456789abc"),
            CoreLobbyGeneration: 2,
            Connected: true,
            ReadError: 0,
            Connecting: false,
            Recovery: false,
            FrontendSafe: true,
            InCoreLobbyReady: true);
        var detachForge = new DetachForgeProcessRequest("conn-local", 4242, 134397361524118290L, "FORGE_EXITED");
        var bind = new BindForgeIdentityRequest(4242, 134397361524118290L, "2535430000430099", 7, 1);
        var handoff = new PrepareHandoffPayload(
            "conn-1",
            RoomGeneration: 2,
            MatchGeneration: 5,
            new LocalLobbyCampaignHandoff(
                LocalLobbyCampaignHandoff.CurrentSchema,
                "room-1",
                2,
                5,
                14,
                "run-01",
                134397361524118290ul,
                new string('f', 32),
                "frp.example.com:13432",
                DateTimeOffset.UnixEpoch,
                158432u,
                0u,
                0u,
                3u,
                "levels/campaignworld030/w3_halsey/w3_halsey",
                [new LocalLobbyCampaignMember(2535430000430099ul, 0, true)],
                ActivationNonce: 9,
                GameSessionStateBytes: [0x01, 0x00]));
        var handoffAck = new HandoffAckRequest(5, true, null, "conn-1");
        var tmsPull = new TmsPullSlotRequest(CoopTmsConstants.ServerScid, "Auto/Campaign.gs", 3, new string('a', 64));

        Roundtrip(CoopPeerMessageTypes.RedeemInvite, inviteReq, PeerJson.RedeemInviteRequest);
        Roundtrip(CoopPeerMessageTypes.RedeemLocalBootstrap, localReq, PeerJson.RedeemLocalBootstrapRequest);
        var decodedStage = Roundtrip(CoopPeerMessageTypes.StageSeatResult, stageResult, PeerJson.StageSeatResult);
        TestAssert.True(secret32.SequenceEqual(decodedStage.UdpTicket.ProbeSecret), "UdpProbeTicket secret roundtrip");
        Roundtrip(CoopPeerMessageTypes.RebindSeat, rebind, PeerJson.RebindSeatRequest);
        Roundtrip(CoopPeerMessageTypes.ReportClientStage, stageReport, PeerJson.ReportClientStageRequest);
        Roundtrip(CoopPeerMessageTypes.ReportNativeLobbyState, nativeLobbyState, PeerJson.ReportNativeLobbyStateRequest);
        Roundtrip(CoopPeerMessageTypes.DetachForgeProcess, detachForge, PeerJson.DetachForgeProcessRequest);
        Roundtrip(CoopPeerMessageTypes.BindForgeIdentity, bind, PeerJson.BindForgeIdentityRequest);
        var decodedHandoff = Roundtrip(CoopPeerMessageTypes.PrepareHandoff, handoff, PeerJson.PrepareHandoffPayload);
        TestAssert.Equal("frp.example.com:13432", decodedHandoff.Handoff.Endpoint, "Handoff endpoint roundtrip");
        TestAssert.Equal(5ul, decodedHandoff.MatchGeneration, "Handoff MatchGeneration roundtrip");
        Roundtrip(CoopPeerMessageTypes.HandoffAck, handoffAck, PeerJson.HandoffAckRequest);
        Roundtrip(CoopPeerMessageTypes.TmsPullSlot, tmsPull, PeerJson.TmsPullSlotRequest);

        // Framing bounds checks
        TestAssert.True(!CoopPeerFraming.TryReadFrameLength([0, 0, 0, 0], out _), "Length 0 rejected");
        var tooLargeHeader = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tooLargeHeader, CoopPeerFraming.MaxFrameBytes + 1);
        TestAssert.True(!CoopPeerFraming.TryReadFrameLength(tooLargeHeader, out _), "Length > 65536 rejected");
        AssertInvalidData(() => CoopPeerFraming.EncodeFrame(
            new CoopPeerFrame(1, "r1", CoopPeerMessageTypes.PeerPing, 1, JsonSerializer.SerializeToElement(new PeerPingPayload(1), PeerJson.PeerPingPayload))),
            "Legacy v1 protocol version rejected");
        AssertInvalidData(() => CoopPeerFraming.EncodeFrame(
            new CoopPeerFrame(99, "r2", CoopPeerMessageTypes.PeerPing, 1, JsonSerializer.SerializeToElement(new PeerPingPayload(1), PeerJson.PeerPingPayload))),
            "Future unsupported protocol version rejected");

        static T Roundtrip<T>(string type, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        {
            var frame = CoopPeerFraming.BuildFrame("req-1", type, 2, payload, typeInfo);
            var bytes = CoopPeerFraming.EncodeFrame(frame);
            var decoded = CoopPeerFraming.DecodeFrame(bytes);
            TestAssert.Equal(type, decoded.Type, $"Frame type {type}");
            return CoopPeerFraming.DeserializePayload(decoded.Payload, typeInfo);
        }
    }

    private static void EightCoopControlCommandsRoundtrip()
    {
        var expected = new[]
        {
            (ControlCommands.StartHost, "start-host"),
            (ControlCommands.StopHost, "stop-host"),
            (ControlCommands.RotateInvite, "rotate-invite"),
            (ControlCommands.KickMember, "kick-member"),
            (ControlCommands.JoinCoopRoom, "join-coop-room"),
            (ControlCommands.JoinLeaderSquad, "join-leader-squad"),
            (ControlCommands.RetestCoopUdp, "retest-coop-udp"),
            (ControlCommands.LeaveCoopRoom, "leave-coop-room"),
        };

        var network = new CoopNetworkOptions("127.0.0.1", 1343, "frp.example.com:13431", "frp.example.com:13432");
        var roomOptions = new CoopRoomOptions(network, DsRuntimeRoot: @"C:\TestData\ds-overlay\ds-overlay-manifest.json", LocalLeaderHosted: true, ReusableInvite: true);
        var joinReq = new CoopJoinRequest(
            DisplayName: "Spartan-117",
            InviteUri: "asarnexus://join/example",
            CacheRoot: @"C:\TestData\embedded-launch-cache",
            Display: new ForgeDisplayOptions(HighFrameRate: true, FrameRate: 120),
            Spartans: new ForgeSpartanOptions(Enabled: true, Osiris: 2, BlueTeam: 1, InGameSelection: true));

        foreach (var (actual, literal) in expected)
        {
            TestAssert.Equal(literal, actual, $"Command constant '{literal}'");
            var request = actual switch
            {
                ControlCommands.StartHost => new ControlRequest("id-1", actual, RoomOptions: roomOptions),
                ControlCommands.KickMember => new ControlRequest("id-2", actual, TargetXuid: null, TargetSlot: 2),
                ControlCommands.JoinCoopRoom => new ControlRequest("id-3", actual, CoopJoin: joinReq),
                ControlCommands.LeaveCoopRoom => new ControlRequest("id-5", actual, ForceLeaveActiveGame: true),
                _ => new ControlRequest("id-0", actual),
            };
            var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, ControlJson.ControlRequest);
            var decoded = DuplexControlProtocol.Decode(frame.AsSpan(DuplexFrameHeader.Size), ControlJson.ControlRequest);
            TestAssert.Equal(request, decoded, $"DuplexControlProtocol roundtrip for {literal}");
        }
    }

    private static void UdpProbeWireLayoutAndTamperRejection()
    {
        var secret = Enumerable.Range(0, 32).Select(static i => (byte)(0xA0 + i)).ToArray();
        var wrongSecret = Enumerable.Range(0, 32).Select(static i => (byte)(0x50 + i)).ToArray();
        var sessionId = new Guid("83161dee-777e-4d65-b1ef-b7a6a552b217");
        var ping = new UdpProbePacket(UdpProbeKind.Ping, SeatSlot: 2, Sequence: 0x01020304u, ClientSendTicks: 0x1122334455667788L, sessionId);

        var encoded = UdpProbeWire.Encode(ping, secret);
        TestAssert.Equal(48, encoded.Length, "UPRB packet is exactly 48 bytes");
        TestAssert.True(encoded[0] == (byte)'U' && encoded[1] == (byte)'P' && encoded[2] == (byte)'R' && encoded[3] == (byte)'B',
            "Magic is 'UPRB' (0x42525055 LE)");
        TestAssert.Equal((byte)1, encoded[4], "Version = 1");
        TestAssert.Equal((byte)1, encoded[5], "Kind = Ping (1)");
        TestAssert.Equal((byte)2, encoded[6], "SeatSlot = 2");
        TestAssert.Equal((byte)0, encoded[7], "Reserved = 0");
        TestAssert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(8, 4)), "Sequence @8");
        TestAssert.Equal(0x1122334455667788L, BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(12, 8)), "ClientSendTicks @12");
        TestAssert.Equal(sessionId, new Guid(encoded.AsSpan(20, 16)), "ProbeSessionId @20");

        TestAssert.True(UdpProbeWire.TryPeekSession(encoded, out var peekSession, out var peekSlot, out var peekKind),
            "TryPeekSession succeeds");
        TestAssert.Equal(sessionId, peekSession, "Peeked session ID");
        TestAssert.Equal((byte)2, peekSlot, "Peeked slot");
        TestAssert.Equal(UdpProbeKind.Ping, peekKind, "Peeked kind");

        TestAssert.True(UdpProbeWire.TryDecodeVerified(encoded, secret, out var decoded), "Verified decode succeeds");
        TestAssert.Equal(ping, decoded, "Roundtripped UdpProbePacket");

        // Equal-length Pong echo
        var pongBytes = UdpProbeWire.EncodePong(decoded, secret);
        TestAssert.Equal(48, pongBytes.Length, "Pong is equal 48 bytes");
        TestAssert.True(UdpProbeWire.TryDecodeVerified(pongBytes, secret, out var decodedPong), "Verified Pong decode");
        TestAssert.Equal(UdpProbeKind.Pong, decodedPong.Kind, "Pong kind");
        TestAssert.Equal(ping.ClientSendTicks, decodedPong.ClientSendTicks, "Pong echoes ClientSendTicks");
        TestAssert.Equal(ping.Sequence, decodedPong.Sequence, "Pong echoes Sequence");

        // Wrong secret rejected
        TestAssert.True(!UdpProbeWire.TryDecodeVerified(encoded, wrongSecret, out _), "Forged/wrong secret rejected");

        // Flipping ANY byte in the 48-byte packet (header, payload, or 12-byte HMAC) must be rejected
        for (var i = 0; i < UdpProbeWire.PacketSize; i++)
        {
            var tampered = encoded.ToArray();
            tampered[i] ^= 0x01;
            TestAssert.True(!UdpProbeWire.TryDecodeVerified(tampered, secret, out _),
                $"Tampering byte {i} rejected by constant-time HMAC/header check");
        }

        // Wrong lengths rejected
        TestAssert.True(!UdpProbeWire.TryDecodeVerified(encoded[..47], secret, out _), "47B truncated packet rejected");
        TestAssert.True(!UdpProbeWire.TryDecodeVerified([.. encoded, 0], secret, out _), "49B oversized packet rejected");
    }

    private static void NativeBinaryFingerprintsMatchPinnedSevenPeTable()
    {
        var all = new[]
        {
            NativeBinaryFingerprints.ForgeExe,
            NativeBinaryFingerprints.ForgeXboxWrapperDll,
            NativeBinaryFingerprints.ForgeServiceLinkDll,
            NativeBinaryFingerprints.ForgeNetProtocolDll,
            NativeBinaryFingerprints.LocalDsExe,
            NativeBinaryFingerprints.LocalDsServiceLink,
            NativeBinaryFingerprints.LocalDsNetProtocol,
        };
        TestAssert.Equal(7, all.Length, "Exactly 7 pinned PE fingerprints");
        TestAssert.Equal(7, all.Distinct().Count(), "All 7 pinned PE identities are distinct");
        TestAssert.Equal(0x5A9E5422u, NativeBinaryFingerprints.ForgeExe.TimeDateStamp, "Halo5Forge.exe TimeDateStamp");
        TestAssert.Equal(0x0751A000u, NativeBinaryFingerprints.ForgeExe.SizeOfImage, "Halo5Forge.exe SizeOfImage");
        TestAssert.Equal(0x5A9E4EF3u, NativeBinaryFingerprints.ForgeXboxWrapperDll.TimeDateStamp, "XboxLiveServicesWrapperLib TimeDateStamp");
        TestAssert.Equal(0x002B1000u, NativeBinaryFingerprints.ForgeXboxWrapperDll.SizeOfImage, "XboxLiveServicesWrapperLib SizeOfImage");
        TestAssert.Equal(0x5A9E5085u, NativeBinaryFingerprints.ForgeServiceLinkDll.TimeDateStamp, "ServiceLink_Release_UWP TimeDateStamp");
        TestAssert.Equal(0x00B04000u, NativeBinaryFingerprints.ForgeServiceLinkDll.SizeOfImage, "ServiceLink_Release_UWP SizeOfImage");
        TestAssert.Equal(0x5A9E5026u, NativeBinaryFingerprints.ForgeNetProtocolDll.TimeDateStamp, "NetProtocolCpp_Release_UWP TimeDateStamp");
        TestAssert.Equal(0x025EC000u, NativeBinaryFingerprints.ForgeNetProtocolDll.SizeOfImage, "NetProtocolCpp_Release_UWP SizeOfImage");
        TestAssert.Equal(0x5A965B9Du, NativeBinaryFingerprints.LocalDsExe.TimeDateStamp, "halo5server.exe TimeDateStamp");
        TestAssert.Equal(0x07DB4000u, NativeBinaryFingerprints.LocalDsExe.SizeOfImage, "halo5server.exe SizeOfImage");
        TestAssert.Equal(0x5A965898u, NativeBinaryFingerprints.LocalDsServiceLink.TimeDateStamp, "ServiceLink_release TimeDateStamp");
        TestAssert.Equal(0x00234000u, NativeBinaryFingerprints.LocalDsServiceLink.SizeOfImage, "ServiceLink_release SizeOfImage");
        TestAssert.Equal(0x5A96582Au, NativeBinaryFingerprints.LocalDsNetProtocol.TimeDateStamp, "NetProtocolCpp_release TimeDateStamp");
        TestAssert.Equal(0x01A2D000u, NativeBinaryFingerprints.LocalDsNetProtocol.SizeOfImage, "NetProtocolCpp_release SizeOfImage");
        TestAssert.Equal(0x010EB824u, NativeBinaryFingerprints.ForgeEntryPoint, "Halo5Forge entry point RVA");
        TestAssert.Equal(0x00185BF0u, NativeBinaryFingerprints.ForgeServiceLinkEntryPoint, "ServiceLink entry point RVA");
    }

    private static async Task PeerClientReportsHandshakeFailureWithoutCertificate()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var client = PeerSessionClient.ConnectAsync(endpoint, new string('a', 64), 1,
            (_, _) => ValueTask.CompletedTask, (_, _) => { }, cancellationToken: cts.Token);

        using (var accepted = await listener.AcceptTcpClientAsync(cts.Token))
        {
            var stream = accepted.GetStream();
            var clientHello = new byte[4096];
            if (await stream.ReadAsync(clientHello, cts.Token) > 0)
            {
                // TLS fatal protocol_version alert before the server supplies a certificate.
                await stream.WriteAsync(new byte[] { 21, 3, 3, 0, 2, 2, 70 }, cts.Token);
            }
        }

        try
        {
            await using var unexpected = await client;
            throw new InvalidOperationException("TLS connected without a certificate.");
        }
        catch (ForgeOperationException ex)
        {
            TestAssert.Equal("TLS_HANDSHAKE_FAILED", ex.Code, "No certificate was supplied for fingerprint comparison");
        }
    }

    private static async Task TlsPeerServerPriorityQueuePreservesControlFramesDuringBulkFlood()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;

        const int bulkFrameCount = 250; // ~8 MiB across 32 KiB bulk frames (> 64 control cap & > 16 bulk cap)
        const int controlFrameCount = 40;
        var connIdTcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = 0;

        TlsPeerServer? serverRef = null;
        await using var server = new TlsPeerServer(
            IPAddress.Loopback,
            port: 0,
            roomGeneration: 7,
            advertisedHost: "127.0.0.1",
            onFrame: (env, _) =>
            {
                connIdTcs.TrySetResult(env.ConnectionId);
                serverRef?.TrySendPayload(env.ConnectionId, env.Frame.RequestId, CoopPeerMessageTypes.Ack,
                    new PeerAckPayload(true), PeerJson.PeerAckPayload, revision: 1);
                return ValueTask.CompletedTask;
            },
            onDisconnected: _ => Interlocked.Increment(ref disconnected),
            onRttSample: _ => { },
            pingInterval: TimeSpan.FromMilliseconds(20));
        serverRef = server;
        server.Start();

        var receivedBulk = 0;
        var receivedControl = 0;
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void CheckDone()
        {
            if (Volatile.Read(ref receivedBulk) >= bulkFrameCount &&
                Volatile.Read(ref receivedControl) >= controlFrameCount)
            {
                allReceived.TrySetResult();
            }
        }

        await using var client = await PeerSessionClient.ConnectAsync(
            $"127.0.0.1:{server.BoundPort}",
            server.FingerprintHex,
            roomGeneration: 7,
            onPushFrame: (_, frame) =>
            {
                if (frame.Type == CoopPeerMessageTypes.TmsChunkFrame)
                {
                    Interlocked.Increment(ref receivedBulk);
                    CheckDone();
                }
                else if (frame.Type == CoopPeerMessageTypes.RoomStatePush)
                {
                    Interlocked.Increment(ref receivedControl);
                    CheckDone();
                }
                return ValueTask.CompletedTask;
            },
            onDisconnected: (_, _) => Interlocked.Increment(ref disconnected),
            pingInterval: TimeSpan.FromMilliseconds(20),
            cancellationToken: ct);

        _ = await client.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true), ct);
        var connId = await connIdTcs.Task.WaitAsync(ct);

        var chunkBytes = RandomNumberGenerator.GetBytes(CoopTmsConstants.PeerSyncFrameBytes);
        var sampleSha = Convert.ToHexStringLower(SHA256.HashData(chunkBytes));
        var samplePush = new RoomStatePush(
            ConnectionInstanceId: "conn-prio",
            RoomId: "83161dee-777e-4d65-b1ef-b7a6a552b217",
            RoomGeneration: 7,
            RoomRevision: 1,
            RoomPhase: CoopRoomPhase.OpenLobby,
            LeaderLobbyReady: true,
            LeaderLobbyBlockReason: null,
            AdmissionGeneration: 1,
            MatchGeneration: 0,
            ParticipantInCurrentMatch: false,
            SharedPartyGuid: Guid.Empty,
            Seats: [],
            ClientActivationNonce: 1,
            NativeLobbySnapshotBody: null,
            FocusActivity: 3);

        var bulkTask = Task.Run(async () =>
        {
            for (var i = 0; i < bulkFrameCount; i++)
            {
                var chunk = new CoopTmsPeerChunkFrame(
                    TransferId: "prio-flood",
                    TargetXuid: "2535430000430099",
                    Scid: CoopTmsConstants.ServerScid,
                    SlotId: 5,
                    SlotPath: "campaign/slot5",
                    SaveRevision: 1,
                    Offset: i * CoopTmsConstants.PeerSyncFrameBytes,
                    TotalBytes: bulkFrameCount * CoopTmsConstants.PeerSyncFrameBytes,
                    ExpectedSha256Hex: sampleSha,
                    Data: chunkBytes,
                    IsLast: i == bulkFrameCount - 1,
                    SaveFields: null);
                var ok = await server.SendBulkPayloadAsync(
                    connId, $"bulk-{i}", CoopPeerMessageTypes.TmsChunkFrame, chunk, PeerJson.CoopTmsPeerChunkFrame, 1, ct);
                TestAssert.True(ok, $"SendBulkPayloadAsync frame {i} must stay connected");
            }
        }, ct);

        var controlTask = Task.Run(async () =>
        {
            for (var i = 0; i < controlFrameCount; i++)
            {
                var ok = server.TrySendPayload(
                    connId, $"ctrl-{i}", CoopPeerMessageTypes.RoomStatePush, samplePush with { RoomRevision = i + 1 }, PeerJson.RoomStatePush, i + 1);
                TestAssert.True(ok, $"TrySendPayload control frame {i} must never overflow/abort during bulk TMS flood");
                await Task.Delay(2, ct);
            }
        }, ct);

        await Task.WhenAll(bulkTask, controlTask);
        await allReceived.Task.WaitAsync(ct);

        TestAssert.Equal(0, Volatile.Read(ref disconnected), "Zero disconnects during concurrent 8 MiB bulk flood + control pushes");
        TestAssert.Equal(bulkFrameCount, Volatile.Read(ref receivedBulk), "All 250 bulk TMS chunks delivered");
        TestAssert.Equal(controlFrameCount, Volatile.Read(ref receivedControl), "All 40 control pushes delivered");

        try
        {
            var wrongPin = (server.FingerprintHex[0] == '0' ? "1" : "0") + server.FingerprintHex[1..];
            await using var unexpected = await PeerSessionClient.ConnectAsync(
                $"127.0.0.1:{server.BoundPort}", wrongPin, 7,
                (_, _) => ValueTask.CompletedTask, (_, _) => { }, cancellationToken: ct);
            throw new InvalidOperationException("TLS connected with an incorrect certificate fingerprint.");
        }
        catch (ForgeOperationException ex)
        {
            TestAssert.Equal("TLS_FINGERPRINT_MISMATCH", ex.Code, "The peer's certificate fails the actual pin comparison");
        }
    }

    private static async Task PeerClientPrioritizesPongAndControlWithBoundedBulkProgress()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var pipe = new GatedPeerStream();
        var inboundDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = CreateGatedPeer(pipe, (_, frame) =>
        {
            if (frame.RequestId == "inbound-marker") inboundDrained.TrySetResult();
            return ValueTask.CompletedTask;
        }, (_, _) => { });

        var requests = new List<Task> { client.PushTmsChunkAsync(MakeBulkChunk()) };
        await pipe.WriteStarted.Task.WaitAsync(ct);
        for (var i = 0; i < 18; i++)
            requests.Add(client.PushTmsChunkAsync(MakeBulkChunk()));
        for (var i = 0; i < 10; i++)
            requests.Add(client.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true)));

        pipe.Receive(CoopPeerFraming.BuildFrame("host-ping", CoopPeerMessageTypes.PeerPing, 7,
            new PeerPingPayload(123), PeerJson.PeerPingPayload));
        pipe.Receive(CoopPeerFraming.BuildFrame("inbound-marker", CoopPeerMessageTypes.Ack, 7,
            new PeerAckPayload(true), PeerJson.PeerAckPayload));
        await inboundDrained.Task.WaitAsync(ct);
        pipe.ReleaseWrite.TrySetResult();

        var sent = new List<CoopPeerFrame>();
        for (var i = 0; i < 13; i++)
            sent.Add(await pipe.Sent.ReadAsync(ct));
        TestAssert.Equal(CoopPeerMessageTypes.TmsPushChunk, sent[0].Type, "The in-flight bulk frame finished first");
        TestAssert.True(sent.Skip(1).Take(8).All(f => f.Type == CoopPeerMessageTypes.ReportClientStage),
            "Control frames preempted queued bulk frames at the frame boundary");
        TestAssert.Equal(CoopPeerMessageTypes.TmsPushChunk, sent[9].Type, "A bulk frame progressed after the control quota");
        var pong = sent.Single(f => f.Type == CoopPeerMessageTypes.PeerPong);
        TestAssert.Equal("host-ping", pong.RequestId, "The Pong kept the ping correlation before the bulk backlog drained");
        TestAssert.Equal(123L, CoopPeerFraming.DeserializePayload(pong.Payload, PeerJson.PeerPongPayload).ClientSendTicks,
            "The heartbeat echoed the host timestamp");
        TestAssert.True(!client.IsClosed, "A full bulk queue left the control path connected");

        await client.DisposeAsync();
        await TestAssert.ThrowsAsync<ForgeOperationException>(() => Task.WhenAll(requests),
            "Disposal settles the unanswered requests");
        TestAssert.True(requests.All(static request => request.IsCompleted), "No send or response waiter was left pending");
    }

    private static async Task PeerClientDisconnectsWhenPongCannotQueue()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var pipe = new GatedPeerStream();
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = CreateGatedPeer(pipe, (_, _) => ValueTask.CompletedTask, (_, reason) =>
            disconnected.TrySetResult(reason));

        var requests = new List<Task> { client.PushTmsChunkAsync(MakeBulkChunk()) };
        await pipe.WriteStarted.Task.WaitAsync(ct);
        for (var i = 0; i < PeerSessionClient.OutboundChannelCapacity; i++)
            requests.Add(client.ReportClientStageAsync(new ReportClientStageRequest(true, 1, true)));
        pipe.Receive(CoopPeerFraming.BuildFrame("overflow-ping", CoopPeerMessageTypes.PeerPing, 7,
            new PeerPingPayload(124), PeerJson.PeerPingPayload));

        TestAssert.Equal("PEER_CONTROL_QUEUE_FULL", await disconnected.Task.WaitAsync(ct),
            "A full control queue disconnected explicitly instead of dropping the Pong");
        TestAssert.True(client.IsClosed, "The overflow closed the peer");
        foreach (var request in requests)
        {
            await TestAssert.ThrowsAsync<ForgeOperationException>(() => request.WaitAsync(ct),
                "Every pending request was failed by the disconnected peer");
            TestAssert.Equal("PEER_DISCONNECTED", (request.Exception?.InnerException as ForgeOperationException)?.Code,
                "Pending requests failed with the peer disconnect");
        }
    }

    private static PeerSessionClient CreateGatedPeer(
        GatedPeerStream pipe, Func<string, CoopPeerFrame, ValueTask> onPush, Action<string, string> onDisconnect) =>
        new("gated-peer", 7, default, new TcpClient(), pipe, onPush, onDisconnect, TimeProvider.System,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(10));

    private static CoopTmsPeerChunkFrame MakeBulkChunk() => new(
        TransferId: "gated-bulk",
        TargetXuid: "2535430000430099",
        Scid: CoopTmsConstants.ServerScid,
        SlotId: 5,
        SlotPath: "campaign/slot5",
        SaveRevision: 1,
        Offset: 0,
        TotalBytes: CoopTmsConstants.PeerSyncFrameBytes,
        ExpectedSha256Hex: new string('a', 64),
        Data: new byte[CoopTmsConstants.PeerSyncFrameBytes],
        IsLast: true,
        SaveFields: null);

    private sealed class GatedPeerStream : Stream
    {
        private readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<CoopPeerFrame> sent = Channel.CreateUnbounded<CoopPeerFrame>();
        private ReadOnlyMemory<byte> unread;
        private bool firstWrite = true;

        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ChannelReader<CoopPeerFrame> Sent => sent.Reader;
        internal void Receive(CoopPeerFrame frame) => incoming.Writer.TryWrite(CoopPeerFraming.EncodeFrame(frame));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (unread.IsEmpty)
                unread = await incoming.Reader.ReadAsync(cancellationToken);
            var count = Math.Min(unread.Length, buffer.Length);
            unread[..count].CopyTo(buffer);
            unread = unread[count..];
            return count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (firstWrite)
            {
                firstWrite = false;
                WriteStarted.TrySetResult();
                await ReleaseWrite.Task.WaitAsync(cancellationToken);
            }
            var frame = CoopPeerFraming.DecodeFramePayload(buffer.Span[CoopPeerFraming.LengthPrefixBytes..]);
            await sent.Writer.WriteAsync(frame, cancellationToken);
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

    private static void AssertInvalidData(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"Expected InvalidDataException: {message}");
    }
}
