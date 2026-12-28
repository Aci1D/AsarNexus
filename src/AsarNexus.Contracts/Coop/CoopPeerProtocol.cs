using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AsarNexus.Contracts.Control;

namespace AsarNexus.Contracts.Coop;

public enum RoomTopologyMode
{
    LocalLeaderHosted = 0,
    DedicatedUnattended = 1,
}

public static class CoopPeerMessageTypes
{
    public const string PeerPing = "peer_ping";
    public const string PeerPong = "peer_pong";
    public const string Ack = "ack";
    public const string Error = "error";
    public const string Kicked = "kicked";

    public const string RedeemInvite = "redeem_invite";
    public const string RedeemLocalBootstrap = "redeem_local_bootstrap";
    public const string StageSeatResult = "stage_seat_result";
    public const string RebindSeat = "rebind_seat";

    public const string ReportClientStage = "report_client_stage";
    public const string ReportNativeLobbyState = "report_native_lobby_state";
    public const string DetachForgeProcess = "detach_forge_process";

    public const string BindForgeIdentity = "bind_forge_identity";
    public const string BindForgeIdentityResult = "bind_forge_identity_result";

    public const string SubmitMailbox = "submit_mailbox";
    public const string SubmitMailboxResult = "submit_mailbox_result";
    public const string RequestRoomState = "request_room_state";
    public const string LeaveSession = "leave_session";

    public const string RoomStatePush = "room_state_push";
    public const string PrepareHandoff = "prepare_handoff";
    public const string AdvanceMission = "advance_mission";
    public const string HandoffAck = "handoff_ack";

    public const string TmsManifestSync = "tms_manifest_sync";
    public const string TmsPullSlot = "tms_pull_slot";
    public const string TmsPullSlotReply = "tms_pull_slot_reply";
    public const string TmsChunkFrame = "tms_chunk_frame";
    public const string TmsPushChunk = "tms_push_chunk";
    public const string TmsPushChunkAck = "tms_push_chunk_ack";
}

public sealed record CoopPeerFrame(
    int ProtocolVersion,
    string RequestId,
    string Type,
    ulong RoomGeneration,
    JsonElement Payload,
    long? Revision = null);

public sealed record PeerPingPayload(long ClientSendTicks);
public sealed record PeerPongPayload(long ClientSendTicks);
public sealed record PeerAckPayload(bool Ok, string? ErrorCode = null);
public sealed record PeerErrorPayload(string Code, string Message);
public sealed record PeerKickedPayload(string Reason);

public sealed record UdpProbeTicket(
    string TargetEndpoint,
    Guid ProbeSessionId,
    byte[] ProbeSecret);

/// <summary>Remote peer invitation redemption (permanently locks seat to AuthenticatedRemotePeer).</summary>
public sealed record RedeemInviteRequest(
    string RoomId,
    ulong RoomGeneration,
    string InviteToken,
    string DisplayName,
    bool LocalBundleReady);

/// <summary>
/// Privileged local control bootstrap redemption (physically separated from remote invites;
/// anchors the connection to LocalControlStaged prior to verified live Forge identity binding).
/// </summary>
public sealed record RedeemLocalBootstrapRequest(
    string RoomId,
    ulong RoomGeneration,
    string LocalBootstrapSecret,
    string DisplayName,
    bool LocalBundleReady);

public sealed record StageSeatResult(
    int Slot,
    bool IsLeader,
    string RebindSecret,
    UdpProbeTicket UdpTicket,
    string ConnectionInstanceId = "");

public sealed record RebindSeatRequest(
    string RoomId,
    ulong RoomGeneration,
    int Slot,
    string RebindSecret,
    string? KnownXuid = null);

public sealed record ReportClientStageRequest(
    bool UdpEchoObserved,
    int? UdpRttMs,
    bool LocalBundleReady,
    CoopSeatLifecycle? ForgeStage = null);

