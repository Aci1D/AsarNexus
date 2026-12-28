using System.Security.Cryptography;
using System.Text;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.Probe.Core.Host;

internal sealed class SeatRecord(int slot)
{
    internal int Slot { get; } = slot;
    internal bool IsLeader { get; set; }
    internal string DisplayName { get; set; } = string.Empty;
    internal ulong? VerifiedXuid { get; set; }
    internal ulong IdentityRevision { get; set; }
    internal int BoundForgePid { get; set; }
    internal long BoundForgeCreation { get; set; }
    internal PeerOriginKind Origin { get; set; } = PeerOriginKind.AuthenticatedRemotePeer;
    internal CoopSeatLifecycle Lifecycle { get; set; } = CoopSeatLifecycle.Empty;
    internal CoopSeatLifecycle PreDisconnectLifecycle { get; set; } = CoopSeatLifecycle.Empty;

    internal Guid ConnectionId { get; set; }
    internal string ConnectionInstanceId { get; set; } = string.Empty;
    internal bool IsLoopback { get; set; }
    internal bool TcpConnected { get; set; }
    internal int? TcpRttMs { get; set; }
    internal bool UdpVerified { get; set; }
    internal int? UdpRttMs { get; set; }
    internal bool LocalBundleReady { get; set; }

    internal Guid ProbeSessionId { get; set; }
    internal byte[] ProbeSecret { get; set; } = [];
    internal string RebindSecret { get; set; } = string.Empty;
    internal int? ClientActivationNonce { get; set; }
    internal DateTimeOffset? GraceExpiresAtUtc { get; set; }

    // Lobby & match runtime projection state (single-writer owned by RoomAuthorityActor).
    internal int ProfileChangeCounter { get; set; }
    internal byte MultiplayerTeam { get; set; }
    internal bool JoinedNativeLobby { get; set; }
    internal bool ConfirmedPartyMembership { get; set; }
    internal bool InStartupRoster { get; set; }
    internal bool HandoffAcked { get; set; }
    internal bool PendingClearGameNotification { get; set; }

    internal bool IsOccupied => Lifecycle != CoopSeatLifecycle.Empty;
    internal bool IsOnline => IsOccupied && Lifecycle != CoopSeatLifecycle.DisconnectedGrace;
    internal bool ForgeProcessBound => VerifiedXuid is not null && BoundForgePid > 0 && BoundForgeCreation > 0;
    internal bool NativeLobbyReady =>
        IsOnline &&
        ForgeProcessBound &&
        ConfirmedPartyMembership &&
        Lifecycle == CoopSeatLifecycle.InCoreLobby;
    internal bool IsLocalHostSeat =>
        Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess && IsLoopback;

    internal void Reset()
    {
        IsLeader = false;
        DisplayName = string.Empty;
        VerifiedXuid = null;
        IdentityRevision = 0;
        BoundForgePid = 0;
        BoundForgeCreation = 0;
        Origin = PeerOriginKind.AuthenticatedRemotePeer;
        Lifecycle = CoopSeatLifecycle.Empty;
        PreDisconnectLifecycle = CoopSeatLifecycle.Empty;
        ConnectionId = Guid.Empty;
        ConnectionInstanceId = string.Empty;
        IsLoopback = false;
        TcpConnected = false;
        TcpRttMs = null;
        UdpVerified = false;
        UdpRttMs = null;
        LocalBundleReady = false;
        ProbeSessionId = Guid.Empty;
        if (ProbeSecret.Length > 0)
        {
            CryptographicOperations.ZeroMemory(ProbeSecret);
            ProbeSecret = [];
        }

        RebindSecret = string.Empty;
        ClientActivationNonce = null;
        GraceExpiresAtUtc = null;
        ProfileChangeCounter = 0;
        MultiplayerTeam = 0;
        JoinedNativeLobby = false;
        ConfirmedPartyMembership = false;
        InStartupRoster = false;
        HandoffAcked = false;
        PendingClearGameNotification = false;
    }

    internal CoopSeatView ToView() => new(
        Slot,
        IsLeader,
        DisplayName,
        VerifiedXuid,
        Origin,
        Lifecycle,
        TcpConnected,
        TcpRttMs,
        UdpVerified,
        UdpRttMs,
        LocalBundleReady,
        ForgeProcessBound,
        NativeLobbyReady,
        InStartupRoster && ForgeProcessBound && Lifecycle == CoopSeatLifecycle.InMatch);
}

