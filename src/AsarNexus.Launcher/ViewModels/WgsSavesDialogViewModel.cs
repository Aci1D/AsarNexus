using System.Collections.ObjectModel;
using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Compiled-binding row for a discovered solo WGS save profile (slots 0..4 only).</summary>
public sealed record WgsLocationItemViewModel(string Id, string Path, string Summary, bool HasCampaign);

/// <summary>Compiled-binding row for an interrupted restore transaction awaiting safe rollback.</summary>
public sealed record WgsRecoveryItemViewModel(string Id, string LocationId, string SafetyBackupId, string State, string Summary);

/// <summary>
/// Compiled-binding backup card item inside <see cref="WgsSavesDialogViewModel"/> with inline
/// two-step restore/delete confirmation (never clobbering the outer single-overlay dialog host).
/// </summary>
public sealed partial class WgsBackupItemViewModel : ObservableObject
{
    public WgsBackupItemViewModel(
        BackupSummary summary,
        bool canMutate,
        Action<WgsBackupItemViewModel> beginRestore,
        Func<WgsBackupItemViewModel, Task> confirmRestore,
        Action<WgsBackupItemViewModel> beginDelete,
        Func<WgsBackupItemViewModel, Task> confirmDelete,
        Action<WgsBackupItemViewModel> cancelConfirm,
        Loc? localization = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var loc = localization ?? Loc.Instance;
        Id = summary.Id;
        Kind = summary.Kind;
        Label = string.IsNullOrWhiteSpace(summary.Label) ? summary.Id : summary.Label;
        TimestampText = summary.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
        SizeText = summary.Error is null
            ? FormatSize(loc, summary.Files, summary.Bytes)
            : summary.Error;
        IsValid = summary.Error is null && !string.Equals(summary.Kind, "LocalSettings", StringComparison.Ordinal);
        Error = summary.Error;

        BeginRestoreCommand = new RelayCommand(() => beginRestore(this), () => CanMutate && IsValid);
        ConfirmRestoreCommand = new AsyncRelayCommand(() => confirmRestore(this), () => CanMutate && IsValid);
        BeginDeleteCommand = new RelayCommand(() => beginDelete(this), () => CanMutate);
        ConfirmDeleteCommand = new AsyncRelayCommand(() => confirmDelete(this), () => CanMutate);
        CancelConfirmCommand = new RelayCommand(() => cancelConfirm(this));

        CanMutate = canMutate;
    }

    internal static string FormatSize(Loc loc, long files, long bytes) =>
        loc.Format("Launch.Wgs.SizeSummary", files, (bytes / 1048576d).ToString("F2", CultureInfo.InvariantCulture));

