using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>
/// Single owner of the co-op LocalDS server selection (<see cref="CoopServerSettingsDraft"/>):
/// draft editing, selection-matched runtime readiness projection and boot acceptance.
/// Edited on the Resources page; the Co-op page consumes it read-only.
/// The Overlay X1 root is not edited here: it follows the Resources Halo 5 source
/// (<see cref="LauncherEnvironmentRequestBuilder.ResolveOverlayX1Root"/>).
/// </summary>
public sealed partial class ServerRuntimeViewModel : ObservableObject, IDisposable
{
    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore settingsStore;
    private readonly FunctionAreaViewModel functionArea;
    private readonly SnackbarViewModel snackbar;
    private readonly Loc localization;
    private readonly Action<Action> dispatch;
    private readonly IConversionWorkerClient? workerClient;
    private readonly Action<ControlError>? presentError;
    private readonly IFolderPickerService? folderPicker;

    private CancellationTokenSource? envProbeCts;
    private long envQueryGeneration;
    private long serverQuerySequence;
    private ForgeEnvironmentStatus? selectedServerEnvironment;
    private string? followedX1Root;
    private bool suppressDraftPersist;
    private bool disposed;

    public ServerRuntimeViewModel(
        IBackendSupervisor? supervisor,
        ISettingsStore settingsStore,
        FunctionAreaViewModel functionArea,
        SnackbarViewModel snackbar,
        Loc? localization = null,
        Action<Action>? dispatchToUi = null,
        IConversionWorkerClient? workerClient = null,
        Action<ControlError>? presentError = null,
        IFolderPickerService? folderPicker = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(functionArea);
        ArgumentNullException.ThrowIfNull(snackbar);

        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.functionArea = functionArea;
        this.snackbar = snackbar;
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        this.workerClient = workerClient;
        this.presentError = presentError;
        this.folderPicker = folderPicker;

        // Defaults must never be persisted over the saved draft; LoadDraftFromSettings re-enables persistence.
        suppressDraftPersist = true;
        ServerRuntimeRoot = string.Empty;
        OverlayUnpackedProgramRoot = string.Empty;
        ServerStatusDetail = this.localization["Coop.Server.Status.NotReady"];

        LoadDraftFromSettings(this.settingsStore.Current);
        ApplyWorkspace(this.supervisor?.Snapshot
            ?? new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null));

