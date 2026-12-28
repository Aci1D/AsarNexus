using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class CoopViewModel
{
    private WorkspaceSnapshot? lastWorkspaceSnapshot;

    public CoopNetworkDraft CaptureNetworkDraft()
    {
        var tcp = AdvertisedTcpEndpoint.Trim();
        var udp = UdpMatchesTcp ? tcp : AdvertisedUdpEndpoint.Trim();
        return new CoopNetworkDraft(
            AdvertisedTcpEndpoint: tcp,
            AdvertisedUdpEndpoint: udp,
            UdpMatchesTcp: UdpMatchesTcp,
            ListenAddress: string.IsNullOrWhiteSpace(ListenAddress) ? "0.0.0.0" : ListenAddress.Trim(),
            ListenPort: ListenPort,
            HostMode: HostMode,
            PlayerDisplayName: PlayerDisplayName.Trim()).Sanitize();
    }

    public void ApplyIncomingInvite(string inviteUri)
    {
        if (string.IsNullOrWhiteSpace(inviteUri)) return;
        JoinInviteUri = inviteUri.Trim();
    }

    /// <summary>Page-level Co-op primary &amp; secondary actions exclusively inside bottom-right FunctionArea.</summary>
    public void ApplyFunctionArea()
    {
        if (!IsInActiveRoom)
        {
            functionArea.ConfigurePageActions(
                primaryLabel: localization["Coop.Action.CreateRoom"],
                primaryIcon: MaterialIconKind.Plus,
                primaryCommand: CreateRoomCommand,
                disabledReason: CreateRoomDisabledReason);
            return;
        }

        if (ShowJoinSquadButton)
        {
            var secondary = new List<FunctionAreaAction>(2)
            {
                new(localization["Coop.Action.RetestNetwork"], MaterialIconKind.Refresh, RetestNetworkCommand),
                IsHostOwner
                    ? new(localization["Coop.Action.CloseRoom"], MaterialIconKind.StopCircleOutline, CloseRoomCommand, IsDestructive: true)
                    : new(localization["Coop.Action.LeaveRoom"], MaterialIconKind.Logout, LeaveRoomCommand, IsDestructive: true),
            };
            functionArea.ConfigurePageActions(
                primaryLabel: JoinSquadActionLabel,
                primaryIcon: MaterialIconKind.Play,
                primaryCommand: JoinLeaderSquadCommand,
                disabledReason: JoinSquadDisabledReason,
                secondaryActions: secondary);
            return;
        }

        IReadOnlyList<FunctionAreaAction>? idleSecondary = IsLocalAgentJoined && CurrentRoomPhase == CoopRoomPhase.OpenLobby
            ? [new FunctionAreaAction(localization["Coop.Action.RetestNetwork"], MaterialIconKind.Refresh, RetestNetworkCommand)]
            : null;

        if (IsHostOwner)
        {
            functionArea.ConfigurePageActions(
                primaryLabel: localization["Coop.Action.CloseRoom"],
                primaryIcon: MaterialIconKind.StopCircleOutline,
                primaryCommand: CloseRoomCommand,
                disabledReason: IsCleanupInProgress ? localization["Coop.Stage.CleaningUp"] : null,
                secondaryActions: idleSecondary);
            return;
        }

        functionArea.ConfigurePageActions(
            primaryLabel: localization["Coop.Action.LeaveRoom"],
            primaryIcon: MaterialIconKind.Logout,
            primaryCommand: LeaveRoomCommand,
            disabledReason: IsCleanupInProgress ? localization["Coop.Stage.CleaningUp"] : null,
            secondaryActions: idleSecondary);
    }

    public void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lastWorkspaceSnapshot = snapshot;

        var host = snapshot.Host;
        var agent = snapshot.Agent;
        var hostRoom = host?.Room is { Phase: not CoopRoomPhase.Stopped } hRoom ? hRoom : null;
        var joinedRoom = agent?.JoinedRoom is { Phase: not CoopRoomPhase.Stopped } aRoom ? aRoom : null;
        var projectedRoom = hostRoom ?? joinedRoom;

        var campaign = agent?.Environment?.Campaign;
        ActiveCacheRoot = campaign is { Ready: true } ? campaign.Root : null;

        IsHostOwner = hostRoom is not null;
        IsLocalAgentJoined = joinedRoom is not null;
        IsCleanupInProgress =
            host is { CleanupInProgress: true } ||
            agent is { CleanupInProgress: true } ||
            projectedRoom is { Phase: CoopRoomPhase.Stopping };

        ActiveRoom = projectedRoom;
        ActiveInviteUri = host?.ActiveInviteUri ?? projectedRoom?.ActiveInviteUri;
        ActiveAdvertisedTcpEndpoint = projectedRoom?.AdvertisedTcpEndpoint ?? host?.Network?.AdvertisedTcpEndpoint ?? string.Empty;
        ActiveAdvertisedUdpEndpoint = projectedRoom?.AdvertisedUdpEndpoint ?? host?.Network?.AdvertisedUdpEndpoint ?? string.Empty;

        UpdateStageBanner(projectedRoom?.Phase ?? CoopRoomPhase.Stopped, projectedRoom?.LeaderLobbyReady == true, IsCleanupInProgress);

        var localSeat = ResolveLocalSeat(projectedRoom, agent, IsHostOwner, IsLocalAgentJoined);
        IsLocalLeader = localSeat?.IsLeader == true;
        LocalSeatBundleReady = localSeat?.LocalBundleReady == true;
        LocalSeatUdpVerified = localSeat?.UdpVerified == true;
        LocalSeatForgeProcessBound = localSeat?.ForgeProcessBound == true;
        LocalSeatLifecycle = localSeat?.Lifecycle ?? CoopSeatLifecycle.Empty;

        UpdateSeatCards(projectedRoom);
        OnPropertyChanged(nameof(LeaderLobbyReady));
        OnPropertyChanged(nameof(LeaderLobbyBlockReason));
        OnPropertyChanged(nameof(ShowJoinSquadButton));
        OnPropertyChanged(nameof(CanJoinLeaderSquad));
        OnPropertyChanged(nameof(ShowJoinSquadBlockedHint));
        OnPropertyChanged(nameof(JoinSquadDisabledReason));
        OnPropertyChanged(nameof(JoinSquadActionLabel));
        JoinLeaderSquadCommand.NotifyCanExecuteChanged();
        RefreshVlanRoomDerivedProperties();

        SyncFunctionAreaIfActive();
    }

    private void LoadDraftFromSettings(CoopNetworkDraft rawDraft)
    {
        var draft = rawDraft.Sanitize();
        suppressDraftPersist = true;
        try
        {
            HostMode = draft.HostMode;
            PlayerDisplayName = draft.PlayerDisplayName;
            UdpMatchesTcp = draft.UdpMatchesTcp;
            AdvertisedTcpEndpoint = draft.AdvertisedTcpEndpoint;
            AdvertisedUdpEndpoint = draft.UdpMatchesTcp ? draft.AdvertisedTcpEndpoint : draft.AdvertisedUdpEndpoint;
            ListenAddress = draft.ListenAddress;
            ListenPortText = draft.ListenPort.ToString(CultureInfo.InvariantCulture);
        }
        finally { suppressDraftPersist = false; }
    }

    private void PersistNetworkDraft()
    {
        if (suppressDraftPersist) return;
        if (TryPersistManualDraftPreservingVlanOverlay()) return;
        var draft = CaptureNetworkDraft();
        settingsStore.Update(s => s with { CoopNetworkDraft = draft });
    }

    private void UpdateInvitePreview(string rawUri)
    {
        var trimmed = rawUri.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            HasInvitePreview = false;
            InvitePreviewEndpoint = null;
            InvitePreviewFingerprintPrefix = null;
            InvitePreviewFingerprintFull = null;
            InvitePreviewSummary = null;
            InvitePreviewError = null;
            return;
        }

        try
        {
            var now = clock();
            var parsed = CoopInviteWire.ParseInviteUri(trimmed, now);
            var expiresUtc = DateTimeOffset.FromUnixTimeSeconds(parsed.ExpiresUnixSeconds);
            var remaining = expiresUtc - now;
            var expiryFormatted = remaining.TotalMinutes >= 1
                ? localization.Format("Coop.Invite.ValidUntil", expiresUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture))
                : localization["Coop.Invite.Expired"];

            HasInvitePreview = true;
            InvitePreviewEndpoint = parsed.AdvertisedTcpEndpoint;
            InvitePreviewFingerprintFull = parsed.Fingerprint;
            InvitePreviewFingerprintPrefix = parsed.Fingerprint.Length >= 24
                ? $"{parsed.Fingerprint[..16]}…{parsed.Fingerprint[^8..]}"
                : parsed.Fingerprint;
            InvitePreviewSummary = expiryFormatted;
            InvitePreviewError = null;
        }
        catch (CoopInviteWireException ex)
        {
            HasInvitePreview = false;
            InvitePreviewEndpoint = null;
            InvitePreviewFingerprintPrefix = null;
            InvitePreviewFingerprintFull = null;
            InvitePreviewSummary = null;
            var mapped = ErrorMapper.Map(ex.Code, ex.Message, localization: localization);
            InvitePreviewError = mapped.Title;
        }
    }

    private void UpdateStageBanner(CoopRoomPhase phase, bool leaderLobbyReady, bool cleanup)
    {
        if (cleanup)
        {
            CurrentStageBannerText = localization["Coop.Stage.CleaningUp"];
            return;
        }

        CurrentStageBannerText = phase switch
        {
            CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame => localization["Coop.Stage.InMatch"],
            CoopRoomPhase.OpenLobby when leaderLobbyReady => localization["Coop.Stage.LeaderLobbyReady"],
            _ => localization["Coop.Stage.OpenLobby"],
        };
    }

    private void UpdateSeatCards(CoopRoomView? room)
    {
        for (var slot = 0; slot < Seats.Count; slot++)
        {
            CoopSeatView? view = null;
            if (room is not null)
            {
                for (var i = 0; i < room.Seats.Count; i++)
                {
                    if (room.Seats[i].Slot == slot)
                    {
                        view = room.Seats[i];
                        break;
                    }
                }
            }

            Seats[slot].Apply(view, CurrentRoomPhase, IsHostOwner, IsCleanupInProgress, IsBusy, localization);
        }

        OccupancyText = string.Create(CultureInfo.InvariantCulture, $"{Seats.Count(static s => s.IsOccupied)}/{Seats.Count}");
    }

    private void RefreshSeatKickStates() => UpdateSeatCards(ActiveRoom);

    private CoopSeatView? ResolveLocalSeat(
        CoopRoomView? room,
        AgentSnapshot? agent,
        bool isHostOwner,
        bool isLocalAgentJoined)
    {
        if (room is null || !isLocalAgentJoined || room.Seats.Count == 0)
            return null;

        if (agent?.LocalSeatSlot is { } localSlot)
        {
            var bySlot = room.Seats.FirstOrDefault(s => s.Slot == localSlot);
            if (bySlot is not null) return bySlot;
        }

        if (isHostOwner)
        {
            var hostSeat = room.Seats.FirstOrDefault(static s => s.Slot == 0);
            if (hostSeat is not null) return hostSeat;
        }

        if (agent is { SignedInXuid: > 0 })
        {
            var byXuid = room.Seats.FirstOrDefault(s => s.VerifiedXuid == agent.SignedInXuid);
            if (byXuid is not null) return byXuid;
        }

        var candidateName = !string.IsNullOrWhiteSpace(activeJoinedDisplayName)
            ? activeJoinedDisplayName
            : PlayerDisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(candidateName))
        {
            var byName = room.Seats.FirstOrDefault(s =>
                string.Equals(s.DisplayName, candidateName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }

        var byLocalOrigin = room.Seats.FirstOrDefault(static s =>
            s.Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess);
        if (byLocalOrigin is not null) return byLocalOrigin;

        return room.Seats.Count == 1 ? room.Seats[0] : null;
    }

    private string? ResolveCacheRoot() =>
        !string.IsNullOrWhiteSpace(ActiveCacheRoot)
            ? ActiveCacheRoot
            : string.IsNullOrWhiteSpace(settingsStore.Current.ConverterPathsDraft.PcCacheOutputPath)
                ? null
                : settingsStore.Current.ConverterPathsDraft.PcCacheOutputPath.Trim();

    private static string ResolveEffectiveDisplayName(string raw)
    {
        var trimmed = raw.Trim();
        if (!string.IsNullOrEmpty(trimmed))
            return trimmed.Length > 32 ? trimmed[..32] : trimmed;
        var user = Environment.UserName?.Trim();
        return string.IsNullOrEmpty(user) ? "Spartan" : (user.Length > 32 ? user[..32] : user);
    }

    private void SyncFunctionAreaIfActive()
    {
        var activeCmd = functionArea.PrimaryActionCommand;
        if (ReferenceEquals(activeCmd, CreateRoomCommand) ||
            ReferenceEquals(activeCmd, JoinLeaderSquadCommand) ||
            ReferenceEquals(activeCmd, CloseRoomCommand) ||
            ReferenceEquals(activeCmd, LeaveRoomCommand))
        {
            ApplyFunctionArea();
        }
    }

    private void PresentError(ControlError error)
    {
        if (presentError is not null)
        {
            presentError(error);
            return;
        }

        var mapped = ErrorMapper.Map(error, localization);
        functionArea.ReportError(mapped);
        snackbar.ShowError(mapped);
    }

    private void OnWorkerRunningChanged(bool running) => dispatch(() =>
    {
        if (disposed) return;
        OnPropertyChanged(nameof(CanJoinLeaderSquad));
        OnPropertyChanged(nameof(ShowJoinSquadBlockedHint));
        OnPropertyChanged(nameof(JoinSquadDisabledReason));
        OnPropertyChanged(nameof(CreateRoomDisabledReason));
        CreateRoomCommand.NotifyCanExecuteChanged();
        JoinStagingCommand.NotifyCanExecuteChanged();
        JoinLeaderSquadCommand.NotifyCanExecuteChanged();
        SyncFunctionAreaIfActive();
    });

    private void OnServerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (disposed || e.PropertyName != nameof(ServerRuntimeViewModel.IsBootAcceptanceRunning))
            return;
        OnPropertyChanged(nameof(CreateRoomDisabledReason));
        CreateRoomCommand.NotifyCanExecuteChanged();
        SyncFunctionAreaIfActive();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        UpdateStageBanner(CurrentRoomPhase, LeaderLobbyReady, IsCleanupInProgress);
        UpdateSeatCards(ActiveRoom);
        UpdateInvitePreview(JoinInviteUri);
        OnPropertyChanged(nameof(JoinSquadActionLabel));
        OnPropertyChanged(nameof(JoinSquadDisabledReason));
        OnPropertyChanged(nameof(CreateRoomDisabledReason));
        RefreshVlanRoomDerivedProperties();
        SyncFunctionAreaIfActive();
    }

    private static IReadOnlyList<string> EnumerateLocalUnicastIpv4Addresses()
    {
        var results = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var ipText = unicast.Address.ToString();
                    if (!EndpointTarget.TryParse($"{ipText}:1343", out _, out _))
                        continue;

                    if (!results.Contains(ipText, StringComparer.Ordinal))
                        results.Add(ipText);
                }
            }
        }
        catch (NetworkInformationException) { }
        return results;
    }
}
