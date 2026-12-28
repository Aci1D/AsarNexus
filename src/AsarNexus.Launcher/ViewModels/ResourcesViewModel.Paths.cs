using System.Globalization;
using System.IO.Enumeration;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class ResourcesViewModel
{
    private int pathProbeGeneration;
    private Dictionary<string, long?> directoryUsage = new(StringComparer.OrdinalIgnoreCase);

    public void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lastSnapshot = snapshot;
        Server?.ApplyWorkspace(snapshot);

        var env = snapshot.Agent?.Environment;
        if (env is not null)
        {
            detectedForgeRoot = env.Forge.InstallDirectory;
            detectedForgePackageFullName = env.Forge.FullName;
            detectedPcCacheRoot = env.Campaign.Root;
        }
        ApplyResourceEnvironment(env);

        RefreshReadinessProjection();
        RefreshCommandStates();
        if (ReferenceEquals(functionArea?.PrimaryActionCommand, StartConvertPcCommand))
            ApplyFunctionArea();
    }

    partial void OnX1SourcePathChanged(string value)
    {
        if (suppressDraftSave) return;
        PersistDraft();
        RefreshReadinessProjection();
        SchedulePathIndicatorsRefresh(debounceMs: 200, probeEnvironment: true);
    }

    partial void OnPcCacheOutputPathChanged(string value)
    {
        if (suppressDraftSave) return;
        lastPcVerifyError = null;
        selectedPcStatus = null;
        PersistDraft();
        RefreshReadinessProjection();
        SchedulePathIndicatorsRefresh(debounceMs: 200, probeEnvironment: true);
    }

    partial void OnDsOutputPathChanged(string value)
    {
        if (suppressDraftSave) return;
        PersistDraft();
        RefreshReadinessProjection();
        SchedulePathIndicatorsRefresh(debounceMs: 200, probeEnvironment: true);
    }

    partial void OnDsModeChanged(DsRuntimeKind value)
    {
        PersistDraft();
        RefreshReadinessProjection();
        SchedulePathIndicatorsRefresh(debounceMs: 200, probeEnvironment: true);
        RefreshCommandStates();
    }

    partial void OnLanguageChanged(string value) => PersistDraft();
    partial void OnKeepRebuildDataChanged(bool value) => PersistDraft();

    partial void OnIsJobRunningChanged(bool value)
    {
        RefreshCommandStates();
        if (ReferenceEquals(functionArea?.PrimaryActionCommand, StartConvertPcCommand))
            ApplyFunctionArea();
    }

    private void PersistDraft()
    {
        if (suppressDraftSave || settingsStore is null)
            return;

        var draft = new ConverterPathsDraft(
            X1SourcePath: X1SourcePath ?? string.Empty,
            PcCacheOutputPath: PcCacheOutputPath ?? string.Empty,
            DsOutputPath: DsOutputPath ?? string.Empty,
            DsMode: DsMode,
            Language: string.IsNullOrWhiteSpace(Language) ? "English(US)" : Language,
            KeepRebuildData: KeepRebuildData).Sanitize();

        settingsStore.Update(s => s with { ConverterPathsDraft = draft });
    }

    private void RefreshAllPathIndicators() => SchedulePathIndicatorsRefresh(debounceMs: 0);

    private void OnSettingsChanged(LauncherSettings next)
    {
        if (disposed || suppressDraftSave)
            return;

        var draft = next.ConverterPathsDraft.Sanitize();
        dispatch(() =>
        {
            if (disposed)
                return;

            var pcChanged = !string.Equals(PcCacheOutputPath, draft.PcCacheOutputPath, StringComparison.Ordinal);
            var dsChanged = !string.Equals(DsOutputPath, draft.DsOutputPath, StringComparison.Ordinal);
            var selectionChanged = converterDsSelection is null ||
                !LauncherEnvironmentRequestBuilder.MatchesSelection(converterDsSelection, GetDsSelection());
            if (!pcChanged && !dsChanged && !selectionChanged)
                return;

            var prev = suppressDraftSave;
            suppressDraftSave = true;
            try
            {
                if (pcChanged)
                {
                    lastPcVerifyError = null;
                    selectedPcStatus = null;
                    PcCacheOutputPath = draft.PcCacheOutputPath;
                }
                if (dsChanged)
                {
                    DsOutputPath = draft.DsOutputPath;
                }
            }
            finally { suppressDraftSave = prev; }

            RefreshReadinessProjection();
            SchedulePathIndicatorsRefresh(debounceMs: 200, probeEnvironment: true);
        });
    }

    private void SchedulePathIndicatorsRefresh(int debounceMs, bool probeEnvironment = false, string? refreshUsagePath = null)
    {
        if (disposed) return;

        if (probeEnvironment)
        {
            Interlocked.Exchange(ref pendingEnvProbe, 1);
            CancelEnvProbeCts();
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var generation = Interlocked.Increment(ref pathProbeGeneration);
        TryCancelCts(Interlocked.Exchange(ref pathProbeCts, cts));

        var x1 = X1SourcePath;
        var pc = PcCacheOutputPath;
        var ds = DsOutputPath;
        if (refreshUsagePath is not null && directoryUsage.ContainsKey(refreshUsagePath))
        {
            directoryUsage = new(directoryUsage, StringComparer.OrdinalIgnoreCase);
            directoryUsage.Remove(refreshUsagePath);
        }
        var cachedUsage = directoryUsage;
        var measuredUsage = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);

        bool IsCurrent() => generation == Volatile.Read(ref pathProbeGeneration) && !token.IsCancellationRequested && !disposed;

        string WithUsage(string note, string path, bool exists, Dictionary<string, long?> usage) =>
            exists && usage.TryGetValue(path.Trim(), out var bytes)
                ? localization.Format("Converter.Paths.WithUsage", note,
                    bytes is { } size ? FormatByteSize(size) : localization["Converter.Paths.UsageUnavailable"])
                : note;

        void Measure(string path, bool exists)
        {
            token.ThrowIfCancellationRequested();
            if (!exists)
                return;

            var trimmed = path.Trim();
            if (!measuredUsage.ContainsKey(trimmed))
                measuredUsage.Add(trimmed, cachedUsage.TryGetValue(trimmed, out var bytes)
                    ? bytes
                    : TryMeasureDirectoryBytes(trimmed, token));
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, token).ConfigureAwait(false);
                if (!IsCurrent())
                    return;

                var (x1Valid, x1Note, x1Exists) = BuildPathNote(x1, mustExist: true);
                var (pcValid, pcNote, pcExists) = BuildPathNote(pc, mustExist: false);
                var (dsValid, dsNote, dsExists) = BuildPathNote(ds, mustExist: false);

                dispatch(() =>
                {
                    if (!IsCurrent())
                        return;
                    IsX1PathValid = x1Valid;
                    X1PathNote = WithUsage(x1Note, x1, x1Exists, cachedUsage);
                    IsPcPathValid = pcValid;
                    PcPathNote = WithUsage(pcNote, pc, pcExists, cachedUsage);
                    IsDsPathValid = dsValid;
                    DsPathNote = WithUsage(dsNote, ds, dsExists, cachedUsage);
                    RefreshReadinessProjection();
                    RefreshCommandStates();
                    if (IsCurrent() && Interlocked.Exchange(ref pendingEnvProbe, 0) != 0)
                        _ = RefreshEnvironmentQuietlyAsync(pc, ds);
                });

                Measure(x1, x1Exists);
                Measure(pc, pcExists);
                Measure(ds, dsExists);
                dispatch(() =>
                {
                    if (!IsCurrent())
                        return;
                    directoryUsage = measuredUsage;
                    X1PathNote = WithUsage(x1Note, x1, x1Exists, measuredUsage);
                    PcPathNote = WithUsage(pcNote, pc, pcExists, measuredUsage);
                    DsPathNote = WithUsage(dsNote, ds, dsExists, measuredUsage);
                });
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref pathProbeCts, null, cts);
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void CancelPathProbeCts() => TryCancelCts(Interlocked.Exchange(ref pathProbeCts, null));

    private void CancelEnvProbeCts() => TryCancelCts(Interlocked.Exchange(ref envProbeCts, null));

    private static void TryCancelCts(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private (bool IsValid, string Note, bool Exists) BuildPathNote(string? rawPath, bool mustExist)
    {
        var trimmed = rawPath?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return (false, localization["Converter.Paths.Empty"], false);

        var exists = Directory.Exists(trimmed);
        bool isValid;
        string statusText;
        if (exists)
        {
            isValid = true;
            statusText = localization["Converter.Paths.Valid"];
        }
        else if (!mustExist && HasValidDriveRoot(trimmed))
        {
            isValid = true;
            statusText = localization["Converter.Paths.WillCreate"];
        }
        else
        {
            isValid = false;
            statusText = localization["Converter.Paths.NotFound"];
        }

        var freeBytes = getFreeSpaceBytes(trimmed);
        if (freeBytes is >= 0)
        {
            var freeText = localization.Format("Converter.Paths.DiskFree", FormatGigabytes(freeBytes.Value));
            return (isValid, localization.Format("Format.Detail", statusText, freeText), exists);
        }

        return (isValid, statusText, exists);
    }

    private static long? TryMeasureDirectoryBytes(string path, CancellationToken token)
    {
        try
        {
            var files = new FileSystemEnumerable<long>(path, static (ref FileSystemEntry entry) => entry.Length,
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry _) =>
                {
                    token.ThrowIfCancellationRequested();
                    return true;
                },
            };
            long bytes = 0;
            foreach (var length in files)
            {
                token.ThrowIfCancellationRequested();
                bytes = checked(bytes + length);
            }
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HasValidDriveRoot(string path)
    {
        try
        {
            if (!Path.IsPathRooted(path)) return false;
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrWhiteSpace(root) && Directory.Exists(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static long? TryQueryDriveFreeSpaceBytes(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                return null;
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
                return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string FormatGigabytes(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F1}");

    internal static string FormatByteSize(long bytes)
    {
        const double k = 1024.0;
        if (bytes < 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < 1024L * 1024L) return string.Create(CultureInfo.InvariantCulture, $"{bytes / k:F1} KB");
        if (bytes < 1024L * 1024L * 1024L) return string.Create(CultureInfo.InvariantCulture, $"{bytes / (k * k):F1} MB");
        if (bytes < 1024L * 1024L * 1024L * 1024L) return string.Create(CultureInfo.InvariantCulture, $"{FormatGigabytes(bytes)} GB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (k * k * k * k):F1} TB");
    }

    private DsRuntimeQuery GetDsSelection()
    {
        var server = LauncherEnvironmentRequestBuilder.BuildServerSelection(settingsStore?.Current);
        var x1Root = string.IsNullOrWhiteSpace(X1SourcePath) ? null : X1SourcePath.Trim();
        return new(EffectiveDsVerifyTarget, DsMode, server.OverlayProgramSource,
            server.OverlayUnpackedProgramRoot, x1Root, converterDsQuerySequence);
    }

    private void UpdateDsSelection()
    {
        var next = GetDsSelection();
        if (converterDsSelection is not null &&
            !LauncherEnvironmentRequestBuilder.MatchesSelection(converterDsSelection, next))
            InvalidateDsEnvironment();
        converterDsSelection = next;
    }

    private void InvalidateDsEnvironment()
    {
        converterDsQuerySequence = LauncherEnvironmentRequestBuilder.NextDsQuerySequence();
        selectedDsEnvironment = null;
        dsVerifyFailed = false;
    }

    internal void RefreshResourceStatus()
    {
        if (Volatile.Read(ref pathProbeCts) is null)
        {
            directoryUsage = new(StringComparer.OrdinalIgnoreCase);
            RefreshAllPathIndicators();
        }
        if (Volatile.Read(ref envProbeCts) is null &&
            (!string.IsNullOrWhiteSpace(EffectivePcVerifyTarget) || !string.IsNullOrWhiteSpace(EffectiveDsVerifyTarget)))
            _ = RefreshEnvironmentQuietlyAsync();
    }

    private void ApplyResourceEnvironment(ForgeEnvironmentStatus? environment)
    {
        if (environment is null)
            return;

        if (LauncherEnvironmentRequestBuilder.SamePath(EffectivePcVerifyTarget, environment.Campaign.Root))
            selectedPcStatus = environment.Campaign;

        UpdateDsSelection();
        if (environment.DsQuery is not { } query || query.Sequence < converterDsQuerySequence ||
            !LauncherEnvironmentRequestBuilder.MatchesSelection(GetDsSelection(),
                query with { Kind = query.Kind ?? environment.LocalDsRuntime.Kind }))
            return;
        converterDsQuerySequence = query.Sequence;
        selectedDsEnvironment = environment;
    }

    private void RefreshReadinessProjection()
    {
        // Row 1: Halo 5 source
        SourceStatusDetail = string.IsNullOrWhiteSpace(X1SourcePath)
            ? localization["Converter.Status.NotSet"]
            : IsX1PathValid
                ? localization["Converter.Status.SourceExists"]
                : localization["Converter.Paths.NotFound"];

        // Row 2: Campaign assets
        var pc = selectedPcStatus;
        var pcReady = lastPcVerifyError is null && pc?.Ready == true;
        IsPcCacheReady = pcReady;
        if (!string.IsNullOrWhiteSpace(lastPcVerifyError))
            PcSnapshotSummary = localization.Format("Format.Reason", localization["Converter.Status.CheckFailed"], lastPcVerifyError);
        else if (pcReady)
            PcSnapshotSummary = localization["Converter.Status.Available"];
        else if (string.IsNullOrWhiteSpace(EffectivePcVerifyTarget))
            PcSnapshotSummary = localization["Converter.Status.NotSet"];
        else if (!HasBuiltPcCache(EffectivePcVerifyTarget))
            PcSnapshotSummary = localization["Converter.Status.NotGenerated"];
        else if (pc?.Error is { Length: > 0 } error)
        {
            var reason = error.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')
                ? ErrorMapper.Map(error, error, localization: localization).Title
                : error;
            PcSnapshotSummary = localization.Format("Format.Reason", localization["Converter.Status.CheckFailed"], reason);
        }
        else
            PcSnapshotSummary = localization["Converter.Status.NotVerified"];

        UpdateDsSelection();
        IsDsRuntimeReady = !dsVerifyFailed && selectedDsEnvironment?.LocalDsRuntime.Ready == true;

        OnPropertyChanged(nameof(SourceStatusIcon));
        OnPropertyChanged(nameof(PcStatusIcon));
        OnPropertyChanged(nameof(SourceAvailability));
        OnPropertyChanged(nameof(PcAvailability));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        dispatch(() =>
        {
            OnPropertyChanged(nameof(DsEstimatedSize));
            RefreshAllPathIndicators();
            RefreshReadinessProjection();
            if (ReferenceEquals(functionArea?.PrimaryActionCommand, StartConvertPcCommand))
                ApplyFunctionArea();
        });
    }
}