public sealed record ReportNativeLobbyStateRequest(
    string ConnectionInstanceId,
    ulong AdmissionGeneration,
    int ForgePid,
    long ForgeCreationFileTime,
    ulong IdentityRevision,
    uint ProviderKind,
    Guid PartyGuid,
    uint CoreLobbyGeneration,
    bool Connected,
    uint ReadError,
    bool Connecting,
    bool Recovery,
    bool FrontendSafe,
    bool InCoreLobbyReady,
    bool ClearPostMatchReturn = false,
    string? Reason = null);

public sealed record DetachForgeProcessRequest(
    string ConnectionInstanceId,
    int ForgePid,
    long ForgeCreationFileTime,
    string Reason);

public sealed record BindForgeIdentityRequest(
    int ForgePid,
    long ForgeCreationFileTime,
    string Xuid,
    ulong IdentityRevision,
    ulong AdmissionGeneration);

public sealed record BindForgeIdentityResult(
    string ConnectionInstanceId,
    int Slot,
    bool IsLeader,
    int ClientActivationNonce,
    long RoomRevision,
    Guid SharedPartyGuid,
    ulong AdmissionGeneration);

public sealed record SubmittedMailboxEntry(
    ulong Sequence,
    uint Kind,
    uint ThreadId,
    uint Method,
    string Path,
    string TypeName,
    byte[] Body);

public sealed record SubmitMailboxRequest(
    string ConnectionInstanceId,
    SubmittedMailboxEntry[] Entries);

public sealed record MailboxRequestReceipt(
    ulong Sequence,
    uint ThreadId,
    uint Method,
    string Path,
    string TypeName,
    byte[] Body,
    string? Subject,
    bool Applied,
    string Code);

public sealed record SubmitMailboxResult(
    MailboxRequestReceipt[] Receipts,
    long RoomRevision,
    byte[]? NativeLobbySnapshotBody = null);

public sealed record RequestRoomStateRequest(string ConnectionInstanceId);
public sealed record LeaveSessionRequest(string ConnectionInstanceId);

/// <summary>
/// Single authoritative realtime room push stream merging staging seat views with optional
/// native Bond lobby snapshots under a single scoped monotonic <see cref="RoomRevision"/>.
/// Strictly omits any dedicated-server handoff descriptor so Action 34/2 arming can never invert.
/// </summary>
public sealed record RoomStatePush(
    string ConnectionInstanceId,
    string RoomId,
    ulong RoomGeneration,
    long RoomRevision,
    CoopRoomPhase RoomPhase,
    bool LeaderLobbyReady,
    string? LeaderLobbyBlockReason,
    Guid SharedPartyGuid,
    IReadOnlyList<CoopSeatView> Seats,
    int? ClientActivationNonce,
    byte[]? NativeLobbySnapshotBody,
    int? FocusActivity,
    bool ClearGame = false,
    ulong AdmissionGeneration = 1,
    ulong MatchGeneration = 0,
    bool ParticipantInCurrentMatch = false,
    ulong MissionGeneration = 0);

public sealed record LocalLobbyCampaignMember(ulong Xuid, uint Slot, bool Leader);

public sealed record LocalLobbyCampaignHandoff(
    string Schema,
    string RoomId,
    ulong RoomGeneration,
    ulong MatchGeneration,
    ulong SelectionRevision,
    string RunId,
    ulong DsCreation,
    string GameId16,
    string Endpoint,
    DateTimeOffset ReadySinceUtc,
    uint MapId,
    uint Mission,
    uint Sublevel,
    uint Difficulty,
    string Scenario,
    IReadOnlyList<LocalLobbyCampaignMember> Members,
    int ActivationNonce = 1,
    byte[]? GameSessionStateBytes = null,
    string? Scid = null,
    string? SessionTemplateName = null,
    string? SessionName = null,
    uint? PreludeMapId = null,
    string? PreludeScenario = null,
    ulong MissionGeneration = 1)
{
    public const string CurrentSchema = "local-lobby-campaign-handoff/2";
}