        this.localization.LanguageChanged += OnLanguageChanged;
        this.settingsStore.Changed += OnSettingsChanged;
        if (this.workerClient is not null)
            this.workerClient.RunningChanged += OnWorkerRunningChanged;
    }

    // ---- Draft (persisted to CoopServerSettingsDraft) ----

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunDsBootAcceptanceCommand))]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    public partial string ServerRuntimeRoot { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RuntimeUnpackedProgramRoot))]
    [NotifyPropertyChangedFor(nameof(IsWin32ProgramSource))]
    [NotifyPropertyChangedFor(nameof(IsStoreProgramSource))]
    public partial string OverlayUnpackedProgramRoot { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWin32ProgramSource))]
    [NotifyPropertyChangedFor(nameof(IsStoreProgramSource))]
    public partial OverlayProgramSource? SelectedProgramSource { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RuntimeUnpackedProgramRoot))]
    [NotifyPropertyChangedFor(nameof(IsWin32ProgramSource))]
    [NotifyPropertyChangedFor(nameof(IsStoreProgramSource))]
    public partial string? RuntimeUnpackedProgramRootOverride { get; private set; }

    public string RuntimeUnpackedProgramRoot
    {
        get => RuntimeUnpackedProgramRootOverride ?? OverlayUnpackedProgramRoot;
        set
        {
            var path = value?.Trim();
            var overrideRoot = string.IsNullOrEmpty(path) ||
                LauncherEnvironmentRequestBuilder.SamePath(path, OverlayUnpackedProgramRoot) ? null : path;
            if (RuntimeUnpackedProgramRootOverride == overrideRoot)
                OnPropertyChanged(nameof(RuntimeUnpackedProgramRoot));
            else
                RuntimeUnpackedProgramRootOverride = overrideRoot;
        }
    }

    // ---- Read-only projections ----

    [ObservableProperty] public partial string ServerStatusDetail { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    public partial bool IsDsRuntimeReady { get; private set; }

    [ObservableProperty] public partial string? ActiveDsRuntimeRoot { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastBootAcceptanceFailure))]
    public partial string? LastBootAcceptanceFailure { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    [NotifyCanExecuteChangedFor(nameof(RunDsBootAcceptanceCommand))]
    public partial bool IsBootAcceptanceRunning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    [NotifyPropertyChangedFor(nameof(ShowRoomLockNote))]
    [NotifyCanExecuteChangedFor(nameof(RunDsBootAcceptanceCommand))]
    public partial bool IsRoomActive { get; private set; }

    public bool IsEditable => !IsRoomActive && !IsBootAcceptanceRunning;
    public bool ShowRoomLockNote => IsRoomActive;
    public bool IsWin32ProgramSource => (SelectedProgramSource ??
        LauncherEnvironmentRequestBuilder.ResolveProgramSource(RuntimeUnpackedProgramRoot)) == OverlayProgramSource.UnpackedDirectory;
    public bool IsStoreProgramSource => !IsWin32ProgramSource;
    public bool HasLastBootAcceptanceFailure => LastBootAcceptanceFailure is not null;

    public string RuntimeAvailability
    {
        get
        {
            if (IsDsRuntimeReady)
                return ServerStatusDetail;

            var unavailable = localization["Converter.Status.Unavailable"];
            return selectedServerEnvironment?.LocalDsRuntime.Kind switch
            {
                DsRuntimeKind.Overlay => localization.Format("Format.Detail", unavailable, "Overlay"),
                DsRuntimeKind.Standalone => localization.Format("Format.Detail", unavailable, "Standalone"),
                _ => unavailable,
            };
        }
    }

    public MaterialIconKind StatusIcon => IsDsRuntimeReady
        ? MaterialIconKind.CheckCircleOutline
        : string.IsNullOrWhiteSpace(ServerRuntimeRoot) ? MaterialIconKind.MinusCircleOutline : MaterialIconKind.AlertCircleOutline;

    private bool CanRunDsBootAcceptance =>
        supervisor is not null &&
        workerClient is not { IsRunning: true } &&
        !IsRoomActive &&
        !IsBootAcceptanceRunning &&
        !string.IsNullOrWhiteSpace(ServerRuntimeRoot);

    [RelayCommand]
    public void SelectProgramSource(OverlayProgramSource source) => SelectedProgramSource = source;

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task BrowseRuntimeUnpackedProgramRootAsync()
    {
        if (folderPicker is null) return;
        var picked = await folderPicker.PickFolderAsync(localization["Coop.Server.RuntimeUnpackedRoot"], RuntimeUnpackedProgramRoot)
            .ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked)) RuntimeUnpackedProgramRoot = picked;
    }

    [RelayCommand]
    public void ClearRuntimeUnpackedProgramRoot() => RuntimeUnpackedProgramRoot = string.Empty;

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task BrowseServerRuntimeRootAsync()
    {
        if (folderPicker is null) return;
        var picked = await folderPicker.PickFolderAsync(localization["Coop.Server.RuntimeRoot"], ServerRuntimeRoot).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked)) ServerRuntimeRoot = picked;
    }

    [RelayCommand]
    public void ClearServerRuntimeRoot() => ServerRuntimeRoot = string.Empty;

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task BrowseOverlayUnpackedProgramRootAsync()
    {
        if (folderPicker is null) return;
        var picked = await folderPicker.PickFolderAsync(localization["Coop.Server.UnpackedRoot"], OverlayUnpackedProgramRoot).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked)) OverlayUnpackedProgramRoot = picked;
    }

    [RelayCommand]
    public void ClearOverlayUnpackedProgramRoot() => OverlayUnpackedProgramRoot = string.Empty;

    [RelayCommand]
    public Task RefreshServerEnvironmentAsync(CancellationToken ct = default) =>
        RefreshServerEnvironmentCoreAsync(ct);

    [RelayCommand(CanExecute = nameof(CanRunDsBootAcceptance), AllowConcurrentExecutions = false)]
    public async Task RunDsBootAcceptanceAsync(CancellationToken ct = default)
    {
        if (!CanRunDsBootAcceptance || supervisor is null) return;

        IsBootAcceptanceRunning = true;
        functionArea.ReportProgress(localization["Coop.Server.VerifyBoot"], isIndeterminate: true);
        try
        {
            var selection = LauncherEnvironmentRequestBuilder.BuildServerSelection(settingsStore.Current);
            var reply = await supervisor.RunDsBootAcceptanceAsync(new DsBootAcceptanceRequest(selection), ct).ConfigureAwait(true);
            if (!reply.Ok)
            {
                PresentError(reply.Error ?? new ControlError("DS_BOOT_ACCEPTANCE_FAILED", "Boot acceptance check failed."));
                return;
            }

            if (reply.DsBootAcceptance is { } acceptance)
            {
                ApplyBootAcceptanceFailure(acceptance);
                if (!acceptance.Passed)
                {
                    PresentError(new ControlError(
                        acceptance.ErrorCode ?? "DS_BOOT_ACCEPTANCE_FAILED",
                        acceptance.ErrorMessage ?? "LocalDS boot acceptance check did not pass."));
                    return;
                }

                snackbar.Show(localization["Coop.Server.BootPassed"], SnackbarSeverity.Success);
            }

            functionArea.ReportCompleted();
        }
        catch (OperationCanceledException)
        {
            functionArea.ResetActivity();
        }
        finally
        {
            IsBootAcceptanceRunning = false;
        }
    }

    public void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.Agent?.Environment is { } env)
            ApplyServerEnvironmentProjection(env);
        if (snapshot.Host?.LastBootAcceptance is { } boot)
            ApplyBootAcceptanceFailure(boot);

        IsRoomActive =
            snapshot.Host?.Room is { Phase: not CoopRoomPhase.Stopped } ||
            snapshot.Agent?.JoinedRoom is { Phase: not CoopRoomPhase.Stopped } ||
            snapshot.Host is { CleanupInProgress: true } ||
            snapshot.Agent is { CleanupInProgress: true };
    }

    partial void OnServerRuntimeRootChanged(string value) => PersistDraftAndReprobe();
    partial void OnOverlayUnpackedProgramRootChanged(string value) => PersistDraftAndReprobe();
    partial void OnSelectedProgramSourceChanged(OverlayProgramSource? value) => PersistDraftAndReprobe();
    partial void OnRuntimeUnpackedProgramRootOverrideChanged(string? value) => PersistDraftAndReprobe();

    private void LoadDraftFromSettings(LauncherSettings settings)
    {
        var draft = (settings.CoopServerSettingsDraft ?? new CoopServerSettingsDraft()).Sanitize();
        followedX1Root = LauncherEnvironmentRequestBuilder.ResolveOverlayX1Root(settings);
        suppressDraftPersist = true;
        try
        {
            ServerRuntimeRoot = draft.RuntimeRoot;
            OverlayUnpackedProgramRoot = draft.OverlayUnpackedProgramRoot;
            SelectedProgramSource = draft.OverlayProgramSource;
            RuntimeUnpackedProgramRootOverride = draft.RuntimeUnpackedProgramRootOverride;
        }
        finally { suppressDraftPersist = false; }
    }

    private void PersistDraftAndReprobe()
    {
        if (suppressDraftPersist) return;
        InvalidateServerEnvironment();
        var draft = new CoopServerSettingsDraft(
            RuntimeRoot: ServerRuntimeRoot,
            OverlayUnpackedProgramRoot: OverlayUnpackedProgramRoot,
            OverlayProgramSource: SelectedProgramSource,
            RuntimeUnpackedProgramRootOverride: RuntimeUnpackedProgramRootOverride).Sanitize();
        settingsStore.Update(s => s with { CoopServerSettingsDraft = draft });
        _ = RefreshServerEnvironmentCoreAsync(debounce: true);
    }

    private void OnSettingsChanged(LauncherSettings next)
    {
        if (disposed || suppressDraftPersist)
            return;

        dispatch(() =>
        {
            if (disposed)
                return;

            var draft = (next.CoopServerSettingsDraft ?? new CoopServerSettingsDraft()).Sanitize();
            var changed =
                !string.Equals(ServerRuntimeRoot, draft.RuntimeRoot, StringComparison.Ordinal) ||
                !string.Equals(OverlayUnpackedProgramRoot, draft.OverlayUnpackedProgramRoot, StringComparison.Ordinal) ||
                SelectedProgramSource != draft.OverlayProgramSource ||
                !string.Equals(RuntimeUnpackedProgramRootOverride, draft.RuntimeUnpackedProgramRootOverride, StringComparison.Ordinal) ||
                !LauncherEnvironmentRequestBuilder.SamePath(followedX1Root, LauncherEnvironmentRequestBuilder.ResolveOverlayX1Root(next));
            if (!changed)
                return;

            LoadDraftFromSettings(next);
            InvalidateServerEnvironment();
            _ = RefreshServerEnvironmentCoreAsync(debounce: true);
        });
    }

    private async Task RefreshServerEnvironmentCoreAsync(CancellationToken ct = default, bool debounce = false)
    {
        if (supervisor is null || disposed)
            return;

        var reqGen = Interlocked.Increment(ref envQueryGeneration);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;
        linked.CancelAfter(TimeSpan.FromSeconds(5));
        var prev = Interlocked.Exchange(ref envProbeCts, linked);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }

        try
        {
            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            if (Volatile.Read(ref envQueryGeneration) != reqGen) return;
            var req = LauncherEnvironmentRequestBuilder.Build(settingsStore.Current);
            serverQuerySequence = req.DsQuerySequence;
            var reply = await supervisor.QueryEnvironmentAsync(req, launchIfMissing: true, token).ConfigureAwait(false);
            if (disposed || Volatile.Read(ref envQueryGeneration) != reqGen)
                return;

            if (reply.Ok && reply.Agent?.Environment is { } replyEnv)
            {
                dispatch(() =>
                {
                    if (!disposed && Volatile.Read(ref envQueryGeneration) == reqGen)
                        ApplyServerEnvironmentProjection(replyEnv);
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            Interlocked.CompareExchange(ref envProbeCts, null, linked);
            linked.Dispose();
        }
    }

    private void ApplyServerEnvironmentProjection(ForgeEnvironmentStatus env)
    {
        var programRoot = LauncherEnvironmentRequestBuilder.ResolveRuntimeProgramRoot(SelectedProgramSource, RuntimeUnpackedProgramRoot);
        var selected = new DsRuntimeQuery(ServerRuntimeRoot, null,
            LauncherEnvironmentRequestBuilder.ResolveProgramSource(programRoot), programRoot, followedX1Root, serverQuerySequence);
        if (env.DsQuery is not { Kind: null } reported || reported.Sequence < selected.Sequence ||
            !LauncherEnvironmentRequestBuilder.MatchesSelection(selected, reported))
        {
            return;
        }

        serverQuerySequence = reported.Sequence;
        selectedServerEnvironment = env;
        var runtime = env.LocalDsRuntime;
        ActiveDsRuntimeRoot = runtime is { Ready: true } ? runtime.Root : null;
        IsDsRuntimeReady = runtime is { Ready: true };

        if (runtime.Ready)
        {
            ServerStatusDetail = runtime.Kind switch
            {
                DsRuntimeKind.Overlay => localization.Format("Coop.Server.Status.Ready", "Overlay"),
                DsRuntimeKind.Standalone => localization.Format("Coop.Server.Status.Ready", "Standalone"),
                _ => localization["Converter.Status.Available"],
            };
        }
        else if (!string.IsNullOrWhiteSpace(runtime.ErrorCode))
        {
            var mapped = ErrorMapper.Map(runtime.ErrorCode, runtime.Error ?? string.Empty, localization: localization);
            ServerStatusDetail = mapped.Title;
        }
        else if (!string.IsNullOrWhiteSpace(runtime.Error))
        {
            ServerStatusDetail = runtime.Error;
        }
        else
        {
            ServerStatusDetail = localization["Coop.Server.Status.NotReady"];
        }
        OnPropertyChanged(nameof(RuntimeAvailability));
    }

    private void InvalidateServerEnvironment()
    {
        serverQuerySequence = LauncherEnvironmentRequestBuilder.NextDsQuerySequence();
        selectedServerEnvironment = null;
        ActiveDsRuntimeRoot = null;
        IsDsRuntimeReady = false;
        ServerStatusDetail = localization["Coop.Server.Status.NotReady"];
        OnPropertyChanged(nameof(RuntimeAvailability));
    }

    private void ApplyBootAcceptanceFailure(DsBootAcceptanceResult boot)
    {
        LastBootAcceptanceFailure = boot.Passed
            ? null
            : localization.Format("Coop.Server.BootSummary.Fail", boot.ErrorCode ?? boot.TargetScenario);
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
        if (!disposed)
            RunDsBootAcceptanceCommand.NotifyCanExecuteChanged();
    });

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (selectedServerEnvironment is { } lastEnv)
            ApplyServerEnvironmentProjection(lastEnv);
        else if (!IsDsRuntimeReady)
        {
            ServerStatusDetail = localization["Coop.Server.Status.NotReady"];
            OnPropertyChanged(nameof(RuntimeAvailability));
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        localization.LanguageChanged -= OnLanguageChanged;
        settingsStore.Changed -= OnSettingsChanged;
        if (workerClient is not null)
            workerClient.RunningChanged -= OnWorkerRunningChanged;
        var cts = Interlocked.Exchange(ref envProbeCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }
}