internal readonly record struct RemovedSeatInfo(
    int Slot,
    Guid ConnectionId,
    string ConnectionInstanceId,
    Guid ProbeSessionId,
    ulong? VerifiedXuid,
    bool WasInStartupRoster);

/// <summary>
/// Lock-free 4-seat room ledger owned exclusively by <see cref="RoomAuthorityActor"/>'s single-writer loop.
/// Locks a constant <c>ClientActivationNonce</c> per <c>(RoomGeneration, Xuid)</c>, enforces phase-specific rebind grace,
/// tracks kicked XUID blacklists and rotatable invites, and strictly enforces <c>FT-DS-05</c> frozen match rosters.
/// </summary>
internal sealed class SeatLedger
{
    public const int MaxSeats = 4;
    public static readonly TimeSpan DefaultGraceTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultMatchGraceTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan DefaultInviteLifetime = TimeSpan.FromHours(12);

    private readonly SeatRecord[] seats = [new(0), new(1), new(2), new(3)];
    private readonly Dictionary<ulong, int> nonceByXuid = new();
    private readonly HashSet<ulong> kickedXuidBlacklist = [];
    private readonly HashSet<ulong> startupRosterXuids = [];
    private readonly TimeSpan graceTimeout;
    private readonly TimeSpan matchGraceTimeout;
    private readonly TimeSpan inviteLifetime;
    private int nextNonce = 1;

    internal SeatLedger(
        Guid roomId,
        ulong roomGeneration,
        Guid sharedPartyGuid,
        RoomTopologyMode topology,
        bool reusableInvite,
        bool dsManifestReady,
        DateTimeOffset nowUtc,
        TimeSpan? graceTimeout = null,
        TimeSpan? inviteLifetime = null,
        TimeSpan? matchGraceTimeout = null)
    {
        RoomId = roomId;
        RoomGeneration = roomGeneration;
        SharedPartyGuid = sharedPartyGuid;
        Topology = topology;
        ReusableInvite = reusableInvite;
        DsManifestReady = dsManifestReady;
        this.graceTimeout = graceTimeout ?? DefaultGraceTimeout;
        this.matchGraceTimeout = matchGraceTimeout ?? graceTimeout ?? DefaultMatchGraceTimeout;
        this.inviteLifetime = inviteLifetime ?? DefaultInviteLifetime;
        RotateInvite(nowUtc);
    }

    internal Guid RoomId { get; }
    internal ulong RoomGeneration { get; }
    internal Guid SharedPartyGuid { get; }
    internal RoomTopologyMode Topology { get; }
    internal bool ReusableInvite { get; }
    internal bool DsManifestReady { get; set; }

    internal string ActiveInviteToken { get; private set; } = string.Empty;
    internal DateTimeOffset InviteExpiresAtUtc { get; private set; }
    internal bool SingleUseInviteConsumed { get; private set; }

    internal IReadOnlyList<SeatRecord> Seats => seats;
    internal IReadOnlySet<ulong> StartupRosterXuids => startupRosterXuids;
    internal IReadOnlySet<ulong> KickedXuidBlacklist => kickedXuidBlacklist;

    internal int OccupiedCount => seats.Count(static s => s.IsOccupied);
    internal int DisconnectedGraceCount => seats.Count(static s => s.Lifecycle == CoopSeatLifecycle.DisconnectedGrace);

    internal SeatRecord? FindByConnection(Guid connectionId) =>
        connectionId == Guid.Empty ? null : seats.FirstOrDefault(s => s.IsOccupied && s.ConnectionId == connectionId);

    internal SeatRecord? FindByXuid(ulong xuid) =>
        xuid == 0 ? null : seats.FirstOrDefault(s => s.IsOccupied && s.VerifiedXuid == xuid);

    internal SeatRecord? FindLeader() =>
        seats.FirstOrDefault(static s => s.IsOccupied && s.IsLeader);

    internal SeatRecord GetSlot(int slot) =>
        slot is >= 0 and < MaxSeats
            ? seats[slot]
            : throw new ArgumentOutOfRangeException(nameof(slot), slot, "Seat slot must be 0..3.");

    internal IReadOnlyList<CoopSeatView> BuildSeatViews() =>
        seats.Where(static s => s.IsOccupied).Select(static s => s.ToView()).ToArray();

