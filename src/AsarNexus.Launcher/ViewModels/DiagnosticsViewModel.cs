using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Diagnostics;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class DiagnosticsViewModel : ObservableObject, IDisposable
{
    public const int MaxLogCapacity = 1000;

    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore? settingsStore;
    private readonly IClipboardService? clipboard;
    private readonly FunctionAreaViewModel? functionArea;
    private readonly SnackbarViewModel? snackbar;
    private readonly Loc localization;
    private readonly Action<Action> dispatch;
    private readonly Action<string> openFolder;
    private readonly Action<ControlError>? writeDiagnosticError;
    private readonly DiagnosticLogReader reader;

    private IReadOnlyList<DiagnosticLogEntry> recentEntries = [];
    private Task? refreshTask;
    private DateTimeOffset? clearedThroughUtc;
    private ControlError? lastRecordedBannerError;
    private int activeProbeCount, probeGeneration;
    private bool isActive, disposed;

    public DiagnosticsViewModel(
        IBackendSupervisor? supervisor = null, ISettingsStore? settingsStore = null,
        IClipboardService? clipboard = null, FunctionAreaViewModel? functionArea = null,
        SnackbarViewModel? snackbar = null, Loc? localization = null,
        Action<Action>? dispatchToUi = null, string? diagnosticsRoot = null,
        Action<string>? openFolder = null, Action<ControlError>? writeDiagnosticError = null)
    {
        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.clipboard = clipboard;
        this.functionArea = functionArea;
        this.snackbar = snackbar;
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        DiagnosticsRoot = string.IsNullOrWhiteSpace(diagnosticsRoot) ? RollingDiagnosticLog.DefaultRoot : diagnosticsRoot;
        reader = new DiagnosticLogReader(DiagnosticsRoot, MaxLogCapacity);
        this.openFolder = openFolder ?? DesktopShellLauncher.OpenFolder;
        this.writeDiagnosticError = writeDiagnosticError;

        FilteredLogs = [];
        SearchQuery = AgentStatusText = HostStatusText = LastProbeSummary = string.Empty;
        ShowLauncher = ShowForgeAgent = ShowRoomHost = ShowConversionWorker = true;
        LogCountSummary = this.localization.Format("Diagnostics.Session.LiveCount", 0, 0);

        ApplyWorkspace(supervisor?.Snapshot
            ?? new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null));
        this.localization.LanguageChanged += OnLanguageChanged;
    }

    public string DiagnosticsRoot { get; }
    public bool IsActive => isActive;
    public bool HasFilteredLogs => FilteredLogs.Count > 0;
    public bool HasLastProbeSummary => !string.IsNullOrWhiteSpace(LastProbeSummary);
    public bool IsFilterAllActive => ShowLauncher && ShowForgeAgent && ShowRoomHost && ShowConversionWorker && !ErrorsOnly;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasFilteredLogs))] public partial IReadOnlyList<DiagnosticLogEntry> FilteredLogs { get; private set; }
    [ObservableProperty] public partial DiagnosticLogEntry? SelectedLogEntry { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFilterAllActive))] public partial bool ShowLauncher { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFilterAllActive))] public partial bool ShowForgeAgent { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFilterAllActive))] public partial bool ShowRoomHost { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFilterAllActive))] public partial bool ShowConversionWorker { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFilterAllActive))] public partial bool ErrorsOnly { get; set; }
    [ObservableProperty] public partial int TotalLogCount { get; private set; }
    [ObservableProperty] public partial int FilteredLogCount { get; private set; }
    [ObservableProperty] public partial string LogCountSummary { get; private set; }
    [ObservableProperty] public partial string AgentStatusText { get; private set; }
    [ObservableProperty] public partial string HostStatusText { get; private set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasLastProbeSummary))] public partial string LastProbeSummary { get; set; }
    [ObservableProperty] public partial bool IsProbing { get; private set; }
    [ObservableProperty] public partial bool IsServiceStatusExpanded { get; set; }

    public void SetActive(bool active)
    {
        if (isActive == active) return;
        isActive = active;
        if (isActive)
        {
            RebuildFilteredLogs();
            _ = RefreshLogsAsync();
        }
    }

    public void ApplyFunctionArea() => functionArea?.ConfigurePageActions(
        localization["Diagnostics.Snackbar.OpenFolder"], MaterialIconKind.FolderOpenOutline, OpenDiagnosticsFolderCommand,
        secondaryActions: [new FunctionAreaAction(localization["Diagnostics.Session.Refresh"], MaterialIconKind.Refresh, RefreshCommand)]);

    public void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AgentStatusText = snapshot.Agent is { } a ? $"ForgeAgent: {snapshot.AgentLink}, {a.Phase} (PID {a.DaemonPid})" : $"ForgeAgent: {snapshot.AgentLink}";
        HostStatusText = snapshot.Host is { } h ? $"RoomHost: {snapshot.HostLink}, {h.Phase} (PID {h.DaemonPid})" : $"RoomHost: {snapshot.HostLink}";
        if (snapshot.BannerError is { } err && err != lastRecordedBannerError)
        {
            lastRecordedBannerError = err;
            writeDiagnosticError?.Invoke(err);
        }
        else if (snapshot.BannerError is null) lastRecordedBannerError = null;
    }

    [RelayCommand] public void OpenDiagnosticsFolder() => openFolder(DiagnosticsRoot);
    [RelayCommand] public void ToggleServiceStatus() => IsServiceStatusExpanded = !IsServiceStatusExpanded;
    [RelayCommand] public void ToggleLauncherFilter() => ShowLauncher = !ShowLauncher;
    [RelayCommand] public void ToggleForgeAgentFilter() => ShowForgeAgent = !ShowForgeAgent;
    [RelayCommand] public void ToggleRoomHostFilter() => ShowRoomHost = !ShowRoomHost;
    [RelayCommand] public void ToggleConversionWorkerFilter() => ShowConversionWorker = !ShowConversionWorker;
    [RelayCommand] public void ToggleErrorsOnly() => ErrorsOnly = !ErrorsOnly;
    [RelayCommand] public void SelectAllSources() { ShowLauncher = ShowForgeAgent = ShowRoomHost = ShowConversionWorker = true; ErrorsOnly = false; }
    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (supervisor is not null)
            ApplyWorkspace(supervisor.Snapshot);
        if (refreshTask is { IsCompleted: false } pending)
            await pending.ConfigureAwait(true);
        await RefreshLogsAsync(force: true).ConfigureAwait(true);
    }

    internal Task RefreshLogsAsync(bool force = false)
    {
        if (disposed || !isActive)
            return Task.CompletedTask;
        if (refreshTask is { IsCompleted: false } pending)
            return pending;
        return refreshTask = LoadRecentLogsAsync(force);
    }

    private async Task LoadRecentLogsAsync(bool force)
    {
        var entries = await Task.Run(() => reader.ReadRecent(force)).ConfigureAwait(true);
        if (disposed || !isActive)
            return;
        if (clearedThroughUtc is { } cutoff)
            entries = entries.Where(entry => entry.TimestampUtc > cutoff).ToArray();
        if (recentEntries.SequenceEqual(entries))
            return;
        recentEntries = entries;
        RebuildFilteredLogs();
    }

    [RelayCommand]
    public void ClearLogs()
    {
        clearedThroughUtc = DateTimeOffset.UtcNow;
        recentEntries = [];
        SelectedLogEntry = null;
        RebuildFilteredLogs();
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task CopySelectedLogAsync()
    {
        if (clipboard is null || (SelectedLogEntry is null && FilteredLogs.Count == 0))
            return;
        var text = SelectedLogEntry is { } selected
            ? selected.Text
            : string.Join(Environment.NewLine, FilteredLogs.Select(e => $"{e.TimestampText} {e.DisplaySource} {e.Text}"));
        await clipboard.SetTextAsync(text).ConfigureAwait(true);
        snackbar?.Show(localization["Snackbar.Copied"], SnackbarSeverity.Success);
    }

    [RelayCommand(AllowConcurrentExecutions = false)] public Task QueryAgentAsync() => RunProbeAsync("ForgeAgent", static (sup, ct) => sup.QueryStatusAsync(DaemonRole.Agent, true, ct));
    [RelayCommand(AllowConcurrentExecutions = false)] public Task QueryHostAsync() => RunProbeAsync("RoomHost", static (sup, ct) => sup.QueryStatusAsync(DaemonRole.Host, true, ct));
    [RelayCommand(AllowConcurrentExecutions = false)] public Task QueryEnvironmentAsync()
    {
        var req = LauncherEnvironmentRequestBuilder.Build(settingsStore?.Current);
        return RunProbeAsync("Environment", (sup, ct) => sup.QueryEnvironmentAsync(req, true, ct));
    }

    partial void OnSearchQueryChanged(string value) => RequestFilterUpdate();
    partial void OnShowLauncherChanged(bool value) => RequestFilterUpdate();
    partial void OnShowForgeAgentChanged(bool value) => RequestFilterUpdate();
    partial void OnShowRoomHostChanged(bool value) => RequestFilterUpdate();
    partial void OnShowConversionWorkerChanged(bool value) => RequestFilterUpdate();
    partial void OnErrorsOnlyChanged(bool value) => RequestFilterUpdate();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        probeGeneration++;
        localization.LanguageChanged -= OnLanguageChanged;
    }

    private void RequestFilterUpdate() { if (isActive) RebuildFilteredLogs(); }

    private void RebuildFilteredLogs()
    {
        var filtered = FilterCurrentEntries();
        TotalLogCount = recentEntries.Count;
        FilteredLogCount = filtered.Count;
        LogCountSummary = localization.Format("Diagnostics.Session.LiveCount", FilteredLogCount, TotalLogCount);
        if (!FilteredLogs.SequenceEqual(filtered))
        {
            var selected = SelectedLogEntry;
            FilteredLogs = filtered;
            SelectedLogEntry = selected is null ? null : filtered.Find(entry => entry == selected);
        }
    }

    private List<DiagnosticLogEntry> FilterCurrentEntries()
    {
        var q = SearchQuery?.Trim() ?? string.Empty;
        var list = new List<DiagnosticLogEntry>(recentEntries.Count);
        foreach (var e in recentEntries)
        {
            var srcOn = e.Source switch { DiagnosticLogSource.Launcher => ShowLauncher, DiagnosticLogSource.ForgeAgent => ShowForgeAgent, DiagnosticLogSource.RoomHost => ShowRoomHost, DiagnosticLogSource.ConversionWorker => ShowConversionWorker, _ => true };
            if (!srcOn || (ErrorsOnly && !e.IsError)) continue;
            if (q.Length > 0 && !e.Text.Contains(q, StringComparison.OrdinalIgnoreCase) && !e.DisplaySource.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(e);
        }
        return list;
    }

    private async Task RunProbeAsync(string label, Func<IBackendSupervisor, CancellationToken, Task<ControlReply>> action)
    {
        if (supervisor is null || disposed) return;
        var generation = probeGeneration;
        IsProbing = ++activeProbeCount > 0;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var reply = await action(supervisor, timeout.Token).ConfigureAwait(true);
            if (disposed || generation != probeGeneration) return;
            if (!reply.Ok && reply.Error is not null)
            {
                var mapped = ErrorMapper.Map(reply.Error, localization);
                LastProbeSummary = $"[{mapped.RawCode}] {mapped.FormatMessage(localization)}";
                writeDiagnosticError?.Invoke(reply.Error);
                snackbar?.ShowError(mapped);
            }
            else
            {
                LastProbeSummary = FormatProbeReply(label, reply);
                snackbar?.Show(localization.Format("Diagnostics.Snackbar.ProbeRefreshed", label), SnackbarSeverity.Success);
            }
        }
        catch (OperationCanceledException)
        {
            if (disposed || generation != probeGeneration) return;
            var err = ErrorMapper.Map("TIMEOUT", $"Probe {label} timed out.", null, localization);
            LastProbeSummary = $"[{err.RawCode}] {err.FormatMessage(localization)}";
            writeDiagnosticError?.Invoke(new ControlError("TIMEOUT", $"Probe {label} timed out."));
            snackbar?.ShowError(err);
        }
        finally { activeProbeCount = Math.Max(0, activeProbeCount - 1); IsProbing = activeProbeCount > 0; }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => dispatch(() =>
    {
        LogCountSummary = localization.Format("Diagnostics.Session.LiveCount", FilteredLogCount, TotalLogCount);
        if (ReferenceEquals(functionArea?.PrimaryActionCommand, OpenDiagnosticsFolderCommand)) ApplyFunctionArea();
    });

    private static string FormatProbeReply(string label, ControlReply r) =>
        r.Agent?.Environment is { } env ? $"Environment: Forge={env.Forge.Availability}, PC={(env.Campaign.Ready ? env.Campaign.SnapshotId ?? "Ready" : env.Campaign.Error ?? "Missing")}, DS={(env.LocalDsRuntime.Ready ? env.LocalDsRuntime.Kind?.ToString() ?? "Ready" : env.LocalDsRuntime.Error ?? "Missing")}"
        : r.Agent is { } a ? $"ForgeAgent OK: phase={a.Phase}, pid={a.DaemonPid}, forgePid={a.AttachedForgePid}"
        : r.Host is { } h ? $"RoomHost OK: phase={h.Phase}, pid={h.DaemonPid}, seats={h.OccupiedSeats}"
        : $"{label} OK ({r.Outcome})";
}
