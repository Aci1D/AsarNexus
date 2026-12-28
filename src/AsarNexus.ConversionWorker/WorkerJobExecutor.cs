using System.Runtime.Versioning;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Saves;
using AsarNexus.Converter.Storage;
using AsarNexus.DsCache;

namespace AsarNexus.ConversionWorker;

internal sealed record WorkerExecutionContext(
    string? DefaultAgentPipe = null,
    string? DefaultInjectorDirectory = null,
    string? ProbeExecutablePath = null,
    bool MenuOnlyUpdate = false);

/// <summary>
/// Executes any <see cref="WorkerJobRequest"/> across <see cref="WorkerCommands"/>,
/// translating converter / DsCache progress updates into <see cref="ConversionProgressFrame"/>
/// and mapping typed domain exceptions into structured <see cref="WorkerJobReply"/> payloads.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WorkerJobExecutor
{
    internal const string DsBuildRequiredInputs = "X1Root and OutputRoot are required.";

    public static async Task<WorkerJobReply> ExecuteAsync(
        WorkerJobRequest request,
        WorkerExecutionContext context,
        Action<ConversionProgressFrame>? onProgress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var jobId = string.IsNullOrWhiteSpace(request.JobId) ? "unknown" : request.JobId;
        if (string.IsNullOrWhiteSpace(request.JobId))
            return Failure(jobId, "JOB_ID_INVALID", "A non-empty worker job ID is required.");
        if (request.ProtocolVersion != DuplexControlProtocol.Version)
            return Failure(jobId, "PROTOCOL_VERSION_UNSUPPORTED", $"Unsupported worker protocol version: {request.ProtocolVersion}.");

        try
        {
            ct.ThrowIfCancellationRequested();
            return request.Command switch
            {
                WorkerCommands.ConvertPc => await ExecuteConvertPcAsync(jobId, request.ConvertPc, context, onProgress, ct).ConfigureAwait(false),
                WorkerCommands.BuildDsOverlay or WorkerCommands.BuildDsStandalone => await ExecuteBuildDsAsync(
                    jobId, request.Command, request.BuildDs, onProgress, ct).ConfigureAwait(false),
                WorkerCommands.VerifyCache => await ExecuteVerifyCacheAsync(jobId, request.VerifyCache, onProgress, ct).ConfigureAwait(false),
                WorkerCommands.WgsSaves => await ExecuteWgsSavesAsync(jobId, request.WgsSave, onProgress, ct).ConfigureAwait(false),
                _ => Failure(jobId, "WORKER_COMMAND_UNSUPPORTED", $"Unsupported worker command: '{request.Command}'.")
            };
        }
        catch (Exception ex)
        {
            return MapException(jobId, ex);
        }
    }

    internal static string? TryFindShaderToolsDirectory(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return Path.GetFullPath(explicitDirectory);

        var candidates = new List<string>();
        var envDir = Environment.GetEnvironmentVariable("ASARNEXUS_V2_NATIVE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(envDir))
            candidates.Add(envDir);

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            candidates.Add(baseDir);
            candidates.Add(Path.Combine(baseDir, "injector"));
            candidates.Add(Path.Combine(baseDir, "native"));
        }

        var procDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(procDir))
            candidates.Add(procDir);

        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            for (var current = new DirectoryInfo(baseDir); current is not null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "AsarNexus.slnx")))
                {
                    candidates.Add(Path.Combine(current.FullName, "artifacts", "native", "injector", "Release"));
                    candidates.Add(Path.Combine(current.FullName, "artifacts", "native", "shader_tools", "Release"));
                    break;
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (HasShaderTools(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    private static bool HasShaderTools(string path) =>
        path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? File.Exists(path)
            : File.Exists(Path.Combine(path, NativeShaderValidator.DllFileName));

    private static async Task<WorkerJobReply> ExecuteConvertPcAsync(
        string jobId,
        WorkerConvertPcRequest? req,
        WorkerExecutionContext context,
        Action<ConversionProgressFrame>? onProgress,
        CancellationToken ct)
    {
        if (req is null)
            return Failure(jobId, "WORKER_REQUEST_INVALID", "convert-pc payload is required.");
        if (string.IsNullOrWhiteSpace(req.SourceRoot) || string.IsNullOrWhiteSpace(req.CacheRoot))
            return Failure(jobId, "CONVERSION_PATH_REQUIRED", "SourceRoot and CacheRoot are required for convert-pc.");

        if (context.MenuOnlyUpdate && req.AllowReplace)
            return Failure(jobId, "WORKER_REQUEST_INVALID", "Menu-only update and full replacement are mutually exclusive.");

        var agentPipe = !string.IsNullOrWhiteSpace(req.AgentPipeName) ? req.AgentPipeName : context.DefaultAgentPipe;
        var requestedInjector = !string.IsNullOrWhiteSpace(req.InjectorDirectory) ? req.InjectorDirectory : context.DefaultInjectorDirectory;
        var resolvedShaderDir = TryFindShaderToolsDirectory(requestedInjector);
        if (!context.MenuOnlyUpdate && string.IsNullOrWhiteSpace(resolvedShaderDir))
            return Failure(jobId, "SHADER_TOOLS_NOT_FOUND", "Could not locate AsarNexus.ShaderTools.dll. Supply --injector-dir.");

        var progress = new SyncProgress<ConversionProgress>(p => onProgress?.Invoke(p.ToFrame()));
        await using var gateway = new AgentConversionGateway(
            agentPipeName: agentPipe,
            probeExePath: context.ProbeExecutablePath,
            injectorDirectory: resolvedShaderDir ?? requestedInjector,
            onProgress: (stage, fraction) => onProgress?.Invoke(new ConversionProgressFrame(
                JobId: jobId,
                Stage: stage,
                StageIndex: 3,
                StageCount: 10,
                Completed: fraction is { } f ? (long)Math.Round(Math.Clamp(f, 0.0, 1.0) * 1000.0) : 0,
                Total: fraction.HasValue ? 1000 : 0,
                Fraction: fraction,
                CurrentItem: null,
                Message: stage,
                IsIndeterminate: !fraction.HasValue)));

        var options = new PcConversionOptions(
            SourceRoot: req.SourceRoot,
            CacheRoot: req.CacheRoot,
            ForgeRoot: req.ForgeRoot,
            PackageFullName: req.PackageFullName,
            Language: string.IsNullOrWhiteSpace(req.Language) ? "English(US)" : req.Language,
            KeepRebuildData: req.KeepRebuildData,
            JobId: jobId,
            AllowReplace: req.AllowReplace);

        var engine = new CampaignConversionEngine();
        SourceConversionResult result;
        if (context.MenuOnlyUpdate)
        {
            result = await engine.UpdateMenuCacheAsync(options, gateway, progress, ct).ConfigureAwait(false);
        }
        else
        {
            using var shaderHost = new NativeShaderValidationHost(resolvedShaderDir!, openDeviceImmediately: false);
            result = await engine.ConvertPcAsync(options, gateway, shaderHost, progress, ct).ConfigureAwait(false);
        }

        var payload = new WorkerConvertPcResult(
            CacheRoot: result.CacheRoot,
            SnapshotId: result.SnapshotId,
            PackageFullName: result.PackageFullName,
            Routes: result.Routes,
            OutputFiles: result.Resources,
            MenuOnlyUpdate: result.MenuOnlyUpdate);

        return new WorkerJobReply(
            JobId: jobId,
            Ok: true,
            Message: result.MenuOnlyUpdate
                ? $"PC menu cache updated (snapshot {result.SnapshotId})."
                : $"PC campaign conversion completed (snapshot {result.SnapshotId}, {result.Resources} resources, {result.Routes} routes).",
            ConvertPc: payload);
    }

    private static async Task<WorkerJobReply> ExecuteBuildDsAsync(
        string jobId,
        string command,
        WorkerBuildDsRequest? req,
        Action<ConversionProgressFrame>? onProgress,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.X1Root) || string.IsNullOrWhiteSpace(req.OutputRoot))
            return Failure(jobId, "WORKER_REQUEST_INVALID", DsBuildRequiredInputs);

        var kind = command == WorkerCommands.BuildDsStandalone ? DsRuntimeKind.Standalone : DsRuntimeKind.Overlay;
        var progress = CreateDsProgress(jobId, onProgress);
        var built = await (kind == DsRuntimeKind.Standalone
            ? DsRuntimeBuilder.BuildStandaloneAsync(req.X1Root, req.DsRoot, req.OutputRoot, req.AllowReplace, progress, ct)
            : DsRuntimeBuilder.BuildOverlayAsync(req.X1Root, req.OutputRoot, req.AllowReplace, progress, ct)).ConfigureAwait(false);

        return CreateDsBuildReply(jobId, kind, built);
    }

    private static WorkerJobReply CreateDsBuildReply(string jobId, DsRuntimeKind kind, DsBuildOutput built)
    {
        var result = new WorkerDsBuildResult(
            Kind: kind,
            OutputRoot: built.ArtifactRoot,
            ManifestPath: built.ManifestPath,
            PayloadRoot: built.PayloadRoot,
            ManifestSha256: built.ManifestSha256,
            SceneCount: built.Scenes,
            RecordCount: built.Files,
            TotalBytes: built.TotalBytes,
            PhysicalWrittenBytes: built.PhysicalWrittenBytes,
            Warnings: built.Warnings,
            X1Root: built.X1Root);

        var kindLabel = kind == DsRuntimeKind.Standalone ? "standalone" : "overlay";
        var warningSuffix = built.Warnings is { Length: > 0 } ? $" ({built.Warnings.Length} warning(s))" : string.Empty;
        return new WorkerJobReply(
            JobId: jobId,
            Ok: true,
            Message: $"DS {kindLabel} runtime built ({built.Files} files, {built.Scenes} scenes, {built.ElapsedSeconds:F2}s){warningSuffix}.",
            DsBuild: result);
    }

    private static async Task<WorkerJobReply> ExecuteVerifyCacheAsync(
        string jobId,
        WorkerVerifyCacheRequest? req,
        Action<ConversionProgressFrame>? onProgress,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.TargetPath))
            return Failure(jobId, "WORKER_REQUEST_INVALID", "verify-cache requires Kind and TargetPath.");

        WorkerVerifyCacheResult verified;
        switch (req.Kind)
        {
            case WorkerVerifyKind.PcCampaign:
            {
                onProgress?.Invoke(new ConversionProgressFrame(jobId, "verify-pc", 1, 1, 0, 1, 0.0, req.TargetPath, "Verifying PC campaign cache"));
                var res = await new CampaignConversionEngine()
                    .VerifyCompletedCacheAsync(
                        new CacheVerificationOptions(req.TargetPath, req.Full),
                        ct,
                        onProgress is null ? null : (completed, total, item) =>
                        {
                            var fraction = total > 0 ? Math.Clamp((double)completed / total, 0.0, 1.0) : 0.0;
                            onProgress(new ConversionProgressFrame(
                                jobId,
                                "verify-pc",
                                1,
                                1,
                                completed,
                                total,
                                fraction,
                                item,
                                $"Verifying PC campaign cache ({completed}/{total})"));
                        })
                    .ConfigureAwait(false);
                var finalTotal = Math.Max(1, res.Resources);
                onProgress?.Invoke(new ConversionProgressFrame(jobId, "verify-pc", 1, 1, finalTotal, finalTotal, 1.0, res.SnapshotId, "PC campaign cache verified"));
                verified = new WorkerVerifyCacheResult(
                    Kind: WorkerVerifyKind.PcCampaign,
                    TargetPath: res.CacheRoot,
                    Verified: true,
                    FullCheck: res.FullCheck,
                    CheckedCount: res.Resources,
                    SnapshotId: res.SnapshotId,
                    Summary: $"PC campaign cache verified ({res.Resources} resources, {res.Routes} routes, snapshot {res.SnapshotId}).");
                break;
            }
            case WorkerVerifyKind.DsOverlay:
            {
                var progress = CreateDsProgress(jobId, onProgress);
                OverlayIntegrityResult res;
                try
                {
                    res = await DsManifestStore.VerifyOverlayAsync(
                        req.TargetPath, req.X1SourceRoot, full: req.Full, verifyModuleReadback: req.Full, progress: progress, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
                {
                    return Failure(jobId, DsCacheErrorCodes.ManifestInvalid, ex.Message);
                }
                verified = new WorkerVerifyCacheResult(
                    Kind: WorkerVerifyKind.DsOverlay,
                    TargetPath: Path.GetFullPath(req.TargetPath),
                    Verified: true,
                    FullCheck: res.FullHash,
                    CheckedCount: res.Files + res.X1AnyFiles,
                    Summary: $"{res.Result}: {res.Files} overlay + {res.X1AnyFiles} x1-any files.");
                break;
            }
            case WorkerVerifyKind.DsStandalone:
            {
                var progress = CreateDsProgress(jobId, onProgress);
                RuntimeIntegrityResult res;
                try
                {
                    res = await DsManifestStore.VerifyStandaloneAsync(
                        req.TargetPath, full: req.Full, verifyModuleReadback: req.Full, progress: progress, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
                {
                    return Failure(jobId, DsCacheErrorCodes.ManifestInvalid, ex.Message);
                }
                verified = new WorkerVerifyCacheResult(
                    Kind: WorkerVerifyKind.DsStandalone,
                    TargetPath: Path.GetFullPath(req.TargetPath),
                    Verified: true,
                    FullCheck: res.FullHash,
                    CheckedCount: res.Files,
                    Summary: $"{res.Result}: {res.Files} runtime files.");
                break;
            }
            default:
                return Failure(jobId, "WORKER_REQUEST_INVALID", $"Unsupported verify-cache kind: {req.Kind}.");
        }

        return new WorkerJobReply(
            JobId: jobId,
            Ok: true,
            Message: verified.Summary,
            VerifyCache: verified);
    }

    private static async Task<WorkerJobReply> ExecuteWgsSavesAsync(
        string jobId,
        WgsSaveRequest? req,
        Action<ConversionProgressFrame>? onProgress,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.BackupDirectory))
            return Failure(jobId, "WORKER_REQUEST_INVALID", "wgs-saves requires BackupDirectory.");

        onProgress?.Invoke(new ConversionProgressFrame(jobId, "wgs-saves", 1, 1, 0, 1, 0.0, req.Action.ToString(), $"Running WGS action {req.Action}"));
        var service = new WgsSaveService();
        var result = await service.ExecuteAsync(req, ct).ConfigureAwait(false);
        onProgress?.Invoke(new ConversionProgressFrame(jobId, "wgs-saves", 1, 1, 1, 1, 1.0, req.Action.ToString(), $"Completed WGS action {req.Action}"));

        return new WorkerJobReply(
            JobId: jobId,
            Ok: true,
            Message: $"WGS save action '{result.Action}' completed ({result.Locations.Length} locations, {result.Backups.Length} backups).",
            WgsSave: result);
    }

    private static IProgress<DsBuildProgress> CreateDsProgress(string jobId, Action<ConversionProgressFrame>? onProgress) =>
        new SyncProgress<DsBuildProgress>(p => onProgress?.Invoke(new ConversionProgressFrame(
            JobId: jobId,
            Stage: p.Stage,
            StageIndex: p.StageIndex,
            StageCount: p.StageCount,
            Completed: p.Completed,
            Total: p.Total,
            Fraction: p.Fraction,
            CurrentItem: p.CurrentItem,
            Message: p.Message ?? p.Stage,
            IsIndeterminate: p.Total <= 0)));

    private static WorkerJobReply MapException(string jobId, Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return new WorkerJobReply(
                JobId: jobId,
                Ok: false,
                Cancelled: true,
                Error: new ControlError("OPERATION_CANCELLED", "The worker job was cancelled."),
                Message: "The worker job was cancelled.");
        }

        var error = ex switch
        {
            DsCacheException ds => new ControlError(ds.ErrorCode, ds.Message),
            WinSqliteException sql => new ControlError(sql.Code, sql.Message, $"sqlite={sql.SqliteCode}"),
            NativeShaderException shader => new ControlError(shader.Code, shader.Message, $"hresult=0x{shader.HResultCode:X8}"),
            GameProcessRunningException running => new ControlError(running.Code, running.Message, running.ProcessName),
            ICodedConverterError coded => new ControlError(
                coded.Code,
                ex.Message,
                ex.InnerException is RecordedException rec ? rec.Message : null),
            FileNotFoundException or DirectoryNotFoundException => new ControlError("PATH_NOT_FOUND", ex.Message),
            UnauthorizedAccessException => new ControlError("ACCESS_DENIED", ex.Message),
            InvalidDataException => new ControlError("INVALID_DATA", ex.Message),
            ArgumentException => new ControlError("INVALID_ARGUMENT", ex.Message),
            IOException => new ControlError("IO_ERROR", ex.Message),
            _ => new ControlError("WORKER_JOB_FAILED", ex.Message, ex.GetType().Name)
        };

        return new WorkerJobReply(
            JobId: jobId,
            Ok: false,
            Cancelled: false,
            Error: error,
            Message: error.Message);
    }

    private static WorkerJobReply Failure(string jobId, string code, string message) =>
        new(JobId: jobId, Ok: false, Error: new ControlError(code, message), Message: message);

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
