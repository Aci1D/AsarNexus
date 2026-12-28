using System.Globalization;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;

namespace AsarNexus.Probe.Core.Agent;

/// <summary>
/// Pure Actor-private state and synchronous Bond reducer for <c>Party_Local</c> (<c>LocalStandby</c> scope).
/// Strictly owned by <see cref="ForgeAgentActor"/> via <see cref="CoopClientCoordinator"/>;
/// holds zero threads, zero timers, zero sockets, and zero second room ledgers.
/// Replaces stateless <c>BuildStandbyLobbySnapshot</c> hardcoding per Repairs-01 E-02 (§3.1 / §4.3).
/// </summary>
internal sealed class LocalLobbyState
{
    private byte[]? cachedSnapshotBytes;
    private uint cachedSnapshotRevision;

    internal Guid PartyGuid { get; private set; }
    internal ulong Xuid { get; private set; }
    internal ulong IdentityRevision { get; private set; }
    internal int LocalActivationNonce { get; private set; } = 1;
    internal uint LocalRevision { get; private set; }
    internal bool JoinObserved { get; private set; }
    internal bool LobbyInitialized { get; private set; }
    internal bool LeaveObserved { get; private set; }
    internal FireteamJoinabilityStatus Joinability { get; private set; } = FireteamJoinabilityStatus.OpenToFriends;
    internal int? FocusActivity { get; private set; }
    internal byte[]? CampaignSelectionBytes { get; private set; }
    internal ulong LastProcessedMailboxSeq { get; private set; }

    internal bool HasActiveParty => PartyGuid != Guid.Empty && Xuid != 0 && IdentityRevision != 0;

    internal void ResetAll()
    {
        PartyGuid = Guid.Empty;
        Xuid = 0;
        IdentityRevision = 0;
        LocalActivationNonce = 1;
        LocalRevision = 0;
        JoinObserved = false;
        LobbyInitialized = false;
        LeaveObserved = false;
        Joinability = FireteamJoinabilityStatus.OpenToFriends;
        FocusActivity = null;
        CampaignSelectionBytes = null;
        LastProcessedMailboxSeq = 0;
        cachedSnapshotBytes = null;
        cachedSnapshotRevision = 0;
    }

    /// <summary>
    /// Binds or switches <see cref="LocalLobbyState"/> to a verified process-owned <c>Party_Local</c>.
    /// Preserves state when called redundantly with the exact same <c>(partyGuid, xuid, identityRevision)</c>.
    /// </summary>
    internal bool BindLocalParty(Guid partyGuid, ulong xuid, ulong identityRevision, uint minimumRevision = 1)
    {
        if (partyGuid == Guid.Empty || xuid == 0 || identityRevision == 0)
            return false;

        if (PartyGuid == partyGuid && Xuid == xuid && IdentityRevision == identityRevision && LocalRevision > 0)
            return false;

        PartyGuid = partyGuid;
        Xuid = xuid;
        IdentityRevision = identityRevision;
        LocalActivationNonce = 1;
        LocalRevision = Math.Max(1u, minimumRevision);
        JoinObserved = false;
        LobbyInitialized = false;
        LeaveObserved = false;
        Joinability = FireteamJoinabilityStatus.OpenToFriends;
        FocusActivity = null;
        CampaignSelectionBytes = null;
        cachedSnapshotBytes = null;
        cachedSnapshotRevision = 0;
        return true;
    }

