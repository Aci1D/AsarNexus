using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Contracts.Wire;

namespace AsarNexus.Probe.Core.Host;

internal sealed record StartCampaignTrigger(
    CampaignLevel TargetLevel,
    CampaignLevel? PreludeLevel,
    string VariantDefinition,
    CampaignVariantOptions VariantOptions,
    byte[] CampaignClientStateBytes,
    ulong StarterXuid,
    CoopTmsResumeIntent? ActiveResume);

internal sealed record MailboxProcessOutcome(
    MailboxRequestReceipt Receipt,
    bool RoomStateChanged,
    StartCampaignTrigger? StartCampaign = null,
    bool CancelMatchRequested = false,
    ulong? KickTargetXuid = null,
    bool IsBenign = false,
    string? CancelMatchReason = null);

internal sealed record HostMailboxObservation(
    int Slot,
    ulong ActorXuid,
    ulong Sequence,
    uint Method,
    string Path,
    string TypeName,
    string ResolvedCommand,
    string Disposition,
    string Code,
    long RoomRevision,
    bool LobbyInitialized,
    LobbyMenuActivity CurrentActivity,
    int? FocusActivity,
    int CampaignSelectionBytes);

/// <summary>
/// Pure synchronous, zero-I/O, zero-lock native Bond lobby projector and mailbox processor.
/// Preserves A-class Halo 5 Forge <c>LobbySessionParameters</c> semantics: per-seat constant
/// <c>ClientActivationNonce</c>, Field 22 <c>ArenaHoppers</c> omitted until real <c>JoinLobbyRequest</c>,
/// <c>GameSessionGrainId</c> strictly omitted until all <c>HandoffAck</c>s are collected, and full
/// support for 4 difficulties, 16 skulls (incl. <c>Blue=0xE8C3F103</c>), <c>campaignnormal</c>/
/// <c>campaignarcade</c>, and empty <c>ActiveZoneSet == ""</c> co-op resume with <c>VerifiedResume</c> protection.
/// </summary>
internal sealed partial class LobbyProjector
{
    private readonly Dictionary<int, CoopTmsResumeIntent> verifiedResumesBySlot = new();
    private int? lastUpdatedResumeSlot;

    internal bool LobbyInitialized { get; private set; }
    internal bool PartyJoinObserved { get; private set; }
    internal FireteamJoinabilityStatus Joinability { get; private set; } = FireteamJoinabilityStatus.OpenToFriends;
    internal int? FocusActivity { get; private set; }
    internal LobbyMenuActivity CurrentActivity => CampaignSelectionBytes is not null
        ? LobbyMenuActivity.Campaign
        : LobbyMenuActivity.None;
    internal long RoomRevision { get; private set; }
    internal ulong CampaignSelectionRevision { get; private set; }
    internal byte[]? CampaignSelectionBytes { get; private set; }
    internal CoopTmsResumeIntent? VerifiedResume
    {
        get
        {
            if (verifiedResumesBySlot.TryGetValue(CoopTmsConstants.FirstCoopSlotId, out var slot5))
            {
                return slot5;
            }

            if (lastUpdatedResumeSlot is { } recentSlot &&
                verifiedResumesBySlot.TryGetValue(recentSlot, out var recent))
            {
                return recent;
            }

            foreach (var entry in verifiedResumesBySlot.Values)
            {
                return entry;
            }

            return null;
        }
    }

    internal bool HasVerifiedResumes => verifiedResumesBySlot.Count > 0;
    internal string? ActiveGameSessionGrainId { get; private set; }
    internal string ActiveLobbyActivityId { get; private set; } = GuidWire.Zero;

    internal long NextRoomRevision() => ++RoomRevision;

    internal void ResetLobbyProjection()
    {
        LobbyInitialized = false;
        PartyJoinObserved = false;
        FocusActivity = null;
        ActiveGameSessionGrainId = null;
        ActiveLobbyActivityId = GuidWire.Zero;
    }