    internal void RotateInvite(DateTimeOffset nowUtc)
    {
        ActiveInviteToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        InviteExpiresAtUtc = nowUtc + inviteLifetime;
        SingleUseInviteConsumed = false;
    }

    internal bool TryValidateInviteToken(string? candidateToken, DateTimeOffset nowUtc, out string errorCode)
    {
        if (string.IsNullOrEmpty(candidateToken) || candidateToken.Length != ActiveInviteToken.Length)
            return Fail("INVITE_TOKEN_INVALID", out errorCode);
        if (nowUtc >= InviteExpiresAtUtc)
            return Fail("INVITE_EXPIRED", out errorCode);
        if (!ReusableInvite && SingleUseInviteConsumed)
            return Fail("INVITE_TOKEN_CONSUMED", out errorCode);
        if (!FixedTimeEqualsAscii(ActiveInviteToken, candidateToken))
            return Fail("INVITE_TOKEN_INVALID", out errorCode);

        errorCode = string.Empty;
        return true;
    }

    internal bool TryStageLocalLeader(
        Guid connectionId,
        string connectionInstanceId,
        string displayName,
        bool localBundleReady,
        out SeatRecord? seat,
        out string errorCode)
    {
        seat = null;
        if (Topology != RoomTopologyMode.LocalLeaderHosted)
            return Fail("LOCAL_BOOTSTRAP_NOT_ENABLED", out errorCode);
        if (seats[0].IsOccupied)
            return Fail("LEADER_SEAT_OCCUPIED", out errorCode);
        if (FindByConnection(connectionId) is not null)
            return Fail("CONNECTION_ALREADY_SEATED", out errorCode);

        seat = seats[0];
        InitializeSeat(seat, isLeader: true, PeerOriginKind.LocalControlStaged, connectionId, connectionInstanceId,
            isLoopback: true, displayName, localBundleReady);
        seat.UdpVerified = true;
        seat.UdpRttMs = null;
        errorCode = string.Empty;
        return true;
    }

    internal bool TryStageRemoteInvite(
        CoopRoomPhase phase,
        Guid connectionId,
        string connectionInstanceId,
        bool isLoopback,
        string inviteToken,
        string displayName,
        bool localBundleReady,
        DateTimeOffset nowUtc,
        out SeatRecord? seat,
        out string errorCode)
    {
        seat = null;
        if (IsMatchInProgress(phase))
            return Fail("MATCH_IN_PROGRESS_NO_DROP_IN", out errorCode);
        if (IsRoomClosed(phase))
            return Fail("ROOM_NOT_ACCEPTING_PEERS", out errorCode);
        if (!TryValidateInviteToken(inviteToken, nowUtc, out errorCode))
            return false;
        if (FindByConnection(connectionId) is not null)
            return Fail("CONNECTION_ALREADY_SEATED", out errorCode);

        var startSlot = Topology == RoomTopologyMode.LocalLeaderHosted ? 1 : 0;
        var free = seats.Skip(startSlot).FirstOrDefault(static s => !s.IsOccupied);
        if (free is null)
            return Fail("ROOM_FULL", out errorCode);

        var becomeLeader = Topology == RoomTopologyMode.DedicatedUnattended && FindLeader() is null;
        // Remote invitation redemption permanently locks Origin to AuthenticatedRemotePeer even on 127.0.0.1.
        InitializeSeat(free, becomeLeader, PeerOriginKind.AuthenticatedRemotePeer, connectionId, connectionInstanceId,
            isLoopback, displayName, localBundleReady);
        if (!ReusableInvite)
            SingleUseInviteConsumed = true;

        seat = free;
        errorCode = string.Empty;
        return true;
    }