    internal (bool StateChanged, string? RejectedCode) ProcessMailboxEntry(SubmittedMailboxEntry entry)
    {
        if (!HasActiveParty)
            return (false, "LOCAL_PARTY_NOT_BOUND");

        if (entry.Sequence <= LastProcessedMailboxSeq && entry.Sequence > 0)
            return (false, null);

        if (entry.Sequence > LastProcessedMailboxSeq)
            LastProcessedMailboxSeq = entry.Sequence;

        var command = ResolveCommandName(entry);
        try
        {
            switch (command)
            {
                case "JoinLobbyRequest":
                    if (entry.Body is { Length: > 0 })
                        _ = ForgeJoinCodec.DecodeJoinRequest(entry.Body);
                    LeaveObserved = false;
                    if (!JoinObserved)
                    {
                        JoinObserved = true;
                        AdvanceRevision();
                        return (true, null);
                    }
                    return (false, null);

                case "InitializeLobby":
                {
                    var init = ForgeInitializeCodec.DecodeInitializeLobby(entry.Body);
                    var nextJoinability = Enum.IsDefined((FireteamJoinabilityStatus)init.InitialFireteamJoinabilityStatus)
                        ? (FireteamJoinabilityStatus)init.InitialFireteamJoinabilityStatus
                        : Joinability;
                    var changed = !JoinObserved || !LobbyInitialized || Joinability != nextJoinability;
                    LeaveObserved = false;
                    JoinObserved = true;
                    LobbyInitialized = true;
                    Joinability = nextJoinability;
                    if (changed) AdvanceRevision();
                    return (changed, null);
                }

                case "LocalPlayerInfo":
                    if (entry.Body is { Length: > 0 })
                        _ = ForgePlayerCodec.DecodeLocalPlayerInfo(entry.Body);
                    if (!JoinObserved)
                    {
                        JoinObserved = true;
                        AdvanceRevision();
                        return (true, null);
                    }
                    return (false, null);

                case "SetJoinability":
                case "UpdatedCurrentFireteamJoinabilityStatus":
                {
                    var raw = ReadInt32Layer1Field0(entry.Body);
                    if (raw < 0 || !Enum.IsDefined((FireteamJoinabilityStatus)raw))
                        return (false, "JOINABILITY_INVALID");
                    var next = (FireteamJoinabilityStatus)raw;
                    if (Joinability != next)
                    {
                        Joinability = next;
                        AdvanceRevision();
                        return (true, null);
                    }
                    return (false, null);
                }

                case "LobbyMenuActivityFocus":
                {
                    var focus = ReadInt32Layer1Field0(entry.Body);
                    if (FocusActivity != focus)
                    {
                        FocusActivity = focus;
                        AdvanceRevision();
                        return (true, null);
                    }
                    return (false, null);
                }

                case "UpdateCampaignUi":
                {
                    var rawCampaign = ForgeGameSessionCodec.DecodeUpdateCampaignUi(entry.Body);
                    _ = ForgeCampaignCodec.DecodeCampaignClientState(rawCampaign);
                    if (CampaignSelectionBytes is null || !CampaignSelectionBytes.AsSpan().SequenceEqual(rawCampaign))
                    {
                        CampaignSelectionBytes = rawCampaign.ToArray();
                        AdvanceRevision();
                        return (true, null);
                    }
                    return (false, null);
                }

                case "LeaveLobby":
                {
                    var changed = JoinObserved || LobbyInitialized || CampaignSelectionBytes is not null || !LeaveObserved;
                    JoinObserved = false;
                    LobbyInitialized = false;
                    LeaveObserved = true;
                    CampaignSelectionBytes = null;
                    if (changed) AdvanceRevision();
                    return (changed, null);
                }

                case "StartCampaign":
                    // E-02 §4.3: Never forge GameSessionGrainId or Starting on Party_Local without an active room/DS.
                    return (false, "LOCAL_ROOM_REQUIRED");

                default:
                    return (false, null);
            }
        }
        catch (WireException)
        {
            return (false, "WIRE_DECODE_FAILED");
        }
        catch (ArgumentException)
        {
            return (false, "WIRE_VALUE_INVALID");
        }
    }

