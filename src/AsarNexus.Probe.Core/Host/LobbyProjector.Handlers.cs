using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;

namespace AsarNexus.Probe.Core.Host;

internal sealed partial class LobbyProjector
{
    internal void ObservePartyJoin(SeatRecord seat)
    {
        PartyJoinObserved = true;
        seat.JoinedNativeLobby = true;
        if (seat.IsLeader)
            LobbyInitialized = true;
    }

    private MailboxProcessOutcome HandleJoinLobbyRequest(SeatRecord actor, int actorNonce, SubmittedMailboxEntry entry)
    {
        if (entry.Body is { Length: > 0 })
        {
            _ = ForgeJoinCodec.DecodeJoinRequest(entry.Body);
        }

        ObservePartyJoin(actor);

        var responseBody = ForgeJoinLobbyResponseCodec.Encode(status: 0, nonce: actorNonce);
        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                responseBody, "JoinLobbyRequest", Applied: true, Code: "OK"),
            RoomStateChanged: true);
    }

    private MailboxProcessOutcome HandleInitializeLobby(SeatRecord actor, SubmittedMailboxEntry entry)
    {
        var init = ForgeInitializeCodec.DecodeInitializeLobby(entry.Body);
        if (!actor.IsLeader)
        {
            return Reject(entry, "InitializeLobby", "LEADER_REQUIRED");
        }

        LobbyInitialized = true;
        if (Enum.IsDefined((FireteamJoinabilityStatus)init.InitialFireteamJoinabilityStatus))
        {
            Joinability = (FireteamJoinabilityStatus)init.InitialFireteamJoinabilityStatus;
        }

        actor.JoinedNativeLobby = true;

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "InitializeLobby", Applied: true, Code: "OK"),
            RoomStateChanged: true);
    }

    private MailboxProcessOutcome HandleLocalPlayerInfo(SeatRecord actor, SubmittedMailboxEntry entry)
    {
        _ = ForgePlayerCodec.DecodeLocalPlayerInfo(entry.Body);
        var changed = !actor.JoinedNativeLobby;
        actor.JoinedNativeLobby = true;

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "LocalPlayerInfo", Applied: true, Code: "OK"),
            RoomStateChanged: changed);
    }

    private MailboxProcessOutcome HandleSetJoinability(SeatRecord actor, string commandName, SubmittedMailboxEntry entry)
    {
        if (!actor.IsLeader)
        {
            return Reject(entry, commandName, "LEADER_REQUIRED");
        }

        var raw = ReadInt32Layer1Field0(entry.Body, "unsupported joinability field");
        if (raw < 0 || !Enum.IsDefined((FireteamJoinabilityStatus)raw))
        {
            return Reject(entry, commandName, "JOINABILITY_INVALID");
        }

        var next = (FireteamJoinabilityStatus)raw;
        var changed = Joinability != next;
        Joinability = next;

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], commandName, Applied: true, Code: "OK"),
            RoomStateChanged: changed);
    }

    private MailboxProcessOutcome HandleLobbyMenuActivityFocus(SeatRecord actor, SubmittedMailboxEntry entry)
    {
        if (!actor.IsLeader)
        {
            return Reject(entry, "LobbyMenuActivityFocus", "LEADER_REQUIRED");
        }

        var focusActivity = ReadInt32Layer1Field0(entry.Body, "unsupported activity focus field");
        var changed = FocusActivity != focusActivity;
        FocusActivity = focusActivity;

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "LobbyMenuActivityFocus", Applied: true, Code: "OK"),
            RoomStateChanged: changed);
    }

    private MailboxProcessOutcome HandlePlayerAppearanceChanged(SeatRecord actor, CoopRoomPhase phase, SubmittedMailboxEntry entry)
    {
        _ = ForgePlayerCodec.DecodePlayerAppearanceChanged(entry.Body);
        if (phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            return Reject(entry, "PlayerAppearanceChanged", "PLAYER_CONFIGURATION_FROZEN");
        }

        actor.ProfileChangeCounter = actor.ProfileChangeCounter == int.MaxValue
            ? int.MinValue
            : actor.ProfileChangeCounter + 1;

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "PlayerAppearanceChanged", Applied: true, Code: "OK"),
            RoomStateChanged: true);
    }

    private MailboxProcessOutcome HandleUpdateMultiplayerTeam(
        SeatLedger ledger,
        SeatRecord actor,
        ulong actorXuid,
        CoopRoomPhase phase,
        SubmittedMailboxEntry entry)
    {
        var update = ForgePlayerCodec.DecodeUpdateMultiplayerTeam(entry.Body);
        if (phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            return Reject(entry, "UpdateMultiplayerTeam", "PLAYER_CONFIGURATION_FROZEN");
        }

        if (!CoopTmsConstants.TryValidateXuid(update.Xuid, out var targetXuid, out _))
        {
            return Reject(entry, "UpdateMultiplayerTeam", "PLAYER_XUID_INVALID");
        }

        if (targetXuid != actorXuid && !actor.IsLeader)
        {
            return Reject(entry, "UpdateMultiplayerTeam", "PLAYER_TEAM_NOT_AUTHORIZED");
        }

        if (update.TeamId > byte.MaxValue)
        {
            return Reject(entry, "UpdateMultiplayerTeam", "PLAYER_TEAM_OUT_OF_RANGE");
        }

        var target = ledger.FindByXuid(targetXuid);
        if (target is null)
        {
            return Reject(entry, "UpdateMultiplayerTeam", "PLAYER_NOT_IN_ROOM");
        }

        var changed = target.MultiplayerTeam != (byte)update.TeamId;
        target.MultiplayerTeam = (byte)update.TeamId;

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "UpdateMultiplayerTeam", Applied: true, Code: "OK"),
            RoomStateChanged: changed);
    }

    private MailboxProcessOutcome HandleUpdateCampaignUi(
        SeatRecord actor,
        ulong actorXuid,
        CoopRoomPhase phase,
        SubmittedMailboxEntry entry)
    {
        var rawCampaignBytes = ForgeGameSessionCodec.DecodeUpdateCampaignUi(entry.Body);
        if (!actor.IsLeader)
        {
            return Reject(entry, "UpdateCampaignUi", "CAMPAIGN_LEADER_REQUIRED");
        }

        if (phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            return Reject(entry, "UpdateCampaignUi", "CAMPAIGN_SELECTION_FROZEN");
        }

        if (!TryValidateAndNormalizeCampaignState(rawCampaignBytes, actorXuid, out var effectiveBytes, out var selection, out _, out _, out var code))
        {
            if (code != "CAMPAIGN_RESUME_MISSION_MISMATCH" ||
                selection.MissionId is not { } missionId ||
                !string.IsNullOrEmpty(selection.CoreSaveLocalOverride))
            {
                return Reject(entry, "UpdateCampaignUi", code);
            }

            // Forge's mission picker changes MissionId while retaining the previous checkpoint fields.
            effectiveBytes = ForgeCampaignCodec.AdvanceToMission(rawCampaignBytes, missionId, levelOffset: 0);
        }

        var membershipChanged = !LobbyInitialized || !PartyJoinObserved || !actor.JoinedNativeLobby;
        ObservePartyJoin(actor);
        var changed = CampaignSelectionBytes is null || !CampaignSelectionBytes.AsSpan().SequenceEqual(effectiveBytes);
        if (changed)
        {
            CampaignSelectionBytes = effectiveBytes;
            CampaignSelectionRevision++;
        }

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "UpdateCampaignUi", Applied: true, Code: "OK"),
            RoomStateChanged: changed || membershipChanged);
    }

    private MailboxProcessOutcome HandleStartCampaign(
        SeatLedger ledger,
        SeatRecord actor,
        ulong actorXuid,
        CoopRoomPhase phase,
        SubmittedMailboxEntry entry)
    {
        var rawCampaignBytes = ForgeGameSessionCodec.DecodeStartCampaign(entry.Body);
        if (!actor.IsLeader)
        {
            return Reject(entry, "StartCampaign", "CAMPAIGN_LEADER_REQUIRED");
        }

        if (phase != CoopRoomPhase.OpenLobby || !ledger.DsManifestReady ||
            !ledger.IsSeatEligibleForMatchParticipant(actor))
        {
            return Reject(entry, "StartCampaign", "launch-blocked");
        }

        if (!TryValidateAndNormalizeCampaignState(
                rawCampaignBytes,
                actorXuid,
                out var effectiveBytes,
                out var decodedState,
                out var variantOptions,
                out var activeResume,
                out var errorCode))
        {
            return Reject(entry, "StartCampaign", errorCode);
        }

        var missionId = decodedState.MissionId;
        if (missionId is null && CampaignSelectionBytes is not null)
        {
            missionId = ForgeCampaignCodec.DecodeCampaignClientState(CampaignSelectionBytes).MissionId;
        }

        if (missionId is null || !CampaignCatalog.BuiltIn.TryResolveMissionEntry(missionId.Value, out var missionEntry) ||
            missionEntry is null)
        {
            return Reject(entry, "StartCampaign", "CAMPAIGN_MISSION_INVALID");
        }

        ObservePartyJoin(actor);
        actor.ConfirmedPartyMembership = true;
        actor.Lifecycle = CoopSeatLifecycle.InCoreLobby;

        var normalizedVariant = CampaignCatalog.NormalizeVariantDefinition(decodedState.GameVariantDefinition);
        var effectiveForDs = ForgeCampaignCodec.EnsureVariantDefinition(effectiveBytes, normalizedVariant);
        if (decodedState.MissionId is null)
            effectiveForDs = ForgeCampaignCodec.UpdateSelection(effectiveForDs, missionId: missionId.Value);

        if (CampaignSelectionBytes is null || !CampaignSelectionBytes.AsSpan().SequenceEqual(effectiveBytes))
        {
            CampaignSelectionBytes = effectiveBytes;
            CampaignSelectionRevision++;
        }

        var trigger = new StartCampaignTrigger(
            TargetLevel: missionEntry.Playable,
            PreludeLevel: missionEntry.Prelude,
            VariantDefinition: normalizedVariant,
            VariantOptions: variantOptions,
            CampaignClientStateBytes: effectiveForDs,
            StarterXuid: actorXuid,
            ActiveResume: activeResume);

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "StartCampaign", Applied: true, Code: "OK"),
            RoomStateChanged: true,
            StartCampaign: trigger);
    }

    private static MailboxProcessOutcome HandleLeaveLobby(SeatRecord actor, CoopRoomPhase phase, SubmittedMailboxEntry entry)
    {
        // LeaveLobby preserves the player's seat and constant nonce without kicking,
        // while clearing native lobby membership & readiness so departed players do not linger as ghosts.
        actor.JoinedNativeLobby = false;
        actor.ConfirmedPartyMembership = false;
        if (phase == CoopRoomPhase.OpenLobby)
        {
            actor.Lifecycle = CoopSeatLifecycle.Staged;
        }

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "LeaveLobby", Applied: true, Code: "OK"),
            RoomStateChanged: true);
    }

    private static MailboxProcessOutcome HandleCancelLobbyActivity(SeatRecord actor, CoopRoomPhase phase, SubmittedMailboxEntry entry)
    {
        _ = ForgeGameSessionCodec.DecodeCancelLobbyActivity(entry.Body);
        var cancelMatch = actor.IsLeader && phase == CoopRoomPhase.PreparingMatch;
        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "CancelLobbyActivity", Applied: true, Code: "OK"),
            RoomStateChanged: cancelMatch,
            CancelMatchRequested: cancelMatch);
    }

    private static MailboxProcessOutcome HandleLeaveGameWithFireteam(SeatRecord actor, CoopRoomPhase phase, SubmittedMailboxEntry entry)
    {
        if (!actor.IsLeader)
        {
            return Reject(entry, "LeaveGameWithFireteam", "LEADER_REQUIRED");
        }

        var cancelMatch = phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame;
        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "LeaveGameWithFireteam", Applied: true, Code: "OK"),
            RoomStateChanged: cancelMatch,
            CancelMatchRequested: cancelMatch);
    }

    private static MailboxProcessOutcome HandleLeaveGameRequest(
        SeatLedger ledger,
        SeatRecord actor,
        CoopRoomPhase phase,
        SubmittedMailboxEntry entry)
    {
        _ = ForgeGameSessionCodec.DecodeLeaveGameRequest(entry.Body);
        var cancelMatch = phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame &&
                          (actor.IsLeader || ledger.OccupiedCount <= 1);
        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "LeaveGameRequest", Applied: true, Code: "OK"),
            RoomStateChanged: cancelMatch,
            CancelMatchRequested: cancelMatch,
            CancelMatchReason: cancelMatch ? "PLAYER_LEFT_MATCH" : null);
    }

    private static MailboxProcessOutcome HandleKickMemberFromFireteam(
        SeatLedger ledger,
        SeatRecord actor,
        SubmittedMailboxEntry entry)
    {
        if (!actor.IsLeader)
        {
            return Reject(entry, "KickMemberFromFireteam", "LEADER_REQUIRED");
        }

        var targetXuidText = ForgePlayerCodec.DecodeKickMemberFromFireteam(entry.Body);
        if (!CoopTmsConstants.TryValidateXuid(targetXuidText, out var targetXuid, out _))
        {
            return Reject(entry, "KickMemberFromFireteam", "KICK_XUID_INVALID");
        }

        if (!ledger.CanKickByXuid(targetXuid, out var kickError))
        {
            return Reject(entry, "KickMemberFromFireteam", kickError);
        }

        return new MailboxProcessOutcome(
            new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
                [], "KickMemberFromFireteam", Applied: true, Code: "OK"),
            RoomStateChanged: true,
            KickTargetXuid: targetXuid);
    }

    private static MailboxProcessOutcome AcknowledgeBenign(SubmittedMailboxEntry entry, string? subject) =>
        new(new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
            [], subject, Applied: true, Code: "OK"), RoomStateChanged: false, IsBenign: true);

    private static MailboxProcessOutcome Reject(SubmittedMailboxEntry entry, string? subject, string code) =>
        new(new MailboxRequestReceipt(entry.Sequence, entry.ThreadId, entry.Method, entry.Path, entry.TypeName,
            [], subject, Applied: false, Code: code), RoomStateChanged: false);

    private bool TryValidateAndNormalizeCampaignState(
        byte[] rawCampaignBytes,
        ulong actorXuid,
        out byte[] effectiveBytes,
        out CampaignClientState decoded,
        out CampaignVariantOptions parsedOptions,
        out CoopTmsResumeIntent? activeResume,
        out string errorCode)
    {
        effectiveBytes = rawCampaignBytes;
        decoded = ForgeCampaignCodec.DecodeCampaignClientState(rawCampaignBytes);
        parsedOptions = new CampaignVariantOptions(1, 0u, false);
        activeResume = null;

        if (!CampaignCatalog.IsSupportedVariantDefinition(decoded.GameVariantDefinition))
        {
            errorCode = "CAMPAIGN_VARIANT_UNSUPPORTED";
            return false;
        }

        if (!CampaignCatalog.TryParseVariantOptions(decoded.GameVariantOptions, out parsedOptions))
        {
            errorCode = "CAMPAIGN_OPTIONS_INVALID";
            return false;
        }

        if (decoded.MissionId is { } missionId &&
            !CampaignCatalog.BuiltIn.TryResolveMissionEntry(missionId, out _))
        {
            errorCode = "CAMPAIGN_MISSION_INVALID";
            return false;
        }

        // Explicitly permit ActiveZoneSet == "" (native engine emits "zi":"" on co-op resume).
        if (decoded.CampaignSlotId is { } slotId)
        {
            if (slotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
            {
                errorCode = "CAMPAIGN_RESUME_SLOT_INVALID";
                return false;
            }

            if (!TryGetVerifiedResume(slotId, out var resume))
            {
                errorCode = "CAMPAIGN_RESUME_SLOT_NOT_VERIFIED";
                return false;
            }

            var actorXuidText = actorXuid.ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(resume.LeaderXuid, actorXuidText, StringComparison.Ordinal))
            {
                errorCode = "CAMPAIGN_RESUME_SLOT_MISMATCH";
                return false;
            }

            if (decoded.MissionId is { } requestedMission && requestedMission != resume.MissionId)
            {
                errorCode = "CAMPAIGN_RESUME_MISSION_MISMATCH";
                return false;
            }

            if (!string.IsNullOrEmpty(decoded.ActiveZoneSet) &&
                !string.IsNullOrEmpty(resume.ActiveZoneSet) &&
                !string.Equals(decoded.ActiveZoneSet, resume.ActiveZoneSet, StringComparison.OrdinalIgnoreCase))
            {
                errorCode = "CAMPAIGN_RESUME_ZONESET_MISMATCH";
                return false;
            }

            // Protect VerifiedResume: align options and slot header fields so lobby/DS defaults never overwrite them.
            activeResume = resume;
            parsedOptions = new CampaignVariantOptions(resume.Difficulty, resume.SkullMask, HasExplicitOptions: true);
            effectiveBytes = BuildResumeAlignedBytes(decoded, resume);
            decoded = ForgeCampaignCodec.DecodeCampaignClientState(effectiveBytes);
        }

        errorCode = string.Empty;
        return true;
    }

    private void ApplyVerifiedResumeAlignment(CampaignClientState state, CoopTmsResumeIntent resume)
    {
        var aligned = BuildResumeAlignedBytes(state, resume);
        CampaignSelectionBytes = aligned;
        CampaignSelectionRevision++;
    }

    private static byte[] BuildResumeAlignedBytes(CampaignClientState state, CoopTmsResumeIntent resume)
    {
        var aligned = new CampaignClientState
        {
            MissionId = resume.MissionId,
            GameVariantDefinition = state.GameVariantDefinition,
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(resume.Difficulty, resume.SkullMask),
            CampaignSlotId = (byte)resume.SlotId,
            ActiveZoneSet = string.IsNullOrEmpty(resume.ActiveZoneSet)
                ? (state.ActiveZoneSet ?? string.Empty)
                : resume.ActiveZoneSet,
            LevelOffset = resume.LevelOffset,
            SaveGameVersion = (uint)resume.SaveGameVersion,
            CoreSaveLocalOverride = state.CoreSaveLocalOverride ?? string.Empty,
        };
        return ForgeCampaignCodec.EncodeCampaignClientState(aligned);
    }

    private static int ReadInt32Layer1Field0(byte[] body, string errorMessage)
    {
        var layers = BondCompact.DecodeStruct(body);
        BondCompact.Require(layers.Count >= 2, "command inheritance required");
        var fields = GuidWire.Index(layers[1], [0], errorMessage);
        return GuidWire.Get(fields, 0, BondType.Int32, 0);
    }

    private static string ResolveCommandName(SubmittedMailboxEntry entry)
    {
        var typeName = UnqualifyTypeName(entry.TypeName);
        if (string.Equals(typeName, "JoinLobbyRequest", StringComparison.Ordinal))
        {
            return "JoinLobbyRequest";
        }

        if (entry.Body is { Length: > 0 } && TryReadBondSubject(entry.Body, out var subject))
        {
            return subject;
        }

        if (!string.IsNullOrWhiteSpace(typeName))
        {
            return typeName;
        }

        if (!string.IsNullOrWhiteSpace(entry.Path) &&
            (entry.Path.Contains("/join", StringComparison.OrdinalIgnoreCase) ||
             entry.Path.Contains("/players/", StringComparison.OrdinalIgnoreCase)))
        {
            return "JoinLobbyRequest";
        }

        return string.Empty;
    }

    private static string UnqualifyTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return string.Empty;
        }

        const string dotPrefix = "i343.NetProtocol.LobbyService.";
        const string cppPrefix = "i343::NetProtocol::LobbyService::";
        if (typeName.StartsWith(dotPrefix, StringComparison.Ordinal))
        {
            return typeName[dotPrefix.Length..];
        }

        if (typeName.StartsWith(cppPrefix, StringComparison.Ordinal))
        {
            return typeName[cppPrefix.Length..];
        }

        return typeName;
    }

    private static bool TryReadBondSubject(byte[] body, out string subject)
    {
        subject = string.Empty;
        try
        {
            var layers = BondCompact.DecodeStruct(body);
            if (layers.Count >= 2 && layers[0] is [{ Id: 0, Type: BondType.String, Value: byte[] raw }])
            {
                subject = WireText.Decode(raw);
                return !string.IsNullOrWhiteSpace(subject);
            }
        }
        catch (WireException)
        {
            // Not a two-layer subject-bearing LobbyMessage.
        }

        return false;
    }
}
