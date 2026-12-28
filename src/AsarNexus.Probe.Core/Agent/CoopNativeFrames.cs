using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

// Single source of truth for all Forge probe op 39 (co-op) and op 49 (TMS client) binary frames.
// Byte layouts and versions match v2/native/include/AbiContracts.h identically.
public static partial class CoopNativeFrames
{
    public const uint CoopOpcode = 39;
    public const uint TmsClientOpcode = 49;

    // CoopBridge (Actions 1..4)
    public const uint CoopBridgeVersion = 2;
    public const int CoopBridgeCommandSize = 72;
    public const int CoopBridgeEventSize = 304;
    public const int CoopBridgeObservationSize = 4944;
    public const uint CoopBridgeActionObserve = 1;
    public const uint CoopBridgeActionEnable = 2;
    public const uint CoopBridgeActionDisable = 3;
    public const uint CoopBridgeActionCancelQueued = 4;

    // LobbyEndpoint (Action 26)
    public const uint LobbyEndpointAction = 26;
    public const uint LobbyEndpointVersion = 1;
    public const int LobbyEndpointCommandSize = 24;
    public const int LobbyCoreSampleSize = 96;
    public const int LobbyEndpointObservationSize = 1800;
    private const int LobbyEndpointEventOffset = 136;
    private const int LobbyEndpointEventSize = sizeof(ulong) + LobbyCoreSampleSize;
    public const uint LobbyProviderNone = 0;
    public const uint LobbyProviderCore = 1;
    public const uint LobbyProviderOffline = 2;
    public const uint LobbyProviderUnknown = 3;

    // LobbyGrant (Action 27)
    public const uint LobbyGrantAction = 27;
    public const uint LobbyGrantVersion = 2;
    public const int LobbyGrantHeaderSize = 72;
    public const int LobbyGrantCommandSize = 96;
    public const int LobbyGrantMaxSnapshotBytes = 48 * 1024;
    public const int LobbyGrantUploadReplySize = 48;
    public const int LobbyGrantRevokeReplySize = 56;
    public const int LobbyGrantQueryReplySize = 72;
    public const uint LobbyGrantUploadFlag = 0;
    public const uint LobbyGrantRevokeFlag = 1;
    public const uint LobbyGrantQueryFlag = 2;
    public const uint LobbyGrantLocalStandbyFlag = 0x100u;

    public enum CoopLobbyGrantScope : uint
    {
        RoomBound = LobbyGrantUploadFlag,
        LocalStandby = LobbyGrantLocalStandbyFlag,
    }

    // LobbyRequestMailbox (Action 28)
    public const uint LobbyMailboxAction = 28;
    public const uint LobbyMailboxVersion = 1;
    public const int LobbyMailboxCommandSize = 24;
    public const int LobbyMailboxHeaderSize = 32;
    public const int LobbyMailboxWireEntrySize = 48;

    // LobbyHooks (Actions 29, 30)
    public const uint LobbyHookControlAction = 29;
    public const uint LobbyHookMailboxAction = 30;
    public const uint LobbyHookVersion = 3;
    public const int LobbyHookCommandSize = 24;
    public const int LobbyHookObservationSize = 4576;
    public const ulong LobbyHookOpInstall = 1;
    public const ulong LobbyHookOpUninstall = 2;

    // UpdateLease (Action 31)
    public const uint UpdateLeaseAction = 31;
    public const uint UpdateLeaseVersion = 1;
    public const int UpdateLeaseCommandSize = 24;
    public const int UpdateLeaseObservationSize = 40;
    public const ulong UpdateLeaseControlObserve = 0;
    public const ulong UpdateLeaseControlInstall = 1;
    public const ulong UpdateLeaseControlRelease = 2;

    // GameSessionGrant (Action 34)
    public const uint GameSessionGrantAction = 34;
    public const uint GameSessionGrantVersion = 1;
    public const int GameSessionGrantCommandSize = 488;
    public const int GameSessionGrantMaxSnapshotBytes = 16 * 1024;
    public const int GameSessionGrantReplySize = 56;
    public const int GameSessionGrantQueryReplySize = 64;
    public const uint GameSessionGrantUploadFlag = 0;
    public const uint GameSessionGrantRevokeFlag = 1;
    public const uint GameSessionGrantQueryFlag = 3;