    /// <summary>
    /// Pure snapshot projection for <see cref="CoopNativeFrames.CoopLobbyGrantScope.LocalStandby"/>.
    /// Guarantees idempotent byte identity for equal <see cref="LocalRevision"/> across 15s renewals.
    /// </summary>
    internal byte[] ProjectSnapshotBytes()
    {
        if (!HasActiveParty)
            throw new InvalidOperationException("Cannot project LocalStandby snapshot before Party_Local is bound.");

        if (cachedSnapshotBytes is not null && cachedSnapshotRevision == LocalRevision)
            return cachedSnapshotBytes;

        var xuidStr = Xuid.ToString(CultureInfo.InvariantCulture);
        var encoded = ForgeLobbyCodec.EncodeLobbySessionParameters(new LobbySessionParameters
        {
            Players =
            [
                new LobbyPlayerEntry(xuidStr, new GamePlayerOptions
                {
                    Xuid = xuidStr,
                    ProfileChangeCounter = 0,
                    MultiplayerTeam = 0,
                    SessionType = PlayerSessionType.None,
                }),
            ],
            SessionGameStartStatus = LobbyInitialized ? SessionGameStartStatus.Ready : SessionGameStartStatus.Init,
            LobbyActivityId = GuidWire.Zero,
            GameSessionGrainId = null,
            FireteamLeader = xuidStr,
            FireteamJoinabilityStatus = LobbyInitialized ? Joinability : FireteamJoinabilityStatus.OpenToFriends,
            CurrentActivity = CampaignSelectionBytes is not null ? LobbyMenuActivity.Campaign : LobbyMenuActivity.None,
            CampaignUiProperties = CampaignSelectionBytes is not null
                ? ForgeMatchCodec.NewCampaignUi(CampaignSelectionBytes, null)
                : null,
            // E-02 §4.3: Field 22 ArenaHoppers omitted until real JoinLobbyRequest is observed.
            ArenaHoppers = JoinObserved ? LocalHopperCatalog.For(PartyGuid) : null,
            // IDB-verified (Halo5Forge.exe 0x24311F0 <- 0x213EFA0 case 3): Field 39 (+592) solely gates
            // entering the native Co-op Campaign menu (0 hard-blocks with "thunderheadAtCapacity");
            // DS launch stays blocked in LocalStandby via StartCampaign -> LOCAL_ROOM_REQUIRED & GSG=null.
            IsThunderheadCampaignAllowed = true,
            LobbyActivationNonce = LocalActivationNonce,
        });

        cachedSnapshotBytes = encoded;
        cachedSnapshotRevision = LocalRevision;
        return encoded;
    }

    private void AdvanceRevision()
    {
        LocalRevision = CoopNativeFrames.RequireValidAction27Revision((long)LocalRevision + 1L);
        cachedSnapshotBytes = null;
        cachedSnapshotRevision = 0;
    }

    private static int ReadInt32Layer1Field0(byte[] body)
    {
        var layers = BondCompact.DecodeStruct(body);
        BondCompact.Require(layers.Count >= 2, "command inheritance required");
        var fields = GuidWire.Index(layers[1], [0], "unsupported local lobby field");
        return GuidWire.Get(fields, 0, BondType.Int32, 0);
    }

    internal static bool IsCampaignFocus(byte[] body)
    {
        try { return ReadInt32Layer1Field0(body) == (int)LobbyMenuActivity.Campaign; }
        catch (WireException) { return false; }
    }

    internal static string ResolveCommandName(SubmittedMailboxEntry entry)
    {
        var typeName = UnqualifyTypeName(entry.TypeName);
        if (string.Equals(typeName, "JoinLobbyRequest", StringComparison.Ordinal))
            return "JoinLobbyRequest";

        if (entry.Body is { Length: > 0 } && TryReadBondSubject(entry.Body, out var subject))
            return subject;

        if (!string.IsNullOrWhiteSpace(typeName))
            return typeName;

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
            return string.Empty;

        const string dotPrefix = "i343.NetProtocol.LobbyService.";
        const string cppPrefix = "i343::NetProtocol::LobbyService::";
        if (typeName.StartsWith(dotPrefix, StringComparison.Ordinal))
            return typeName[dotPrefix.Length..];
        if (typeName.StartsWith(cppPrefix, StringComparison.Ordinal))
            return typeName[cppPrefix.Length..];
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
        catch (WireException) { }
        return false;
    }
}