    internal bool TryRebindSeat(
        CoopRoomPhase phase,
        Guid connectionId,
        string connectionInstanceId,
        bool isLoopback,
        int slot,
        string rebindSecret,
        string? knownXuid,
        DateTimeOffset nowUtc,
        out SeatRecord? seat,
        out Guid supersededConnectionId,
        out string errorCode)
    {
        seat = null;
        supersededConnectionId = Guid.Empty;
        if (IsRoomClosed(phase))
            return Fail("ROOM_NOT_ACCEPTING_PEERS", out errorCode);
        if (slot is < 0 or >= MaxSeats)
            return Fail("SEAT_SLOT_INVALID", out errorCode);
        if (FindByConnection(connectionId) is not null)
            return Fail("CONNECTION_ALREADY_SEATED", out errorCode);

        var candidate = seats[slot];
        if (!candidate.IsOccupied || string.IsNullOrEmpty(candidate.RebindSecret))
            return Fail("SEAT_NOT_IN_GRACE", out errorCode);
        if (!FixedTimeEqualsAscii(candidate.RebindSecret, rebindSecret))
            return Fail("REBIND_SECRET_INVALID", out errorCode);
        if (candidate.Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess && !isLoopback)
            return Fail("LOCAL_SEAT_LOOPBACK_REQUIRED", out errorCode);

        if (!string.IsNullOrWhiteSpace(knownXuid))
        {
            if (!CoopTmsConstants.TryValidateXuid(knownXuid, out var parsedKnown, out _))
                return Fail("XUID_INVALID", out errorCode);
            if (kickedXuidBlacklist.Contains(parsedKnown))
                return Fail("MEMBER_KICKED_BLACKLISTED", out errorCode);
            if (candidate.VerifiedXuid is { } existing && existing != parsedKnown)
                return Fail("REBIND_XUID_MISMATCH", out errorCode);
        }

        if (candidate.VerifiedXuid is { } bound && kickedXuidBlacklist.Contains(bound))
            return Fail("MEMBER_KICKED_BLACKLISTED", out errorCode);
        if (IsMatchInProgress(phase) && !candidate.InStartupRoster)
            return Fail("MATCH_IN_PROGRESS_NO_DROP_IN", out errorCode);

        var inGrace = candidate.Lifecycle == CoopSeatLifecycle.DisconnectedGrace;
        if (inGrace && (candidate.GraceExpiresAtUtc is not { } expires || nowUtc > expires))
            return Fail("SEAT_GRACE_EXPIRED", out errorCode);

        var preLifecycle = inGrace ? candidate.PreDisconnectLifecycle : candidate.Lifecycle;
        if (!inGrace)
            supersededConnectionId = candidate.ConnectionId;
        candidate.ConnectionId = connectionId;
        candidate.ConnectionInstanceId = connectionInstanceId;
        candidate.IsLoopback = isLoopback;
        candidate.TcpConnected = true;
        candidate.TcpRttMs = null;
        candidate.GraceExpiresAtUtc = null;
        if (!candidate.ForgeProcessBound)
        {
            candidate.JoinedNativeLobby = false;
            candidate.ConfirmedPartyMembership = false;
            candidate.PendingClearGameNotification = false;
            candidate.Lifecycle = CoopSeatLifecycle.Staged;
        }
        else if (phase == CoopRoomPhase.OpenLobby &&
                 preLifecycle is CoopSeatLifecycle.ArmingHandoff or CoopSeatLifecycle.InMatch)
        {
            candidate.Lifecycle = candidate.ConfirmedPartyMembership ? CoopSeatLifecycle.InCoreLobby : CoopSeatLifecycle.IdentityBound;
        }
        else if (phase == CoopRoomPhase.PreparingMatch && candidate.InStartupRoster)
        {
            candidate.Lifecycle = CoopSeatLifecycle.ArmingHandoff;
            candidate.HandoffAcked = false;
        }
        else if (phase is CoopRoomPhase.HandingOff or CoopRoomPhase.InGame && candidate.InStartupRoster)
        {
            candidate.Lifecycle = CoopSeatLifecycle.InMatch;
        }
        else
        {
            candidate.Lifecycle = preLifecycle is CoopSeatLifecycle.Empty or CoopSeatLifecycle.DisconnectedGrace
                ? CoopSeatLifecycle.Staged
                : preLifecycle;
        }

        seat = candidate;
        errorCode = string.Empty;
        return true;
    }

    internal bool TryCheckIdentityEligibility(SeatRecord seat, ulong xuid, CoopRoomPhase phase, out string errorCode)
    {
        if (xuid == 0)
            return Fail("XUID_INVALID", out errorCode);
        if (kickedXuidBlacklist.Contains(xuid))
            return Fail("MEMBER_KICKED_BLACKLISTED", out errorCode);
        if (seat.VerifiedXuid is { } existing && existing != xuid)
            return Fail("SEAT_XUID_IMMUTABLE", out errorCode);
        if (seats.Any(other => other.Slot != seat.Slot && other.IsOccupied && other.VerifiedXuid == xuid))
            return Fail("DUPLICATE_XUID_IN_ROOM", out errorCode);
        if (IsMatchInProgress(phase) && !startupRosterXuids.Contains(xuid))
            return Fail("MATCH_IN_PROGRESS_NO_DROP_IN", out errorCode);

        errorCode = string.Empty;
        return true;
    }