    // JoinHandleGrant (Action 35 v2)
    public const uint JoinHandleGrantAction = 35;
    public const uint JoinHandleGrantVersion = 2;
    public const int JoinHandleGrantCommandSize = 104;
    public const int JoinHandleGrantReplySize = 128;
    public const uint JoinHandleGrantIssueFlag = 0;
    public const uint JoinHandleGrantRevokeFlag = 1;
    public const uint JoinHandleGrantReadFlag = 2;
    public const uint JoinHandleStateNone = 0;
    public const uint JoinHandleStateIssued = 1;
    public const uint JoinHandleStateAnswered = 2;
    public const uint JoinHandleStateRevoked = 3;

    // LanJoin (Action 36)
    public const uint LanJoinAction = 36;
    public const uint LanJoinVersion = 1;
    public const int LanJoinCommandSize = 88;
    public const int LanJoinSampleSize = 96;
    public const int LanJoinObservationSize = 408;
    public const uint LanJoinFlagJoin = 0;
    public const uint LanJoinFlagObserve = 1;
    public const uint LanJoinStateIdle = 0;
    public const uint LanJoinStateRejected = 1;
    public const uint LanJoinStateExecuted = 2;
    public const uint LanJoinStateFaulted = 3;

    // SessionDocumentBoundary (Action 37)
    public const uint SessionDocumentBoundaryAction = 37;
    public const uint SessionDocumentBoundaryVersion = 1;
    public const int SessionDocumentBoundaryCommandSize = 24;
    public const int SessionDocumentBoundaryObservationSize = 3600;
    public const uint SessionDocumentBoundaryUninstallFlag = 0;
    public const uint SessionDocumentBoundaryInstallFlag = 1;
    public const uint SessionDocumentBoundaryObserveFlag = 2;

    // TmsClientBridge (op 49)
    public const uint TmsClientMagic = 0x544D5331u;
    public const ushort TmsClientVersion = 1;
    public const ushort TmsActionConfigureBridge = 3;
    public const ushort TmsActionForceRecheck = 4;
    public const ushort TmsActionObserveEvents = 6;
    public const int TmsCommandSize = 16;
    public const int TmsConfigureCommandSize = 552;
    public const int TmsEventReplySize = 64;
    public const uint TmsForceRecheckFlagRemountIfOnTheater = 1;

    // Common Win32 error codes observed on probe frames
    public const uint ErrorSuccess = 0;
    public const uint ErrorMoreData = 234;
    public const uint ErrorIoPending = 997;
    public const uint ErrorNotFound = 1168;
    public const uint ErrorRevisionMismatch = 1306;
    public const uint ErrorBusy = 170;
    public const uint ErrorNotReady = 21;

    public static readonly uint TheaterLobbyNodeHash = MenuNodeHash("theater_lobby"u8);
    public static readonly uint MainMenuNodeHash = MenuNodeHash("main_menu"u8);

    public static uint MenuNodeHash(ReadOnlySpan<byte> ascii)
    {
        uint h = 0;
        var at = 0;
        for (; at + 4 <= ascii.Length; at += 4)
        {
            var k = BinaryPrimitives.ReadUInt32LittleEndian(ascii.Slice(at, 4));
            h = BitOperations.RotateLeft(h ^ Mix(k), 13) * 5u + 0xe6546b64u;
        }

        if (at != ascii.Length)
        {
            uint tail = 0;
            for (var i = 0; i < ascii.Length - at; i++)
            {
                tail |= (uint)ascii[at + i] << (i * 8);
            }

            h ^= Mix(tail);
        }

        h ^= (uint)ascii.Length;
        h ^= h >> 16;
        h *= 0x85ebca6bu;
        h ^= h >> 13;
        h *= 0xc2b2ae35u;
        return h ^ (h >> 16);

        static uint Mix(uint k) => BitOperations.RotateLeft(k * 0xcc9e2d51u, 15) * 0x1b873593u;
    }

    // ------------------------------------------------------------------
    // ProbeFrame transport helpers
    // ------------------------------------------------------------------

    internal static ProbeFrame ToOp39Frame(ReadOnlySpan<byte> payload, ulong offset = 0)
    {
        var frame = new ProbeFrame(CoopOpcode) { Offset = offset };
        frame.SetPayload(payload);
        return frame;
    }