    public string Id { get; }
    public string Kind { get; }
    public string Label { get; }
    public string TimestampText { get; }
    public string SizeText { get; }
    public bool IsValid { get; }
    public string? Error { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDefaultActions))]
    public partial bool IsConfirmingRestore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDefaultActions))]
    public partial bool IsConfirmingDelete { get; set; }

    [ObservableProperty]
    public partial bool CanMutate { get; set; }

    public bool ShowDefaultActions => !IsConfirmingRestore && !IsConfirmingDelete;

    public IRelayCommand BeginRestoreCommand { get; }
    public IAsyncRelayCommand ConfirmRestoreCommand { get; }
    public IRelayCommand BeginDeleteCommand { get; }
    public IAsyncRelayCommand ConfirmDeleteCommand { get; }
    public IRelayCommand CancelConfirmCommand { get; }

    partial void OnCanMutateChanged(bool value)
    {
        BeginRestoreCommand.NotifyCanExecuteChanged();
        ConfirmRestoreCommand.NotifyCanExecuteChanged();
        BeginDeleteCommand.NotifyCanExecuteChanged();
        ConfirmDeleteCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>
/// Modal ViewModel for Solo WGS Save Manager (slots 0..4 ONLY — physically isolated from Co-op TMS slots 5..9).
/// All mutations execute via <see cref="IConversionWorkerClient"/> <c>wgs-saves</c> and are strictly disabled
/// while Halo 5: Forge is running.
/// </summary>
public sealed partial class WgsSavesDialogViewModel : ObservableObject
{
    private readonly IConversionWorkerClient? workerClient;
    private readonly SnackbarViewModel? snackbar;
    private readonly string backupDirectory;
    private readonly string? cacheSnapshotId;
    private readonly Loc localization;
    private readonly Action<Action> dispatch;

    public WgsSavesDialogViewModel(
        IConversionWorkerClient? workerClient,
        SnackbarViewModel? snackbar,
        string backupDirectory,
        bool isForgeRunning,
        string? cacheSnapshotId = null,
        Loc? localization = null,
        Action<Action>? dispatchToUi = null)
    {
        this.workerClient = workerClient;
        this.snackbar = snackbar;
        this.backupDirectory = backupDirectory;
        this.cacheSnapshotId = cacheSnapshotId;
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());

        Locations = [];
        Backups = [];
        PendingRecoveries = [];
        BackupNote = string.Empty;
        IsForgeRunning = isForgeRunning;

        Locations.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasLocations));
            OnPropertyChanged(nameof(HasMultipleLocations));
            CreateBackupCommand.NotifyCanExecuteChanged();
        };
        Backups.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBackups));
            OnPropertyChanged(nameof(IsEmptyBackups));
        };
        PendingRecoveries.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasPendingRecovery));
            RollbackPendingRecoveryCommand.NotifyCanExecuteChanged();
        };
    }

    public ObservableCollection<WgsLocationItemViewModel> Locations { get; }
    public ObservableCollection<WgsBackupItemViewModel> Backups { get; }
    public ObservableCollection<WgsRecoveryItemViewModel> PendingRecoveries { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMutateSaves))]
    [NotifyPropertyChangedFor(nameof(CanCreateBackup))]
    [NotifyPropertyChangedFor(nameof(CanRollbackPending))]
    [NotifyPropertyChangedFor(nameof(CanRefresh))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RollbackPendingRecoveryCommand))]
    public partial bool IsForgeRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMutateSaves))]
    [NotifyPropertyChangedFor(nameof(CanCreateBackup))]
    [NotifyPropertyChangedFor(nameof(CanRollbackPending))]
    [NotifyPropertyChangedFor(nameof(CanRefresh))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RollbackPendingRecoveryCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string BackupNote { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateBackupCommand))]
    public partial WgsLocationItemViewModel? SelectedLocation { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    public partial string? StatusMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorCode))]
    public partial string? ErrorCode { get; set; }

    [ObservableProperty]
    public partial bool IsRestoring { get; private set; }

    public bool HasLocations => Locations.Count > 0;
    public bool HasMultipleLocations => Locations.Count > 1;
    public bool HasBackups => Backups.Count > 0;
    public bool IsEmptyBackups => !IsBusy && Backups.Count == 0;
    public bool HasPendingRecovery => PendingRecoveries.Count > 0;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasErrorCode => !string.IsNullOrWhiteSpace(ErrorCode);

    public bool CanRefresh => !IsForgeRunning && !IsBusy && workerClient is { IsRunning: false };
    public bool CanMutateSaves => CanRefresh;
    public bool CanCreateBackup => CanMutateSaves && SelectedLocation is not null;
    public bool CanRollbackPending => CanMutateSaves && HasPendingRecovery;

    public void UpdateForgeRunning(bool running) => dispatch(() =>
    {
        IsForgeRunning = running;
        SyncRowMutationState();
    });

    public void NotifyWorkerStateChanged() => dispatch(() =>
    {
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanMutateSaves));
        OnPropertyChanged(nameof(CanCreateBackup));
        OnPropertyChanged(nameof(CanRollbackPending));
        RefreshCommand.NotifyCanExecuteChanged();
        CreateBackupCommand.NotifyCanExecuteChanged();
        RollbackPendingRecoveryCommand.NotifyCanExecuteChanged();
        SyncRowMutationState();
    });

    partial void OnIsForgeRunningChanged(bool value) => SyncRowMutationState();
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmptyBackups));
        SyncRowMutationState();
    }

    [RelayCommand(CanExecute = nameof(CanRefresh), AllowConcurrentExecutions = false)]
    public Task RefreshAsync(CancellationToken ct = default) =>
        ExecuteWgsAsync(
            new WgsSaveRequest(WgsSaveAction.List, backupDirectory, SaveLocationId: SelectedLocation?.Id),
            successToast: null,
            ct);

    [RelayCommand(CanExecute = nameof(CanCreateBackup), AllowConcurrentExecutions = false)]
    public async Task CreateBackupAsync(CancellationToken ct = default)
    {
        if (SelectedLocation is null)
            return;

        var note = string.IsNullOrWhiteSpace(BackupNote) ? null : BackupNote.Trim();
        var ok = await ExecuteWgsAsync(
            new WgsSaveRequest(
                WgsSaveAction.Backup,
                backupDirectory,
                SaveLocationId: SelectedLocation.Id,
                BackupLabel: note,
                CacheIdentity: cacheSnapshotId),
            successToast: localization["Launch.Wgs.BackupCreated"],
            ct).ConfigureAwait(true);

        if (ok)
            BackupNote = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanRollbackPending), AllowConcurrentExecutions = false)]
    public Task RollbackPendingRecoveryAsync(CancellationToken ct = default)
    {
        var first = PendingRecoveries.FirstOrDefault();
        return ExecuteWgsAsync(
            new WgsSaveRequest(
                WgsSaveAction.Recover,
                backupDirectory,
                SaveLocationId: SelectedLocation?.Id,
                RecoveryId: first?.Id),
            successToast: localization["Launch.Wgs.Recovered"],
            ct);
    }

    private void BeginRowRestore(WgsBackupItemViewModel target)
    {
        ClearRowConfirmations();
        target.IsConfirmingRestore = true;
    }

    private void BeginRowDelete(WgsBackupItemViewModel target)
    {
        ClearRowConfirmations();
        target.IsConfirmingDelete = true;
    }

    private void CancelRowConfirm(WgsBackupItemViewModel target)
    {
        target.IsConfirmingRestore = false;
        target.IsConfirmingDelete = false;
    }

    private Task ConfirmRowRestoreAsync(WgsBackupItemViewModel target)
    {
        target.IsConfirmingRestore = false;
        return ExecuteWgsAsync(
            new WgsSaveRequest(
                WgsSaveAction.Restore,
                backupDirectory,
                SaveLocationId: SelectedLocation?.Id,
                BackupId: target.Id),
            successToast: localization["Launch.Wgs.BackupRestored"],
            CancellationToken.None);
    }

    private Task ConfirmRowDeleteAsync(WgsBackupItemViewModel target)
    {
        target.IsConfirmingDelete = false;
        return ExecuteWgsAsync(
            new WgsSaveRequest(
                WgsSaveAction.Delete,
                backupDirectory,
                SaveLocationId: SelectedLocation?.Id,
                BackupId: target.Id),
            successToast: localization["Launch.Wgs.BackupDeleted"],
            CancellationToken.None);
    }

    private async Task<bool> ExecuteWgsAsync(WgsSaveRequest request, string? successToast, CancellationToken ct)
    {
        if (workerClient is null || IsForgeRunning || IsBusy)
            return false;

        ErrorMessage = null;
        ErrorCode = null;
        StatusMessage = null;
        IsBusy = true;
        var isRestoreOp = request.Action is WgsSaveAction.Restore or WgsSaveAction.Recover;
        if (isRestoreOp)
            IsRestoring = true;
        try
        {
            var reply = await workerClient.RunWgsSavesAsync(request, ct: ct).ConfigureAwait(true);
            if (!reply.Ok)
            {
                var error = reply.Error ?? new ControlError("WGS_SAVE_FAILED", reply.Message ?? "WGS save operation failed.");
                var mapped = ErrorMapper.Map(error, localization);
                StatusMessage = null;
                ErrorCode = mapped.RawCode;
                ErrorMessage = mapped.FormatMessage(localization);
                return false;
            }

            StatusMessage = null;
            if (reply.WgsSave is { } result)
                ApplyResult(result);

            if (!string.IsNullOrWhiteSpace(successToast))
            {
                if (!HasStatusMessage)
                    StatusMessage = successToast;
                snackbar?.Show(successToast, SnackbarSeverity.Success);
            }

            return true;
        }
        finally
        {
            if (isRestoreOp)
                IsRestoring = false;
            IsBusy = false;
        }
    }

    private void ApplyResult(WgsSaveResult result)
    {
        var previousSelectedId = SelectedLocation?.Id ?? result.SelectedLocationId;

        Locations.Clear();
        foreach (var loc in result.Locations)
        {
            var profileText = loc.Profiles.Length > 0 ? string.Join(", ", loc.Profiles) : loc.Id;
            var summary = localization.Format("Format.Detail", profileText,
                WgsBackupItemViewModel.FormatSize(localization, loc.Files, loc.Bytes));
            Locations.Add(new WgsLocationItemViewModel(loc.Id, loc.Path, summary, loc.HasCampaign));
        }

        SelectedLocation = Locations.FirstOrDefault(l => string.Equals(l.Id, previousSelectedId, StringComparison.OrdinalIgnoreCase))
            ?? Locations.FirstOrDefault(static l => l.HasCampaign)
            ?? Locations.FirstOrDefault();

        Backups.Clear();
        foreach (var backup in result.Backups)
        {
            Backups.Add(new WgsBackupItemViewModel(
                backup,
                CanMutateSaves,
                BeginRowRestore,
                ConfirmRowRestoreAsync,
                BeginRowDelete,
                ConfirmRowDeleteAsync,
                CancelRowConfirm,
                localization));
        }

        PendingRecoveries.Clear();
        foreach (var rec in result.Recovery)
        {
            var summary = localization.Format("Format.Detail",
                localization.Format("Launch.Wgs.SafetyBackup", rec.SafetyBackupId), rec.State);
            PendingRecoveries.Add(new WgsRecoveryItemViewModel(rec.Id, rec.LocationId, rec.SafetyBackupId, rec.State, summary));
        }

        if (result.DiscoveryErrors.Length > 0 && !HasError)
            StatusMessage = string.Join("; ", result.DiscoveryErrors);
    }

    private void ClearRowConfirmations()
    {
        foreach (var item in Backups)
        {
            item.IsConfirmingRestore = false;
            item.IsConfirmingDelete = false;
        }
    }

    private void SyncRowMutationState()
    {
        var canMutate = CanMutateSaves;
        foreach (var item in Backups)
            item.CanMutate = canMutate;
    }
}