    internal int BindIdentity(
        SeatRecord seat,
        ulong xuid,
        ulong identityRevision,
        PeerOriginKind origin,
        int forgePid = 1,
        long forgeCreation = 1)
    {
        if (!nonceByXuid.TryGetValue(xuid, out var nonce))
        {
            nonce = nextNonce++;
            nonceByXuid[xuid] = nonce;
        }

        var processChanged = seat.BoundForgePid != forgePid ||
                             seat.BoundForgeCreation != forgeCreation ||
                             seat.IdentityRevision != identityRevision;
        seat.VerifiedXuid = xuid;
        seat.IdentityRevision = identityRevision;
        seat.BoundForgePid = forgePid;
        seat.BoundForgeCreation = forgeCreation;
        seat.Origin = origin;
        seat.ClientActivationNonce = nonce;
        if (processChanged)
        {
            seat.JoinedNativeLobby = false;
            seat.ConfirmedPartyMembership = false;
            seat.PendingClearGameNotification = false;
            if (!seat.InStartupRoster && seat.Lifecycle != CoopSeatLifecycle.DisconnectedGrace)
                seat.Lifecycle = CoopSeatLifecycle.IdentityBound;
        }
        else if (seat.Lifecycle is CoopSeatLifecycle.Staged or CoopSeatLifecycle.LaunchingForge)
        {
            seat.Lifecycle = CoopSeatLifecycle.IdentityBound;
        }

        return nonce;
    }

    internal void DetachForgeProcess(SeatRecord seat)
    {
        seat.BoundForgePid = 0;
        seat.BoundForgeCreation = 0;
        seat.IdentityRevision = 0;
        seat.JoinedNativeLobby = false;
        seat.ConfirmedPartyMembership = false;
        seat.PendingClearGameNotification = false;
        seat.PreDisconnectLifecycle = CoopSeatLifecycle.Staged;
        seat.HandoffAcked = false;
        if (seat.IsOnline)
            seat.Lifecycle = CoopSeatLifecycle.Staged;
    }

    internal bool MarkDisconnectedGrace(
        Guid connectionId,
        string connectionInstanceId,
        CoopRoomPhase phase,
        DateTimeOffset nowUtc,
        out SeatRecord? seat)
    {
        seat = FindByConnection(connectionId);
        if (seat is null || !string.Equals(seat.ConnectionInstanceId, connectionInstanceId, StringComparison.Ordinal))
        {
            seat = null;
            return false;
        }

        seat.PreDisconnectLifecycle = seat.Lifecycle;
        seat.Lifecycle = CoopSeatLifecycle.DisconnectedGrace;
        seat.TcpConnected = false;
        seat.TcpRttMs = null;
        seat.ConnectionId = Guid.Empty;
        var effectiveGrace = phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame
            ? matchGraceTimeout
            : graceTimeout;
        seat.GraceExpiresAtUtc = nowUtc + effectiveGrace;
        if (phase == CoopRoomPhase.PreparingMatch)
            seat.HandoffAcked = false;

        return true;
    }

    internal List<RemovedSeatInfo> ExpireDisconnectedGrace(DateTimeOffset nowUtc)
    {
        var expired = new List<RemovedSeatInfo>();
        foreach (var seat in seats)
        {
            if (seat.Lifecycle == CoopSeatLifecycle.DisconnectedGrace &&
                seat.GraceExpiresAtUtc is { } deadline &&
                nowUtc >= deadline)
            {
                expired.Add(ClearSeat(seat));
            }
        }

        if (expired.Count > 0)
            EnsureDedicatedLeaderIfNeeded();

        return expired;
    }

    internal bool TryLeaveSeat(Guid connectionId, out RemovedSeatInfo removed)
    {
        removed = default;
        var seat = FindByConnection(connectionId);
        if (seat is null)
            return false;

        removed = ClearSeat(seat);
        EnsureDedicatedLeaderIfNeeded();
        return true;
    }