    internal void BeginPreparingMatch(string? lobbyActivityId = null)
    {
        ActiveGameSessionGrainId = null;
        ActiveLobbyActivityId = !string.IsNullOrEmpty(lobbyActivityId) && GuidWire.IsGuid(lobbyActivityId)
            ? lobbyActivityId
            : Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Publishes <c>GameSessionGrainId</c> ONLY as the final step after every online member in
    /// <c>StartupRoster</c> has acknowledged Action 34 + Action 2 via <c>HandoffAck(Ok: true)</c>.
    /// </summary>
    internal void PublishHandoffGameSession(string gameSessionGrainId, string lobbyActivityId)
    {
        if (string.IsNullOrEmpty(gameSessionGrainId) || gameSessionGrainId == GuidWire.Zero || !GuidWire.IsGuid(gameSessionGrainId))
        {
            throw new ArgumentException("Non-zero canonical GameSessionGrainId is required.", nameof(gameSessionGrainId));
        }

        ActiveGameSessionGrainId = gameSessionGrainId.ToLowerInvariant();
        ActiveLobbyActivityId = !string.IsNullOrEmpty(lobbyActivityId) && GuidWire.IsGuid(lobbyActivityId)
            ? lobbyActivityId.ToLowerInvariant()
            : ActiveLobbyActivityId;
    }

    internal void ClearActiveGameSession()
    {
        ActiveGameSessionGrainId = null;
        ActiveLobbyActivityId = GuidWire.Zero;
    }

    internal bool TryGetVerifiedResume(int slotId, [NotNullWhen(true)] out CoopTmsResumeIntent? intent)
    {
        if (verifiedResumesBySlot.TryGetValue(slotId, out var found))
        {
            intent = found;
            return true;
        }

        intent = null;
        return false;
    }

    internal bool HasVerifiedResumeForLeader(string leaderXuid)
    {
        foreach (var resume in verifiedResumesBySlot.Values)
        {
            if (string.Equals(resume.LeaderXuid, leaderXuid, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal void ClearVerifiedResumes()
    {
        verifiedResumesBySlot.Clear();
        lastUpdatedResumeSlot = null;
    }

    internal bool ClearUnverifiedCampaignResumeSlot(ulong? leaderXuid)
    {
        if (CampaignSelectionBytes is not { Length: > 0 } selectionBytes)
        {
            return false;
        }

        var state = ForgeCampaignCodec.DecodeCampaignClientState(selectionBytes);
        if (state.CampaignSlotId is not { } slotId)
        {
            return false;
        }

        if (leaderXuid is { } xuid &&
            TryGetVerifiedResume(slotId, out var resume) &&
            string.Equals(resume.LeaderXuid, xuid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return false;
        }

        state.CampaignSlotId = null;
        var updated = ForgeCampaignCodec.EncodeCampaignClientState(state);
        CampaignSelectionBytes = updated;
        CampaignSelectionRevision++;
        return true;
    }

    internal bool SetVerifiedResume(CoopTmsResumeIntent? intent, out string errorCode)
    {
        if (intent is null)
        {
            ClearVerifiedResumes();
            errorCode = string.Empty;
            return true;
        }

        if (!intent.TryValidate(out var normalized, out errorCode) || normalized is null)
        {
            return false;
        }

        verifiedResumesBySlot[normalized.SlotId] = normalized;
        lastUpdatedResumeSlot = normalized.SlotId;
        if (CampaignSelectionBytes is not null)
        {
            var decoded = ForgeCampaignCodec.DecodeCampaignClientState(CampaignSelectionBytes);
            if (decoded.CampaignSlotId == normalized.SlotId)
            {
                ApplyVerifiedResumeAlignment(decoded, normalized);
            }
        }

        errorCode = string.Empty;
        return true;
    }

    internal MailboxProcessOutcome ProcessMailboxEntry(
        SeatLedger ledger,
        SeatRecord actor,
        CoopRoomPhase phase,
        SubmittedMailboxEntry entry)
    {
        if (actor.VerifiedXuid is not { } actorXuid || actor.ClientActivationNonce is not { } actorNonce)
        {
            return Reject(entry, null, "IDENTITY_NOT_BOUND");
        }

        var resolvedName = ResolveCommandName(entry);
        try
        {
            return resolvedName switch
            {
                "JoinLobbyRequest" => HandleJoinLobbyRequest(actor, actorNonce, entry),
                "InitializeLobby" => HandleInitializeLobby(actor, entry),
                "LocalPlayerInfo" => HandleLocalPlayerInfo(actor, entry),
                "SetJoinability" or "UpdatedCurrentFireteamJoinabilityStatus" => HandleSetJoinability(actor, resolvedName, entry),
                "LobbyMenuActivityFocus" => HandleLobbyMenuActivityFocus(actor, entry),
                "PlayerAppearanceChanged" => HandlePlayerAppearanceChanged(actor, phase, entry),
                "UpdateMultiplayerTeam" => HandleUpdateMultiplayerTeam(ledger, actor, actorXuid, phase, entry),
                "UpdateCampaignUi" => HandleUpdateCampaignUi(actor, actorXuid, phase, entry),
                "StartCampaign" => HandleStartCampaign(ledger, actor, actorXuid, phase, entry),
                "LeaveLobby" => HandleLeaveLobby(actor, phase, entry),
                "CancelLobbyActivity" => HandleCancelLobbyActivity(actor, phase, entry),
                "LeaveGameWithFireteam" => HandleLeaveGameWithFireteam(actor, phase, entry),
                "LeaveGameRequest" => HandleLeaveGameRequest(ledger, actor, phase, entry),
                "KickMemberFromFireteam" => HandleKickMemberFromFireteam(ledger, actor, entry),
                _ => AcknowledgeBenign(entry, resolvedName),
            };
        }
        catch (WireException)
        {
            return Reject(entry, resolvedName, "WIRE_DECODE_FAILED");
        }
        catch (ArgumentException)
        {
            return Reject(entry, resolvedName, "WIRE_VALUE_INVALID");
        }
    }

    internal byte[] ProjectLobbyParametersBytes(SeatLedger ledger, SeatRecord targetSeat, CoopRoomPhase phase)
    {
        if (targetSeat.ClientActivationNonce is not { } nonce)
        {
            throw new InvalidOperationException("Cannot project LobbySessionParameters before identity binding.");
        }

        // E-04 / E-G02 waiting-seat projection invariant: ONLY frozen match participants receive
        // Countdown/Starting/InGame, LobbyActivityId, and GameSessionGrainId. Non-participating
        // waiting seats stay in Ready/Init with null GameSessionGrainId and never enter DS.
        var matchPhase = phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame;
        var targetInMatch = matchPhase && targetSeat.InStartupRoster;
        var publishGameSessionToTarget = phase is CoopRoomPhase.HandingOff or CoopRoomPhase.InGame && targetSeat.InStartupRoster;
        if (publishGameSessionToTarget && string.IsNullOrEmpty(ActiveGameSessionGrainId))
        {
            throw new InvalidOperationException("GAME_HANDOFF_INCOMPLETE");
        }

        var status = !targetInMatch
            ? (LobbyInitialized ? SessionGameStartStatus.Ready : SessionGameStartStatus.Init)
            : phase switch
            {
                CoopRoomPhase.PreparingMatch => SessionGameStartStatus.Countdown,
                CoopRoomPhase.HandingOff => SessionGameStartStatus.Starting,
                CoopRoomPhase.InGame => SessionGameStartStatus.InGame,
                _ => SessionGameStartStatus.Init,
            };

        var players = new List<LobbyPlayerEntry>(SeatLedger.MaxSeats);
        foreach (var seat in ledger.Seats)
        {
            if (!seat.IsOccupied || seat.VerifiedXuid is not { } xuid ||
                !seat.JoinedNativeLobby || seat.Lifecycle == CoopSeatLifecycle.Staged)
            {
                continue;
            }

            var xuidText = xuid.ToString(CultureInfo.InvariantCulture);
            var sessionType = publishGameSessionToTarget && seat.InStartupRoster && seat.HandoffAcked
                ? PlayerSessionType.Game
                : PlayerSessionType.None;
            players.Add(new LobbyPlayerEntry(xuidText, new GamePlayerOptions
            {
                Xuid = xuidText,
                ProfileChangeCounter = seat.ProfileChangeCounter,
                MultiplayerTeam = seat.MultiplayerTeam,
                SessionType = sessionType,
            }));
        }

        var leaderSeat = ledger.FindLeader();
        var leaderXuid = leaderSeat?.VerifiedXuid is { } lx ? lx.ToString(CultureInfo.InvariantCulture) : null;

        var parameters = new LobbySessionParameters
        {
            Players = players,
            SessionGameStartStatus = status,
            LobbyActivityId = targetInMatch ? ActiveLobbyActivityId : GuidWire.Zero,
            // Hard invariant: GameSessionGrainId is strictly null for waiting seats and prior to HandingOff.
            GameSessionGrainId = publishGameSessionToTarget ? ActiveGameSessionGrainId : null,
            FireteamLeader = leaderXuid,
            FireteamJoinabilityStatus = LobbyInitialized ? Joinability : FireteamJoinabilityStatus.OpenToFriends,
            CurrentActivity = CurrentActivity,
            CampaignUiProperties = CampaignSelectionBytes is not null
                ? ForgeMatchCodec.NewCampaignUi(CampaignSelectionBytes, null)
                : null,
            // Field 22 strictly omitted until real JoinLobbyRequest is observed for SharedPartyGuid.
            ArenaHoppers = PartyJoinObserved ? LocalHopperCatalog.For(ledger.SharedPartyGuid) : null,
            IsThunderheadCampaignAllowed = ledger.DsManifestReady,
            LobbyActivationNonce = nonce,
        };

        return ForgeLobbyCodec.EncodeLobbySessionParameters(parameters);
    }

    internal RoomStatePush BuildRoomStatePush(
        SeatLedger ledger,
        SeatRecord targetSeat,
        CoopRoomPhase phase,
        bool clearGame = false,
        ulong matchGeneration = 0,
        ulong missionGeneration = 0)
    {
        var (leaderReady, blockReason) = ledger.EvaluateLeaderLobbyReady(phase, LobbyInitialized, PartyJoinObserved);
        byte[]? nativeBody = targetSeat.ClientActivationNonce is not null
            ? ProjectLobbyParametersBytes(ledger, targetSeat, phase)
            : null;
        int? focusActivity = FocusActivity ?? (CampaignSelectionBytes is not null ? (int)LobbyMenuActivity.Campaign : null);

        clearGame |= phase == CoopRoomPhase.OpenLobby && targetSeat.PendingClearGameNotification;
        var participantInMatch = phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame &&
                                 targetSeat.InStartupRoster;

        return new RoomStatePush(
            ConnectionInstanceId: targetSeat.ConnectionInstanceId,
            RoomId: ledger.RoomId.ToString("D", CultureInfo.InvariantCulture),
            RoomGeneration: ledger.RoomGeneration,
            RoomRevision: RoomRevision,
            RoomPhase: phase,
            LeaderLobbyReady: leaderReady,
            LeaderLobbyBlockReason: blockReason,
            SharedPartyGuid: ledger.SharedPartyGuid,
            Seats: ledger.BuildSeatViews(),
            ClientActivationNonce: targetSeat.ClientActivationNonce,
            NativeLobbySnapshotBody: nativeBody,
            FocusActivity: focusActivity,
            ClearGame: clearGame,
            AdmissionGeneration: 1UL,
            MatchGeneration: matchGeneration,
            ParticipantInCurrentMatch: participantInMatch,
            MissionGeneration: missionGeneration);
    }

    internal CoopRoomView BuildRoomView(
        SeatLedger ledger,
        CoopRoomPhase phase,
        CoopNetworkOptions network,
        string? activeInviteUri)
    {
        var (leaderReady, blockReason) = ledger.EvaluateLeaderLobbyReady(phase, LobbyInitialized, PartyJoinObserved);
        return new CoopRoomView(
            RoomId: ledger.RoomId,
            RoomGeneration: ledger.RoomGeneration,
            RoomRevision: RoomRevision,
            Phase: phase,
            AdvertisedTcpEndpoint: network.AdvertisedTcpEndpoint,
            AdvertisedUdpEndpoint: network.AdvertisedUdpEndpoint,
            ActiveInviteUri: activeInviteUri,
            LeaderLobbyReady: leaderReady,
            LeaderLobbyBlockReason: blockReason,
            Seats: ledger.BuildSeatViews(),
            AdmissionGeneration: 1UL);
    }
}