    internal static ProbeFrame ToOp49Frame(ReadOnlySpan<byte> payload)
    {
        var frame = new ProbeFrame(TmsClientOpcode);
        frame.SetPayload(payload);
        return frame;
    }

    // ------------------------------------------------------------------
    // op 39 Actions 1..4: CoopBridge
    // ------------------------------------------------------------------

    public static byte[] EncodeAction1Observe()
    {
        var bytes = new byte[CoopBridgeCommandSize];
        WriteU32(bytes, 0, CoopBridgeCommandSize);
        WriteU32(bytes, 4, CoopBridgeVersion);
        WriteU32(bytes, 8, CoopBridgeActionObserve);
        return bytes;
    }

    public static byte[] EncodeAction2Enable(
        string ipv4Address,
        uint port,
        ulong instanceGeneration,
        ulong generation,
        int activationNonce,
        ulong expectedXuid,
        ulong identityRevision)
    {
        if (port != 1343)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Action 2 requires port 1343.");
        if (instanceGeneration == 0 || generation == 0 || activationNonce == 0 || expectedXuid == 0 || identityRevision == 0)
            throw new ArgumentException("Action 2 requires non-zero generation, nonce, XUID, and identity revision.");
        var bytes = new byte[CoopBridgeCommandSize];
        WriteU32(bytes, 0, CoopBridgeCommandSize);
        WriteU32(bytes, 4, CoopBridgeVersion);
        WriteU32(bytes, 8, CoopBridgeActionEnable);
        WriteU32(bytes, 12, port);
        WriteU64(bytes, 16, instanceGeneration);
        WriteU64(bytes, 24, generation);
        WriteI32(bytes, 32, activationNonce);
        WriteBoundedAscii(bytes.AsSpan(36, 16), ipv4Address, nameof(ipv4Address));
        WriteU64(bytes, 56, expectedXuid);
        WriteU64(bytes, 64, identityRevision);
        return bytes;
    }

    public static byte[] EncodeAction3Disable(ulong instanceGeneration, ulong generation, int activationNonce) =>
        EncodeAction3Or4(CoopBridgeActionDisable, instanceGeneration, generation, activationNonce);

    public static byte[] EncodeAction4CancelQueued(ulong instanceGeneration, ulong generation, int activationNonce) =>
        EncodeAction3Or4(CoopBridgeActionCancelQueued, instanceGeneration, generation, activationNonce);

    private static byte[] EncodeAction3Or4(uint action, ulong instanceGeneration, ulong generation, int activationNonce)
    {
        if (instanceGeneration == 0 || generation == 0 || activationNonce == 0)
            throw new ArgumentException($"Action {action} requires non-zero instanceGeneration, generation, and activationNonce.");
        var bytes = new byte[CoopBridgeCommandSize];
        WriteU32(bytes, 0, CoopBridgeCommandSize);
        WriteU32(bytes, 4, CoopBridgeVersion);
        WriteU32(bytes, 8, action);
        WriteU64(bytes, 16, instanceGeneration);
        WriteU64(bytes, 24, generation);
        WriteI32(bytes, 32, activationNonce);
        return bytes;
    }

    public static CoopBridgeObservationReply DecodeAction1Observation(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, CoopBridgeObservationSize, CoopBridgeVersion, "op39#1");
        var eventCount = ReadU32(payload, 60);
        if (eventCount > 16)
            throw AbiFault($"op39#1 eventCount={eventCount} exceeds 16.");

        var events = eventCount == 0 ? [] : new CoopBridgeEventRecord[eventCount];
        for (var i = 0; i < events.Length; i++)
        {
            var e = payload.Slice(80 + i * CoopBridgeEventSize, CoopBridgeEventSize);
            events[i] = new CoopBridgeEventRecord(
                Sequence: ReadU64(e, 0),
                InstanceGeneration: ReadU64(e, 8),
                Generation: ReadU64(e, 16),
                ActivationNonce: ReadI32(e, 24),
                Action: ReadU32(e, 28),
                Error: ReadU32(e, 32),
                ThreadId: ReadU32(e, 36),
                Enabled: ReadU32(e, 40) != 0,
                Address: ReadAsciiZ(e.Slice(44, 256)));
        }

