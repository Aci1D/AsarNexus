using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.VirtualLan;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class CoopViewModel
{
    private readonly IVirtualLanService? virtualLan;
    private CoopNetworkDraft? savedManualNetworkDraft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVlanJoinCodeInput))]
    [NotifyCanExecuteChangedFor(nameof(JoinVlanCommand))]
    public partial string VlanJoinCodeInput { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVlanCustomRelayNodes))]
    [NotifyPropertyChangedFor(nameof(VlanRelaySummary))]
    public partial string VlanCustomRelayNodes { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsVlanRelayExpanderOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVlanActive))]
    [NotifyPropertyChangedFor(nameof(IsVlanStopped))]
    [NotifyPropertyChangedFor(nameof(IsVlanHostActive))]
    [NotifyPropertyChangedFor(nameof(IsVlanGuestActive))]
    [NotifyPropertyChangedFor(nameof(ShowVlanCard))]
    [NotifyPropertyChangedFor(nameof(ShowVlanSetupControls))]
    [NotifyPropertyChangedFor(nameof(ShowVlanHostWaitingRoom))]
    [NotifyPropertyChangedFor(nameof(ShowVlanHostCodeReady))]
    [NotifyPropertyChangedFor(nameof(VlanStatusText))]
    [NotifyPropertyChangedFor(nameof(VlanEndpointSummary))]
    [NotifyPropertyChangedFor(nameof(HasVlanEndpointSummary))]
    [NotifyPropertyChangedFor(nameof(VlanErrorText))]
    [NotifyPropertyChangedFor(nameof(HasVlanError))]
    [NotifyCanExecuteChangedFor(nameof(StartHostVlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinVlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopVlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyVlanJoinCodeCommand))]
    public partial VirtualLanSnapshot VlanSnapshot { get; private set; } = VirtualLanSnapshot.CreateInitial(runtimeInstalled: false);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VlanErrorText))]
    [NotifyPropertyChangedFor(nameof(HasVlanError))]
    public partial string? VlanLocalValidationError { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartHostVlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinVlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopVlanCommand))]
    public partial bool IsVlanBusy { get; private set; }

    public bool IsVlanActive => VlanSnapshot.IsActive;
    public bool IsVlanStopped => !VlanSnapshot.IsActive;
    public bool IsVlanHostActive => VlanSnapshot.Role == VirtualLanRole.Host && VlanSnapshot.IsActive;
    public bool IsVlanGuestActive => VlanSnapshot.Role == VirtualLanRole.Guest && VlanSnapshot.State == VirtualLanState.Connected;
    public bool HasVlanJoinCodeInput => !string.IsNullOrWhiteSpace(VlanJoinCodeInput);
    public bool HasVlanCustomRelayNodes => !string.IsNullOrWhiteSpace(VlanCustomRelayNodes);
    public bool ShowVlanCard => !IsInActiveRoom || IsVlanActive;
    public bool ShowVlanSetupControls => !IsVlanActive && !IsInActiveRoom;
    public bool ShowVlanHostWaitingRoom => VlanSnapshot.Role == VirtualLanRole.Host && VlanSnapshot.State == VirtualLanState.Connected && !HasActiveInviteUri;
    public bool ShowVlanHostCodeReady => VlanSnapshot.Role == VirtualLanRole.Host && VlanSnapshot.State == VirtualLanState.Connected && HasActiveInviteUri;

    public string VlanStatusText => FormatVlanStatus(VlanSnapshot);

    public string VlanEndpointSummary =>
        !string.IsNullOrWhiteSpace(VlanSnapshot.ForwardedTcpEndpoint)
            ? localization.Format("Coop.Vlan.EndpointSummary", VlanSnapshot.ForwardedTcpEndpoint)
            : string.Empty;

    public bool HasVlanEndpointSummary => IsVlanActive && !string.IsNullOrWhiteSpace(VlanSnapshot.ForwardedTcpEndpoint);

    public string VlanRelaySummary
    {
        get
        {
            var (valid, _) = EasyTierConfigBuilder.ParsePeerList(VlanCustomRelayNodes);
            if (valid.Count > 0)
                return localization.Format("Coop.Vlan.Advanced.SummaryCustom", valid.Count);
            return VirtualLanDefaults.DefaultRelayPeers.Count > 0
                ? localization["Coop.Vlan.Advanced.SummaryDefault"]
                : localization["Coop.Vlan.Advanced.SummaryUnset"];
        }
    }

    public string? VlanErrorText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(VlanLocalValidationError))
                return VlanLocalValidationError;
            if (!string.IsNullOrWhiteSpace(VlanSnapshot.ErrorCode))
                return ErrorMapper.Map(VlanSnapshot.ErrorCode, VlanSnapshot.ErrorMessage, VlanSnapshot.DiagnosticDetail, localization).Title;
            return null;
        }
    }

    public bool HasVlanError => !string.IsNullOrWhiteSpace(VlanErrorText);

    private bool CanStartHostVlan =>
        virtualLan is not null &&
        !IsVlanBusy &&
        !IsVlanActive &&
        !IsInActiveRoom &&
        !IsCleanupInProgress &&
        !IsBusy;

    private bool CanJoinVlan =>
        virtualLan is not null &&
        !IsVlanBusy &&
        !IsVlanActive &&
        !IsInActiveRoom &&
        !IsCleanupInProgress &&
        !IsBusy &&
        HasVlanJoinCodeInput;

    private bool CanStopVlan =>
        virtualLan is not null &&
        !IsVlanBusy &&
        IsVlanActive &&
        (!IsInActiveRoom || (!IsBusy && !IsCleanupInProgress));

    private bool CanCopyVlanJoinCode =>
        virtualLan is not null &&
        clipboard is not null &&
        ShowVlanHostCodeReady;

    private void InitializeVirtualLan()
    {
        VlanCustomRelayNodes = settingsStore.Current.VirtualLanDraft.Sanitize().CustomRelayNodes;
        if (virtualLan is not null)
        {
            VlanSnapshot = virtualLan.Snapshot;
            virtualLan.Changed += OnVirtualLanChanged;
        }
    }

    private void DisposeVirtualLan()
    {
        if (virtualLan is not null)
            virtualLan.Changed -= OnVirtualLanChanged;
    }

    partial void OnVlanJoinCodeInputChanged(string value)
    {
        _ = value;
        VlanLocalValidationError = null;
    }

    partial void OnVlanCustomRelayNodesChanged(string value)
    {
        VlanLocalValidationError = null;
        if (suppressDraftPersist)
            return;
        var draft = new VirtualLanDraft(value).Sanitize();
        settingsStore.Update(s => s with { VirtualLanDraft = draft });
    }

    [RelayCommand]
    public void ClearVlanJoinCode() => VlanJoinCodeInput = string.Empty;

    [RelayCommand]
    public void ClearVlanCustomRelayNodes() => VlanCustomRelayNodes = string.Empty;

    [RelayCommand(CanExecute = nameof(CanStartHostVlan), AllowConcurrentExecutions = false)]
    public async Task StartHostVlanAsync(CancellationToken ct = default)
    {
        if (virtualLan is null || !CanStartHostVlan)
            return;

        var (customPeers, invalidPeers) = EasyTierConfigBuilder.ParsePeerList(VlanCustomRelayNodes);
        if (invalidPeers.Count > 0)
        {
            IsVlanRelayExpanderOpen = true;
            var mapped = ErrorMapper.Map("VLAN_RELAY_INVALID", $"Invalid relay URI: {invalidPeers[0]}", localization: localization);
            VlanLocalValidationError = mapped.Title;
            snackbar.ShowError(mapped);
            return;
        }

        var effectiveRelays = customPeers.Count > 0 ? customPeers : VirtualLanDefaults.DefaultRelayPeers;
        if (effectiveRelays.Count == 0)
        {
            IsVlanRelayExpanderOpen = true;
            var mapped = ErrorMapper.Map("VLAN_RELAY_REQUIRED", "No relay node URI configured.", localization: localization);
            VlanLocalValidationError = mapped.Title;
            snackbar.ShowError(mapped);
            return;
        }

        VlanLocalValidationError = null;
        IsVlanBusy = true;
        var manualSnapshot = savedManualNetworkDraft ?? CaptureNetworkDraft();
        try
        {
            var endpoint = await virtualLan.StartHostAsync(
                new VirtualLanHostStartRequest(
                    HostTcpPort: manualSnapshot.ListenPort,
                    HostUdpPort: VirtualLanDefaults.DefaultCoopPort,
                    RelayPeers: effectiveRelays,
                    Hostname: PlayerDisplayName),
                ct).ConfigureAwait(true);

            savedManualNetworkDraft = manualSnapshot;
            ApplyTemporaryVlanDraft(endpoint, manualSnapshot);
            SyncVlanSnapshot();
        }
        catch (OperationCanceledException) { }
        catch (VirtualLanException ex)
        {
            if (ex.Code is "VLAN_RELAY_REQUIRED" or "VLAN_RELAY_INVALID" or "VLAN_RELAY_UNREACHABLE")
                IsVlanRelayExpanderOpen = true;
            PresentError(new ControlError(ex.Code, ex.Message, ex.Detail));
        }
        finally
        {
            IsVlanBusy = false;
            SyncVlanSnapshot();
        }
    }

    [RelayCommand(CanExecute = nameof(CanJoinVlan), AllowConcurrentExecutions = false)]
    public async Task JoinVlanAsync(CancellationToken ct = default)
    {
        if (virtualLan is null || !CanJoinVlan)
            return;

        var rawCode = VlanJoinCodeInput.Trim();
        try
        {
            _ = VirtualLanJoinCode.Parse(rawCode, clock());
        }
        catch (VirtualLanException ex)
        {
            var mapped = ErrorMapper.Map(ex.Code, ex.Message, ex.Detail, localization);
            VlanLocalValidationError = mapped.Title;
            snackbar.ShowError(mapped);
            return;
        }

        VlanLocalValidationError = null;
        IsVlanBusy = true;
        var previousInviteUri = JoinInviteUri;
        VirtualLanJoinResult? joinResult = null;
        try
        {
            joinResult = await virtualLan.JoinAsync(rawCode, ct).ConfigureAwait(true);
            JoinInviteUri = joinResult.CoopInviteUri;
            SyncVlanSnapshot();
        }
        catch (OperationCanceledException) { }
        catch (VirtualLanException ex)
        {
            PresentError(new ControlError(ex.Code, ex.Message, ex.Detail));
        }
        finally
        {
            IsVlanBusy = false;
            SyncVlanSnapshot();
        }

        if (joinResult is null || supervisor is null)
            return;

        var joined = false;
        try
        {
            joined = CanJoinStaging && await JoinStagingCoreAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            if (joined)
            {
                VlanJoinCodeInput = string.Empty;
            }
            else
            {
                JoinInviteUri = previousInviteUri;
                await StopVlanAfterRoomExitAsync().ConfigureAwait(true);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyVlanJoinCode), AllowConcurrentExecutions = false)]
    public async Task CopyVlanJoinCodeAsync(CancellationToken ct = default)
    {
        if (virtualLan is null || clipboard is null || !CanCopyVlanJoinCode || string.IsNullOrWhiteSpace(ActiveInviteUri))
            return;

        try
        {
            var code = virtualLan.BuildHostJoinCode(ActiveInviteUri);
            await clipboard.SetTextAsync(code, ct).ConfigureAwait(true);
            snackbar.Show(localization["Snackbar.Copied"], SnackbarSeverity.Success);
        }
        catch (VirtualLanException ex)
        {
            PresentError(new ControlError(ex.Code, ex.Message, ex.Detail));
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopVlan), AllowConcurrentExecutions = false)]
    public async Task StopVlanAsync(CancellationToken ct = default)
    {
        if (virtualLan is null || !CanStopVlan)
            return;

        if (IsInActiveRoom)
        {
            if (IsHostOwner)
            {
                await CloseRoomAsync(ct).ConfigureAwait(true);
                return;
            }
            if (IsLocalAgentJoined)
            {
                await LeaveRoomAsync(ct).ConfigureAwait(true);
                return;
            }
        }

        VlanLocalValidationError = null;
        IsVlanBusy = true;
        try
        {
            await virtualLan.StopAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            IsVlanBusy = false;
            RestoreManualNetworkDraftIfSaved();
            SyncVlanSnapshot();
        }
    }

    private async Task StopVlanAfterRoomExitAsync()
    {
        if (virtualLan is not { Snapshot.IsActive: true })
        {
            RestoreManualNetworkDraftIfSaved();
            return;
        }

        try
        {
            await virtualLan.StopAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch { }
        finally
        {
            RestoreManualNetworkDraftIfSaved();
            SyncVlanSnapshot();
        }
    }

    private CoopNetworkOptions ResolveEffectiveRoomNetwork(CoopNetworkDraft draft)
    {
        if (IsVlanHostActive &&
            !string.IsNullOrWhiteSpace(VlanSnapshot.ForwardedTcpEndpoint) &&
            !string.IsNullOrWhiteSpace(VlanSnapshot.ForwardedUdpEndpoint) &&
            VlanSnapshot.HostTcpPort is >= 1 and <= 65535)
        {
            var listen = string.Equals(draft.ListenAddress, "127.0.0.1", StringComparison.Ordinal)
                ? "127.0.0.1"
                : "0.0.0.0";
            return new CoopNetworkOptions(
                ListenAddress: listen,
                ListenPort: VlanSnapshot.HostTcpPort,
                AdvertisedTcpEndpoint: VlanSnapshot.ForwardedTcpEndpoint,
                AdvertisedUdpEndpoint: VlanSnapshot.ForwardedUdpEndpoint);
        }

        return draft.ToCoopNetworkOptions();
    }

    private void ApplyTemporaryVlanDraft(VirtualLanHostEndpoint endpoint, CoopNetworkDraft manualSnapshot)
    {
        var effectiveListen = string.Equals(manualSnapshot.ListenAddress, "127.0.0.1", StringComparison.Ordinal)
            ? "127.0.0.1"
            : "0.0.0.0";

        var prev = suppressDraftPersist;
        suppressDraftPersist = true;
        try
        {
            ListenAddress = effectiveListen;
            ListenPortText = endpoint.HostTcpPort.ToString(CultureInfo.InvariantCulture);
            UdpMatchesTcp = endpoint.UdpMatchesTcp;
            AdvertisedTcpEndpoint = endpoint.AdvertisedTcpEndpoint;
            AdvertisedUdpEndpoint = endpoint.AdvertisedUdpEndpoint;
            NetworkValidationError = null;
        }
        finally
        {
            suppressDraftPersist = prev;
        }
        SyncFunctionAreaIfActive();
    }

    private void RestoreManualNetworkDraftIfSaved()
    {
        if (savedManualNetworkDraft is not { } saved)
            return;

        savedManualNetworkDraft = null;
        var prev = suppressDraftPersist;
        suppressDraftPersist = true;
        try
        {
            ListenAddress = saved.ListenAddress;
            ListenPortText = saved.ListenPort.ToString(CultureInfo.InvariantCulture);
            UdpMatchesTcp = saved.UdpMatchesTcp;
            AdvertisedTcpEndpoint = saved.AdvertisedTcpEndpoint;
            AdvertisedUdpEndpoint = saved.UdpMatchesTcp ? saved.AdvertisedTcpEndpoint : saved.AdvertisedUdpEndpoint;
            NetworkValidationError = null;
        }
        finally
        {
            suppressDraftPersist = prev;
        }
        RefreshLocalAdapters();
        SyncFunctionAreaIfActive();
    }

    private bool TryPersistManualDraftPreservingVlanOverlay()
    {
        if (savedManualNetworkDraft is not { } saved)
            return false;

        var updatedManual = saved with
        {
            HostMode = HostMode,
            PlayerDisplayName = PlayerDisplayName.Trim(),
        };
        updatedManual = updatedManual.Sanitize();
        savedManualNetworkDraft = updatedManual;
        settingsStore.Update(s => s with { CoopNetworkDraft = updatedManual });
        return true;
    }

    private void OnVirtualLanChanged() => dispatch(() =>
    {
        if (disposed)
            return;
        SyncVlanSnapshot();
    });

    private void SyncVlanSnapshot()
    {
        if (virtualLan is not null)
            VlanSnapshot = virtualLan.Snapshot;
        if (!IsVlanHostActive && savedManualNetworkDraft is not null)
            RestoreManualNetworkDraftIfSaved();
        RefreshVlanRoomDerivedProperties();
    }

    private void RefreshVlanRoomDerivedProperties()
    {
        OnPropertyChanged(nameof(ShowVlanCard));
        OnPropertyChanged(nameof(ShowVlanSetupControls));
        OnPropertyChanged(nameof(ShowVlanHostWaitingRoom));
        OnPropertyChanged(nameof(ShowVlanHostCodeReady));
        OnPropertyChanged(nameof(VlanStatusText));
        OnPropertyChanged(nameof(VlanEndpointSummary));
        OnPropertyChanged(nameof(HasVlanEndpointSummary));
        OnPropertyChanged(nameof(VlanRelaySummary));
        OnPropertyChanged(nameof(VlanErrorText));
        OnPropertyChanged(nameof(HasVlanError));
        StartHostVlanCommand.NotifyCanExecuteChanged();
        JoinVlanCommand.NotifyCanExecuteChanged();
        StopVlanCommand.NotifyCanExecuteChanged();
        CopyVlanJoinCodeCommand.NotifyCanExecuteChanged();
    }

    private string FormatVlanStatus(VirtualLanSnapshot snap) => snap.State switch
    {
        VirtualLanState.Starting => localization["Coop.Vlan.Status.Starting"],
        VirtualLanState.WaitingForHost => snap.Role == VirtualLanRole.Host
            ? localization["Coop.Vlan.Status.WaitingRelay"]
            : localization["Coop.Vlan.Status.WaitingHost"],
        VirtualLanState.Stopping => localization["Coop.Vlan.Status.Stopping"],
        VirtualLanState.Faulted => localization["Coop.Vlan.Status.Faulted"],
        VirtualLanState.Connected when snap.Role == VirtualLanRole.Host => snap.RemotePeerCount > 0
            ? localization.Format("Coop.Vlan.Status.HostReadyPeers", snap.RemotePeerCount)
            : localization["Coop.Vlan.Status.HostReady"],
        VirtualLanState.Connected when snap.Role == VirtualLanRole.Guest => (snap.IsDirectP2p, snap.HostLatencyMs) switch
        {
            (true, { } rtt) => localization.Format("Coop.Vlan.Status.GuestDirectRtt", (int)Math.Round(rtt)),
            (true, null) => localization["Coop.Vlan.Status.GuestDirect"],
            _ => localization["Coop.Vlan.Status.GuestRelay"],
        },
        _ => localization["Coop.Vlan.Status.Stopped"],
    };
}
