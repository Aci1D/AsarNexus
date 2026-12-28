using System.Buffers.Binary;
using System.Text;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.Probe.Core.Agent;

public static partial class CoopNativeFrames
{
    // ------------------------------------------------------------------
    // op 39 Action 34: CoopGameSessionGrant
    // ------------------------------------------------------------------

    public static byte[] EncodeAction34Upload(
        ulong xuid,
        ulong identityRevision,
        ulong leaseId,
        Guid gameId,
        uint revision,
        long expiresUnixMs,
        string scid,
        string templateName,
        string sessionName,
        ReadOnlySpan<byte> snapshotBytes)
    {
        if (xuid == 0 || identityRevision == 0 || leaseId == 0 || gameId == Guid.Empty)
            throw new ArgumentException("Action 34 upload requires non-zero identity, lease, and gameId.");
        if (snapshotBytes.Length is < 1 or > GameSessionGrantMaxSnapshotBytes)
            throw new ArgumentOutOfRangeException(nameof(snapshotBytes), snapshotBytes.Length, "Invalid game session snapshot size.");

        var totalSize = GameSessionGrantCommandSize + snapshotBytes.Length;
        var bytes = new byte[totalSize];
        WriteU32(bytes, 0, (uint)totalSize);
        WriteU32(bytes, 4, GameSessionGrantVersion);
        WriteU32(bytes, 8, GameSessionGrantAction);
        WriteU32(bytes, 12, GameSessionGrantUploadFlag);
        WriteU64(bytes, 16, xuid);
        WriteU64(bytes, 24, identityRevision);
        WriteU64(bytes, 32, leaseId);
        gameId.TryWriteBytes(bytes.AsSpan(40, 16));
        WriteU32(bytes, 56, revision);
        WriteU32(bytes, 60, (uint)snapshotBytes.Length);
        WriteI64(bytes, 64, expiresUnixMs);
        WriteBoundedAscii(bytes.AsSpan(72, 64), scid, nameof(scid));
        WriteBoundedAscii(bytes.AsSpan(136, 128), templateName, nameof(templateName));
        WriteBoundedAscii(bytes.AsSpan(264, 224), sessionName, nameof(sessionName));
        snapshotBytes.CopyTo(bytes.AsSpan(GameSessionGrantCommandSize));
        return bytes;
    }

    public static byte[] EncodeAction34Revoke(ulong xuid, ulong identityRevision, ulong leaseId)
    {
        if (xuid == 0 || identityRevision == 0 || leaseId == 0)
            throw new ArgumentException("Action 34 revoke requires non-zero identity and leaseId.");
        var bytes = new byte[GameSessionGrantCommandSize];
        WriteU32(bytes, 0, GameSessionGrantCommandSize);
        WriteU32(bytes, 4, GameSessionGrantVersion);
        WriteU32(bytes, 8, GameSessionGrantAction);
        WriteU32(bytes, 12, GameSessionGrantRevokeFlag);
        WriteU64(bytes, 16, xuid);
        WriteU64(bytes, 24, identityRevision);
        WriteU64(bytes, 32, leaseId);
        return bytes;
    }

    public static byte[] EncodeAction34Query()
    {
        var bytes = new byte[GameSessionGrantCommandSize];
        WriteU32(bytes, 0, GameSessionGrantCommandSize);
        WriteU32(bytes, 4, GameSessionGrantVersion);
        WriteU32(bytes, 8, GameSessionGrantAction);
        WriteU32(bytes, 12, GameSessionGrantQueryFlag);
        return bytes;
    }