/// <summary>
/// Dedicated two-phase handoff frame delivering the localized endpoint and Action 34 payload
/// before any <c>GameSessionGrainId</c> is broadcast via <see cref="RoomStatePush"/>.
/// </summary>
public sealed record PrepareHandoffPayload(
    string ConnectionInstanceId,
    ulong RoomGeneration,
    ulong MatchGeneration,
    LocalLobbyCampaignHandoff Handoff);

public sealed record AdvanceMissionPayload(
    ulong RoomGeneration,
    ulong MatchGeneration,
    ulong MissionGeneration,
    Guid MatchId,
    uint MapId,
    uint Mission,
    uint Sublevel,
    string Scenario,
    byte[] GameSessionStateBytes);

public sealed record HandoffAckRequest(
    ulong MatchGeneration,
    bool Ok,
    string? ErrorCode = null,
    string? ConnectionInstanceId = null);

public sealed record TmsPullSlotRequest(
    string Scid,
    string SlotPath,
    long KnownSaveRevision,
    string? KnownSha256Hex,
    string? TransferId = null);

public sealed record TmsPullSlotReply(
    bool Found,
    CoopTmsPeerManifest? Manifest,
    bool UpToDate);

public sealed record TmsPushChunkAck(
    bool Accepted,
    bool Completed,
    long SaveRevision,
    string? Sha256Hex,
    string? ErrorCode = null);

/// <summary>
/// TLS 1.3 peer control framing: 4-byte little-endian length prefix + source-generated UTF-8 JSON.
/// </summary>
public static class CoopPeerFraming
{
    public const int ProtocolVersion = 2;
    public const int LengthPrefixBytes = 4;
    public const int MaxFrameBytes = 65536;

    public static CoopPeerFrame BuildFrame<TPayload>(
        string requestId,
        string type,
        ulong roomGeneration,
        TPayload payload,
        JsonTypeInfo<TPayload> payloadTypeInfo,
        long? revision = null)
    {
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(type))
        {
            throw new InvalidDataException("PEER_FRAME_ENVELOPE_INVALID");
        }

        var element = JsonSerializer.SerializeToElement(payload, payloadTypeInfo);
        return new CoopPeerFrame(ProtocolVersion, requestId, type, roomGeneration, element, revision);
    }

    public static byte[] EncodeFrame(CoopPeerFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.ProtocolVersion != ProtocolVersion)
        {
            throw new InvalidDataException(
                $"PEER_PROTOCOL_VERSION_UNSUPPORTED: expected v{ProtocolVersion}, received v{frame.ProtocolVersion}.");
        }

        if (string.IsNullOrWhiteSpace(frame.RequestId) ||
            string.IsNullOrWhiteSpace(frame.Type))
        {
            throw new InvalidDataException("PEER_FRAME_ENVELOPE_INVALID");
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(frame, CoopPeerJsonContext.Default.CoopPeerFrame);
        if (json.Length is < 1 or > MaxFrameBytes)
        {
            throw new InvalidDataException($"PEER_FRAME_TOO_LARGE: {json.Length}");
        }

        var packet = new byte[LengthPrefixBytes + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, LengthPrefixBytes), json.Length);
        json.CopyTo(packet.AsSpan(LengthPrefixBytes));
        return packet;
    }

    public static bool TryReadFrameLength(ReadOnlySpan<byte> header, out int payloadLength)
    {
        payloadLength = 0;
        if (header.Length < LengthPrefixBytes)
        {
            return false;
        }

        var value = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (value is < 1 or > MaxFrameBytes)
        {
            return false;
        }

        payloadLength = value;
        return true;
    }

    public static CoopPeerFrame DecodeFrame(ReadOnlySpan<byte> packet)
    {
        if (!TryReadFrameLength(packet, out var payloadLength) ||
            packet.Length != LengthPrefixBytes + payloadLength)
        {
            throw new InvalidDataException("PEER_FRAME_LENGTH_INVALID");
        }

        return DecodeFramePayload(packet.Slice(LengthPrefixBytes, payloadLength));
    }

    public static CoopPeerFrame DecodeFramePayload(ReadOnlySpan<byte> jsonBytes)
    {
        if (jsonBytes.Length is < 1 or > MaxFrameBytes)
        {
            throw new InvalidDataException("PEER_FRAME_LENGTH_INVALID");
        }

        CoopPeerFrame? frame;
        try
        {
            frame = JsonSerializer.Deserialize(jsonBytes, CoopPeerJsonContext.Default.CoopPeerFrame);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("PEER_FRAME_JSON_INVALID", ex);
        }

        if (frame is null)
        {
            throw new InvalidDataException("PEER_FRAME_ENVELOPE_INVALID");
        }

        if (frame.ProtocolVersion != ProtocolVersion)
        {
            throw new InvalidDataException(
                $"PEER_PROTOCOL_VERSION_UNSUPPORTED: expected v{ProtocolVersion}, received v{frame.ProtocolVersion}.");
        }

        if (string.IsNullOrWhiteSpace(frame.RequestId) ||
            string.IsNullOrWhiteSpace(frame.Type))
        {
            throw new InvalidDataException("PEER_FRAME_ENVELOPE_INVALID");
        }

        return frame;
    }

    public static TPayload DeserializePayload<TPayload>(JsonElement element, JsonTypeInfo<TPayload> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(element, typeInfo)
                ?? throw new InvalidDataException("PEER_PAYLOAD_NULL");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("PEER_PAYLOAD_JSON_INVALID", ex);
        }
    }
}