        return new CoopBridgeObservationReply(
            Pid: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            CreationFileTime: ReadU64(payload, 16),
            Sequence: ReadU64(payload, 24),
            Tick: ReadU64(payload, 32),
            Xuid: ReadU64(payload, 40),
            SignedIn: ReadU32(payload, 48) != 0,
            StorageReady: ReadU32(payload, 52) != 0,
            IdentityError: ReadU32(payload, 56),
            CommandGeneration: ReadU64(payload, 64),
            IdentityRevision: ReadU64(payload, 72),
            Events: events);
    }

    // ------------------------------------------------------------------
    // op 39 Action 26: CoopLobbyEndpoint
    // ------------------------------------------------------------------

    public static byte[] EncodeAction26Observe(ulong afterSequence = 0)
    {
        var bytes = new byte[LobbyEndpointCommandSize];
        WriteU32(bytes, 0, LobbyEndpointCommandSize);
        WriteU32(bytes, 4, LobbyEndpointVersion);
        WriteU32(bytes, 8, LobbyEndpointAction);
        WriteU64(bytes, 16, afterSequence);
        return bytes;
    }

    public static CoopLobbyEndpointReply DecodeAction26Observation(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, LobbyEndpointObservationSize, LobbyEndpointVersion, "op39#26");
        return new CoopLobbyEndpointReply(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            Sequence: ReadU64(payload, 16),
            Samples: ReadU64(payload, 24),
            Current: DecodeLobbyCoreSample(payload.Slice(32, LobbyCoreSampleSize)),
            EventCount: ReadU32(payload, 128),
            Truncated: ReadU32(payload, 132) != 0);
    }

    internal static (ulong Sequence, CoopLobbyCoreSampleRecord Sample) ReadAction26Event(ReadOnlySpan<byte> payload, int index)
    {
        var entry = payload.Slice(LobbyEndpointEventOffset + index * LobbyEndpointEventSize, LobbyEndpointEventSize);
        return (ReadU64(entry, 0), DecodeLobbyCoreSample(entry[sizeof(ulong)..]));
    }

    internal const int LobbyEndpointEventCapacity = (LobbyEndpointObservationSize - LobbyEndpointEventOffset) / LobbyEndpointEventSize;

    private static CoopLobbyCoreSampleRecord DecodeLobbyCoreSample(ReadOnlySpan<byte> s) => new(
        Tick: ReadU64(s, 0),
        Xuid: ReadU64(s, 8),
        IdentityRevision: ReadU64(s, 16),
        LobbyPointer: ReadU64(s, 24),
        ManagerLifecycle: ReadI32(s, 32),
        ProviderKind: ReadU32(s, 36),
        Connecting: s[40] != 0,
        ConnectedMirror: s[41] != 0,
        Requested: s[42] != 0,
        Connected: s[43] != 0,
        Mode: s[44],
        JoinPending: s[45] != 0,
        Recovery: s[46] != 0,
        PartyCreationGate: s[47] != 0,
        Manager336: s[48],
        Generation: ReadU32(s, 52),
        Nonce: ReadU32(s, 56),
        Attempts: ReadU32(s, 60),
        ReadError: ReadU32(s, 64),
        LobbyGuid: new Guid(s.Slice(68, 16)),
        Gate1208: ReadU64(s, 88));

    // ------------------------------------------------------------------
    // op 39 Action 27: CoopLobbyGrant
    // ------------------------------------------------------------------

    public static uint RequireValidAction27Revision(long revision)
    {
        if (revision < 0 || revision > uint.MaxValue)
            throw new ForgeOperationException("COOP_REVISION_OVERFLOW",
                $"Action 27 revision {revision} exceeds the 32-bit unsigned protocol boundary.");
        return (uint)revision;
    }

    public static byte[] EncodeAction27Upload(
        ulong xuid,
        ulong identityRevision,
        ulong leaseId,
        int nonce,
        uint revision,
        Guid lobbyGuid,
        long expiresUnixMs,
        ReadOnlySpan<byte> snapshotBytes,
        CoopLobbyGrantScope scope = CoopLobbyGrantScope.RoomBound)
    {
        if (xuid == 0 || identityRevision == 0 || leaseId == 0 || lobbyGuid == Guid.Empty)
            throw new ArgumentException("Action 27 upload requires non-zero identity, lease, and lobbyGuid.");
        if (scope is not (CoopLobbyGrantScope.RoomBound or CoopLobbyGrantScope.LocalStandby))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown Action 27 grant scope flag.");
        if (snapshotBytes.Length is < 1 or > LobbyGrantMaxSnapshotBytes)
            throw new ArgumentOutOfRangeException(nameof(snapshotBytes), snapshotBytes.Length, "Invalid lobby snapshot size.");

        var totalSize = LobbyGrantCommandSize + snapshotBytes.Length;
        var bytes = new byte[totalSize];
        WriteU32(bytes, 0, (uint)totalSize);
        WriteU32(bytes, 4, LobbyGrantVersion);
        WriteU32(bytes, 8, LobbyGrantAction);
        WriteU32(bytes, 24, (uint)(LobbyGrantHeaderSize + snapshotBytes.Length));
        WriteU32(bytes, 28, (uint)scope);
        WriteU64(bytes, 32, xuid);
        WriteU64(bytes, 40, identityRevision);
        WriteU64(bytes, 48, leaseId);
        WriteI32(bytes, 56, nonce);
        WriteU32(bytes, 60, revision);
        lobbyGuid.TryWriteBytes(bytes.AsSpan(64, 16));
        WriteU32(bytes, 80, (uint)snapshotBytes.Length);
        WriteI64(bytes, 88, expiresUnixMs);
        snapshotBytes.CopyTo(bytes.AsSpan(LobbyGrantCommandSize));
        return bytes;
    }

    public static byte[] EncodeAction27Revoke(ulong xuid, ulong identityRevision, ulong leaseId)
    {
        if (xuid == 0 || identityRevision == 0 || leaseId == 0)
            throw new ArgumentException("Action 27 revoke requires non-zero identity and leaseId.");
        var bytes = new byte[LobbyGrantCommandSize];
        WriteU32(bytes, 0, LobbyGrantCommandSize);
        WriteU32(bytes, 4, LobbyGrantVersion);
        WriteU32(bytes, 8, LobbyGrantAction);
        WriteU32(bytes, 24, LobbyGrantHeaderSize);
        WriteU32(bytes, 28, LobbyGrantRevokeFlag);
        WriteU64(bytes, 32, xuid);
        WriteU64(bytes, 40, identityRevision);
        WriteU64(bytes, 48, leaseId);
        return bytes;
    }

    public static byte[] EncodeAction27Query()
    {
        var bytes = new byte[LobbyGrantCommandSize];
        WriteU32(bytes, 0, LobbyGrantCommandSize);
        WriteU32(bytes, 4, LobbyGrantVersion);
        WriteU32(bytes, 8, LobbyGrantAction);
        WriteU32(bytes, 24, LobbyGrantHeaderSize);
        WriteU32(bytes, 28, LobbyGrantQueryFlag);
        return bytes;
    }

    public static CoopLobbyGrantUploadResult DecodeAction27UploadReply(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, LobbyGrantUploadReplySize, LobbyGrantVersion, "op39#27-upload");
        return new CoopLobbyGrantUploadResult(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            Xuid: ReadU64(payload, 16),
            IdentityRevision: ReadU64(payload, 24),
            LeaseId: ReadU64(payload, 32),
            Nonce: ReadI32(payload, 40),
            Revision: ReadU32(payload, 44));
    }

    public static CoopLobbyGrantQueryResult DecodeAction27QueryReply(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, LobbyGrantQueryReplySize, LobbyGrantVersion, "op39#27-query");
        return new CoopLobbyGrantQueryResult(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            HighestLeaseId: ReadU64(payload, 16),
            ActiveLeaseId: ReadU64(payload, 24),
            ActiveXuid: ReadU64(payload, 32),
            ActiveIdentityRevision: ReadU64(payload, 40),
            ActiveNonce: ReadI32(payload, 48),
            ActiveRevision: ReadU32(payload, 52),
            ActiveLobbyGuid: new Guid(payload.Slice(56, 16)));
    }

    // ------------------------------------------------------------------
    // op 39 Action 28: CoopLobbyRequestMailbox
    // ------------------------------------------------------------------

    public static byte[] EncodeAction28ReadMailbox(ulong afterSequence)
    {
        var bytes = new byte[LobbyMailboxCommandSize];
        WriteU32(bytes, 0, LobbyMailboxCommandSize);
        WriteU32(bytes, 4, LobbyMailboxVersion);
        WriteU32(bytes, 8, LobbyMailboxAction);
        WriteU64(bytes, 16, afterSequence);
        return bytes;
    }

    public static CoopLobbyMailboxBatch DecodeAction28Mailbox(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < LobbyMailboxHeaderSize ||
            ReadU32(payload, 0) != (uint)payload.Length ||
            ReadU32(payload, 4) != LobbyMailboxVersion)
            throw AbiFault("Native request mailbox header is invalid.");

        var error = ReadU32(payload, 8);
        var threadId = ReadU32(payload, 12);
        var next = ReadU64(payload, 16);
        var count = ReadU32(payload, 24);
        var truncated = ReadU32(payload, 28) != 0;

        var poolOffset = (ulong)LobbyMailboxHeaderSize + (ulong)count * LobbyMailboxWireEntrySize;
        if (poolOffset > (ulong)payload.Length)
            throw AbiFault("Native request mailbox entry table exceeds payload.");

        var entries = count == 0 ? [] : new SubmittedMailboxEntry[count];
        var poolBase = (int)poolOffset;
        for (var i = 0; i < entries.Length; i++)
        {
            var w = payload.Slice(LobbyMailboxHeaderSize + i * LobbyMailboxWireEntrySize, LobbyMailboxWireEntrySize);
            var seq = ReadU64(w, 0);
            var kind = ReadU32(w, 8);
            var entryTid = ReadU32(w, 12);
            var method = ReadU32(w, 16);
            var pathBytes = ReadU32(w, 20);
            var typeBytes = ReadU32(w, 24);
            var bodyBytes = ReadU32(w, 28);
            var offset = ReadU32(w, 32);

            var start = (ulong)poolBase + offset;
            var total = (ulong)pathBytes + typeBytes + bodyBytes;
            if (start + total > (ulong)payload.Length)
                throw AbiFault($"Native request mailbox entry {i} exceeds payload bounds.");

            var cursor = (int)start;
            var path = Encoding.UTF8.GetString(payload.Slice(cursor, (int)pathBytes));
            cursor += (int)pathBytes;
            var typeName = Encoding.UTF8.GetString(payload.Slice(cursor, (int)typeBytes));
            cursor += (int)typeBytes;
            var body = bodyBytes == 0 ? [] : payload.Slice(cursor, (int)bodyBytes).ToArray();
            entries[i] = new SubmittedMailboxEntry(seq, kind, entryTid, method, path, typeName, body);
        }

        return new CoopLobbyMailboxBatch(error, threadId, next, truncated, entries);
    }

    // ------------------------------------------------------------------
    // op 39 Actions 29/30 (LobbyHooks), 31 (UpdateLease)
    // ------------------------------------------------------------------

    public static byte[] EncodeAction29Control(bool install)
    {
        var bytes = new byte[LobbyHookCommandSize];
        WriteU32(bytes, 0, LobbyHookCommandSize);
        WriteU32(bytes, 4, LobbyHookVersion);
        WriteU32(bytes, 8, LobbyHookControlAction);
        WriteU64(bytes, 16, install ? LobbyHookOpInstall : LobbyHookOpUninstall);
        return bytes;
    }

    public static byte[] EncodeAction30Observe(ulong afterSequence = 0)
    {
        var bytes = new byte[LobbyHookCommandSize];
        WriteU32(bytes, 0, LobbyHookCommandSize);
        WriteU32(bytes, 4, LobbyHookVersion);
        WriteU32(bytes, 8, LobbyHookMailboxAction);
        WriteU64(bytes, 16, afterSequence);
        return bytes;
    }

    public static CoopLobbyHookStatus DecodeAction29Or30Observation(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, LobbyHookObservationSize, LobbyHookVersion, "op39#29/30");
        return new CoopLobbyHookStatus(
            Error: ReadU32(payload, 8),
            ThreadId: ReadU32(payload, 12),
            Sequence: ReadU64(payload, 16),
            InstalledMask: ReadU32(payload, 24),
            Pending: ReadU32(payload, 28),
            EventCount: ReadU32(payload, 32),
            Truncated: ReadU32(payload, 36) != 0,
            SendHits: ReadU64(payload, 48),
            ListenHits: ReadU64(payload, 56),
            StopHits: ReadU64(payload, 64));
    }

    public static byte[] EncodeAction31UpdateLease(ulong control)
    {
        if (control > UpdateLeaseControlRelease)
            throw new ArgumentOutOfRangeException(nameof(control), control, "UpdateLease control must be 0..2.");
        var bytes = new byte[UpdateLeaseCommandSize];
        WriteU32(bytes, 0, UpdateLeaseCommandSize);
        WriteU32(bytes, 4, UpdateLeaseVersion);
        WriteU32(bytes, 8, UpdateLeaseAction);
        WriteU64(bytes, 16, control);
        return bytes;
    }

    public static CoopUpdateLeaseReply DecodeAction31Observation(ReadOnlySpan<byte> payload)
    {
        RequireSizeAndVersion(payload, UpdateLeaseObservationSize, UpdateLeaseVersion, "op39#31");
        return new CoopUpdateLeaseReply(
            Error: ReadU32(payload, 8),
            UpdateThread: ReadU32(payload, 12),
            Mode: ReadU32(payload, 16),
            Updates: ReadU64(payload, 24),
            Tick: ReadU64(payload, 32));
    }

    private static byte[] EncodeTmsCommand(ushort action, uint flags, uint waitTimeoutMs)
    {
        var bytes = new byte[TmsCommandSize];
        WriteTmsHeader(bytes, action, flags, waitTimeoutMs);
        return bytes;
    }

    private static void WriteTmsHeader(Span<byte> dst, ushort action, uint flags, uint waitTimeoutMs)
    {
        WriteU32(dst, 0, TmsClientMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4, 2), TmsClientVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), action);
        WriteU32(dst, 8, flags);
        WriteU32(dst, 12, waitTimeoutMs);
    }

    private static void RequireNonZeroHandle16(ReadOnlySpan<byte> handle16)
    {
        if (handle16.Length != 16)
            throw new ArgumentException("Join handle must be exactly 16 bytes.", nameof(handle16));
        byte mask = 0;
        for (var i = 0; i < 16; i++) mask |= handle16[i];
        if (mask == 0)
            throw new ArgumentException("Join handle must be non-zero.", nameof(handle16));
    }

    private static void WriteBoundedAscii(Span<byte> dest, string value, string paramName)
    {
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException("Non-empty ASCII string is required.", paramName);
        if (value.Length >= dest.Length)
            throw new ArgumentException($"ASCII value exceeds {dest.Length - 1} bytes.", paramName);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch < 0x20 || ch >= 0x7F)
                throw new ArgumentException("Value must contain printable ASCII only.", paramName);
            dest[i] = (byte)ch;
        }
    }

    private static string ReadAsciiZ(ReadOnlySpan<byte> field)
    {
        var nul = field.IndexOf((byte)0);
        return Encoding.ASCII.GetString(nul >= 0 ? field[..nul] : field);
    }

    private static void RequireSizeAndVersion(ReadOnlySpan<byte> payload, int expectedSize, uint expectedVersion, string label)
    {
        if (payload.Length != expectedSize || ReadU32(payload, 0) != (uint)expectedSize || ReadU32(payload, 4) != expectedVersion)
            throw AbiFault($"Unexpected {label} receipt (bytes={payload.Length}).");
    }

    private static ForgeOperationException AbiFault(string message) => new("CAMPAIGN_PROBE_ABI", message);
    private static uint ReadU32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32LittleEndian(s[at..]);
    private static int ReadI32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt32LittleEndian(s[at..]);
    private static ulong ReadU64(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt64LittleEndian(s[at..]);
    private static void WriteU32(Span<byte> s, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(s[at..], v);
    private static void WriteI32(Span<byte> s, int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(s[at..], v);
    private static void WriteU64(Span<byte> s, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(s[at..], v);
    private static void WriteI64(Span<byte> s, int at, long v) => BinaryPrimitives.WriteInt64LittleEndian(s[at..], v);
}
