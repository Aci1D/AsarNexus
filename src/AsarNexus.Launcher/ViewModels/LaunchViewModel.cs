using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Non-generic compiled-binding option item for Launch page ComboBoxes.</summary>
public sealed record LaunchOptionItem(int Value, string Label);

/// <summary>
/// Solo Campaign Launch page ViewModel.
/// Strictly separates local editable drafts from read-only active <see cref="AgentSnapshot"/> projections.
/// </summary>
public sealed partial class LaunchViewModel : ObservableObject, IDisposable
{
    private static readonly int[] StandardFrameRates = [30, 60];
    private static readonly int[] HighFrameRates = [30, 60, 120, 144, 180];

    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore settingsStore;
    private readonly IConversionWorkerClient? workerClient;
    private readonly IDialogService dialogService;
    private readonly FunctionAreaViewModel functionArea;
    private readonly SnackbarViewModel snackbar;
    private readonly Action<NavSection> navigate;
    private readonly Loc localization;
    private readonly Action<Action> dispatch;
    private readonly string saveBackupDirectory;
    private readonly Action<ControlError>? presentError;

    private WgsSavesDialogViewModel? activeWgsDialog;
    private KeybindDialogViewModel? activeKeybindDialog;
    private SpartanDialogViewModel? activeSpartanDialog;
    private bool perfOverlayApplyInFlight;
    private ForgePerfOverlayMode? pendingPerfOverlayMode;
    private bool suppressDraftPersist;
    private bool disposed;

    public LaunchViewModel(
        IBackendSupervisor? supervisor,
        ISettingsStore settingsStore,
        IConversionWorkerClient? workerClient,
        IDialogService dialogService,
        FunctionAreaViewModel functionArea,
        SnackbarViewModel snackbar,
        Action<NavSection> navigate,
        Loc? localization = null,
        Action<Action>? dispatchToUi = null,
        string? saveBackupDirectory = null,
        Action<ControlError>? presentError = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(functionArea);
        ArgumentNullException.ThrowIfNull(snackbar);
        ArgumentNullException.ThrowIfNull(navigate);

        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.workerClient = workerClient;
        this.dialogService = dialogService;
        this.functionArea = functionArea;
        this.snackbar = snackbar;
        this.navigate = navigate;
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        this.saveBackupDirectory = string.IsNullOrWhiteSpace(saveBackupDirectory)
            ? GetDefaultSaveBackupDirectory()
            : saveBackupDirectory;
        this.presentError = presentError;

        ReadinessHeadline = this.localization["Launch.Readiness.Missing"];
        SpartanSummary = string.Empty;
        FrameRateOptions = BuildFrameRateOptions(highFrameRate: false);
        ScreenModeOptions = BuildScreenModeOptions(this.localization);
        ResolutionOptions = BuildResolutionOptions(this.localization);
        PerfOverlayOptions = BuildPerfOverlayOptions(this.localization);

        LoadDraftFromSettings(this.settingsStore.Current);
        RefreshModalSummaries();

        var initialSnapshot = this.supervisor?.Snapshot
            ?? new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null);
        ApplyWorkspace(initialSnapshot);

