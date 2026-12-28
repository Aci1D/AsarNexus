using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class LaunchViewModel
{
    [RelayCommand]
    public void OpenResources() => navigate(NavSection.Resources);

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task RefreshEnvironmentAsync(CancellationToken ct = default)
    {
        if (supervisor is null) return;

        var reply = await supervisor.QueryEnvironmentAsync(
            LauncherEnvironmentRequestBuilder.Build(settingsStore.Current),
            launchIfMissing: true,
            ct).ConfigureAwait(true);

        if (!reply.Ok && reply.Error is { } error)
            PresentError(error);
    }

    [RelayCommand(CanExecute = nameof(CanStartCampaign), AllowConcurrentExecutions = false)]
    public async Task StartCampaignAsync(CancellationToken ct = default)
    {
        if (!CanStartCampaign || supervisor is null || string.IsNullOrWhiteSpace(ResolvedCacheRoot))
            return;

        IsLaunching = true;
        SyncFunctionAreaIfActive();
        functionArea.ReportProgress(StartCampaignActionLabel, isIndeterminate: true);
        try
        {
            var current = settingsStore.Current;
            var displayDraft = CaptureDisplayDraft();
            var launchRequest = new ForgeLaunchRequest(
                CacheRoot: ResolvedCacheRoot,
                Intent: LaunchIntentMode.MainMenu,
                Display: displayDraft.ToForgeDisplayOptions(),
                Spartans: current.SpartanDraft.Sanitize().ToForgeSpartanOptions(),
                PerfOverlay: displayDraft.ToForgePerfOverlayOptions());

            var reply = await supervisor.LaunchCampaignAsync(launchRequest, ct).ConfigureAwait(true);
            if (!reply.Ok && reply.Error is { } error)
                PresentError(error);
            else if (reply.Outcome != CommandOutcomeKind.AcceptedPending)
                functionArea.ReportCompleted();
        }
        catch (OperationCanceledException)
        {
            functionArea.ResetActivity();
        }
        finally
        {
            IsLaunching = false;
            SyncFunctionAreaIfActive();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task OpenSpartanDialogAsync(CancellationToken ct = default)
    {
        var dialogVm = new SpartanDialogViewModel(
            settingsStore.Current.SpartanDraft,
            CanApplyLiveOptions,
            localization);

        activeSpartanDialog = dialogVm;
        DialogResult result;
        try
        {
            result = await dialogService.ShowCustomAsync(
                new DialogRequest(
                    Title: localization["Launch.Spartan.Title"],
                    ContentViewModel: dialogVm,
                    PrimaryLabel: localization["Dialog.Apply"],
                    CancelLabel: localization["Dialog.Cancel"],
                    AllowEscapeDismiss: true,
                    AllowScrimDismiss: false),
                ct).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(activeSpartanDialog, dialogVm))
                activeSpartanDialog = null;
        }

        if (result.Outcome != DialogOutcome.Primary)
            return;

        var updatedDraft = dialogVm.ToDraft();
        settingsStore.Update(s => s with { SpartanDraft = updatedDraft });
        RefreshModalSummaries();

        if (CanApplyLiveOptions && supervisor is not null)
        {
            var reply = await supervisor.ApplyLiveOptionsAsync(
                new ForgeLiveOptions(Spartans: updatedDraft.ToForgeSpartanOptions()),
                ct).ConfigureAwait(true);

            if (!reply.Ok && reply.Error is { } error)
            {
                PresentError(error);
                return;
            }

            // C7: Only confirm applied when backend returns Ok && Applied
            if (reply.Ok && reply.Outcome == CommandOutcomeKind.Applied)
                snackbar.Show(localization["Launch.Spartan.AppliedLive"], SnackbarSeverity.Success);
            else
                snackbar.Show(localization["Launch.Spartan.SavedDraft"], SnackbarSeverity.Info);
        }
        else
        {
            snackbar.Show(localization[HasAnyForgeProcess ? "Launch.Options.SavedForBootstrap" : "Launch.Spartan.SavedDraft"],
                SnackbarSeverity.Info);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task OpenKeybindDialogAsync(CancellationToken ct = default)
    {
        var dialogVm = new KeybindDialogViewModel(workerClient, saveBackupDirectory, localization)
        {
            IsForgeRunning = HasAnyForgeProcess,
        };
        activeKeybindDialog = dialogVm;
        try
        {
            var initialRead = dialogVm.ReadAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                var modal = dialogService.ShowCustomAsync(
                    new DialogRequest(
                        Title: localization["Launch.Keybind.Title"],
                        ContentViewModel: dialogVm,
                        PrimaryLabel: localization["Dialog.Apply"],
                        CancelLabel: localization["Dialog.Cancel"],
                        AllowEscapeDismiss: true,
                        AllowScrimDismiss: false,
                        OnPrimaryAsync: () => dialogVm.ApplyAsync(ct)), ct);
                await initialRead;
                var result = await modal;
                if (result.Outcome != DialogOutcome.Primary) return;
                if (dialogVm.Conflicts.Length == 0) break;

                var confirmed = await dialogService.ShowConfirmAsync(
                    localization["Launch.Keybind.ConflictTitle"], dialogVm.FormatConflicts(),
                    localization["Launch.Keybind.Overwrite"], localization["Dialog.Cancel"], ct: ct);
                if (confirmed && await dialogVm.ApplyAsync(ct, overwrite: true)) break;
            }

            if (dialogVm.Saved)
                snackbar.Show(localization["Launch.Keybind.Applied"], SnackbarSeverity.Success);
        }
        finally
        {
            if (ReferenceEquals(activeKeybindDialog, dialogVm))
                activeKeybindDialog = null;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task OpenWgsSavesDialogAsync(CancellationToken ct = default)
    {
        var dialogVm = new WgsSavesDialogViewModel(
            workerClient,
            snackbar,
            saveBackupDirectory,
            HasAnyForgeProcess,
            ActiveCacheSnapshotId,
            localization,
            dispatch);

        activeWgsDialog = dialogVm;
        try
        {
            if (workerClient is not null)
                _ = dialogVm.RefreshAsync(ct);

            _ = await dialogService.ShowCustomAsync(
                new DialogRequest(
                    Title: localization["Launch.Wgs.Title"],
                    ContentViewModel: dialogVm,
                    CancelLabel: localization["Dialog.Close"],
                    AllowEscapeDismiss: true,
                    AllowScrimDismiss: false),
                ct).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(activeWgsDialog, dialogVm))
            {
                if (!dialogVm.IsRestoring)
                {
                    activeWgsDialog = null;
                }
                else
                {
                    System.ComponentModel.PropertyChangedEventHandler? onRestoreChanged = null;
                    onRestoreChanged = (_, args) =>
                    {
                        if (args.PropertyName == nameof(WgsSavesDialogViewModel.IsRestoring) && !dialogVm.IsRestoring)
                        {
                            dialogVm.PropertyChanged -= onRestoreChanged;
                            if (ReferenceEquals(activeWgsDialog, dialogVm))
                                activeWgsDialog = null;
                        }
                    };
                    dialogVm.PropertyChanged += onRestoreChanged;
                    if (!dialogVm.IsRestoring)
                    {
                        dialogVm.PropertyChanged -= onRestoreChanged;
                        if (ReferenceEquals(activeWgsDialog, dialogVm))
                            activeWgsDialog = null;
                    }
                }
            }
        }
    }

    private async Task ApplyPerfOverlayLiveAsync(ForgePerfOverlayMode mode)
    {
        if (supervisor is null || disposed)
            return;

        pendingPerfOverlayMode = mode;
        if (perfOverlayApplyInFlight)
            return;

        perfOverlayApplyInFlight = true;
        try
        {
            while (pendingPerfOverlayMode is { } nextMode && !disposed && CanApplyLiveOptions && supervisor is not null)
            {
                pendingPerfOverlayMode = null;
                var reply = await supervisor.ApplyLiveOptionsAsync(
                    new ForgeLiveOptions(PerfOverlay: new ForgePerfOverlayOptions(nextMode, "F4"))).ConfigureAwait(true);
                if (!reply.Ok && reply.Error is { } error && pendingPerfOverlayMode is null)
                    PresentError(error);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            perfOverlayApplyInFlight = false;
            pendingPerfOverlayMode = null;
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
}
