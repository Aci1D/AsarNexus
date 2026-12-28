using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

public sealed partial class ResourcesViewModel
{
    private string? EffectivePcVerifyTarget =>
        !string.IsNullOrWhiteSpace(PcCacheOutputPath) ? PcCacheOutputPath.Trim() : detectedPcCacheRoot;

    private string? EffectiveDsVerifyTarget =>
        !string.IsNullOrWhiteSpace(DsOutputPath) ? DsOutputPath.Trim() : settingsStore?.Current.CoopServerSettingsDraft?.RuntimeRoot;

    private bool BuiltDsMatchesSelection => builtDs is { } artifact && artifact.Kind == DsMode &&
        LauncherEnvironmentRequestBuilder.SamePath(artifact.OutputRoot, EffectiveDsVerifyTarget);

    private string? ConvertPcBlockedReason =>
        lastSnapshot?.Agent is { ForgeState: ForgeRuntimeState.Ready or ForgeRuntimeState.BridgeRetained or ForgeRuntimeState.AttachingOrBootstrapping }
            ? localization["Converter.Disabled.AttachedForge"]
            : lastSnapshot?.Agent?.JoinedRoom is { Phase: not CoopRoomPhase.Stopped } ||
              lastSnapshot?.Host?.Room is { Phase: not CoopRoomPhase.Stopped }
                ? localization["Converter.Disabled.CoopRoom"]
                : null;

    private bool CanStartConvertPc() =>
        !IsJobRunning &&
        ConvertPcBlockedReason is null &&
        workerClient is not null &&
        !string.IsNullOrWhiteSpace(X1SourcePath) &&
        !string.IsNullOrWhiteSpace(PcCacheOutputPath);

    private bool CanStartBuildDs() =>
        !IsJobRunning &&
        workerClient is not null &&
        !string.IsNullOrWhiteSpace(X1SourcePath) &&
        !string.IsNullOrWhiteSpace(DsOutputPath);

    private bool CanDeepVerifyPc() =>
        !IsJobRunning &&
        workerClient is not null &&
        !string.IsNullOrWhiteSpace(EffectivePcVerifyTarget);

    private bool CanDeepVerifyDs() =>
        !IsJobRunning &&
        workerClient is not null &&
        !string.IsNullOrWhiteSpace(EffectiveDsVerifyTarget);

    private bool CanDeepVerifyAny() => CanDeepVerifyPc() || CanDeepVerifyDs();

    [RelayCommand(CanExecute = nameof(CanStartConvertPc), AllowConcurrentExecutions = false)]
    public Task StartConvertPcAsync()
    {
        if (!CanStartConvertPc()) return Task.CompletedTask;
        var req = new WorkerConvertPcRequest(
            SourceRoot: X1SourcePath.Trim(),
            CacheRoot: PcCacheOutputPath.Trim(),
            ForgeRoot: detectedForgeRoot,
            PackageFullName: detectedForgePackageFullName,
            Language: string.IsNullOrWhiteSpace(Language) ? "English(US)" : Language.Trim(),
            KeepRebuildData: KeepRebuildData);

        return ExecuteWorkerJobAsync(
            initialStage: localization["Converter.Action.StartPc"],
            runAsync: async (client, progress, ct) =>
            {
                var replace = File.Exists(Path.Combine(req.CacheRoot, "playable.json"));
                if (replace && (dialogService is null ||
                    !await dialogService.ShowConfirmAsync(
                        localization["Converter.ConfirmRebuildPc.Title"],
                        localization.Format("Converter.ConfirmRebuildPc.Message", req.CacheRoot),
                        localization["Converter.ConfirmRebuildPc.Action"], localization["Dialog.Cancel"], isDestructive: true, ct: ct).ConfigureAwait(true)))
                    return new WorkerJobReply(string.Empty, Ok: false, Cancelled: true);

                ct.ThrowIfCancellationRequested();
                if (ConvertPcBlockedReason is not null ||
                    !LauncherEnvironmentRequestBuilder.SamePath(PcCacheOutputPath, req.CacheRoot) ||
                    !LauncherEnvironmentRequestBuilder.SamePath(X1SourcePath, req.SourceRoot))
                    return new WorkerJobReply(string.Empty, Ok: false, Cancelled: true);

                return await client.ConvertPcAsync(req with { AllowReplace = replace, KeepRebuildData = req.KeepRebuildData && !replace }, progress, ct).ConfigureAwait(true);
            },
            onSucceeded: reply =>
            {
                ApplyPcJobSuccess(req.CacheRoot, reply.ConvertPc?.SnapshotId);
                SchedulePathIndicatorsRefresh(debounceMs: 0, refreshUsagePath: req.CacheRoot);
                RefreshReadinessProjection();
                snackbar?.Show(localization["Converter.Snackbar.JobComplete"], SnackbarSeverity.Success);
            });
    }

