using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

public static class CoopNativeFramesSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.NativeFrames", "Op39WireSizesOffsetsAndDecodeRoundtrips", Op39WireSizesOffsetsAndDecodeRoundtrips);
        registry.Add("Coop.NativeFrames", "Action35And36AntiSwapAndStrictZeroing", Action35And36AntiSwapAndStrictZeroing);
        registry.Add("Coop.NativeFrames", "Op49TmsClientFramesAndTmsStoreDisplayCompanion", Op49TmsClientFramesAndTmsStoreDisplayCompanion);
    }

    private static Task Op39WireSizesOffsetsAndDecodeRoundtrips()
    {
        // Action 1..4 (CoopBridgeCommand = 72 bytes, v2)
        var a1 = CoopNativeFrames.EncodeAction1Observe();
        TestAssert.Equal(72, a1.Length, "Action 1 command size");
        TestAssert.Equal(72u, U32(a1, 0), "Action 1 size header");
        TestAssert.Equal(2u, U32(a1, 4), "Action 1 version=2");
        TestAssert.Equal(1u, U32(a1, 8), "Action 1 action=1");

        var a2 = CoopNativeFrames.EncodeAction2Enable("127.0.0.1", 1343, 0x1122334455667788UL, 9UL, 77, 2535430000000001UL, 5UL);
        TestAssert.Equal(72, a2.Length, "Action 2 command size");
        TestAssert.Equal(2u, U32(a2, 8), "Action 2 action=2");
        TestAssert.Equal(1343u, U32(a2, 12), "Action 2 port=1343");
        TestAssert.Equal(0x1122334455667788UL, U64(a2, 16), "Action 2 instanceGeneration");
        TestAssert.Equal(9UL, U64(a2, 24), "Action 2 generation");
        TestAssert.Equal(77, I32(a2, 32), "Action 2 activationNonce");
        TestAssert.Equal("127.0.0.1", Encoding.ASCII.GetString(a2, 36, 9), "Action 2 ipv4Address");
        TestAssert.Equal(2535430000000001UL, U64(a2, 56), "Action 2 expectedXuid");
        TestAssert.Equal(5UL, U64(a2, 64), "Action 2 identityRevision");

        var a3 = CoopNativeFrames.EncodeAction3Disable(0xAAUL, 10UL, 77);
        TestAssert.Equal(72, a3.Length, "Action 3 command size");
        TestAssert.Equal(3u, U32(a3, 8), "Action 3 action=3");
        TestAssert.Equal(0xAAUL, U64(a3, 16), "Action 3 instanceGeneration");
        TestAssert.Equal(10UL, U64(a3, 24), "Action 3 generation");
        TestAssert.Equal(77, I32(a3, 32), "Action 3 activationNonce");

        var a4 = CoopNativeFrames.EncodeAction4CancelQueued(0xBBUL, 11UL, 88);
        TestAssert.Equal(72, a4.Length, "Action 4 command size");
        TestAssert.Equal(4u, U32(a4, 8), "Action 4 action=4");

        // Action 1 observation decode (4944 bytes, 16 x 304-byte events starting at offset 80)
        var obs1 = new byte[CoopNativeFrames.CoopBridgeObservationSize];
        WriteU32(obs1, 0, (uint)obs1.Length);
        WriteU32(obs1, 4, CoopNativeFrames.CoopBridgeVersion);
        WriteU64(obs1, 24, 42UL); // sequence
        WriteU64(obs1, 40, 2535430000000001UL); // xuid
        WriteU32(obs1, 48, 1u);   // signedIn
        WriteU32(obs1, 52, 1u);   // storageReady
        WriteU32(obs1, 60, 1u);   // eventCount
        WriteU64(obs1, 64, 9UL);  // commandGeneration
        WriteU64(obs1, 72, 5UL);  // identityRevision
        WriteU64(obs1, 80 + 0, 42UL);
        WriteU64(obs1, 80 + 8, 0x1122334455667788UL);
        WriteU64(obs1, 80 + 16, 9UL);
        WriteI32(obs1, 80 + 24, 77);
        WriteU32(obs1, 80 + 28, CoopNativeFrames.CoopBridgeActionEnable);
        WriteU32(obs1, 80 + 32, CoopNativeFrames.ErrorSuccess);
        WriteU32(obs1, 80 + 40, 1u);
        Encoding.ASCII.GetBytes("127.0.0.1:1343").CopyTo(obs1.AsSpan(80 + 44));
        var decObs1 = CoopNativeFrames.DecodeAction1Observation(obs1);
        TestAssert.Equal(42UL, decObs1.Sequence, "Decoded Action 1 sequence");
        TestAssert.Equal(9UL, decObs1.CommandGeneration, "Decoded Action 1 commandGeneration");
        TestAssert.Equal(1, decObs1.Events.Length, "Decoded Action 1 event count");
        TestAssert.Equal(77, decObs1.Events[0].ActivationNonce, "Decoded event nonce");
        TestAssert.Equal("127.0.0.1:1343", decObs1.Events[0].Address, "Decoded event address");
        TestAssert.True(decObs1.Events[0].Enabled && decObs1.Events[0].Error == 0, "Decoded event applied");

        // Action 26 (LobbyEndpointCommand = 24B, Observation = 1800B)
        var a26 = CoopNativeFrames.EncodeAction26Observe(12UL);
        TestAssert.Equal(24, a26.Length, "Action 26 size");
        TestAssert.Equal(26u, U32(a26, 8), "Action 26 action=26");
        TestAssert.Equal(12UL, U64(a26, 16), "Action 26 afterSequence");

        var partyGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var obs26 = new byte[CoopNativeFrames.LobbyEndpointObservationSize];
        WriteU32(obs26, 0, (uint)obs26.Length);
        WriteU32(obs26, 4, CoopNativeFrames.LobbyEndpointVersion);
        WriteU64(obs26, 16, 15UL); // sequence
        WriteU64(obs26, 24, 1UL);  // samples
        WriteU32(obs26, 32 + 36, CoopNativeFrames.LobbyProviderCore);
        obs26[32 + 43] = 1; // connected
        partyGuid.TryWriteBytes(obs26.AsSpan(32 + 68, 16));
        var dec26 = CoopNativeFrames.DecodeAction26Observation(obs26);
        TestAssert.Equal(CoopNativeFrames.LobbyProviderCore, dec26.Current.ProviderKind, "Decoded Action 26 CoreLobby");
        TestAssert.Equal(partyGuid, dec26.Current.LobbyGuid, "Decoded Action 26 LobbyGuid");
        TestAssert.Equal(1UL, dec26.Samples, "Decoded Action 26 sample count");

        WriteU32(obs26, 128, 2u);
        WriteU64(obs26, 136, 13UL);
        WriteU64(obs26, 144, 807UL);
        WriteU32(obs26, 144 + 36, CoopNativeFrames.LobbyProviderOffline);
        WriteU64(obs26, 240, 14UL);
        WriteU32(obs26, 248 + 36, CoopNativeFrames.LobbyProviderCore);
        obs26[248 + 40] = 1;
        partyGuid.TryWriteBytes(obs26.AsSpan(248 + 68, 16));
        var (offlineSequence, offline) = CoopNativeFrames.ReadAction26Event(obs26, 0);
        var (connectingSequence, connecting) = CoopNativeFrames.ReadAction26Event(obs26, 1);
        TestAssert.Equal(13UL, offlineSequence, "Retained history starts at the native event sequence");
        TestAssert.Equal(807UL, offline.Tick, "Retained history preserves the native timestamp");
        TestAssert.Equal(CoopNativeFrames.LobbyProviderOffline, offline.ProviderKind, "Earlier OfflineLobby remains visible after CoreLobby returns");
        TestAssert.Equal(14UL, connectingSequence, "The next history event uses its own sequence");
        TestAssert.True(connecting.LobbyGuid == partyGuid && connecting.Connecting && !connecting.Connected,
            "History separates connecting from the current connected sample");

        // Action 27 (LobbyGrant = 96B header + snapshot)
        var snap = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var a27 = CoopNativeFrames.EncodeAction27Upload(123UL, 4UL, 99UL, 77, 3u, partyGuid, 1700000000000L, snap);
        TestAssert.Equal(100, a27.Length, "Action 27 upload size");
        TestAssert.Equal(100u, U32(a27, 0), "Action 27 total size=100");
        TestAssert.Equal(2u, U32(a27, 4), "Action 27 version=2");
        TestAssert.Equal(27u, U32(a27, 8), "Action 27 action=27");
        TestAssert.Equal(76u, U32(a27, 24), "Action 27 inner payload size=72+4");
        TestAssert.Equal(0u, U32(a27, 28), "Action 27 upload flag=0");
        TestAssert.Equal(123UL, U64(a27, 32), "Action 27 xuid");
        TestAssert.Equal(99UL, U64(a27, 48), "Action 27 leaseId");
        TestAssert.Equal(77, I32(a27, 56), "Action 27 activationNonce");
        TestAssert.Equal(3u, U32(a27, 60), "Action 27 revision");
        TestAssert.Equal(partyGuid, new Guid(a27.AsSpan(64, 16)), "Action 27 lobbyGuid offset 64");
        TestAssert.Equal(4u, U32(a27, 80), "Action 27 snapshotBytes offset 80");

        // E-01: LocalStandby (0x100), Revoke (1), unknown scope rejection, and strict uint32 revision overflow rejection.
        var a27Standby = CoopNativeFrames.EncodeAction27Upload(
            123UL, 4UL, 100UL, 77, 1u, partyGuid, 1700000000000L, snap, CoopNativeFrames.CoopLobbyGrantScope.LocalStandby);
        TestAssert.Equal(100, a27Standby.Length, "Action 27 LocalStandby upload size");
        TestAssert.Equal(CoopNativeFrames.LobbyGrantLocalStandbyFlag, U32(a27Standby, 28), "Action 27 LocalStandby flag=0x100");
        AssertThrows<ArgumentOutOfRangeException>(() =>
            CoopNativeFrames.EncodeAction27Upload(123UL, 4UL, 101UL, 77, 2u, partyGuid, 1700000000000L, snap, (CoopNativeFrames.CoopLobbyGrantScope)0x101u),
            "Action 27 rejects unknown scope flag");
        var a27Revoke = CoopNativeFrames.EncodeAction27Revoke(123UL, 4UL, 102UL);
        TestAssert.Equal(96, a27Revoke.Length, "Action 27 revoke size=96");
        TestAssert.Equal(CoopNativeFrames.LobbyGrantRevokeFlag, U32(a27Revoke, 28), "Action 27 revoke flag=1");
        TestAssert.Equal(uint.MaxValue, CoopNativeFrames.RequireValidAction27Revision(uint.MaxValue), "Action 27 accepts uint.MaxValue");
        AssertThrows<ForgeOperationException>(() => CoopNativeFrames.RequireValidAction27Revision((long)uint.MaxValue + 1L),
            "Action 27 rejects revision > uint.MaxValue without clamping");
        AssertThrows<ForgeOperationException>(() => CoopNativeFrames.RequireValidAction27Revision(-1L),
            "Action 27 rejects negative revision");

        // Action 28 (LobbyMailbox = 32B header + N*48B WireEntry table + data pool)
        var pathBytes = Encoding.UTF8.GetBytes($"/lobbies/{partyGuid:D}/members");
        var typeBytes = Encoding.UTF8.GetBytes("Halo5.JoinLobbyRequest");
        var bodyBytes = new byte[] { 1, 2, 3 };
        var mbBuf = new byte[32 + 48 + pathBytes.Length + typeBytes.Length + bodyBytes.Length];
        WriteU32(mbBuf, 0, (uint)mbBuf.Length);
        WriteU32(mbBuf, 4, CoopNativeFrames.LobbyMailboxVersion);
        WriteU32(mbBuf, 8, 0u); // error
        WriteU64(mbBuf, 16, 100UL); // nextSequence
        WriteU32(mbBuf, 24, 1u); // entryCount
        WriteU64(mbBuf, 32 + 0, 100UL); // seq
        WriteU32(mbBuf, 32 + 8, 1u); // kind
        WriteU32(mbBuf, 32 + 12, 4321u); // tid
        WriteU32(mbBuf, 32 + 16, 2u); // method (POST)
        WriteU32(mbBuf, 32 + 20, (uint)pathBytes.Length);
        WriteU32(mbBuf, 32 + 24, (uint)typeBytes.Length);
        WriteU32(mbBuf, 32 + 28, (uint)bodyBytes.Length);
        WriteU32(mbBuf, 32 + 32, 0u); // pool offset
        var pos = 32 + 48;
        pathBytes.CopyTo(mbBuf.AsSpan(pos)); pos += pathBytes.Length;
        typeBytes.CopyTo(mbBuf.AsSpan(pos)); pos += typeBytes.Length;
        bodyBytes.CopyTo(mbBuf.AsSpan(pos));
        var decMb = CoopNativeFrames.DecodeAction28Mailbox(mbBuf);
        TestAssert.Equal(100UL, decMb.NextSequence, "Action 28 nextSequence");
        TestAssert.Equal(1, decMb.Entries.Length, "Action 28 entry count");
        TestAssert.Equal(2u, decMb.Entries[0].Method, "Action 28 method");
        TestAssert.Equal($"/lobbies/{partyGuid:D}/members", decMb.Entries[0].Path, "Action 28 path");
        TestAssert.Equal("Halo5.JoinLobbyRequest", decMb.Entries[0].TypeName, "Action 28 typeName");
        TestAssert.Equal(3, decMb.Entries[0].Body.Length, "Action 28 body length");

        // Action 34 (GameSessionGrant = 488B header + snapshot)
        var gameGuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var a34 = CoopNativeFrames.EncodeAction34Upload(
            555UL, 2UL, 888UL, gameGuid, 1u, 1700000123000L,
            CoopTmsConstants.ServerScid, "asarnexus-local-campaign", gameGuid.ToString("D"), [0xCA, 0xFE]);
        TestAssert.Equal(490, a34.Length, "Action 34 upload size");
        TestAssert.Equal(490u, U32(a34, 0), "Action 34 total size=490");
        TestAssert.Equal(34u, U32(a34, 8), "Action 34 action=34");
        TestAssert.Equal(gameGuid, new Guid(a34.AsSpan(40, 16)), "Action 34 gameId at offset 40");
        TestAssert.Equal(2u, U32(a34, 60), "Action 34 snapshotBytes at offset 60");
        TestAssert.True(Encoding.ASCII.GetString(a34, 72, CoopTmsConstants.ServerScid.Length) == CoopTmsConstants.ServerScid, "Action 34 scid at offset 72");
        TestAssert.True(Encoding.ASCII.GetString(a34, 136, "asarnexus-local-campaign".Length) == "asarnexus-local-campaign", "Action 34 template at offset 136");
        TestAssert.True(Encoding.ASCII.GetString(a34, 264, 36) == gameGuid.ToString("D"), "Action 34 sessionName at offset 264");

        // Action 37 (SessionDocumentBoundary = 24B cmd, 64B obs)
        var a37 = CoopNativeFrames.EncodeAction37(CoopNativeFrames.SessionDocumentBoundaryObserveFlag, 0UL);
        TestAssert.Equal(24, a37.Length, "Action 37 size");
        TestAssert.Equal(37u, U32(a37, 8), "Action 37 action=37");

        return Task.CompletedTask;
    }

    private static Task Action35And36AntiSwapAndStrictZeroing()
    {
        var currentParty = Guid.Parse("10101010-2020-3030-4040-505050505050");
        var targetParty = Guid.Parse("90909090-8080-7070-6060-505050505050");
        var handle16 = Enumerable.Range(1, 16).Select(static i => (byte)i).ToArray();

        // Action 35 Issue v2 (104 bytes): lobbyGuid == currentParty at [40..56], handle16 at [56..72], targetLobbyGuid == targetParty at [88..104]
        var a35 = CoopNativeFrames.EncodeAction35Issue(999UL, 3UL, 444UL, currentParty, targetParty, handle16, 1700000050000L);
        TestAssert.Equal(104, a35.Length, "Action 35 v2 size=104");
        TestAssert.Equal(2u, U32(a35, 4), "Action 35 version=2");
        TestAssert.Equal(35u, U32(a35, 8), "Action 35 action=35");
        TestAssert.Equal(0u, U32(a35, 12), "Action 35 issue flag=0");
        TestAssert.Equal(currentParty, new Guid(a35.AsSpan(40, 16)), "Action 35 lobbyGuid MUST be currentNativePartyGuid");
        TestAssert.True(a35.AsSpan(56, 16).SequenceEqual(handle16), "Action 35 handle16 at offset 56");
        TestAssert.Equal(targetParty, new Guid(a35.AsSpan(88, 16)), "Action 35 targetLobbyGuid MUST be targetRoomPartyGuid");

        // Anti-swap / invariant rejections for Action 35
        AssertThrows<ArgumentException>(() => CoopNativeFrames.EncodeAction35Issue(999UL, 3UL, 444UL, currentParty, currentParty, handle16, 1700000050000L),
            "Action 35 rejects identical source and target party GUIDs");
        AssertThrows<ArgumentException>(() => CoopNativeFrames.EncodeAction35Issue(999UL, 3UL, 444UL, Guid.Empty, targetParty, handle16, 1700000050000L),
            "Action 35 rejects empty current party GUID");
        AssertThrows<ArgumentException>(() => CoopNativeFrames.EncodeAction35Issue(999UL, 3UL, 444UL, currentParty, targetParty, new byte[16], 1700000050000L),
            "Action 35 rejects all-zero handle16");

        // Action 36 Join (88 bytes): lobbyGuid == currentParty at [40..56], handle16 at [56..72], address[72..88] STRICTLY ZEROED
        var a36Join = CoopNativeFrames.EncodeAction36Join(999UL, 3UL, 444UL, currentParty, handle16);
        TestAssert.Equal(88, a36Join.Length, "Action 36 Join size=88");
        TestAssert.Equal(1u, U32(a36Join, 4), "Action 36 version=1");
        TestAssert.Equal(36u, U32(a36Join, 8), "Action 36 action=36");
        TestAssert.Equal(0u, U32(a36Join, 12), "Action 36 FlagJoin=0");
        TestAssert.Equal(currentParty, new Guid(a36Join.AsSpan(40, 16)), "Action 36 lobbyGuid MUST be currentNativePartyGuid");
        TestAssert.True(a36Join.AsSpan(56, 16).SequenceEqual(handle16), "Action 36 handle16 at offset 56");
        TestAssert.True(a36Join.AsSpan(72, 16).ToArray().All(static b => b == 0), "Action 36 Join address[72..88] strictly zeroed");

        // Action 36 Observe (88 bytes): ALL identity/party/handle/address bytes [16..88] MUST be strictly zeroed
        var a36Obs = CoopNativeFrames.EncodeAction36Observe();
        TestAssert.Equal(88, a36Obs.Length, "Action 36 Observe size=88");
        TestAssert.Equal(1u, U32(a36Obs, 12), "Action 36 FlagObserve=1");
        TestAssert.True(a36Obs.AsSpan(16, 72).ToArray().All(static b => b == 0),
            "Action 36 Observe identity/party/handle/address fields [16..88] strictly zeroed");

        return Task.CompletedTask;
    }

    private static Task Op49TmsClientFramesAndTmsStoreDisplayCompanion()
    {
        // Action 3: ConfigureBridge (552 B, pure LocalOnly mode == 2)
        var cfg = CoopNativeFrames.EncodeTmsConfigureBridge(
            TmsClientMode.LocalOnly, 2535430000000001UL, @"C:\AsarNexus\tms",
            triggerRecheck: false, clearDirtyFlags: true);
        TestAssert.Equal(CoopNativeFrames.TmsConfigureCommandSize, cfg.Length, "op 49 Action 3 size=552");
        TestAssert.Equal(CoopNativeFrames.TmsClientMagic, U32(cfg, 0), "op 49 Action 3 magic");
        TestAssert.Equal(CoopNativeFrames.TmsClientVersion, BinaryPrimitives.ReadUInt16LittleEndian(cfg.AsSpan(4, 2)), "op 49 version=1");
        TestAssert.Equal(CoopNativeFrames.TmsActionConfigureBridge, BinaryPrimitives.ReadUInt16LittleEndian(cfg.AsSpan(6, 2)), "op 49 Action 3");
        TestAssert.Equal((ushort)TmsClientMode.LocalOnly, BinaryPrimitives.ReadUInt16LittleEndian(cfg.AsSpan(16, 2)), "op 49 Action 3 LocalOnly=2");
        TestAssert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(cfg.AsSpan(18, 2)), "op 49 Action 3 clearDirtyFlags=2");
        TestAssert.Equal(2535430000000001UL, U64(cfg, 24), "op 49 Action 3 expectedXuid at offset 24");

        // Action 4: ForceRecheck (16 B, flags=0 pre-lobby vs flags=1 remountLobbyIfOnTheater)
        var recheckNoRemount = CoopNativeFrames.EncodeTmsForceRecheck(remountLobbyIfOnTheater: false);
        TestAssert.Equal(CoopNativeFrames.TmsCommandSize, recheckNoRemount.Length, "op 49 Action 4 size=16");
        TestAssert.Equal(CoopNativeFrames.TmsActionForceRecheck, BinaryPrimitives.ReadUInt16LittleEndian(recheckNoRemount.AsSpan(6, 2)), "op 49 Action 4");
        TestAssert.Equal(0u, U32(recheckNoRemount, 8), "op 49 Action 4 remount=false -> flags=0");
        TestAssert.Equal(0u, U32(recheckNoRemount, 12), "op 49 Action 4 waitTimeoutMs=0");

        var recheckRemount = CoopNativeFrames.EncodeTmsForceRecheck(remountLobbyIfOnTheater: true);
        TestAssert.Equal(1u, U32(recheckRemount, 8), "op 49 Action 4 remount=true -> flags=1");
        TestAssert.Equal(0u, U32(recheckRemount, 12), "op 49 Action 4 remount waitTimeoutMs=0");

        var obsEv = CoopNativeFrames.EncodeTmsObserveEvents();
        TestAssert.Equal(16, obsEv.Length, "Action 6 size=16");
        TestAssert.Equal(0u, U32(obsEv, 8), "Action 6 observe flags=0");
        TestAssert.Equal(0u, U32(obsEv, 12), "Action 6 observe has no acknowledgement sequence");
        var ackEv = CoopNativeFrames.EncodeTmsAcknowledgeEvents(0x15, 17);
        TestAssert.Equal(16, ackEv.Length, "Action 6 acknowledgement size=16");
        TestAssert.Equal(0x1502u, U32(ackEv, 8), "Action 6 acknowledgement flag and slot mask");
        TestAssert.Equal(17u, U32(ackEv, 12), "Action 6 acknowledgement through saveCalls");

        // 64 B TmsClientEventReply decode (offset 52 == RemountCalls)
        var evBuf = new byte[CoopNativeFrames.TmsEventReplySize];
        WriteU32(evBuf, 0, CoopNativeFrames.TmsClientMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(evBuf.AsSpan(4, 2), CoopNativeFrames.TmsClientVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(evBuf.AsSpan(6, 2), (ushort)TmsClientMode.LocalOnly);
        WriteU32(evBuf, 12, 0x0Fu);
        WriteU64(evBuf, 16, 2535430000000001UL);
        WriteU32(evBuf, 48, 3u);
        WriteU32(evBuf, 52, 2u);
        WriteU64(evBuf, 56, 1700000000000UL);
        var evFact = CoopNativeFrames.DecodeTmsEventReply(evBuf);
        TestAssert.Equal(TmsClientMode.LocalOnly, evFact.Mode, "Decoded event reply LocalOnly");
        TestAssert.Equal(3u, evFact.RecheckCalls, "Decoded RecheckCalls @48");
        TestAssert.Equal(2u, evFact.RemountCalls, "Decoded RemountCalls @52");
        TestAssert.Equal(1700000000000UL, evFact.LastSaveEpochMs, "Decoded LastSaveEpochMs @56");

        var canonicalDisplay = CoopTmsMetadataJson.SynthesizeDisplayNameJson(2, 1, 2, 1);
        TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var relPath), "Slot 5 canonical path");

        // TmsStore writes companion .display.txt atomically and ReadNativeOrCommittedSlot reads both committed and ForgeProbe-direct files!
        var tempRoot = Path.Combine(Path.GetTempPath(), "asarnexus-tms-companion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            const string xuidStr = "2535430000000001";
            var store = new TmsStore(tempRoot);
            var blob = RandomNumberGenerator.GetBytes(96 * 1024);
            var sha = Convert.ToHexString(SHA256.HashData(blob));
            string? txId = null;
            CoopTmsPutChunkResult? lastPut = null;
            for (var off = 0; off < blob.Length; off += CoopTmsConstants.MaxChunkBytes)
            {
                var count = Math.Min(CoopTmsConstants.MaxChunkBytes, blob.Length - off);
                var final = off + count == blob.Length;
                lastPut = store.PutChunk(new CoopTmsPutChunkRequest(
                    xuidStr, CoopTmsConstants.ClientScid, relPath, txId, off,
                    blob.AsSpan(off, count).ToArray(), final, final ? sha : null, canonicalDisplay));
                txId ??= lastPut.ContinuationToken;
            }
            TestAssert.True(lastPut is { Finalized: true, Metadata: not null }, "Chunked PutChunk committed slot 5");

            var dataPath = store.GetCommittedDataPath(xuidStr, CoopTmsConstants.ClientScid, relPath);
            TestAssert.True(File.Exists(dataPath), "Committed slot data exists");
            TestAssert.True(File.Exists(dataPath + ".display.txt"), "Companion .display.txt written atomically alongside slot");
            TestAssert.Equal(canonicalDisplay, File.ReadAllText(dataPath + ".display.txt", Encoding.UTF8), "Companion .display.txt matches canonical displayJson");

            var nativeRead = store.ReadNativeOrCommittedSlot(xuidStr, CoopTmsConstants.ClientScid, relPath);
            TestAssert.True(nativeRead.Found && nativeRead.Payload.AsSpan().SequenceEqual(blob), "ReadNativeOrCommittedSlot reads committed slot");
            TestAssert.Equal(canonicalDisplay, nativeRead.DisplayNameJson, "ReadNativeOrCommittedSlot preserves displayJson");
            TestAssert.True(string.Equals(sha, nativeRead.Sha256Hex, StringComparison.OrdinalIgnoreCase), "ReadNativeOrCommittedSlot SHA-256 matches");

            // Simulate ForgeProbe writing slot 6 directly into localRoot without .meta.json
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(6, out var relPath6), "Slot 6 canonical path");
            var directPath = store.GetCommittedDataPath(xuidStr, CoopTmsConstants.ClientScid, relPath6);
            Directory.CreateDirectory(Path.GetDirectoryName(directPath)!);
            var directBlob = RandomNumberGenerator.GetBytes(8192);
            File.WriteAllBytes(directPath, directBlob);
            File.WriteAllText(directPath + ".display.txt", canonicalDisplay, new UTF8Encoding(false));
            var directRead = store.ReadNativeOrCommittedSlot(xuidStr, CoopTmsConstants.ClientScid, relPath6);
            TestAssert.True(directRead.Found && directRead.Payload.AsSpan().SequenceEqual(directBlob), "Reads ForgeProbe direct localRoot slot");
            TestAssert.Equal(canonicalDisplay, directRead.DisplayNameJson, "Reads ForgeProbe direct .display.txt");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static int I32(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at));
    private static void WriteU32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
    private static void WriteI32(byte[] b, int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), v);
    private static void WriteU64(byte[] b, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), v);

    private static void AssertThrows<TException>(Action action, string label) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}: {label}");
    }
}
