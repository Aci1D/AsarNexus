using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.Theming;
using AsarNexus.Launcher.VirtualLan;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>
/// Root launcher shell ViewModel owning the 5-section navigation state, directional Shared Axis index,
/// header quick toggles (language / Windows accent / theme mode), environment chip,
/// close-window policy, incoming invite conflict routing, and overlay hosts.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore? settingsStore;
    private readonly IConversionWorkerClient? workerClient;
    private readonly IVirtualLanService? virtualLan;
    private readonly IAppThemeState themeState;
    private readonly Loc localization;
    private readonly IClipboardService? clipboard;
    private readonly Action<Action> dispatch;
    private readonly Action<Action> dispatchBackground;
    private readonly Action<ControlError>? writeDiagnosticError;
    private readonly Dictionary<NavSection, object> pageViewModels = new();
    private readonly SemaphoreSlim inviteGate = new(1, 1);

    private ISettingsStore? ownedFallbackSettings;
    private Action<string>? registeredCoopInviteHandler;
    private string? controlMessage;
    private (ulong Revision, string Code, string Message)? lastObservedAgentError;
    private (ulong Revision, string Code, string Message)? lastObservedHostError;
    private int workspaceSyncPending;
    private bool backendOwnedBusy;
    private bool workerExitUnconfirmed;
    private bool disposed;

    internal bool WorkerExitDetached { get; private set; }

    public ShellViewModel(
        IBackendSupervisor? supervisor = null,
        ISettingsStore? settingsStore = null,
        IConversionWorkerClient? workerClient = null,
        IAppThemeState? themeState = null,
        Loc? localization = null,
        IClipboardService? clipboard = null,
        Action<Action>? dispatchToUi = null,
        Action<Action>? dispatchBackgroundToUi = null,
        Action<ControlError>? writeDiagnosticError = null,
        IVirtualLanService? virtualLan = null)
    {
        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.workerClient = workerClient;
        this.virtualLan = virtualLan;
        this.themeState = themeState ?? new InMemoryAppThemeState();
        this.localization = localization ?? Loc.Instance;
        this.clipboard = clipboard;
        dispatch = dispatchToUi ?? (static action => action());
        dispatchBackground = dispatchBackgroundToUi ?? dispatch;
        this.writeDiagnosticError = writeDiagnosticError;

        FunctionArea = new FunctionAreaViewModel(this.localization);
        DialogHost = new DialogHostViewModel(this.localization, dispatch);
        Snackbar = new SnackbarViewModel(this.localization, dispatch);

        Workspace = supervisor?.Snapshot
            ?? new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null);

        SelectedSection = NavSection.Launch;
        PreviousSectionIndex = 0;
        IsTransitionForward = true;
        EnvironmentStatusKind = EnvironmentChipKind.Checking;
        EnvironmentStatusLabel = this.localization["Shell.Env.Checking"];
        EnvironmentStatusDetail = string.Empty;
        IsForgeStatusChecking = true;
        IsLocalDsStatusChecking = true;

        PageContent = ResolvePageContent(SelectedSection);

        ApplySettingsToControllers();
        RefreshThemeProperties();
        ApplyWorkspace(Workspace);

        this.localization.LanguageChanged += OnLanguageChanged;
        this.themeState.ThemeChanged += OnThemeChanged;

        if (this.supervisor is not null)
        {
            this.supervisor.Changed += OnSupervisorChanged;
            this.supervisor.PushReceived += OnSupervisorPushReceived;
        }
    }

    public FunctionAreaViewModel FunctionArea { get; }
    public DialogHostViewModel DialogHost { get; }
    public SnackbarViewModel Snackbar { get; }
    public IDialogService DialogService => DialogHost;
    public IBackendSupervisor? Supervisor => supervisor;
    public ISettingsStore? SettingsStore => settingsStore;
    public IConversionWorkerClient? WorkerClient => workerClient;

    public event Action<string>? IncomingInviteAccepted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSectionIndex))]
    [NotifyPropertyChangedFor(nameof(IsLaunchSelected))]
    [NotifyPropertyChangedFor(nameof(IsResourcesSelected))]
    [NotifyPropertyChangedFor(nameof(IsCoopSelected))]
    [NotifyPropertyChangedFor(nameof(IsDiagnosticsSelected))]
    [NotifyPropertyChangedFor(nameof(IsAboutSelected))]
    [NotifyPropertyChangedFor(nameof(IsDiagnosticsPage))]
    [NotifyPropertyChangedFor(nameof(HasPendingInvite))]
    public partial NavSection SelectedSection { get; set; }

    [ObservableProperty]
    public partial int PreviousSectionIndex { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransitionReversed))]
    public partial bool IsTransitionForward { get; private set; }

    [ObservableProperty]
    public partial object? PageContent { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingInvite))]
    [NotifyPropertyChangedFor(nameof(ControlMessage))]
    [NotifyPropertyChangedFor(nameof(HasControlMessage))]
    public partial WorkspaceSnapshot Workspace { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnvironmentStatusIcon))]
    [NotifyPropertyChangedFor(nameof(IsEnvReady))]
    [NotifyPropertyChangedFor(nameof(IsEnvWarning))]
    [NotifyPropertyChangedFor(nameof(IsEnvInfo))]
    public partial EnvironmentChipKind EnvironmentStatusKind { get; private set; }

    [ObservableProperty]
    public partial string EnvironmentStatusLabel { get; private set; }

    [ObservableProperty]
    public partial string EnvironmentStatusDetail { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsForgeMissing))]
    [NotifyPropertyChangedFor(nameof(ForgeInstallIcon))]
    [NotifyPropertyChangedFor(nameof(ForgeInstallStatusText))]
    public partial bool IsForgeInstalled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsForgeMissing))]
    [NotifyPropertyChangedFor(nameof(ForgeInstallIcon))]
    [NotifyPropertyChangedFor(nameof(ForgeInstallStatusText))]
    public partial bool IsForgeStatusChecking { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalDsMissing))]
    [NotifyPropertyChangedFor(nameof(LocalDsInstallIcon))]
    [NotifyPropertyChangedFor(nameof(LocalDsInstallStatusText))]
    public partial bool IsLocalDsInstalled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalDsMissing))]
    [NotifyPropertyChangedFor(nameof(LocalDsInstallIcon))]
    [NotifyPropertyChangedFor(nameof(LocalDsInstallStatusText))]
    public partial bool IsLocalDsStatusChecking { get; private set; }

    [ObservableProperty]
    public partial bool IsCloseApproved { get; private set; }

    [ObservableProperty]
    public partial bool IsCloseFlowActive { get; private set; }

    public int SelectedSectionIndex => (int)SelectedSection;
    public bool IsTransitionReversed => !IsTransitionForward;

    public bool IsLaunchSelected => SelectedSection == NavSection.Launch;
    public bool IsResourcesSelected => SelectedSection == NavSection.Resources;
    public bool IsCoopSelected => SelectedSection == NavSection.Coop;
    public bool IsDiagnosticsSelected => SelectedSection == NavSection.Diagnostics;
    public bool IsAboutSelected => SelectedSection == NavSection.About;
    public bool IsDiagnosticsPage => IsDiagnosticsSelected;

    public bool IsEnvReady => EnvironmentStatusKind == EnvironmentChipKind.ForgeReady;
    public bool IsEnvWarning => EnvironmentStatusKind == EnvironmentChipKind.NeedsSetup;
    public bool IsEnvInfo => EnvironmentStatusKind is EnvironmentChipKind.UnattendedHostReady or EnvironmentChipKind.ForgeInstalled;
    public MaterialIconKind EnvironmentStatusIcon => ShellEnvironmentEvaluator.ResolveIcon(EnvironmentStatusKind);

    public bool IsForgeMissing => !IsForgeInstalled && !IsForgeStatusChecking;
    public MaterialIconKind ForgeInstallIcon => ResolveInstallIcon(IsForgeInstalled, IsForgeStatusChecking);
    public string ForgeInstallStatusText => ResolveInstallStatusText(IsForgeInstalled, IsForgeStatusChecking);

    public bool IsLocalDsMissing => !IsLocalDsInstalled && !IsLocalDsStatusChecking;
    public MaterialIconKind LocalDsInstallIcon => ResolveInstallIcon(IsLocalDsInstalled, IsLocalDsStatusChecking);
    public string LocalDsInstallStatusText => ResolveInstallStatusText(IsLocalDsInstalled, IsLocalDsStatusChecking);

    public string LanguageButtonLabel => localization["Shell.Lang.Toggle"];
    public bool FollowSystemAccent => themeState.FollowSystemAccent;
    public MaterialIconKind AccentToggleIcon => FollowSystemAccent ? MaterialIconKind.Palette : MaterialIconKind.PaletteOutline;
    public string AccentToggleTooltip => FollowSystemAccent ? localization["Shell.Accent.FollowSystem"] : localization["Shell.Accent.Custom"];
    public ThemeModePreference ThemePreference => themeState.ThemePreference;

    public MaterialIconKind ThemeModeIcon => themeState.IsDarkTheme ? MaterialIconKind.WeatherNight : MaterialIconKind.WeatherSunny;

    public string ThemeModeTooltip => themeState.IsDarkTheme ? localization["Shell.Theme.Dark"] : localization["Shell.Theme.Light"];

    public bool HasPendingInvite => SelectedSection == NavSection.Coop && Workspace.PendingIncomingInviteUri is not null;
    public string? ControlMessage => controlMessage ?? Workspace.BannerError?.Message;
    public bool HasControlMessage => !string.IsNullOrWhiteSpace(ControlMessage);

    public void RegisterPageViewModel(NavSection section, object viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        if (pageViewModels.TryGetValue(section, out var existing) && !ReferenceEquals(existing, viewModel))
        {
            if (existing is CoopViewModel)
                DetachCoopInviteHandler();
            if (existing is IDisposable disposableExisting)
                disposableExisting.Dispose();
        }

        pageViewModels[section] = viewModel;

        if (viewModel is CoopViewModel coopVm)
        {
            DetachCoopInviteHandler();
            registeredCoopInviteHandler = coopVm.ApplyIncomingInvite;
            IncomingInviteAccepted += registeredCoopInviteHandler;
        }
        else if (viewModel is DiagnosticsViewModel diagVm)
        {
            diagVm.SetActive(SelectedSection == NavSection.Diagnostics);
        }

        ForwardWorkspaceToPage(viewModel, Workspace);
        if (SelectedSection == section)
        {
            PageContent = viewModel;
            ApplyPageFunctionArea(viewModel);
        }
    }

    public object? GetPageViewModel(NavSection section) =>
        pageViewModels.TryGetValue(section, out var vm) ? vm : null;

    public void Navigate(NavSection section)
    {
        if (SelectedSection == section)
            return;

        var oldIndex = (int)SelectedSection;
        var newIndex = (int)section;
        PreviousSectionIndex = oldIndex;
        IsTransitionForward = newIndex >= oldIndex;
        SelectedSection = section;
        if (pageViewModels.TryGetValue(NavSection.Diagnostics, out var diagPage) && diagPage is DiagnosticsViewModel diagVm)
            diagVm.SetActive(section == NavSection.Diagnostics);
        PageContent = ResolvePageContent(section);
        if (PageContent is ResourcesViewModel converter)
            converter.RefreshResourceStatus();
        ApplyPageFunctionArea(PageContent);
    }

    public void Navigate(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return;

        NavSection? parsed = target.Trim() switch
        {
            "Launch" or "Campaign" => NavSection.Launch,
            "Converter" => NavSection.Resources,
            "Coop" => NavSection.Coop,
            "Diagnostics" => NavSection.Diagnostics,
            "About" => NavSection.About,
            _ => null,
        };

        if (parsed is { } section)
            Navigate(section);
    }

    [RelayCommand]
    public void NavigateToSection(NavSection section) => Navigate(section);

    [RelayCommand]
    public void NavigateByName(string? target) => Navigate(target);

    [RelayCommand]
    public void ToggleLanguage()
    {
        localization.ToggleLanguage();
        settingsStore?.Update(s => s with { Language = localization.LanguageCode });
    }

    [RelayCommand]
    public void ToggleFollowSystemAccent()
    {
        themeState.FollowSystemAccent = !themeState.FollowSystemAccent;
        settingsStore?.Update(s => s with { FollowSystemAccent = themeState.FollowSystemAccent });
        RefreshThemeProperties();
    }

    [RelayCommand]
    public void CycleThemeMode()
    {
        themeState.CycleThemePreference();
        settingsStore?.Update(s => s with { ThemeMode = themeState.ThemePreference });
        RefreshThemeProperties();
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task ShowDiaryAsync()
    {
        if (DialogHost.IsOpen)
            return;

        await DialogHost.ShowCustomAsync(new DialogRequest(
            Title: "Osiris, Nexus.",
            ContentViewModel: new DiaryDialogViewModel(),
            AllowEscapeDismiss: true,
            AllowScrimDismiss: true)).ConfigureAwait(true);
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task ShowEnvironmentDetailsAsync()
    {
        var offerConverter = EnvironmentStatusKind is EnvironmentChipKind.NeedsSetup or EnvironmentChipKind.ForgeInstalled;
        var result = await DialogHost.ShowCustomAsync(new DialogRequest(
            Title: localization["Shell.Env.Title"],
            Message: EnvironmentStatusDetail,
            PrimaryLabel: offerConverter ? localization["Launch.Readiness.OpenConverter"] : localization["Dialog.Ok"],
            CancelLabel: offerConverter ? localization["Dialog.Close"] : null,
            AllowEscapeDismiss: true,
            AllowScrimDismiss: true)).ConfigureAwait(true);

        if (offerConverter && result.Outcome == DialogOutcome.Primary)
            Navigate(NavSection.Resources);
    }

    public CloseAction EvaluateImmediateClose()
    {
        if (IsWgsRestoreRunning() || workerClient is { IsRunning: true })
            return CloseAction.Ask;
        return ClosePolicyEvaluator.Evaluate(Workspace);
    }

    /// <summary>
    /// Executes the G1–G2 close policy:
    /// idle -> stop idle daemons + flush settings + close;
    /// WGS restore active -> wait-only modal (never force-cancel restore);
    /// conversion worker active -> cancelable 2-way modal;
    /// active co-op room/match -> 3-way modal (Stop / KeepBackground / Cancel).
    /// </summary>
    public async Task<bool> HandleWindowCloseRequestAsync(CancellationToken ct = default)
    {
        if (IsCloseApproved)
            return true;
        if (IsCloseFlowActive)
            return false;

        IsCloseFlowActive = true;
        try
        {
            var wgsRestoreActive = IsWgsRestoreRunning();
            var workerRunning = workerClient is { IsRunning: true };
            var hasCoopOrGameActivity = ClosePolicyEvaluator.Evaluate(Workspace) != CloseAction.ExitDetached;

            if (!wgsRestoreActive && !workerRunning && !hasCoopOrGameActivity)
            {
                var error = await StopIdleDaemonsGracefullyAsync(ct).ConfigureAwait(true);
                if (error is not null)
                {
                    PresentError(error);
                    return false;
                }
                if (virtualLan is { Snapshot.IsActive: true })
                {
                    try { await virtualLan.StopAsync(ct).ConfigureAwait(true); }
                    catch { }
                }
                await FlushSettingsSafelyAsync(ct).ConfigureAwait(true);
                IsCloseApproved = true;
                return true;
            }

            if (wgsRestoreActive)
            {
                if (DialogHost.ContentViewModel is WgsSavesDialogViewModel wgsDialog)
                    wgsDialog.StatusMessage = localization["Dialog.CloseWindow.WgsRestoreMessage"];
                Snackbar.Show(localization["Dialog.CloseWindow.WgsRestoreMessage"], SnackbarSeverity.Warning);
                return false;
            }

            if (DialogHost.IsSubmitting)
                return false;

            CloseChoice choice;
            if (workerRunning && !hasCoopOrGameActivity)
            {
                choice = await DialogHost.ShowCloseConfirmationAsync(
                    ct: ct,
                    title: localization["Dialog.CloseWindow.ConversionTitle"],
                    message: localization["Dialog.CloseWindow.ConversionMessage"],
                    stopLabel: localization["Dialog.CloseWindow.CancelAndExit"],
                    detachLabel: null,
                    cancelLabel: localization["Dialog.Back"],
                    includeDetach: workerExitUnconfirmed).ConfigureAwait(true);
            }
            else
            {
                var isMatchActive = IsActiveCoopMatch(Workspace);
                var vlanActive = virtualLan is { Snapshot.IsActive: true };
                choice = await DialogHost.ShowCloseConfirmationAsync(
                    ct: ct,
                    title: localization["Dialog.CloseWindow.Title"],
                    message: vlanActive
                        ? localization["Dialog.CloseWindow.VlanRoomMessage"]
                        : isMatchActive
                            ? localization["Dialog.CloseWindow.MatchMessage"]
                            : localization["Dialog.CloseWindow.RoomMessage"],
                    stopLabel: localization["Dialog.CloseWindow.StopAndExit"],
                    detachLabel: vlanActive ? null : localization["Dialog.CloseWindow.KeepBackground"],
                    cancelLabel: localization["Dialog.Cancel"],
                    includeDetach: !vlanActive).ConfigureAwait(true);
            }

            var action = ClosePolicyEvaluator.Evaluate(Workspace, choice);
            if (choice == CloseChoice.Cancel || action == CloseAction.KeepOpen)
                return false;

            var shouldStopWorker = workerClient is { IsRunning: true } && choice == CloseChoice.StopServices;
            if ((action == CloseAction.StopAndExitAfterCleanup && supervisor is not null) || shouldStopWorker)
            {
                DialogHost.ShowStoppingOverlay(
                    localization["Dialog.Stopping.Title"],
                    localization["Dialog.Stopping.Message"]);

                ControlError? error = null;
                try
                {
                    using var stopTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stopTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    if (shouldStopWorker && workerClient is not null)
                    {
                        workerExitUnconfirmed = !await workerClient.StopActiveWorkerAsync("window-closing", stopTimeout.Token)
                            .ConfigureAwait(true);
                        if (workerExitUnconfirmed)
                            error = new ControlError("SHUTDOWN_UNCONFIRMED", "The conversion worker has not confirmed exit.");
                    }
                    if (error is null)
                    {
                        if (action == CloseAction.StopAndExitAfterCleanup && supervisor is not null)
                            error = await supervisor.StopServicesAsync(stopTimeout.Token).ConfigureAwait(true);
                        else if (shouldStopWorker && !hasCoopOrGameActivity)
                            error = await StopIdleDaemonsGracefullyAsync(stopTimeout.Token).ConfigureAwait(true);
                    }
                    if (error is null && virtualLan is { Snapshot.IsActive: true })
                    {
                        try { await virtualLan.StopAsync(stopTimeout.Token).ConfigureAwait(true); }
                        catch { }
                    }
                }
                catch (OperationCanceledException)
                {
                    workerExitUnconfirmed = shouldStopWorker && workerClient is { IsRunning: true };
                    error = new ControlError("SHUTDOWN_UNCONFIRMED", "Backend cleanup has not yet been confirmed.");
                }
                finally
                {
                    DialogHost.DismissOverlay();
                }

                if (error is not null)
                {
                    PresentError(error);
                    return false;
                }
            }

            await FlushSettingsSafelyAsync(ct).ConfigureAwait(true);
            WorkerExitDetached = choice == CloseChoice.Detach && workerClient is { IsRunning: true };
            IsCloseApproved = true;
            return true;
        }
        finally
        {
            IsCloseFlowActive = false;
        }
    }

    public async Task HandleIncomingInviteAsync(string inviteUri, CancellationToken ct = default)
    {
        if (disposed || string.IsNullOrWhiteSpace(inviteUri))
            return;

        await inviteGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (disposed)
                return;

            if (supervisor is not null && !ReferenceEquals(Workspace, supervisor.Snapshot))
                ApplyWorkspace(supervisor.Snapshot);

            CoopInvite parsed;
            try
            {
                parsed = CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
            }
            catch (CoopInviteWireException ex)
            {
                PresentError(new ControlError(ex.Code, ex.Message));
                return;
            }

            if (IsWgsRestoreRunning())
            {
                if (DialogHost.ContentViewModel is WgsSavesDialogViewModel wgsDialog)
                    wgsDialog.StatusMessage = localization["Dialog.CloseWindow.WgsRestoreMessage"];
                Snackbar.Show(localization["Dialog.CloseWindow.WgsRestoreMessage"], SnackbarSeverity.Warning);
                return;
            }

            var activeRoom = Workspace.Host?.Room is { Phase: not CoopRoomPhase.Stopped } hostRoom
                ? hostRoom
                : Workspace.Agent?.JoinedRoom is { Phase: not CoopRoomPhase.Stopped } joinedRoom
                    ? joinedRoom
                    : null;

            if (activeRoom is not null && activeRoom.RoomId != parsed.RoomId)
            {
                if (DialogHost.IsOpen || DialogHost.IsSubmitting || IsWgsRestoreRunning())
                    return;

                var confirmed = await DialogHost.ShowInviteConflictAsync(
                    incomingEndpoint: parsed.AdvertisedTcpEndpoint,
                    currentSummary: activeRoom.AdvertisedTcpEndpoint,
                    ct).ConfigureAwait(true);

                if (!confirmed)
                {
                    supervisor?.ClearPendingInvite();
                    return;
                }

                if (supervisor is not null)
                {
                    if (Workspace.Agent?.JoinedRoom is { Phase: not CoopRoomPhase.Stopped })
                    {
                        var leaveReply = await supervisor.LeaveCoopRoomAsync(ct: ct).ConfigureAwait(true);
                        if (!leaveReply.Ok)
                        {
                            PresentError(leaveReply.Error ?? new ControlError("COOP_LEAVE_FAILED", "Failed to leave the current co-op room."));
                            return;
                        }
                    }

                    if (Workspace.Host?.Room is { Phase: not CoopRoomPhase.Stopped })
                    {
                        var stopReply = await supervisor.StopHostAsync(ct).ConfigureAwait(true);
                        if (!stopReply.Ok)
                        {
                            PresentError(stopReply.Error ?? new ControlError("STOP_HOST_FAILED", "Failed to close the current co-op room."));
                            return;
                        }
                    }
                }
            }

            try
            {
                supervisor?.RouteInvite(inviteUri);
            }
            catch (CoopInviteWireException ex)
            {
                PresentError(new ControlError(ex.Code, ex.Message));
                return;
            }

            Navigate(NavSection.Coop);
            Snackbar.Show(localization["Snackbar.InviteReceived"], SnackbarSeverity.Info);
            IncomingInviteAccepted?.Invoke(inviteUri);
        }
        finally
        {
            inviteGate.Release();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        DetachCoopInviteHandler();
        localization.LanguageChanged -= OnLanguageChanged;
        themeState.ThemeChanged -= OnThemeChanged;
        if (supervisor is not null)
        {
            supervisor.Changed -= OnSupervisorChanged;
            supervisor.PushReceived -= OnSupervisorPushReceived;
        }

        foreach (var page in pageViewModels.Values)
        {
            if (page is IDisposable disposablePage)
                disposablePage.Dispose();
        }
        pageViewModels.Clear();

        ownedFallbackSettings?.Dispose();
        ownedFallbackSettings = null;
        FunctionArea.Dispose();
        Snackbar.Dispose();
    }

    private bool IsWgsRestoreRunning() =>
        pageViewModels.TryGetValue(NavSection.Launch, out var page) &&
        page is LaunchViewModel { IsWgsRestoreActive: true };

    private static bool IsActiveCoopMatch(WorkspaceSnapshot snapshot)
    {
        var phase = snapshot.Host?.Room?.Phase ?? snapshot.Agent?.JoinedRoom?.Phase ?? CoopRoomPhase.Stopped;
        return phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame ||
               snapshot.Agent?.Phase is "InGame" or "MatchActive" ||
               snapshot.Host?.Phase is "StartingMatch" or "MatchActive" or "InGame";
    }

    private void DetachCoopInviteHandler()
    {
        if (registeredCoopInviteHandler is not null)
        {
            IncomingInviteAccepted -= registeredCoopInviteHandler;
            registeredCoopInviteHandler = null;
        }
    }
}