    public static CoopGameSessionGrantActionReply DecodeAction34Reply(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, GameSessionGrantReplySize, GameSessionGrantVersion, "op39#34-reply");
        return new CoopGameSessionGrantActionReply(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            Xuid: ReadU64(payload, 16),
            IdentityRevision: ReadU64(payload, 24),
            LeaseId: ReadU64(payload, 32),
            Flags: ReadU32(payload, 44),
            Revision: ReadU32(payload, 48));
    }

    public static CoopGameSessionGrantQueryResult DecodeAction34QueryReply(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, GameSessionGrantQueryReplySize, GameSessionGrantVersion, "op39#34-query");
        return new CoopGameSessionGrantQueryResult(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            HighestLeaseId: ReadU64(payload, 16),
            ActiveLeaseId: ReadU64(payload, 24),
            ActiveXuid: ReadU64(payload, 32),
            ActiveIdentityRevision: ReadU64(payload, 40),
            ActiveGameId: new Guid(payload.Slice(48, 16)));
    }

    // ------------------------------------------------------------------
    // op 39 Action 35 v2: CoopJoinHandleGrant (compile-time anti-swap)
    // ------------------------------------------------------------------

    public static byte[] EncodeAction35Issue(
        ulong xuid,
        ulong idRev,
        ulong leaseId,
        Guid currentNativePartyGuid,
        Guid targetRoomPartyGuid,
        ReadOnlySpan<byte> handle16,
        long expiresUnixMs)
    {
        if (xuid == 0 || idRev == 0 || leaseId == 0)
            throw new ArgumentException("Action 35 issue requires non-zero identity and lease.");
        if (currentNativePartyGuid == Guid.Empty || targetRoomPartyGuid == Guid.Empty ||
            currentNativePartyGuid == targetRoomPartyGuid)
            throw new ArgumentException("Action 35 requires distinct non-empty source and target party GUIDs.");
        RequireNonZeroHandle16(handle16);

        var bytes = new byte[JoinHandleGrantCommandSize];
        WriteU32(bytes, 0, JoinHandleGrantCommandSize);
        WriteU32(bytes, 4, JoinHandleGrantVersion);
        WriteU32(bytes, 8, JoinHandleGrantAction);
        WriteU32(bytes, 12, JoinHandleGrantIssueFlag);
        WriteU64(bytes, 16, xuid);
        WriteU64(bytes, 24, idRev);
        WriteU64(bytes, 32, leaseId);
        // lobbyGuid (+40) = currentNativePartyGuid (source party)
        currentNativePartyGuid.TryWriteBytes(bytes.AsSpan(40, 16));
        handle16.CopyTo(bytes.AsSpan(56, 16));
        WriteI64(bytes, 72, expiresUnixMs);
        // targetLobbyGuid (+88) = targetRoomPartyGuid (destination party)
        targetRoomPartyGuid.TryWriteBytes(bytes.AsSpan(88, 16));
        return bytes;
    }

    public static byte[] EncodeAction35Read()
    {
        var bytes = new byte[JoinHandleGrantCommandSize];
        WriteU32(bytes, 0, JoinHandleGrantCommandSize);
        WriteU32(bytes, 4, JoinHandleGrantVersion);
        WriteU32(bytes, 8, JoinHandleGrantAction);
        WriteU32(bytes, 12, JoinHandleGrantReadFlag);
        return bytes;
    }

    public static byte[] EncodeAction35Revoke(ulong xuid, ulong idRev, ulong leaseId, Guid sourceParty,
        ReadOnlySpan<byte> handle16)
    {
        RequireNonZeroHandle16(handle16);
        var bytes = EncodeAction35Read();
        WriteU32(bytes, 12, JoinHandleGrantRevokeFlag);
        WriteU64(bytes, 16, xuid);
        WriteU64(bytes, 24, idRev);
        WriteU64(bytes, 32, leaseId);
        sourceParty.TryWriteBytes(bytes.AsSpan(40, 16));
        handle16.CopyTo(bytes.AsSpan(56, 16));
        return bytes;
    }

    public static CoopJoinHandleGrantReplyRecord DecodeAction35Reply(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, JoinHandleGrantReplySize, JoinHandleGrantVersion, "op39#35");
        return new CoopJoinHandleGrantReplyRecord(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            Xuid: ReadU64(payload, 16),
            IdentityRevision: ReadU64(payload, 24),
            LeaseId: ReadU64(payload, 32),
            LobbyGuid: new Guid(payload.Slice(40, 16)),
            Handle: payload.Slice(56, 16).ToArray(),
            Flags: ReadU32(payload, 72),
            State: ReadU32(payload, 76),
            AnswerStatus: ReadU32(payload, 80),
            Answers: ReadU32(payload, 84),
            IssuedTick: ReadU64(payload, 88),
            MonotonicDeadline: ReadU64(payload, 96),
            AnsweredTick: ReadU64(payload, 104),
            TargetLobbyGuid: new Guid(payload.Slice(112, 16)));
    }

    // ------------------------------------------------------------------
    // op 39 Action 36: CoopLanJoin (compile-time anti-swap + zeroed Observe)
    // ------------------------------------------------------------------

    public static byte[] EncodeAction36Join(
        ulong xuid,
        ulong idRev,
        ulong leaseId,
        Guid currentNativePartyGuid,
        ReadOnlySpan<byte> handle16)
    {
        if (xuid == 0 || idRev == 0 || leaseId == 0 || currentNativePartyGuid == Guid.Empty)
            throw new ArgumentException("Action 36 join requires non-zero identity, lease, and source party GUID.");
        RequireNonZeroHandle16(handle16);

        var bytes = new byte[LanJoinCommandSize];
        WriteU32(bytes, 0, LanJoinCommandSize);
        WriteU32(bytes, 4, LanJoinVersion);
        WriteU32(bytes, 8, LanJoinAction);
        WriteU32(bytes, 12, LanJoinFlagJoin);
        WriteU64(bytes, 16, xuid);
        WriteU64(bytes, 24, idRev);
        WriteU64(bytes, 32, leaseId);
        // lobbyGuid (+40) = currentNativePartyGuid; address (+72..88) strictly zeroed.
        currentNativePartyGuid.TryWriteBytes(bytes.AsSpan(40, 16));
        handle16.CopyTo(bytes.AsSpan(56, 16));
        return bytes;
    }

    public static byte[] EncodeAction36Observe()
    {
        // All identity, party, handle, and address bytes strictly zeroed per CoopLanJoinQueue.h:38-39.
        var bytes = new byte[LanJoinCommandSize];
        WriteU32(bytes, 0, LanJoinCommandSize);
        WriteU32(bytes, 4, LanJoinVersion);
        WriteU32(bytes, 8, LanJoinAction);
        WriteU32(bytes, 12, LanJoinFlagObserve);
        return bytes;
    }

    public static CoopLanJoinObservationReply DecodeAction36Observation(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, LanJoinObservationSize, LanJoinVersion, "op39#36");
        return new CoopLanJoinObservationReply(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            Attempts: ReadU64(payload, 16),
            State: ReadU32(payload, 24),
            FailedCheck: ReadU32(payload, 28),
            CheckError: ReadU32(payload, 32),
            HandleState: ReadU32(payload, 36),
            HandleAnswerStatus: ReadU32(payload, 40),
            HandleAnswers: ReadU32(payload, 44),
            Xuid: ReadU64(payload, 48),
            IdentityRevision: ReadU64(payload, 56),
            LeaseId: ReadU64(payload, 64),
            LobbyGuid: new Guid(payload.Slice(72, 16)),
            StagedTick: ReadU64(payload, 88),
            ExecutedTick: ReadU64(payload, 96),
            ObserveUntilTick: ReadU64(payload, 104),
            LatestSamples: ReadU64(payload, 112),
            Before: DecodeLanJoinSample(payload.Slice(120, LanJoinSampleSize)),
            AfterCall: DecodeLanJoinSample(payload.Slice(216, LanJoinSampleSize)),
            Latest: DecodeLanJoinSample(payload.Slice(312, LanJoinSampleSize)));
    }

    private static CoopLanJoinSampleRecord DecodeLanJoinSample(ReadOnlySpan<byte> s) => new(
        Tick: ReadU64(s, 0),
        ReadError: ReadU32(s, 8),
        ProviderKind: ReadU32(s, 12),
        LobbyPointer: ReadU64(s, 16),
        LobbyGuid: new Guid(s.Slice(24, 16)),
        Generation: ReadU32(s, 40),
        PlayerCount: ReadU32(s, 44),
        Connected: s[48] != 0,
        Lan: s[49] != 0,
        SessionReady: s[50] != 0,
        DedicatedGate: s[51] != 0);

    // ------------------------------------------------------------------
    // op 39 Action 37: CoopSessionDocumentBoundary
    // ------------------------------------------------------------------

    public static byte[] EncodeAction37(uint flags, ulong afterSequence = 0)
    {
        if (flags > SessionDocumentBoundaryObserveFlag)
            throw new ArgumentOutOfRangeException(nameof(flags), flags, "Action 37 flags must be 0..2.");
        if (flags != SessionDocumentBoundaryObserveFlag && afterSequence != 0)
            throw new ArgumentException("Action 37 install/uninstall requires afterSequence == 0.");
        var bytes = new byte[SessionDocumentBoundaryCommandSize];
        WriteU32(bytes, 0, SessionDocumentBoundaryCommandSize);
        WriteU32(bytes, 4, SessionDocumentBoundaryVersion);
        WriteU32(bytes, 8, SessionDocumentBoundaryAction);
        WriteU32(bytes, 12, flags);
        WriteU64(bytes, 16, afterSequence);
        return bytes;
    }

    public static CoopSessionDocumentBoundaryReply DecodeAction37Observation(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, SessionDocumentBoundaryObservationSize, SessionDocumentBoundaryVersion, "op39#37");
        return new CoopSessionDocumentBoundaryReply(
            Error: ReadU32(payload, 8),
            ServiceThread: ReadU32(payload, 12),
            Pending: ReadU32(payload, 16),
            InstalledMask: ReadU32(payload, 20),
            RouteInitializingGate: ReadU32(payload, 24),
            EventCount: ReadU32(payload, 28),
            Sequence: ReadU64(payload, 32),
            LocalJoinCompleted: ReadU64(payload, 40),
            LocalLeaveCompleted: ReadU64(payload, 48),
            LocalCorrelationCompleted: ReadU64(payload, 56),
            DedicatedJoinEnter: ReadU64(payload, 104),
            CoreEndpointEnter: ReadU64(payload, 112),
            EndpointResult: ReadU64(payload, 120),
            UdpJoinStarted: ReadU64(payload, 128),
            LastEndpointSessionByte: ReadU32(payload, 136),
            LastEndpointResultAl: ReadU32(payload, 140));
    }

    // ------------------------------------------------------------------
    // op 49: TmsClientBridge (local-only co-op slots 5..9)
    // ------------------------------------------------------------------

    public static byte[] EncodeTmsConfigureBridge(
        TmsClientMode mode,
        ulong expectedXuid,
        string localRoot,
        bool triggerRecheck = false,
        bool clearDirtyFlags = false)
    {
        if (localRoot is null) throw new ArgumentNullException(nameof(localRoot));
        if (localRoot.Length >= 260 || localRoot.Contains('\0'))
            throw new ArgumentException("TMS localRoot must fit within wchar_t[260].", nameof(localRoot));

        var bytes = new byte[TmsConfigureCommandSize];
        WriteTmsHeader(bytes, TmsActionConfigureBridge, flags: 0, waitTimeoutMs: 0);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), (ushort)mode);
        ushort cfgFlags = 0;
        if (triggerRecheck) cfgFlags |= 1;
        if (clearDirtyFlags) cfgFlags |= 2;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), cfgFlags);
        WriteU64(bytes, 24, expectedXuid);
        if (localRoot.Length > 0)
        {
            Encoding.Unicode.GetBytes(localRoot, bytes.AsSpan(32, 520));
        }
        return bytes;
    }

    public static byte[] EncodeTmsForceRecheck(bool remountLobbyIfOnTheater = false) =>
        EncodeTmsCommand(
            TmsActionForceRecheck,
            flags: remountLobbyIfOnTheater ? TmsForceRecheckFlagRemountIfOnTheater : 0u,
            waitTimeoutMs: 0);

    public static byte[] EncodeTmsObserveEvents() =>
        EncodeTmsCommand(TmsActionObserveEvents, flags: 0, waitTimeoutMs: 0);

    public static byte[] EncodeTmsAcknowledgeEvents(uint slotMask, uint throughSaveCalls) =>
        EncodeTmsCommand(TmsActionObserveEvents, flags: 2u | (slotMask << 8), waitTimeoutMs: throughSaveCalls);

    public static TmsBridgeEventFact DecodeTmsEventReply(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != TmsEventReplySize ||
            ReadU32(payload, 0) != TmsClientMagic ||
            BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2)) != TmsClientVersion)
            throw AbiFault("Invalid op49 TmsClientEventReply.");

        return new TmsBridgeEventFact(
            Mode: (TmsClientMode)BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6, 2)),
            ErrorCode: ReadU32(payload, 8),
            IatInstalledMask: ReadU32(payload, 12),
            ConfiguredXuid: ReadU64(payload, 16),
            DirtySlotMask: ReadU32(payload, 24),
            MetadataCalls: ReadU32(payload, 28),
            LoadCalls: ReadU32(payload, 32),
            SaveCalls: ReadU32(payload, 36),
            DeleteCalls: ReadU32(payload, 40),
            PassthroughCalls: ReadU32(payload, 44),
            RecheckCalls: ReadU32(payload, 48),
            RemountCalls: ReadU32(payload, 52),
            LastSaveEpochMs: ReadU64(payload, 56));
    }
}