    internal bool TryKickBySlot(int slot, out RemovedSeatInfo removed, out string errorCode)
    {
        removed = default;
        if (slot is < 0 or >= MaxSeats)
            return Fail("KICK_SLOT_INVALID", out errorCode);

        var seat = seats[slot];
        if (!seat.IsOccupied)
            return Fail("KICK_TARGET_NOT_FOUND", out errorCode);
        if (Topology == RoomTopologyMode.LocalLeaderHosted && slot == 0)
            return Fail("CANNOT_KICK_LOCAL_LEADER", out errorCode);

        if (seat.VerifiedXuid is { } xuid)
            kickedXuidBlacklist.Add(xuid);

        removed = ClearSeat(seat);
        EnsureDedicatedLeaderIfNeeded();
        errorCode = string.Empty;
        return true;
    }

    internal bool CanKickByXuid(ulong xuid, out string errorCode)
    {
        if (xuid == 0)
            return Fail("KICK_XUID_INVALID", out errorCode);

        var seat = FindByXuid(xuid);
        if (seat is not null && Topology == RoomTopologyMode.LocalLeaderHosted && seat.Slot == 0)
            return Fail("CANNOT_KICK_LOCAL_LEADER", out errorCode);

        errorCode = string.Empty;
        return true;
    }

    internal bool TryKickByXuid(ulong xuid, out RemovedSeatInfo? removed, out string errorCode)
    {
        removed = null;
        if (!CanKickByXuid(xuid, out errorCode))
            return false;

        var seat = FindByXuid(xuid);
        kickedXuidBlacklist.Add(xuid);
        if (seat is not null)
        {
            removed = ClearSeat(seat);
            EnsureDedicatedLeaderIfNeeded();
        }

        errorCode = string.Empty;
        return true;
    }

    /// <summary>
    /// Authoritative, revocable derivation of whether the room leader is truly inside the native
    /// <c>CoreLobby</c> on <see cref="SharedPartyGuid"/> with verified process identity, protocol
    /// initialization, live native observation evidence, and safe frontend state.
    /// </summary>
    internal (bool Ready, string? BlockReason) EvaluateLeaderLobbyReady(
        CoopRoomPhase phase,
        bool lobbyInitialized,
        bool partyJoinObserved)
    {
        if (phase != CoopRoomPhase.OpenLobby)
            return (false, "ROOM_NOT_OPEN_LOBBY");
        if (!DsManifestReady)
            return (false, "DS_RUNTIME_NOT_READY");

        var leader = FindLeader();
        if (leader is null || !leader.IsOccupied)
            return (false, "LEADER_SEAT_EMPTY");
        if (!leader.IsOnline || !leader.TcpConnected)
            return (false, "LEADER_OFFLINE");
        if (!leader.ForgeProcessBound || leader.VerifiedXuid is null)
            return (false, "LEADER_FORGE_NOT_BOUND");
        if (!leader.LocalBundleReady)
            return (false, "LEADER_BUNDLE_NOT_READY");
        if (!leader.IsLocalHostSeat && !leader.UdpVerified)
            return (false, "LEADER_UDP_NOT_VERIFIED");
        if (!partyJoinObserved || !lobbyInitialized || !leader.JoinedNativeLobby)
            return (false, "LEADER_LOBBY_NOT_INITIALIZED");
        if (leader.Lifecycle != CoopSeatLifecycle.InCoreLobby)
            return (false, "LEADER_NATIVE_EVIDENCE_PENDING");

        return (true, null);
    }

    internal bool IsSeatEligibleForMatchParticipant(SeatRecord seat) =>
        seat.IsOnline &&
        seat.TcpConnected &&
        seat.VerifiedXuid is not null &&
        seat.ForgeProcessBound &&
        seat.LocalBundleReady &&
        (seat.IsLocalHostSeat || seat.UdpVerified) &&
        (seat.IsLeader || seat.ConfirmedPartyMembership);

    internal IReadOnlyList<LocalLobbyCampaignMember> FreezeStartupRoster()
    {
        startupRosterXuids.Clear();
        var members = new List<LocalLobbyCampaignMember>(MaxSeats);
        foreach (var seat in seats)
        {
            seat.InStartupRoster = false;
            seat.HandoffAcked = false;
            if (!IsSeatEligibleForMatchParticipant(seat) || seat.VerifiedXuid is not { } xuid)
                continue;

            seat.InStartupRoster = true;
            seat.Lifecycle = CoopSeatLifecycle.ArmingHandoff;
            startupRosterXuids.Add(xuid);
            members.Add(new LocalLobbyCampaignMember(xuid, (uint)seat.Slot, seat.IsLeader));
        }

        return members;
    }

