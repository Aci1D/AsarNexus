using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class CoopViewModel
{
    private bool CanCreateRoom =>
        supervisor is not null &&
        workerClient is not { IsRunning: true } &&
        !IsInActiveRoom &&
        !IsCleanupInProgress &&
        !IsBusy &&
        !Server.IsBootAcceptanceRunning;

    public string? CreateRoomDisabledReason
    {
        get
        {
            if (CanCreateRoom) return string.IsNullOrWhiteSpace(NetworkValidationError) ? null : NetworkValidationError;
            if (IsCleanupInProgress) return localization["Coop.Stage.CleaningUp"];
            if (workerClient is { IsRunning: true }) return localization["Error.WorkerBusy.Title"];
            if (IsBusy || Server.IsBootAcceptanceRunning) return localization["Capsule.Working"];
            return null;
        }
    }

    private bool CanJoinStaging =>
        supervisor is not null &&
        workerClient is not { IsRunning: true } &&
        !IsInActiveRoom &&
        !IsCleanupInProgress &&
        !IsBusy &&
        HasInvitePreview;

    private bool CanCopyInvite => HasActiveInviteUri && clipboard is not null;
    private bool CanRotateInvite => supervisor is not null && IsHostOwner && IsInActiveRoom && !IsCleanupInProgress && !IsBusy;
    private bool CanRetestNetwork => supervisor is not null && IsLocalAgentJoined && !IsCleanupInProgress && !IsBusy && CurrentRoomPhase == CoopRoomPhase.OpenLobby;
    private bool CanLeaveRoom => supervisor is not null && IsLocalAgentJoined && !IsCleanupInProgress && !IsBusy;
    private bool CanCloseRoom => supervisor is not null && IsHostOwner && IsInActiveRoom && !IsCleanupInProgress && !IsBusy;

    [RelayCommand]
    public void OpenResources() => navigate(NavSection.Resources);

    [RelayCommand]
    public void SelectHostMode(CoopHostMode mode) => HostMode = mode;

    [RelayCommand]
    public void ToggleLoopbackListen() => UseLoopbackListenOnly = !UseLoopbackListenOnly;

    [RelayCommand]
    public void RefreshLocalAdapters()
    {
        var port = ListenPort;
        var ips = localIpProvider();
        var items = new List<LocalIpQuickFillItem>(ips.Count);
        foreach (var ip in ips)
        {
            var endpoint = string.Create(CultureInfo.InvariantCulture, $"{ip}:{port}");
            items.Add(new LocalIpQuickFillItem(ip, endpoint, new RelayCommand(() => AdvertisedTcpEndpoint = endpoint)));
        }
        LocalAdapterItems = items;
    }

    [RelayCommand]
    public void ClearInviteUri() => JoinInviteUri = string.Empty;

    [RelayCommand(CanExecute = nameof(CanCreateRoom), AllowConcurrentExecutions = false)]
    public async Task CreateRoomAsync(CancellationToken ct = default)
    {
        if (!CanCreateRoom || supervisor is null) return;

        if (UseLoopbackListenOnly && string.IsNullOrWhiteSpace(AdvertisedTcpEndpoint))
            AdvertisedTcpEndpoint = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{ListenPort}");

        if (string.IsNullOrWhiteSpace(AdvertisedTcpEndpoint) ||
            (!UdpMatchesTcp && string.IsNullOrWhiteSpace(AdvertisedUdpEndpoint)))
        {
            var requiredMessage = localization["Coop.Disabled.EndpointRequired"];
            NetworkValidationError = requiredMessage;
            snackbar.Show(requiredMessage, SnackbarSeverity.Warning);
            SyncFunctionAreaIfActive();
            return;
        }

        var draft = CaptureNetworkDraft();
        var network = ResolveEffectiveRoomNetwork(draft);
        if (!CoopNetworkValidator.Validate(network, out var field, out var errorCode))
        {
            var mapped = ErrorMapper.Map(errorCode, $"Invalid field '{field}'.", localization: localization);
            NetworkValidationError = mapped.Title;
            snackbar.ShowError(mapped);
            SyncFunctionAreaIfActive();
            return;
        }

        if (draft.HostMode == CoopHostMode.LocalHostLeader &&
            !string.Equals(network.ListenAddress, "0.0.0.0", StringComparison.Ordinal) &&
            !string.Equals(network.ListenAddress, "127.0.0.1", StringComparison.Ordinal))
        {
            var message = localization["Coop.Validation.LocalLeaderLoopbackListen"];
            NetworkValidationError = message;
            snackbar.Show(message, SnackbarSeverity.Error);
            SyncFunctionAreaIfActive();
            return;
        }

        NetworkValidationError = null;
        IsBusy = true;
        functionArea.ReportProgress(localization["Coop.Action.CreateRoom"], isIndeterminate: true);
        var hostStarted = false;
        try
        {
            var serverSelection = LauncherEnvironmentRequestBuilder.BuildServerSelection(settingsStore.Current);

            var roomOptions = new CoopRoomOptions(
                Network: network,
                DsRuntimeRoot: serverSelection.RuntimeRoot,
                OverlayProgramSource: serverSelection.OverlayProgramSource,
                OverlayUnpackedProgramRoot: serverSelection.OverlayUnpackedProgramRoot,
                OverlayX1SourceRoot: serverSelection.OverlayX1SourceRoot,
                LocalLeaderHosted: draft.HostMode == CoopHostMode.LocalHostLeader,
                ReusableInvite: true);

            var startReply = await supervisor.StartHostAsync(roomOptions, ct).ConfigureAwait(true);
            if (!startReply.Ok)
            {
                PresentError(startReply.Error ?? new ControlError("START_HOST_FAILED", "Failed to start co-op host room."));
                return;
            }
            hostStarted = true;

            if (draft.HostMode == CoopHostMode.LocalHostLeader)
            {
                if (string.IsNullOrWhiteSpace(startReply.LocalBootstrapSecret))
                {
                    try { _ = await supervisor.StopHostAsync(CancellationToken.None).ConfigureAwait(true); }
                    catch { }
                    PresentError(new ControlError("LOCAL_BOOTSTRAP_MISSING", "Host did not return a one-time local bootstrap secret."));
                    return;
                }

                var connectHost = string.Equals(network.ListenAddress, "0.0.0.0", StringComparison.Ordinal)
                    ? "127.0.0.1"
                    : network.ListenAddress;
                var localEndpoint = string.Create(CultureInfo.InvariantCulture, $"{connectHost}:{network.ListenPort}");
                var displayName = ResolveEffectiveDisplayName(draft.PlayerDisplayName);
                activeJoinedDisplayName = displayName;

                var settings = settingsStore.Current;
                var joinReply = await supervisor.JoinCoopRoomAsync(
                    new CoopJoinRequest(
                        DisplayName: displayName,
                        InviteUri: startReply.Host?.ActiveInviteUri,
                        LocalBootstrapSecret: startReply.LocalBootstrapSecret,
                        LocalHostEndpoint: localEndpoint,
                        RoomId: startReply.Host?.Room?.RoomId,
                        RoomGeneration: startReply.Host?.RoomGeneration,
                        CacheRoot: ResolveCacheRoot(),
                        Display: settings.LaunchDisplayDraft.Sanitize().ToForgeDisplayOptions(),
                        Spartans: settings.SpartanDraft.Sanitize().ToForgeSpartanOptions()),
                    ct).ConfigureAwait(true);

                if (!joinReply.Ok)
                {
                    try { _ = await supervisor.StopHostAsync(CancellationToken.None).ConfigureAwait(true); }
                    catch { }
                    PresentError(joinReply.Error ?? new ControlError("LOCAL_JOIN_FAILED", "Host started, but local leader failed to join Seat 0."));
                    return;
                }
            }

            functionArea.ReportCompleted();
        }
        catch (OperationCanceledException)
        {
            if (hostStarted && draft.HostMode == CoopHostMode.LocalHostLeader)
            {
                try { _ = await supervisor.StopHostAsync(CancellationToken.None).ConfigureAwait(true); }
                catch { }
            }
            functionArea.ResetActivity();
        }
        catch (Exception)
        {
            if (hostStarted && draft.HostMode == CoopHostMode.LocalHostLeader)
            {
                try { _ = await supervisor.StopHostAsync(CancellationToken.None).ConfigureAwait(true); }
                catch { }
            }
            functionArea.ResetActivity();
            throw;
        }
        finally
        {
            IsBusy = false;
            RefreshSeatKickStates();
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(CanExecute = nameof(CanJoinStaging), AllowConcurrentExecutions = false)]
    public Task JoinStagingAsync(CancellationToken ct = default) => JoinStagingCoreAsync(ct);

    private async Task<bool> JoinStagingCoreAsync(CancellationToken ct = default)
    {
        if (!CanJoinStaging || supervisor is null) return false;

        var uri = JoinInviteUri.Trim();
        try { _ = CoopInviteWire.ParseInviteUri(uri, clock()); }
        catch (CoopInviteWireException ex)
        {
            PresentError(new ControlError(ex.Code, ex.Message));
            return false;
        }

        IsBusy = true;
        functionArea.ReportProgress(localization["Coop.Action.JoinStaging"], isIndeterminate: true);
        try
        {
            var displayName = ResolveEffectiveDisplayName(PlayerDisplayName);
            activeJoinedDisplayName = displayName;
            var settings = settingsStore.Current;

            var reply = await supervisor.JoinCoopRoomAsync(
                new CoopJoinRequest(
                    DisplayName: displayName,
                    InviteUri: uri,
                    CacheRoot: ResolveCacheRoot(),
                    Display: settings.LaunchDisplayDraft.Sanitize().ToForgeDisplayOptions(),
                    Spartans: settings.SpartanDraft.Sanitize().ToForgeSpartanOptions()),
                ct).ConfigureAwait(true);

            if (!reply.Ok)
            {
                PresentError(reply.Error ?? new ControlError("COOP_JOIN_FAILED", "Failed to join staging lobby."));
                return false;
            }

            if (string.Equals(supervisor.Snapshot.PendingIncomingInviteUri?.Trim(), uri, StringComparison.Ordinal))
                supervisor.ClearPendingInvite();
            functionArea.ReportCompleted();
            return true;
        }
        catch (OperationCanceledException)
        {
            functionArea.ResetActivity();
            return false;
        }
        catch (Exception)
        {
            functionArea.ResetActivity();
            throw;
        }
        finally
        {
            IsBusy = false;
            RefreshSeatKickStates();
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyInvite), AllowConcurrentExecutions = false)]
    public async Task CopyInviteAsync(CancellationToken ct = default)
    {
        if (clipboard is null || string.IsNullOrWhiteSpace(ActiveInviteUri))
            return;

        await clipboard.SetTextAsync(ActiveInviteUri, ct).ConfigureAwait(true);
        snackbar.Show(localization["Snackbar.Copied"], SnackbarSeverity.Success);
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task CopyEndpointAsync(string? endpoint, CancellationToken ct = default)
    {
        if (clipboard is null || string.IsNullOrWhiteSpace(endpoint))
            return;

        await clipboard.SetTextAsync(endpoint.Trim(), ct).ConfigureAwait(true);
        snackbar.Show(localization["Snackbar.Copied"], SnackbarSeverity.Success);
    }

    [RelayCommand(CanExecute = nameof(CanRotateInvite), AllowConcurrentExecutions = false)]
    public async Task RotateInviteAsync(CancellationToken ct = default)
    {
        if (supervisor is null) return;

        IsBusy = true;
        try
        {
            var reply = await supervisor.RotateInviteAsync(ct).ConfigureAwait(true);
            if (!reply.Ok)
            {
                PresentError(reply.Error ?? new ControlError("ROTATE_INVITE_FAILED", "Failed to rotate invite link."));
                return;
            }
            snackbar.Show(localization["Coop.Invite.Rotated"], SnackbarSeverity.Success);
        }
        finally
        {
            IsBusy = false;
            RefreshSeatKickStates();
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetestNetwork), AllowConcurrentExecutions = false)]
    public async Task RetestNetworkAsync(CancellationToken ct = default)
    {
        if (supervisor is null) return;

        IsBusy = true;
        try
        {
            var reply = await supervisor.RetestCoopUdpAsync(ct).ConfigureAwait(true);

            if (!reply.Ok && reply.Error is { } error)
                PresentError(error);
        }
        finally
        {
            IsBusy = false;
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(CanExecute = nameof(CanJoinLeaderSquad), AllowConcurrentExecutions = false)]
    public async Task JoinLeaderSquadAsync(CancellationToken ct = default)
    {
        if (!CanJoinLeaderSquad || supervisor is null) return;

        var request = new ControlRequest($"join-squad-{Guid.NewGuid():N}", ControlCommands.JoinLeaderSquad,
            WaitForJoinCompletion: true);
        var listening = true;
        var cancel = new AsyncRelayCommand(async () =>
        {
            var reply = await supervisor.CancelAsync(DaemonRole.Agent, request.RequestId).ConfigureAwait(true);
            if (Volatile.Read(ref listening) && !reply.Ok && reply.Error is { } error)
            {
                functionArea.IsCancelling = false;
                snackbar.ShowError(ErrorMapper.Map(error, localization));
            }
        });

        void OnJoinPush(ControlPush push)
        {
            if (push.OperationRequestId != request.RequestId || push.Agent is not { OperationActive: true } agent ||
                push.EventKind is not ("OperationAccepted" or "OperationProgress" or "CancellationAccepted" or "CleanupStarted"))
                return;
            dispatch(() =>
            {
                if (!Volatile.Read(ref listening) || disposed)
                    return;
                var cleanup = agent.CleanupInProgress;
                functionArea.ReportProgress(
                    cleanup ? localization["Coop.Stage.CleaningUp"] : push.ProgressStage ?? agent.LastStage ?? JoinSquadActionLabel,
                    fraction: cleanup ? null : push.ProgressFraction,
                    canCancel: !cleanup, cancelCommand: cancel);
            });
        }

        IsBusy = true;
        functionArea.ReportProgress(JoinSquadActionLabel, isIndeterminate: true);
        supervisor.PushReceived += OnJoinPush;
        try
        {
            var reply = await supervisor.RequestAsync(DaemonRole.Agent, request, ct: ct).ConfigureAwait(true);
            if (reply.Error?.Code == "OPERATION_CANCELLED")
                functionArea.ReportCancelled();
            else if (!reply.Ok)
            {
                PresentError(reply.Error ?? new ControlError("JOIN_LEADER_SQUAD_FAILED", "Failed to enter game lobby."));
            }
            else if (reply.Outcome == CommandOutcomeKind.Applied)
                functionArea.ReportCompleted();
        }
        catch (OperationCanceledException)
        {
            functionArea.ResetActivity();
        }
        catch (Exception)
        {
            functionArea.ResetActivity();
            throw;
        }
        finally
        {
            Volatile.Write(ref listening, false);
            supervisor.PushReceived -= OnJoinPush;
            IsBusy = false;
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(CanExecute = nameof(CanLeaveRoom), AllowConcurrentExecutions = false)]
    public async Task LeaveRoomAsync(CancellationToken ct = default)
    {
        if (supervisor is null || IsBusy || isConfirmPending || !IsLocalAgentJoined) return;

        var inActiveMatch = IsStageInMatch;
        if (inActiveMatch)
        {
            var roomIdBeforeConfirm = ActiveRoom?.RoomId;
            isConfirmPending = true;
            bool confirmed;
            try
            {
                confirmed = await dialogService.ShowConfirmAsync(
                    localization["Coop.Action.LeaveRoom"],
                    localization["Coop.Leave.ConfirmInGame"],
                    localization["Coop.Action.LeaveRoom"],
                    localization["Dialog.Cancel"],
                    isDestructive: true,
                    ct).ConfigureAwait(true);
            }
            finally
            {
                isConfirmPending = false;
            }
            if (!confirmed || IsBusy || !IsLocalAgentJoined || ActiveRoom?.RoomId != roomIdBeforeConfirm)
                return;
        }

        IsBusy = true;
        try
        {
            var reply = await supervisor.LeaveCoopRoomAsync(forceLeaveActiveGame: inActiveMatch, ct).ConfigureAwait(true);
            if (!reply.Ok && reply.Error is { } error)
                PresentError(error);
            else if (reply.Ok)
                await StopVlanAfterRoomExitAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCloseRoom), AllowConcurrentExecutions = false)]
    public async Task CloseRoomAsync(CancellationToken ct = default)
    {
        if (supervisor is null || IsBusy || isConfirmPending || !IsHostOwner || !IsInActiveRoom) return;

        var occupiedRemote = ActiveRoom?.Seats.Any(static s => !s.IsLeader) == true;
        if (IsStageInMatch || occupiedRemote)
        {
            var roomIdBeforeConfirm = ActiveRoom?.RoomId;
            var confirmMessage = IsStageInMatch
                ? localization["Coop.Close.ConfirmInMatch"]
                : localization["Coop.Close.Confirm"];
            isConfirmPending = true;
            bool confirmed;
            try
            {
                confirmed = await dialogService.ShowConfirmAsync(
                    localization["Coop.Action.CloseRoom"],
                    confirmMessage,
                    localization["Coop.Action.CloseRoom"],
                    localization["Dialog.Cancel"],
                    isDestructive: true,
                    ct).ConfigureAwait(true);
            }
            finally
            {
                isConfirmPending = false;
            }
            if (!confirmed || IsBusy || !IsHostOwner || ActiveRoom?.RoomId != roomIdBeforeConfirm)
                return;
        }

        IsBusy = true;
        try
        {
            ControlError? leaveError = null;
            ControlReply stopReply;
            try
            {
                if (IsLocalAgentJoined)
                {
                    var leaveReply = await supervisor.LeaveCoopRoomAsync(forceLeaveActiveGame: IsStageInMatch, ct).ConfigureAwait(true);
                    leaveError = leaveReply.Error;
                }
            }
            finally
            {
                stopReply = await supervisor.StopHostAsync(ct).ConfigureAwait(true);
            }

            if ((stopReply.Error ?? leaveError) is { } error)
                PresentError(error);
            else
                await StopVlanAfterRoomExitAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
            SyncFunctionAreaIfActive();
        }
    }

    // D16: Truthful kick confirmation distinguishing VerifiedXuid != null (banned) vs null (Staging — rotate invite)
    private async Task KickSeatAsync(CoopSeatItemViewModel seat)
    {
        if (supervisor is null || IsBusy || isConfirmPending || !seat.CanKick)
            return;

        var targetSlot = seat.Slot;
        var targetXuid = seat.VerifiedXuid;
        var targetDisplayName = seat.DisplayName;
        var roomIdBeforeConfirm = ActiveRoom?.RoomId;

        var confirmMsg = targetXuid is > 0
            ? localization.Format("Coop.Kick.ConfirmVerified", targetDisplayName)
            : localization.Format("Coop.Kick.ConfirmUnverified", targetDisplayName);

        isConfirmPending = true;
        bool confirmed;
        try
        {
            confirmed = await dialogService.ShowConfirmAsync(
                localization["Coop.Action.Kick"],
                confirmMsg,
                localization["Coop.Action.Kick"],
                localization["Dialog.Cancel"],
                isDestructive: true).ConfigureAwait(true);
        }
        finally
        {
            isConfirmPending = false;
        }
        if (!confirmed || IsBusy || !IsHostOwner || ActiveRoom?.RoomId != roomIdBeforeConfirm)
            return;

        if (!seat.IsOccupied ||
            seat.IsLeader ||
            seat.Slot != targetSlot ||
            seat.VerifiedXuid != targetXuid ||
            !string.Equals(seat.DisplayName, targetDisplayName, StringComparison.Ordinal))
        {
            return;
        }

        IsBusy = true;
        RefreshSeatKickStates();
        try
        {
            var reply = await supervisor.KickMemberAsync(
                targetSlot: targetSlot,
                targetXuid: targetXuid?.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(true);
            if (!reply.Ok)
            {
                PresentError(reply.Error ?? new ControlError("KICK_FAILED", $"Failed to kick seat {targetSlot}."));
            }
        }
        finally
        {
            IsBusy = false;
            RefreshSeatKickStates();
            SyncFunctionAreaIfActive();
        }
    }
}
