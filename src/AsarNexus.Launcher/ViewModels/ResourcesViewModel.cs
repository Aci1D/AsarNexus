using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>
/// Unidirectional MVVM ViewModel for the Resources page (asset paths, server settings, conversion jobs).
/// Keeps path/mode drafts isolated in <see cref="ISettingsStore"/> and drives
/// short-lived <see cref="IConversionWorkerClient"/> jobs with progress routed to <see cref="FunctionAreaViewModel"/>.
/// </summary>
public sealed partial class ResourcesViewModel : ObservableObject, IDisposable
{
    private readonly IConversionWorkerClient? workerClient;
    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore? settingsStore;
    private readonly IFolderPickerService? folderPicker;
    private readonly FunctionAreaViewModel? functionArea;
    private readonly SnackbarViewModel? snackbar;
    private readonly IDialogService? dialogService;
    private readonly Loc localization;
    private readonly Action<Action> dispatch;
    private readonly Action<Action> dispatchProgress;
    private readonly Func<string, long?> getFreeSpaceBytes;

    private CancellationTokenSource? activeJobCts;
    private CancellationTokenSource? pathProbeCts;
    private CancellationTokenSource? envProbeCts;
    private int pendingEnvProbe;
    private ConversionProgressFrame? pendingProgressFrame;
    private int progressDispatchScheduled;
    private long lastProgressDispatchTicks;
    private string? lastProgressStage;
    private int lastProgressStageIndex = -1;
    private bool suppressDraftSave;
    private bool disposed;

    private string? detectedForgeRoot;
    private string? detectedForgePackageFullName;
    private string? detectedPcCacheRoot;
    private WorkspaceSnapshot? lastSnapshot;
    private string? lastPcVerifyError;
    private bool dsVerifyFailed;
    private WorkerDsBuildResult? builtDs;
    private ForgeEnvironmentStatus? selectedDsEnvironment;
    private DsRuntimeQuery? converterDsSelection;
    private long converterDsQuerySequence;
    private CampaignBundleStatus? selectedPcStatus;

    public ResourcesViewModel(
        IConversionWorkerClient? workerClient = null,
        IBackendSupervisor? supervisor = null,
        ISettingsStore? settingsStore = null,
        IFolderPickerService? folderPicker = null,
        FunctionAreaViewModel? functionArea = null,
        SnackbarViewModel? snackbar = null,
        Loc? localization = null,
        Action<Action>? dispatchToUi = null,
        Func<string, long?>? getFreeSpaceBytes = null,
        Action<Action>? dispatchProgressToUi = null,
        IDialogService? dialogService = null,
        ServerRuntimeViewModel? server = null)
    {
        this.workerClient = workerClient;
        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.folderPicker = folderPicker;
        this.functionArea = functionArea;
        this.snackbar = snackbar;
        this.dialogService = dialogService;
        Server = server;
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        dispatchProgress = dispatchProgressToUi ?? dispatch;
        this.getFreeSpaceBytes = getFreeSpaceBytes ?? TryQueryDriveFreeSpaceBytes;

        var draft = (settingsStore?.Current.ConverterPathsDraft ?? new ConverterPathsDraft()).Sanitize();

        suppressDraftSave = true;
        X1SourcePath = draft.X1SourcePath;
        PcCacheOutputPath = draft.PcCacheOutputPath;
        DsOutputPath = draft.DsOutputPath;
        DsMode = draft.DsMode;
        Language = draft.Language;
        KeepRebuildData = draft.KeepRebuildData;
        suppressDraftSave = false;

        X1PathNote = PcPathNote = DsPathNote = string.Empty;
        SourceStatusDetail = PcSnapshotSummary = string.Empty;

        RefreshAllPathIndicators();
        ApplyWorkspace(supervisor?.Snapshot
            ?? new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null));