        this.localization.LanguageChanged += OnLanguageChanged;
        if (this.workerClient is not null)
            this.workerClient.RunningChanged += OnWorkerRunningChanged;
    }

    // ---- Draft display preferences (NEVER overwritten by AgentSnapshot pushes) ----

    [ObservableProperty] public partial bool HighFrameRate { get; set; }
    [ObservableProperty] public partial IReadOnlyList<LaunchOptionItem> FrameRateOptions { get; private set; }
    [ObservableProperty] public partial int SelectedFrameRateIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<LaunchOptionItem> ScreenModeOptions { get; private set; }
    [ObservableProperty] public partial int SelectedScreenModeIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<LaunchOptionItem> ResolutionOptions { get; private set; }
    [ObservableProperty] public partial int SelectedResolutionIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<LaunchOptionItem> PerfOverlayOptions { get; private set; }
    [ObservableProperty] public partial int SelectedPerfOverlayIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FovDisplayText))]
    public partial double FieldOfView { get; set; }

    public int TargetFps => FrameRateOptions[Math.Clamp(SelectedFrameRateIndex, 0, FrameRateOptions.Count - 1)].Value;
    public ForgeScreenMode ScreenMode => (ForgeScreenMode)ScreenModeOptions[Math.Clamp(SelectedScreenModeIndex, 0, ScreenModeOptions.Count - 1)].Value;
    public int ResolutionHeight => ResolutionOptions[Math.Clamp(SelectedResolutionIndex, 0, ResolutionOptions.Count - 1)].Value;
    public ForgePerfOverlayMode PerfOverlayMode => (ForgePerfOverlayMode)PerfOverlayOptions[Math.Clamp(SelectedPerfOverlayIndex, 0, PerfOverlayOptions.Count - 1)].Value;
    public string FovDisplayText => string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(Math.Clamp(FieldOfView, 60.0, 120.0))}°");

    public bool IsWgsRestoreActive => activeWgsDialog is { IsRestoring: true };

    // ---- Modal summary text ----

    [ObservableProperty] public partial string SpartanSummary { get; private set; }

    // ---- Read-only active backend projections ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadinessIcon))]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    public partial bool IsCacheReady { get; private set; }

    [ObservableProperty] public partial string ReadinessHeadline { get; private set; }
    [ObservableProperty] public partial bool HasAnyForgeProcess { get; private set; }
    [ObservableProperty] public partial bool CanApplyLiveOptions { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartCampaignActionLabel))]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    public partial ForgeRuntimeState ForgeState { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    private partial bool IsCoopMatchActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    public partial bool IsCleanupInProgress { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    public partial bool IsLaunching { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    public partial bool IsOperationActive { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartCampaign))]
    [NotifyPropertyChangedFor(nameof(StartCampaignDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(StartCampaignCommand))]
    public partial string? ActiveCacheRoot { get; private set; }

    [ObservableProperty] public partial string? ActiveCacheSnapshotId { get; private set; }

    public MaterialIconKind ReadinessIcon => IsCacheReady
        ? MaterialIconKind.CheckCircleOutline
        : MaterialIconKind.PackageVariantClosed;

    public string? ResolvedCacheRoot =>
        !string.IsNullOrWhiteSpace(ActiveCacheRoot)
            ? ActiveCacheRoot
            : string.IsNullOrWhiteSpace(settingsStore.Current.ConverterPathsDraft.PcCacheOutputPath)
                ? null
                : settingsStore.Current.ConverterPathsDraft.PcCacheOutputPath.Trim();

    public bool CanStartCampaign =>
        supervisor is not null &&
        workerClient is not { IsRunning: true } &&
        IsCacheReady &&
        !IsCoopMatchActive &&
        ForgeState is not (ForgeRuntimeState.AmbiguousMultiple or ForgeRuntimeState.AttachingOrBootstrapping) &&
        !IsCleanupInProgress &&
        !IsLaunching &&
        !IsOperationActive &&
        !string.IsNullOrWhiteSpace(ResolvedCacheRoot);

    public string? StartCampaignDisabledReason
    {
        get
        {
            if (CanStartCampaign) return null;
            if (IsCoopMatchActive) return localization["Launch.Disabled.CoopMatch"];
            if (ForgeState == ForgeRuntimeState.AmbiguousMultiple) return localization["Launch.Disabled.MultipleForge"];
            if (ForgeState == ForgeRuntimeState.AttachingOrBootstrapping) return localization["Launch.Disabled.Busy"];
            if (workerClient is { IsRunning: true }) return localization["Error.WorkerBusy.Title"];
            if (IsLaunching || IsOperationActive) return localization["Launch.Disabled.Busy"];
            if (IsCleanupInProgress) return localization["Launch.Disabled.Cleanup"];
            return localization["Launch.Readiness.Missing"];
        }
    }

    public string StartCampaignActionLabel => localization[ForgeState switch
    {
        ForgeRuntimeState.RunningExternal => "Launch.Action.Attach",
        ForgeRuntimeState.BridgeRetained => "Launch.Action.ResumeBootstrap",
        ForgeRuntimeState.Ready => "Launch.Action.SyncOptions",
        _ => "Launch.Action.Start",
    }];

    public LaunchDisplayDraft CaptureDisplayDraft() => new LaunchDisplayDraft(
        HighFrameRate: HighFrameRate,
        TargetFps: TargetFps,
        FieldOfView: (float)Math.Round(Math.Clamp(FieldOfView, 60.0, 120.0)),
        ScreenMode: ScreenMode,
        ResolutionHeight: ResolutionHeight,
        PerfOverlayMode: PerfOverlayMode).Sanitize();

    public void ApplyFunctionArea()
    {
        functionArea.ConfigurePageActions(
            primaryLabel: StartCampaignActionLabel,
            primaryIcon: MaterialIconKind.Play,
            primaryCommand: StartCampaignCommand,
            disabledReason: StartCampaignDisabledReason);
    }

    public void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var agent = snapshot.Agent;
        var campaign = agent?.Environment?.Campaign;

        IsCacheReady = campaign is { Ready: true };
        ActiveCacheRoot = campaign is { Ready: true } ? campaign.Root : null;
        ActiveCacheSnapshotId = campaign is { Ready: true } ? campaign.SnapshotId : null;
        ForgeState = agent?.ForgeState ?? ForgeRuntimeState.NotRunning;
        var wasForgeRunning = HasAnyForgeProcess;
        HasAnyForgeProcess = agent is { ForgeState: not ForgeRuntimeState.NotRunning } or { AttachedForgePid: > 0 };
        CanApplyLiveOptions = ForgeState == ForgeRuntimeState.Ready;
        IsCoopMatchActive = agent is { Phase: "ArmingHandoff" or "InDedicatedMatch" } or
            { JoinedRoom.Phase: CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame };
        IsOperationActive = agent is { OperationActive: true };
        IsCleanupInProgress = agent is { CleanupInProgress: true };

        ReadinessHeadline = IsCacheReady
            ? localization["Launch.Readiness.Ready"]
            : localization["Launch.Readiness.Missing"];

        activeWgsDialog?.UpdateForgeRunning(HasAnyForgeProcess);
        if (activeKeybindDialog is { } keys && wasForgeRunning != HasAnyForgeProcess)
        {
            keys.IsForgeRunning = HasAnyForgeProcess;
            if (!keys.IsForgeRunning) _ = keys.ReadAsync();
        }
        if (activeSpartanDialog is { } spartan) spartan.CanApplyLiveOptions = CanApplyLiveOptions;
        SyncFunctionAreaIfActive();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        localization.LanguageChanged -= OnLanguageChanged;
        if (workerClient is not null)
            workerClient.RunningChanged -= OnWorkerRunningChanged;
    }

    private void OnWorkerRunningChanged(bool running) => dispatch(() =>
    {
        if (disposed) return;
        OnPropertyChanged(nameof(CanStartCampaign));
        OnPropertyChanged(nameof(StartCampaignDisabledReason));
        StartCampaignCommand.NotifyCanExecuteChanged();
        activeWgsDialog?.NotifyWorkerStateChanged();
        SyncFunctionAreaIfActive();
    });

    partial void OnHighFrameRateChanged(bool value)
    {
        var previousFps = TargetFps;
        var coercedFps = !value && previousFps > 60 ? 60 : previousFps;

        var previousSuppress = suppressDraftPersist;
        suppressDraftPersist = true;
        try
        {
            FrameRateOptions = BuildFrameRateOptions(value);
            SelectedFrameRateIndex = FindOptionIndex(FrameRateOptions, coercedFps);
        }
        finally { suppressDraftPersist = previousSuppress; }

        OnPropertyChanged(nameof(TargetFps));
        PersistDisplayDraft();
    }

    partial void OnSelectedFrameRateIndexChanged(int value)
    {
        OnPropertyChanged(nameof(TargetFps));
        PersistDisplayDraft();
    }

    partial void OnSelectedScreenModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ScreenMode));
        PersistDisplayDraft();
    }

    partial void OnSelectedResolutionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ResolutionHeight));
        PersistDisplayDraft();
    }

    partial void OnSelectedPerfOverlayIndexChanged(int value)
    {
        OnPropertyChanged(nameof(PerfOverlayMode));
        PersistDisplayDraft();
        if (suppressDraftPersist) return;
        if (CanApplyLiveOptions && supervisor is not null)
            _ = ApplyPerfOverlayLiveAsync(PerfOverlayMode);
        else if (HasAnyForgeProcess)
            snackbar.Show(localization["Launch.Options.SavedForBootstrap"], SnackbarSeverity.Info);
    }

    partial void OnFieldOfViewChanged(double value) => PersistDisplayDraft();

    private void LoadDraftFromSettings(LauncherSettings settings)
    {
        var draft = settings.LaunchDisplayDraft.Sanitize();
        var rates = draft.HighFrameRate ? HighFrameRates : StandardFrameRates;
        var snappedFps = SnapToSupported(draft.TargetFps, rates, fallback: 60);

        suppressDraftPersist = true;
        try
        {
            HighFrameRate = draft.HighFrameRate;
            FrameRateOptions = BuildFrameRateOptions(draft.HighFrameRate);
            SelectedFrameRateIndex = FindOptionIndex(FrameRateOptions, snappedFps);
            SelectedScreenModeIndex = Math.Clamp((int)draft.ScreenMode, 0, ScreenModeOptions.Count - 1);
            SelectedResolutionIndex = FindOptionIndex(ResolutionOptions, draft.ResolutionHeight, fallback: 0);
            SelectedPerfOverlayIndex = Math.Clamp((int)draft.PerfOverlayMode, 0, PerfOverlayOptions.Count - 1);
            FieldOfView = Math.Clamp(draft.FieldOfView, 60f, 120f);
        }
        finally { suppressDraftPersist = false; }
    }

    private void PersistDisplayDraft()
    {
        if (suppressDraftPersist) return;
        var draft = CaptureDisplayDraft();
        settingsStore.Update(s => s with { LaunchDisplayDraft = draft });
    }

    private void RefreshModalSummaries()
    {
        var current = settingsStore.Current;
        SpartanSummary = SpartanDialogViewModel.FormatSummary(current.SpartanDraft, localization);
    }

    private void SyncFunctionAreaIfActive()
    {
        if (ReferenceEquals(functionArea.PrimaryActionCommand, StartCampaignCommand))
            ApplyFunctionArea();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        var prevScreen = SelectedScreenModeIndex;
        var prevRes = SelectedResolutionIndex;
        var prevPerf = SelectedPerfOverlayIndex;

        suppressDraftPersist = true;
        try
        {
            ScreenModeOptions = BuildScreenModeOptions(localization);
            ResolutionOptions = BuildResolutionOptions(localization);
            PerfOverlayOptions = BuildPerfOverlayOptions(localization);
            SelectedScreenModeIndex = Math.Clamp(prevScreen, 0, ScreenModeOptions.Count - 1);
            SelectedResolutionIndex = Math.Clamp(prevRes, 0, ResolutionOptions.Count - 1);
            SelectedPerfOverlayIndex = Math.Clamp(prevPerf, 0, PerfOverlayOptions.Count - 1);
        }
        finally { suppressDraftPersist = false; }

        RefreshModalSummaries();
        ReadinessHeadline = IsCacheReady
            ? localization["Launch.Readiness.Ready"]
            : localization["Launch.Readiness.Missing"];
        OnPropertyChanged(nameof(StartCampaignDisabledReason));
        SyncFunctionAreaIfActive();
    }

    private static IReadOnlyList<LaunchOptionItem> BuildFrameRateOptions(bool highFrameRate) =>
        (highFrameRate ? HighFrameRates : StandardFrameRates)
            .Select(static fps => new LaunchOptionItem(fps, string.Create(CultureInfo.InvariantCulture, $"{fps} FPS")))
            .ToArray();

    private static IReadOnlyList<LaunchOptionItem> BuildScreenModeOptions(Loc loc) =>
    [
        new((int)ForgeScreenMode.Window, loc["Launch.Display.Windowed"]),
        new((int)ForgeScreenMode.FullScreen, loc["Launch.Display.Fullscreen"]),
        new((int)ForgeScreenMode.Borderless, loc["Launch.Display.Borderless"]),
    ];

    private static IReadOnlyList<LaunchOptionItem> BuildResolutionOptions(Loc loc)
    {
        var heights = ForgeDisplayOptions.PresetResolutionHeights;
        var options = new LaunchOptionItem[heights.Length + 1];
        options[0] = new(0, loc["Launch.Display.FollowGame"]);
        for (var i = 0; i < heights.Length; i++)
        {
            var height = heights[i];
            options[i + 1] = new(height, string.Create(CultureInfo.InvariantCulture, $"{height * 16 / 9} × {height}"));
        }
        return options;
    }

    private static IReadOnlyList<LaunchOptionItem> BuildPerfOverlayOptions(Loc loc) =>
    [
        new((int)ForgePerfOverlayMode.Off, loc["Launch.Display.PerfOverlay.Off"]),
        new((int)ForgePerfOverlayMode.FpsOnly, loc["Launch.Display.PerfOverlay.FpsOnly"]),
        new((int)ForgePerfOverlayMode.FullTelemetry, loc["Launch.Display.PerfOverlay.Full"]),
    ];

    private static int FindOptionIndex(IReadOnlyList<LaunchOptionItem> options, int value, int fallback = 1)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].Value == value)
                return i;
        }
        return Math.Min(fallback, options.Count - 1);
    }

    private static int SnapToSupported(int value, int[] supported, int fallback)
    {
        foreach (var item in supported)
        {
            if (item == value)
                return item;
        }
        return fallback;
    }

    private static string GetDefaultSaveBackupDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = AppContext.BaseDirectory;
        return Path.Combine(localAppData, "AsarNexus", "save-backups");
    }
}