public enum UdpProbeKind : byte
{
    Ping = 1,
    Pong = 2,
}

public readonly record struct UdpProbePacket(
    UdpProbeKind Kind,
    byte SeatSlot,
    uint Sequence,
    long ClientSendTicks,
    Guid ProbeSessionId);

/// <summary>
/// Fixed 48-byte little-endian UDP 1343 echo probe (<c>"UPRB"</c>, <c>0x42525055</c>) authenticated with
/// 96-bit truncated HMAC-SHA256 over bytes 0..36 and verified in constant time. Equal request/reply length
/// eliminates reflection amplification.
/// </summary>
public static class UdpProbeWire
{
    public const uint Magic = 0x42525055u; // 'U','P','R','B'
    public const byte Version = 1;
    public const int PacketSize = 48;
    public const int SignedByteCount = 36;
    public const int HmacTruncatedBytes = 12;
    public const int ProbeSecretBytes = 32;
    public const byte MaxSeatSlot = 3;

    public static byte[] Encode(UdpProbePacket packet, ReadOnlySpan<byte> probeSecret)
    {
        var buffer = new byte[PacketSize];
        Encode(packet, probeSecret, buffer);
        return buffer;
    }

    public static void Encode(UdpProbePacket packet, ReadOnlySpan<byte> probeSecret, Span<byte> destination)
    {
        if (destination.Length != PacketSize)
        {
            throw new ArgumentException($"UDP probe packet requires exactly {PacketSize} bytes.", nameof(destination));
        }

        if (probeSecret.Length != ProbeSecretBytes)
        {
            throw new ArgumentException($"UDP probe secret requires exactly {ProbeSecretBytes} bytes.", nameof(probeSecret));
        }

        if (packet.Kind is not (UdpProbeKind.Ping or UdpProbeKind.Pong))
        {
            throw new ArgumentOutOfRangeException(nameof(packet), packet.Kind, "Invalid UDP probe kind.");
        }

        if (packet.SeatSlot > MaxSeatSlot)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), packet.SeatSlot, "Seat slot must be 0..3.");
        }

        if (packet.ProbeSessionId == Guid.Empty)
        {
            throw new ArgumentException("ProbeSessionId must be non-empty.", nameof(packet));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[..4], Magic);
        destination[4] = Version;
        destination[5] = (byte)packet.Kind;
        destination[6] = packet.SeatSlot;
        destination[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), packet.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(12, 8), packet.ClientSendTicks);
        packet.ProbeSessionId.TryWriteBytes(destination.Slice(20, 16));

        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(probeSecret, destination[..SignedByteCount], digest);
        digest[..HmacTruncatedBytes].CopyTo(destination.Slice(SignedByteCount, HmacTruncatedBytes));
    }

    public static byte[] EncodePong(UdpProbePacket ping, ReadOnlySpan<byte> probeSecret) =>
        Encode(ping with { Kind = UdpProbeKind.Pong }, probeSecret);

    public static bool TryPeekSession(
        ReadOnlySpan<byte> packet,
        out Guid probeSessionId,
        out byte seatSlot,
        out UdpProbeKind kind)
    {
        probeSessionId = Guid.Empty;
        seatSlot = 0;
        kind = default;
        if (packet.Length != PacketSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(packet[..4]) != Magic ||
            packet[4] != Version ||
            packet[7] != 0)
        {
            return false;
        }

        var rawKind = (UdpProbeKind)packet[5];
        if (rawKind is not (UdpProbeKind.Ping or UdpProbeKind.Pong) || packet[6] > MaxSeatSlot)
        {
            return false;
        }

        var session = new Guid(packet.Slice(20, 16));
        if (session == Guid.Empty)
        {
            return false;
        }

        probeSessionId = session;
        seatSlot = packet[6];
        kind = rawKind;
        return true;
    }

    public static bool TryDecodeVerified(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> probeSecret,
        out UdpProbePacket parsed)
    {
        parsed = default;
        if (probeSecret.Length != ProbeSecretBytes ||
            !TryPeekSession(packet, out var sessionId, out var seatSlot, out var kind))
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[32];
        HMACSHA256.HashData(probeSecret, packet[..SignedByteCount], expected);
        if (!CryptographicOperations.FixedTimeEquals(
                expected[..HmacTruncatedBytes],
                packet.Slice(SignedByteCount, HmacTruncatedBytes)))
        {
            return false;
        }

        parsed = new UdpProbePacket(
            kind,
            seatSlot,
            BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(8, 4)),
            BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(12, 8)),
            sessionId);
        return true;
    }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CoopPeerFrame))]