    internal IReadOnlyList<LocalLobbyCampaignMember> BuildActiveMatchRoster()
    {
        var members = new List<LocalLobbyCampaignMember>(MaxSeats);
        foreach (var seat in seats)
        {
            if (seat.IsOccupied && seat.InStartupRoster && seat.VerifiedXuid is { } xuid)
                members.Add(new LocalLobbyCampaignMember(xuid, (uint)seat.Slot, seat.IsLeader));
        }

        return members;
    }

    internal bool HasAnyOnlineStartupRosterSeat() =>
        seats.Any(static s => s.IsOnline && s.InStartupRoster);

    internal bool AllOnlineStartupRosterAcked()
    {
        var ackedCount = 0;
        foreach (var seat in seats)
        {
            if (!seat.IsOnline || !seat.InStartupRoster || !seat.ForgeProcessBound) continue;
            if (!seat.HandoffAcked) return false;
            ackedCount++;
        }

        return ackedCount > 0;
    }

    internal void SettleSeatsToOpenLobby(bool hadPublishedGame)
    {
        startupRosterXuids.Clear();
        foreach (var seat in seats)
        {
            if (!seat.IsOccupied) continue;

            var participated = seat.InStartupRoster;
            seat.InStartupRoster = false;
            seat.HandoffAcked = false;
            if (!participated) continue;

            var settled = CoopSeatLifecycle.Staged;
            if (seat.ForgeProcessBound)
            {
                settled = !hadPublishedGame && seat.ConfirmedPartyMembership
                    ? CoopSeatLifecycle.InCoreLobby : CoopSeatLifecycle.IdentityBound;
            }
            else
            {
                seat.JoinedNativeLobby = false;
                seat.ConfirmedPartyMembership = false;
            }

            seat.PreDisconnectLifecycle = settled;
            seat.PendingClearGameNotification = hadPublishedGame && seat.ForgeProcessBound && !seat.IsOnline;
            if (seat.IsOnline)
                seat.Lifecycle = settled;
        }
    }

    private static bool IsMatchInProgress(CoopRoomPhase phase) =>
        phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame;

    private static bool IsRoomClosed(CoopRoomPhase phase) =>
        phase is CoopRoomPhase.Stopped or CoopRoomPhase.Stopping;

    private static bool Fail(string code, out string errorCode)
    {
        errorCode = code;
        return false;
    }

    private static bool FixedTimeEqualsAscii(string expected, string? actual) =>
        !string.IsNullOrEmpty(actual) &&
        actual.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));

    private static void InitializeSeat(
        SeatRecord seat,
        bool isLeader,
        PeerOriginKind origin,
        Guid connectionId,
        string connectionInstanceId,
        bool isLoopback,
        string displayName,
        bool localBundleReady)
    {
        seat.Reset();
        seat.IsLeader = isLeader;
        seat.Origin = origin;
        seat.ConnectionId = connectionId;
        seat.ConnectionInstanceId = connectionInstanceId;
        seat.IsLoopback = isLoopback;
        seat.DisplayName = string.IsNullOrWhiteSpace(displayName) ? $"Spartan-{seat.Slot + 1}" : displayName.Trim();
        seat.Lifecycle = CoopSeatLifecycle.Staged;
        seat.PreDisconnectLifecycle = CoopSeatLifecycle.Staged;
        seat.TcpConnected = true;
        seat.LocalBundleReady = localBundleReady;
        seat.ProbeSessionId = Guid.NewGuid();
        seat.ProbeSecret = RandomNumberGenerator.GetBytes(UdpProbeWire.ProbeSecretBytes);
        seat.RebindSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    }

    private static RemovedSeatInfo ClearSeat(SeatRecord seat)
    {
        var info = new RemovedSeatInfo(
            seat.Slot,
            seat.ConnectionId,
            seat.ConnectionInstanceId,
            seat.ProbeSessionId,
            seat.VerifiedXuid,
            seat.InStartupRoster);
        seat.Reset();
        return info;
    }

    private void EnsureDedicatedLeaderIfNeeded()
    {
        if (Topology != RoomTopologyMode.DedicatedUnattended || FindLeader() is not null)
            return;

        if (seats.FirstOrDefault(static s => s.IsOccupied) is { } nextLeader)
            nextLeader.IsLeader = true;
    }
}
