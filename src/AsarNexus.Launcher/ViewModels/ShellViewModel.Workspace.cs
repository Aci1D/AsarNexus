using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class ShellViewModel
{
    public async Task RunColdStartupSequenceAsync(
        Action? onReadyForStartupInvite = null,
        CancellationToken ct = default)
    {
        if (supervisor is null || disposed)
            return;

        try
        {
            using var attachCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attachCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await supervisor.AttachExistingAsync(attachCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) { return; }
        catch (Exception) { }

        if (ct.IsCancellationRequested || disposed)
            return;

        onReadyForStartupInvite?.Invoke();
        await RefreshEnvironmentSilentlyAsync(launchIfMissing: true, ct).ConfigureAwait(false);
    }

    internal async Task RefreshEnvironmentSilentlyAsync(bool launchIfMissing, CancellationToken ct = default)
    {
        if (supervisor is null || disposed)
            return;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            _ = await supervisor.QueryEnvironmentAsync(
                LauncherEnvironmentRequestBuilder.Build(settingsStore?.Current),
                launchIfMissing,
                budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    public void RegisterAllPages(IFolderPickerService? folderPicker = null)
    {
        var effectiveSettings = settingsStore ?? (ownedFallbackSettings ??= new InMemorySettingsStore());

        var launchVm = new LaunchViewModel(
            supervisor: supervisor,
            settingsStore: effectiveSettings,
            workerClient: workerClient,
            dialogService: DialogService,
            functionArea: FunctionArea,
            snackbar: Snackbar,
            navigate: Navigate,
            localization: localization,
            dispatchToUi: dispatch,
            presentError: PresentError);

        var serverVm = new ServerRuntimeViewModel(
            supervisor: supervisor,
            settingsStore: effectiveSettings,
            functionArea: FunctionArea,
            snackbar: Snackbar,
            localization: localization,
            dispatchToUi: dispatch,
            workerClient: workerClient,
            presentError: PresentError,
            folderPicker: folderPicker);

        var converterVm = new ResourcesViewModel(
            workerClient: workerClient,
            supervisor: supervisor,
            settingsStore: effectiveSettings,
            folderPicker: folderPicker,
            functionArea: FunctionArea,
            snackbar: Snackbar,
            localization: localization,
            dispatchToUi: dispatch,
            dispatchProgressToUi: dispatchBackground,
            dialogService: DialogService,
            server: serverVm);

        var coopVm = new CoopViewModel(
            supervisor: supervisor,
            settingsStore: effectiveSettings,
            dialogService: DialogService,
            clipboard: clipboard,
            functionArea: FunctionArea,
            snackbar: Snackbar,
            navigate: Navigate,
            server: serverVm,
            localization: localization,
            dispatchToUi: dispatch,
            workerClient: workerClient,
            presentError: PresentError,
            virtualLan: virtualLan);

        var diagnosticsVm = new DiagnosticsViewModel(
            supervisor: supervisor,
            settingsStore: effectiveSettings,
            clipboard: clipboard,
            functionArea: FunctionArea,
            snackbar: Snackbar,
            localization: localization,
            dispatchToUi: dispatch,
            writeDiagnosticError: writeDiagnosticError);

        var aboutVm = new AboutViewModel(
            settingsStore: effectiveSettings,
            clipboard: clipboard,
            functionArea: FunctionArea,
            snackbar: Snackbar,
            localization: localization);

        RegisterPageViewModel(NavSection.Launch, launchVm);
        RegisterPageViewModel(NavSection.Resources, converterVm);
        RegisterPageViewModel(NavSection.Coop, coopVm);
        RegisterPageViewModel(NavSection.Diagnostics, diagnosticsVm);
        RegisterPageViewModel(NavSection.About, aboutVm);

        if (!aboutVm.IsVersionRecorded)
            Navigate(NavSection.About);
    }

    public void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Workspace = snapshot;
        UpdateEnvironmentStatus(snapshot);

        foreach (var page in pageViewModels.Values)
            ForwardWorkspaceToPage(page, snapshot);

        if (snapshot.HasInFlightCommand)
        {
            var stage = snapshot.Agent?.LastStage
                ?? snapshot.Agent?.Phase
                ?? snapshot.Host?.Phase
                ?? localization["Capsule.Working"];
            if (workerClient is not { IsRunning: true })
            {
                backendOwnedBusy = true;
                if (!FunctionArea.IsBusy)
                    FunctionArea.ReportProgress(stage, isIndeterminate: true);
            }
        }
        else if (backendOwnedBusy)
        {
            backendOwnedBusy = false;
            if (FunctionArea.IsBusy && workerClient is not { IsRunning: true })
                FunctionArea.ReportCompleted();
        }

        SurfaceNewBackendError(ref lastObservedAgentError, snapshot.Agent?.Revision ?? 0, snapshot.Agent?.LastError);
        SurfaceNewBackendError(ref lastObservedHostError, snapshot.Host?.Revision ?? 0, snapshot.Host?.LastError);
    }

    private void SurfaceNewBackendError(
        ref (ulong Revision, string Code, string Message)? lastObserved,
        ulong revision,
        ControlError? error)
    {
        if (error is null)
        {
            lastObserved = null;
            return;
        }

        var key = (revision, error.Code, error.Message);
        if (lastObserved is { } prev &&
            (prev == key ||
             (string.Equals(prev.Code, key.Code, StringComparison.Ordinal) &&
              string.Equals(prev.Message, key.Message, StringComparison.Ordinal))))
        {
            lastObserved = key;
            return;
        }

        lastObserved = key;
        DisplayError(error);
    }

    public void ShowControlMessage(string? value)
    {
        controlMessage = value;
        OnPropertyChanged(nameof(ControlMessage));
        OnPropertyChanged(nameof(HasControlMessage));
    }

    public void PresentError(ControlError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        writeDiagnosticError?.Invoke(error);
        DisplayError(error);
    }

    private void DisplayError(ControlError error)
    {
        var mapped = ErrorMapper.Map(error, localization);
        ShowControlMessage(ErrorMapper.IsCancelledCode(mapped.RawCode)
            ? mapped.Title
            : $"[{mapped.RawCode}] {mapped.FormatMessage(localization)}");
        FunctionArea.ReportError(mapped);

        Action? remediation = mapped.SuggestedActionKind switch
        {
            ErrorSuggestedActionKind.OpenResources => () => Navigate(NavSection.Resources),
            ErrorSuggestedActionKind.ViewCoopRoom or ErrorSuggestedActionKind.ReviewNetworkSettings => () => Navigate(NavSection.Coop),
            ErrorSuggestedActionKind.OpenDiagnostics => () => Navigate(NavSection.Diagnostics),
            ErrorSuggestedActionKind.CopyErrorCode when clipboard is not null => () =>
            {
                _ = clipboard.SetTextAsync(mapped.RawCode);
                Snackbar.Show(localization["Snackbar.Copied"], SnackbarSeverity.Success);
            },
            _ => null,
        };

        Snackbar.ShowError(mapped, remediation);
    }

    private async Task<ControlError?> StopIdleDaemonsGracefullyAsync(CancellationToken ct)
    {
        if (supervisor is null)
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var current = supervisor.Snapshot;
            if (current.HostLink == ChannelLinkState.Connected &&
                current.Host is { Phase: not "Stopped", OperationActive: false, CleanupInProgress: false } host &&
                (host.Room is null || host.Room.Phase == CoopRoomPhase.Stopped))
            {
                var error = await SendShutdownAsync(DaemonRole.Host).ConfigureAwait(false);
                if (error is not null) return error;
            }

            current = supervisor.Snapshot;
            if (current.AgentLink == ChannelLinkState.Connected &&
                current.Agent is { Phase: not "Stopped", OperationActive: false, CleanupInProgress: false } agent &&
                !agent.ActivePartyGuid.HasValue &&
                (agent.JoinedRoom is null || agent.JoinedRoom.Phase == CoopRoomPhase.Stopped))
            {
                // The Agent shutdown releases the session connection. Forge can stay open.
                return await SendShutdownAsync(DaemonRole.Agent).ConfigureAwait(false);
            }
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new ControlError("SHUTDOWN_UNCONFIRMED", "The idle backend did not confirm shutdown.");
        }

        async Task<ControlError?> SendShutdownAsync(DaemonRole role)
        {
            var reply = await supervisor.RequestAsync(role,
                new ControlRequest(Guid.NewGuid().ToString("N"), ControlCommands.Shutdown),
                launchIfMissing: false, timeout.Token).ConfigureAwait(false);
            var stopped = role == DaemonRole.Agent
                ? reply.Agent is { Phase: "Stopped", CleanupInProgress: false }
                : reply.Host is { Phase: "Stopped", CleanupInProgress: false };
            return reply is { Ok: true, Outcome: CommandOutcomeKind.Applied } && stopped
                ? null : reply.Error ?? new ControlError("SHUTDOWN_UNCONFIRMED", "The idle backend did not confirm shutdown.");
        }
    }

    private async Task FlushSettingsSafelyAsync(CancellationToken ct)
    {
        if (settingsStore is null)
            return;
        try { await settingsStore.FlushAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException) { }
    }

    private object? ResolvePageContent(NavSection section) =>
        pageViewModels.TryGetValue(section, out var registered) ? registered : null;

    private static void ForwardWorkspaceToPage(object pageViewModel, WorkspaceSnapshot snapshot)
    {
        switch (pageViewModel)
        {
            case LaunchViewModel launch:
                launch.ApplyWorkspace(snapshot);
                break;
            case CoopViewModel coop:
                coop.ApplyWorkspace(snapshot);
                break;
            case ResourcesViewModel converter:
                converter.ApplyWorkspace(snapshot);
                break;
            case DiagnosticsViewModel diagnostics:
                diagnostics.ApplyWorkspace(snapshot);
                break;
        }
    }

    private static void ApplyPageFunctionArea(object? pageViewModel)
    {
        switch (pageViewModel)
        {
            case LaunchViewModel launch:
                launch.ApplyFunctionArea();
                break;
            case CoopViewModel coop:
                coop.ApplyFunctionArea();
                break;
            case ResourcesViewModel converter:
                converter.ApplyFunctionArea();
                break;
            case DiagnosticsViewModel diagnostics:
                diagnostics.ApplyFunctionArea();
                break;
            case AboutViewModel about:
                about.ApplyFunctionArea();
                break;
        }
    }

    private void ApplySettingsToControllers()
    {
        if (settingsStore is null)
            return;

        var settings = settingsStore.Current;
        if (!string.IsNullOrWhiteSpace(settings.Language))
            localization.SetLanguageCode(settings.Language);

        themeState.ThemePreference = settings.ThemeMode;
        themeState.FollowSystemAccent = settings.FollowSystemAccent;
        if (LauncherSettings.TryParseSeedColor(settings.SeedColorHex, out var seed))
            themeState.SeedColor = seed;
    }

    private void UpdateEnvironmentStatus(WorkspaceSnapshot snapshot)
    {
        var summary = ShellEnvironmentEvaluator.Evaluate(snapshot, localization);
        EnvironmentStatusKind = summary.Kind;
        EnvironmentStatusLabel = summary.Label;
        EnvironmentStatusDetail = summary.Detail;

        var env = snapshot.Agent?.Environment;
        var checking = env is null && snapshot.AgentLink != ChannelLinkState.Faulted;
        IsForgeStatusChecking = checking;
        IsForgeInstalled = env?.Forge.Availability == PackageAvailability.Ready;
        IsLocalDsStatusChecking = checking;
        IsLocalDsInstalled = env?.LocalDs.Availability == PackageAvailability.Ready;
    }

    private static MaterialIconKind ResolveInstallIcon(bool installed, bool checking) =>
        checking
            ? MaterialIconKind.ProgressClock
            : installed
                ? MaterialIconKind.CheckCircleOutline
                : MaterialIconKind.CloseCircleOutline;

    private string ResolveInstallStatusText(bool installed, bool checking) =>
        checking
            ? localization["Shell.Env.StateChecking"]
            : installed
                ? localization["Shell.Env.StateInstalled"]
                : localization["Shell.Env.StateMissing"];

    private void OnSupervisorChanged()
    {
        if (disposed || supervisor is null)
            return;
        if (Interlocked.Exchange(ref workspaceSyncPending, 1) != 0)
            return;
        dispatch(() =>
        {
            Volatile.Write(ref workspaceSyncPending, 0);
            if (disposed || supervisor is null)
                return;
            ApplyWorkspace(supervisor.Snapshot);
        });
    }

    private void OnSupervisorPushReceived(ControlPush push)
    {
        if (disposed)
            return;
        if (string.IsNullOrWhiteSpace(push.ProgressStage) && !push.ProgressFraction.HasValue)
            return;

        dispatch(() =>
        {
            if (disposed || workerClient is { IsRunning: true } || !Workspace.HasInFlightCommand)
                return;

            var currentRevision = push.Agent is not null
                ? Workspace.Agent?.Revision ?? 0
                : Workspace.Host?.Revision ?? 0;
            if (push.Revision < currentRevision)
                return;

            backendOwnedBusy = true;
            FunctionArea.ReportProgress(
                stageTitle: push.ProgressStage ?? push.EventKind,
                stageDetail: push.Message,
                fraction: push.ProgressFraction,
                isIndeterminate: !push.ProgressFraction.HasValue);
        });
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(LanguageButtonLabel));
        OnPropertyChanged(nameof(AccentToggleTooltip));
        OnPropertyChanged(nameof(ThemeModeTooltip));
        UpdateEnvironmentStatus(Workspace);
        OnPropertyChanged(nameof(ForgeInstallStatusText));
        OnPropertyChanged(nameof(LocalDsInstallStatusText));
    }

    private void OnThemeChanged(object? sender, EventArgs e) =>
        dispatch(RefreshThemeProperties);

    private void RefreshThemeProperties()
    {
        OnPropertyChanged(nameof(FollowSystemAccent));
        OnPropertyChanged(nameof(AccentToggleIcon));
        OnPropertyChanged(nameof(AccentToggleTooltip));
        OnPropertyChanged(nameof(ThemePreference));
        OnPropertyChanged(nameof(ThemeModeIcon));
        OnPropertyChanged(nameof(ThemeModeTooltip));
    }
}