    [RelayCommand(CanExecute = nameof(CanStartBuildDs), AllowConcurrentExecutions = false)]
    public async Task StartBuildDsAsync()
    {
        if (!CanStartBuildDs()) return;

        var rawOut = DsOutputPath.Trim();
        if (!TryValidateDsOutputPath(rawOut, out var outFull, out var unsafeReason))
        {
            var mapped = ErrorMapper.Map(new ControlError("DS_OUTPUT_NOT_MANAGED", unsafeReason), localization);
            functionArea?.ReportError(mapped);
            snackbar?.ShowError(mapped);
            return;
        }

        var kind = DsMode;
        var x1Root = X1SourcePath.Trim();
        var copyServer = kind == DsRuntimeKind.Standalone && IncludeDedicatedServer;
        var dsRoot = copyServer
            ? LauncherEnvironmentRequestBuilder.ResolveDedicatedServerRoot(settingsStore?.Current) ?? string.Empty
            : null;
        _ = await ExecuteWorkerJobAsync(
            initialStage: localization["Converter.Action.BuildDs"],
            runAsync: async (client, progress, ct) =>
            {
                var manifest = kind == DsRuntimeKind.Overlay ? "ds-overlay-manifest.json" : "runtime-manifest.json";
                var replace = File.Exists(Path.Combine(outFull, manifest)) ||
                    Directory.Exists(Path.Combine(outFull, "payload")) || Directory.Exists(Path.Combine(outFull, "receipts"));
                if (replace && (dialogService is null ||
                    !await dialogService.ShowConfirmAsync(
                        localization["Converter.ConfirmRebuildDs.Title"],
                        localization.Format("Converter.ConfirmRebuildDs.Message", outFull),
                        localization["Dialog.Confirm"], localization["Dialog.Cancel"], isDestructive: true).ConfigureAwait(true)))
                    return new WorkerJobReply(string.Empty, Ok: false, Cancelled: true);

                ct.ThrowIfCancellationRequested();
                if (DsMode != kind || !LauncherEnvironmentRequestBuilder.SamePath(DsOutputPath, outFull) ||
                    !LauncherEnvironmentRequestBuilder.SamePath(X1SourcePath, x1Root) ||
                    kind == DsRuntimeKind.Standalone && IncludeDedicatedServer != copyServer ||
                    copyServer && !LauncherEnvironmentRequestBuilder.SamePath(dsRoot,
                        LauncherEnvironmentRequestBuilder.ResolveDedicatedServerRoot(settingsStore?.Current)))
                    return new WorkerJobReply(string.Empty, Ok: false, Cancelled: true);

                return await client.BuildDsAsync(kind, new(x1Root, outFull, replace, dsRoot), progress, ct).ConfigureAwait(true);
            },
            onSucceeded: reply =>
            {
                HandleDsBuildSucceeded(reply);
                SchedulePathIndicatorsRefresh(debounceMs: 0, refreshUsagePath: rawOut);
            }).ConfigureAwait(true);
    }

    internal bool TryValidateDsOutputPath(string rawOutPath, out string outFull, out string reason)
    {
        outFull = string.Empty;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(rawOutPath))
        {
            reason = "DS output path is empty.";
            return false;
        }