[JsonSerializable(typeof(PeerPingPayload))]
[JsonSerializable(typeof(PeerPongPayload))]
[JsonSerializable(typeof(PeerAckPayload))]
[JsonSerializable(typeof(PeerErrorPayload))]
[JsonSerializable(typeof(PeerKickedPayload))]
[JsonSerializable(typeof(UdpProbeTicket))]
[JsonSerializable(typeof(RedeemInviteRequest))]
[JsonSerializable(typeof(RedeemLocalBootstrapRequest))]
[JsonSerializable(typeof(StageSeatResult))]
[JsonSerializable(typeof(RebindSeatRequest))]
[JsonSerializable(typeof(ReportClientStageRequest))]
[JsonSerializable(typeof(ReportNativeLobbyStateRequest))]
[JsonSerializable(typeof(DetachForgeProcessRequest))]
[JsonSerializable(typeof(BindForgeIdentityRequest))]
[JsonSerializable(typeof(BindForgeIdentityResult))]
[JsonSerializable(typeof(SubmittedMailboxEntry))]
[JsonSerializable(typeof(SubmitMailboxRequest))]
[JsonSerializable(typeof(MailboxRequestReceipt))]
[JsonSerializable(typeof(SubmitMailboxResult))]
[JsonSerializable(typeof(RequestRoomStateRequest))]
[JsonSerializable(typeof(LeaveSessionRequest))]
[JsonSerializable(typeof(RoomStatePush))]
[JsonSerializable(typeof(LocalLobbyCampaignMember))]
[JsonSerializable(typeof(LocalLobbyCampaignHandoff))]
[JsonSerializable(typeof(PrepareHandoffPayload))]
[JsonSerializable(typeof(AdvanceMissionPayload))]
[JsonSerializable(typeof(HandoffAckRequest))]
[JsonSerializable(typeof(CoopTmsPeerManifest))]
[JsonSerializable(typeof(CoopTmsPeerChunkFrame))]
[JsonSerializable(typeof(TmsPullSlotRequest))]
[JsonSerializable(typeof(TmsPullSlotReply))]
[JsonSerializable(typeof(TmsPushChunkAck))]
public sealed partial class CoopPeerJsonContext : JsonSerializerContext;