        this.localization.LanguageChanged += OnLanguageChanged;
        if (this.settingsStore is not null)
            this.settingsStore.Changed += OnSettingsChanged;
    }

    /// <summary>Co-op server selection edited on this page (owned and disposed here); shared read-only with the Co-op page.</summary>
    public ServerRuntimeViewModel? Server { get; }

    // --- Draft Path & Mode Properties ---

    [ObservableProperty] public partial string X1SourcePath { get; set; }
    [ObservableProperty] public partial string PcCacheOutputPath { get; set; }
    [ObservableProperty] public partial string DsOutputPath { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayMode))]
    [NotifyPropertyChangedFor(nameof(IsStandaloneMode))]
    public partial DsRuntimeKind DsMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DsEstimatedSize))]
    public partial bool IncludeDedicatedServer { get; set; }

    [ObservableProperty] public partial string Language { get; set; }
    [ObservableProperty] public partial bool KeepRebuildData { get; set; }

    // --- Quiet Single-Line Path Notes (status + disk free) ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceStatusIcon))]
    public partial bool IsX1PathValid { get; private set; }
    [ObservableProperty] public partial string X1PathNote { get; private set; }

    [ObservableProperty] public partial bool IsPcPathValid { get; private set; }
    [ObservableProperty] public partial string PcPathNote { get; private set; }

    [ObservableProperty] public partial bool IsDsPathValid { get; private set; }
    [ObservableProperty] public partial string DsPathNote { get; private set; }


    // --- 3-Row Resource Status Projection ---

    [ObservableProperty] public partial string SourceStatusDetail { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PcStatusIcon))]
    public partial bool IsPcCacheReady { get; private set; }
    [ObservableProperty] public partial string PcSnapshotSummary { get; private set; }

    [ObservableProperty]
    public partial bool IsDsRuntimeReady { get; private set; }

    // --- Live Job State ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancelJob))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsJobRunning { get; private set; }

    public bool IsOverlayMode => DsMode == DsRuntimeKind.Overlay;
    public bool IsStandaloneMode => DsMode == DsRuntimeKind.Standalone;
    public bool IsIdle => !IsJobRunning;
    public bool CanCancelJob => IsJobRunning;
    public bool CanUseBuiltDsForServer => !IsJobRunning &&
        (BuiltDsMatchesSelection || selectedDsEnvironment?.LocalDsRuntime.ManifestSha256 is not null);
    public string SourceAvailability => localization[IsX1PathValid ? "Converter.Status.Available" : "Converter.Status.Unavailable"];
    public string PcAvailability => localization[IsPcCacheReady ? "Converter.Status.Available" : "Converter.Status.Unavailable"];

    public MaterialIconKind SourceStatusIcon => IsX1PathValid
        ? MaterialIconKind.CheckCircleOutline
        : string.IsNullOrWhiteSpace(X1SourcePath) ? MaterialIconKind.MinusCircleOutline : MaterialIconKind.AlertCircleOutline;

    public MaterialIconKind PcStatusIcon => IsPcCacheReady
        ? MaterialIconKind.CheckCircleOutline
        : !string.IsNullOrWhiteSpace(lastPcVerifyError) ? MaterialIconKind.AlertCircleOutline : MaterialIconKind.MinusCircleOutline;

    public string DsEstimatedSize =>
        localization[IncludeDedicatedServer ? "Converter.Mode.StandaloneBuiltInHint" : "Converter.Mode.StandaloneHint"];

    public void ApplyFunctionArea()
    {
        if (functionArea is null) return;

        var secondary = new List<FunctionAreaAction>
        {
            new(localization["Converter.Action.BuildDs"], MaterialIconKind.ServerNetworkOutline, StartBuildDsCommand),
            new(localization["Converter.Action.DeepVerify"], MaterialIconKind.Magnify, DeepVerifyCommand),
        };

        if (IsJobRunning)
        {
            secondary.Add(new FunctionAreaAction(
                localization["Converter.Action.Cancel"],
                MaterialIconKind.StopCircleOutline,
                CancelActiveJobCommand,
                IsDestructive: true));
        }

        functionArea.ConfigurePageActions(
            primaryLabel: localization["Converter.Action.StartPc"],
            primaryIcon: MaterialIconKind.SwapHorizontal,
            primaryCommand: StartConvertPcCommand,
            disabledReason: ConvertPcBlockedReason,
            secondaryActions: secondary);
    }

    [RelayCommand] public void SelectOverlayMode() => DsMode = DsRuntimeKind.Overlay;
    [RelayCommand] public void SelectStandaloneMode() => DsMode = DsRuntimeKind.Standalone;

    [RelayCommand(CanExecute = nameof(CanUseBuiltDsForServer))]
    public void UseBuiltDsForServer()
    {
        var target = EffectiveDsVerifyTarget;
        if (string.IsNullOrWhiteSpace(target) || settingsStore is null)
            return;

        if (!CanUseBuiltDsForServer)
            return;
        ApplyDsRuntimeRoot(target);
        snackbar?.Show(localization["Converter.Snackbar.UsedForServer"], SnackbarSeverity.Success);
        _ = RefreshEnvironmentQuietlyAsync();
    }

    private void ApplyDsRuntimeRoot(string target) => settingsStore?.Update(s => s with
    {
        CoopServerSettingsDraft = (s.CoopServerSettingsDraft with { RuntimeRoot = target }).Sanitize(),
    });

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task BrowseX1SourceAsync()
    {
        if (folderPicker is null) return;
        var picked = await folderPicker.PickFolderAsync(localization["Converter.Paths.X1Source"], X1SourcePath).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked)) X1SourcePath = picked;
    }

    [RelayCommand] public void ClearX1Source() => X1SourcePath = string.Empty;

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task BrowsePcOutputAsync()
    {
        if (folderPicker is null) return;
        var picked = await folderPicker.PickFolderAsync(localization["Converter.Paths.PcOutput"], PcCacheOutputPath).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked)) PcCacheOutputPath = picked;
    }

    [RelayCommand] public void ClearPcOutput() => PcCacheOutputPath = string.Empty;

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task BrowseDsOutputAsync()
    {
        if (folderPicker is null) return;
        var picked = await folderPicker.PickFolderAsync(localization["Converter.Paths.DsOutput"], DsOutputPath).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked)) DsOutputPath = picked;
    }

    [RelayCommand] public void ClearDsOutput() => DsOutputPath = string.Empty;


    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        localization.LanguageChanged -= OnLanguageChanged;
        if (settingsStore is not null)
            settingsStore.Changed -= OnSettingsChanged;
        Server?.Dispose();
        CancelPathProbeCts();
        CancelEnvProbeCts();
        CancelLocalCts();
    }
}