        var trimmed = rawOutPath.Trim();
        if (trimmed.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal))
        {
            reason = "Network/UNC DS output paths are not supported.";
            return false;
        }

        if (!TryNormalizeFullDirectoryPath(trimmed, out outFull))
        {
            reason = "DS output path is invalid: " + trimmed;
            return false;
        }

        if (string.Equals(Path.GetPathRoot(outFull), outFull, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Refusing to use a drive root as the DS output directory: " + outFull;
            return false;
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.LocalApplicationData,
        })
        {
            var special = Environment.GetFolderPath(folder);
            if (TryNormalizeFullDirectoryPath(special, out var cleanSpecial) && PathContains(outFull, cleanSpecial))
            {
                reason = "Refusing to use a protected user profile directory: " + outFull;
                return false;
            }
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
        })
        {
            var special = Environment.GetFolderPath(folder);
            if (TryNormalizeFullDirectoryPath(special, out var cleanSpecial) &&
                (PathContains(cleanSpecial, outFull) || PathContains(outFull, cleanSpecial)))
            {
                reason = "Refusing to use a protected system directory: " + outFull;
                return false;
            }
        }

        if (TryNormalizeFullDirectoryPath(AppContext.BaseDirectory, out var cleanBase) &&
            (PathContains(cleanBase, outFull) || PathContains(outFull, cleanBase)))
        {
            reason = "Refusing to use a directory overlapping the launcher installation: " + outFull;
            return false;
        }

        if (TryNormalizeFullDirectoryPath(X1SourcePath, out var cleanX1) &&
            (PathContains(cleanX1, outFull) || PathContains(outFull, cleanX1)))
        {
            reason = "DS output directory overlaps the Halo 5 X1 source directory.";
            return false;
        }

        foreach (var root in new[] { lastSnapshot?.Agent?.Environment?.LocalDs.InstallDirectory,
            settingsStore?.Current.CoopServerSettingsDraft?.OverlayUnpackedProgramRoot,
            settingsStore?.Current.CoopServerSettingsDraft?.RuntimeUnpackedProgramRootOverride })
        {
            if (TryNormalizeFullDirectoryPath(root, out var program) &&
                (PathContains(program, outFull) || PathContains(outFull, program)))
            {
                reason = "DS output directory overlaps the Official LocalDS source directory.";
                return false;
            }
        }

        string[] pcRoots = [PcCacheOutputPath, detectedPcCacheRoot ?? string.Empty];
        string[] pcOwnedSubtrees = ["campaign", "base", "runtime", "archive", "multiplayer"];
        foreach (var rawPc in pcRoots)
        {
            if (!TryNormalizeFullDirectoryPath(rawPc, out var cleanPc))
                continue;
            if (string.Equals(outFull, cleanPc, StringComparison.OrdinalIgnoreCase) || PathContains(outFull, cleanPc))
            {
                reason = "DS output directory cannot be the PC campaign cache root or its ancestor.";
                return false;
            }
            foreach (var sub in pcOwnedSubtrees)
            {
                var subPath = Path.Combine(cleanPc, sub);
                if (PathContains(subPath, outFull))
                {
                    reason = $"DS output directory cannot be inside the PC campaign cache '{sub}' folder.";
                    return false;
                }
            }
        }

        if (Directory.Exists(outFull))
        {
            foreach (var marker in new[] { "cache.json", "playable.json", "layout-v3.json" })
            {
                if (File.Exists(Path.Combine(outFull, marker)))
                {
                    reason = "DS output directory contains PC campaign cache metadata (" + marker + ").";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryNormalizeFullDirectoryPath(string? raw, out string full)
    {
        full = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        try
        {
            var trimmed = raw.Trim();
            if (!Path.IsPathFullyQualified(trimmed))
                return false;
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            return full.Length > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool PathContains(string parent, string candidate)
    {
        var cleanParent = Path.TrimEndingDirectorySeparator(parent);
        var cleanCandidate = Path.TrimEndingDirectorySeparator(candidate);
        var prefix = Path.EndsInDirectorySeparator(cleanParent) ? cleanParent : cleanParent + Path.DirectorySeparatorChar;
        return cleanCandidate.Equals(cleanParent, StringComparison.OrdinalIgnoreCase) ||
               cleanCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasBuiltPcCache(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        var trimmed = dir.Trim();
        return Directory.Exists(trimmed) &&
            (File.Exists(Path.Combine(trimmed, "playable.json")) ||
             File.Exists(Path.Combine(trimmed, "cache.json")));
    }

    internal static bool TryDetectDsManifestKind(string? dir, out WorkerVerifyKind kind)
    {
        kind = WorkerVerifyKind.DsOverlay;
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        var trimmed = dir.Trim();
        if (!Directory.Exists(trimmed))
            return false;
        if (File.Exists(Path.Combine(trimmed, "ds-overlay-manifest.json")))
        {
            kind = WorkerVerifyKind.DsOverlay;
            return true;
        }
        if (File.Exists(Path.Combine(trimmed, "runtime-manifest.json")))
        {
            kind = WorkerVerifyKind.DsStandalone;
            return true;
        }
        return false;
    }

    [RelayCommand(CanExecute = nameof(CanDeepVerifyAny), AllowConcurrentExecutions = false)]
    public async Task DeepVerifyAsync()
    {
        var hasPc = CanDeepVerifyPc() && HasBuiltPcCache(EffectivePcVerifyTarget);
        var detectedDsVerifyKind = WorkerVerifyKind.DsOverlay;
        var hasDs = CanDeepVerifyDs() && TryDetectDsManifestKind(EffectiveDsVerifyTarget, out detectedDsVerifyKind);

        if (!hasPc && !hasDs)
        {
            snackbar?.Show(localization["Converter.Status.NotGenerated"], SnackbarSeverity.Info);
            return;
        }

        if (hasPc)
        {
            var pcOk = await DeepVerifyPcCoreAsync(showSuccessSnackbar: false).ConfigureAwait(true);
            if (!pcOk)
                return;
        }

        if (hasDs)
        {
            var dsOk = await DeepVerifyDsCoreAsync(detectedDsVerifyKind, showSuccessSnackbar: false).ConfigureAwait(true);
            if (!dsOk)
                return;
        }

        snackbar?.Show(localization["Converter.Snackbar.VerifyPassed"], SnackbarSeverity.Success);
    }

    [RelayCommand(CanExecute = nameof(CanDeepVerifyPc), AllowConcurrentExecutions = false)]
    public Task DeepVerifyPcAsync() => DeepVerifyPcCoreAsync(showSuccessSnackbar: true);

    private Task<bool> DeepVerifyPcCoreAsync(bool showSuccessSnackbar)
    {
        var target = EffectivePcVerifyTarget;
        if (string.IsNullOrWhiteSpace(target))
            return Task.FromResult(false);

        var req = new WorkerVerifyCacheRequest(
            Kind: WorkerVerifyKind.PcCampaign,
            TargetPath: target,
            Full: true);

        return ExecuteWorkerJobAsync(
            initialStage: localization["Converter.Action.DeepVerify"],
            runAsync: (client, progress, ct) => client.VerifyCacheAsync(req, progress, ct),
            onSucceeded: reply =>
            {
                ApplyPcJobSuccess(target, reply.VerifyCache?.SnapshotId);
                RefreshReadinessProjection();
                if (showSuccessSnackbar)
                    snackbar?.Show(localization["Converter.Snackbar.VerifyPassed"], SnackbarSeverity.Success);
            },
            onFailed: mapped =>
            {
                if (LauncherEnvironmentRequestBuilder.SamePath(target, EffectivePcVerifyTarget))
                    lastPcVerifyError = mapped.Title;
                RefreshReadinessProjection();
            });
    }

    private void ApplyPcJobSuccess(string target, string? snapshotId)
    {
        if (!LauncherEnvironmentRequestBuilder.SamePath(target, EffectivePcVerifyTarget))
            return;

        lastPcVerifyError = null;
        if (!string.IsNullOrWhiteSpace(snapshotId))
            selectedPcStatus = new CampaignBundleStatus(Ready: true, Root: target, SnapshotId: snapshotId);
    }

    [RelayCommand(CanExecute = nameof(CanDeepVerifyDs), AllowConcurrentExecutions = false)]
    public Task DeepVerifyDsAsync()
    {
        var target = EffectiveDsVerifyTarget;
        if (string.IsNullOrWhiteSpace(target))
            return Task.CompletedTask;

        WorkerVerifyKind kind;
        if (TryDetectDsManifestKind(target, out var detectedKind))
        {
            kind = detectedKind;
        }
        else
        {
            kind = DsMode == DsRuntimeKind.Standalone
                ? WorkerVerifyKind.DsStandalone
                : WorkerVerifyKind.DsOverlay;
        }

        return DeepVerifyDsCoreAsync(kind, showSuccessSnackbar: true);
    }

    private Task<bool> DeepVerifyDsCoreAsync(WorkerVerifyKind kind, bool showSuccessSnackbar)
    {
        var target = EffectiveDsVerifyTarget;
        if (string.IsNullOrWhiteSpace(target))
            return Task.FromResult(false);

        var req = new WorkerVerifyCacheRequest(
            Kind: kind,
            TargetPath: target,
            Full: true);

        return ExecuteWorkerJobAsync(
            initialStage: localization["Converter.Action.DeepVerify"],
            runAsync: (client, progress, ct) => client.VerifyCacheAsync(req, progress, ct),
            onSucceeded: reply =>
            {
                dsVerifyFailed = false;
                RefreshReadinessProjection();
                if (showSuccessSnackbar)
                    snackbar?.Show(localization["Converter.Snackbar.VerifyPassed"], SnackbarSeverity.Success);
            },
            onFailed: _ =>
            {
                dsVerifyFailed = true;
                RefreshReadinessProjection();
            });
    }

    [RelayCommand(CanExecute = nameof(CanCancelJob))]
    public async Task CancelActiveJobAsync()
    {
        if (!IsJobRunning) return;
        if (functionArea is not null)
            functionArea.IsCancelling = true;

        if (workerClient is not null)
        {
            try
            {
                await workerClient.CancelActiveJobAsync("user-cancelled").ConfigureAwait(true);
            }
            catch (OperationCanceledException) { }
        }

        CancelLocalCts();
    }

    private void HandleDsBuildSucceeded(WorkerJobReply reply)
    {
        dsVerifyFailed = false;
        builtDs = reply.DsBuild;
        InvalidateDsEnvironment();
        if (builtDs is { } artifact && Server is not { IsEditable: false })
            ApplyDsRuntimeRoot(artifact.OutputRoot);
        RefreshReadinessProjection();
        RefreshCommandStates();
        snackbar?.Show(localization["Converter.Snackbar.JobComplete"], SnackbarSeverity.Success);
    }

    private async Task<bool> ExecuteWorkerJobAsync(
        string initialStage,
        Func<IConversionWorkerClient, Action<ConversionProgressFrame>, CancellationToken, Task<WorkerJobReply>> runAsync,
        Action<WorkerJobReply> onSucceeded,
        Action<MappedErrorPresentation>? onFailed = null)
    {
        if (workerClient is null || IsJobRunning)
            return false;

        CancelLocalCts();
        ResetProgressCoalescing();
        var cts = new CancellationTokenSource();
        activeJobCts = cts;

        IsJobRunning = true;
        functionArea?.ReportProgress(
            stageTitle: initialStage,
            stageDetail: null,
            fraction: null,
            isIndeterminate: true,
            canCancel: true,
            cancelCommand: CancelActiveJobCommand);
        functionArea?.Expand();

        WorkerJobReply reply;
        try
        {
            reply = await runAsync(workerClient, OnProgressFrameReceived, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            reply = new WorkerJobReply(
                JobId: "cancelled",
                Ok: false,
                Cancelled: true,
                Error: new ControlError("OPERATION_CANCELLED", "The worker job was cancelled."),
                Message: "The worker job was cancelled.");
        }
        catch (Exception ex)
        {
            reply = new WorkerJobReply(
                JobId: "faulted",
                Ok: false,
                Cancelled: false,
                Error: new ControlError("WORKER_JOB_FAILED", ex.Message, ex.GetType().Name),
                Message: ex.Message);
        }
        finally
        {
            if (ReferenceEquals(activeJobCts, cts))
                activeJobCts = null;
            cts.Dispose();
            ResetProgressCoalescing();
            IsJobRunning = false;
        }

        if (reply.Ok)
        {
            functionArea?.ReportCompleted(localization["Converter.Snackbar.JobComplete"]);
            onSucceeded(reply);
            _ = RefreshEnvironmentQuietlyAsync();
            return true;
        }

        if (reply.Cancelled || string.Equals(reply.Error?.Code, "OPERATION_CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            functionArea?.ReportCancelled();
            snackbar?.Show(localization["Error.Cancelled.Title"], SnackbarSeverity.Info);
            return false;
        }

        var error = reply.Error ?? new ControlError("WORKER_JOB_FAILED", reply.Message ?? "Conversion failed.");
        var mapped = ErrorMapper.Map(error, localization);
        onFailed?.Invoke(mapped);
        functionArea?.ReportError(mapped);
        snackbar?.ShowError(mapped);
        return false;
    }

    private void ResetProgressCoalescing()
    {
        Volatile.Write(ref pendingProgressFrame, null);
        Volatile.Write(ref progressDispatchScheduled, 0);
        Volatile.Write(ref lastProgressDispatchTicks, 0);
        Volatile.Write(ref lastProgressStage, null);
        Volatile.Write(ref lastProgressStageIndex, -1);
    }

    private void OnProgressFrameReceived(ConversionProgressFrame frame)
    {
        if (disposed || frame is null) return;

        Volatile.Write(ref pendingProgressFrame, frame);

        var now = Environment.TickCount64;
        var lastTicks = Volatile.Read(ref lastProgressDispatchTicks);
        var stageChanged = !string.Equals(Volatile.Read(ref lastProgressStage), frame.Stage, StringComparison.Ordinal) ||
                           Volatile.Read(ref lastProgressStageIndex) != frame.StageIndex;
        var isTerminal = frame.Fraction is >= 1.0 || (frame.Total > 0 && frame.Completed >= frame.Total);

        if (!stageChanged && !isTerminal && lastTicks != 0 && (now - lastTicks) < 100)
            return;

        if (Interlocked.Exchange(ref progressDispatchScheduled, 1) != 0)
            return;

        Volatile.Write(ref lastProgressDispatchTicks, now);
        Volatile.Write(ref lastProgressStage, frame.Stage);
        Volatile.Write(ref lastProgressStageIndex, frame.StageIndex);

        dispatchProgress(() =>
        {
            Volatile.Write(ref progressDispatchScheduled, 0);
            if (disposed || !IsJobRunning) return;
            var latest = Interlocked.Exchange(ref pendingProgressFrame, null);
            if (latest is not null)
                functionArea?.ReportWorkerProgress(latest, CancelActiveJobCommand);
        });
    }

    private async Task RefreshEnvironmentQuietlyAsync(string? cacheRootOverride = null, string? dsRootOverride = null)
    {
        if (supervisor is null || disposed) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TryCancelCts(Interlocked.Exchange(ref envProbeCts, cts));

        try
        {
            var rawCache = string.IsNullOrWhiteSpace(cacheRootOverride) ? EffectivePcVerifyTarget : cacheRootOverride.Trim();
            var rawDs = string.IsNullOrWhiteSpace(dsRootOverride) ? EffectiveDsVerifyTarget : dsRootOverride.Trim();
            var req = LauncherEnvironmentRequestBuilder.Build(
                settingsStore?.Current,
                cacheRootOverride: rawCache,
                dsRuntimeRootOverride: rawDs,
                overlayX1SourceRootOverride: GetDsSelection().X1Root,
                dsExpectedKind: DsMode);
            dispatch(() =>
            {
                if (!cts.IsCancellationRequested)
                    converterDsQuerySequence = Math.Max(converterDsQuerySequence, req.DsQuerySequence);
            });
            var reply = await supervisor.QueryEnvironmentAsync(req, launchIfMissing: true, cts.Token).ConfigureAwait(false);
            if (reply.Ok && reply.Agent?.Environment is { } environment)
            {
                dispatch(() =>
                {
                    if (!disposed && !cts.IsCancellationRequested)
                    {
                        ApplyResourceEnvironment(environment);
                        RefreshReadinessProjection();
                        RefreshCommandStates();
                    }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            Interlocked.CompareExchange(ref envProbeCts, null, cts);
        }
    }

    private void RefreshCommandStates()
    {
        StartConvertPcCommand.NotifyCanExecuteChanged();
        StartBuildDsCommand.NotifyCanExecuteChanged();
        DeepVerifyCommand.NotifyCanExecuteChanged();
        DeepVerifyPcCommand.NotifyCanExecuteChanged();
        DeepVerifyDsCommand.NotifyCanExecuteChanged();
        UseBuiltDsForServerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUseBuiltDsForServer));
        CancelActiveJobCommand.NotifyCanExecuteChanged();
    }

    private void CancelLocalCts()
    {
        var cts = activeJobCts;
        activeJobCts = null;
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
