using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Saves;
using AsarNexus.Converter.Storage;
using AsarNexus.DsCache;

namespace AsarNexus.ConversionWorker;

internal sealed class CliArgumentException(string message) : Exception(message);

/// <summary>
/// Direct CLI runner and 5-pillar NativeAOT self-check for <c>AsarNexus.ConversionWorker.exe</c>.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WorkerCli
{
    public static int RunSelfCheckAot(string[] args)
    {
        try
        {
            string? explicitInjectorDir = null;
            for (var i = 1; i < args.Length; i++)
            {
                if (args[i] == "--injector-dir")
                    explicitInjectorDir = RequireValue(args, ref i, "--injector-dir");
                else
                    throw new CliArgumentException($"Unknown argument for --self-check-aot: '{args[i]}'.");
            }

            // Pillar 1: Windows system winsqlite3.dll (:memory:, 0-byte BLOB NOT NULL, 64 KiB BLOB, rollback).
            WinSqliteDatabase.SelfCheckAot();

            // Pillar 2: All 8 PC converter embedded resources decompress cleanly.
            var pcResources = ConverterResources.VerifyAllPresent();
            if (pcResources.Count != ConverterResources.All.Count)
                throw new InvalidDataException($"Expected {ConverterResources.All.Count} PC converter resources, verified {pcResources.Count}.");

            // Pillar 3: All 3 DS embedded resources, 48B empty oracle, DsCache/DsWire JSON contexts, ToolBinaryIdentity.
            var dsCheck = DsCacheSelfCheck.VerifyAot();
            if (!dsCheck.Ok)
                throw new InvalidDataException("DsCacheSelfCheck returned Ok=false.");

            // Pillar 4: PC Conversion engine (11 checkpoint keys + material/texture tables) + optional/explicit NativeShaderValidator.
            var shaderDir = WorkerJobExecutor.TryFindShaderToolsDirectory(explicitInjectorDir);
            var converterCheck = CampaignConversionEngine.SelfCheckAot(shaderDir, requireHardwareGpu: false);

            // Pillar 5: 8B DuplexControlProtocol + WorkerJsonContext / ControlJsonContext / Saves AOT checks.
            VerifyDuplexAndSavesAot();
            VerifyAgentCaptureReleaseOwnershipAsync().GetAwaiter().GetResult();
            using var cancel = new CancellationTokenSource();
            var recovery = WorkerJobExecutor.ExecuteAsync(
                new("self-check-recovery", WorkerCommands.WgsSaves, WgsSave: new(WgsSaveAction.Recover, ".")),
                new(), _ =>
                {
                    cancel.Cancel();
                    throw new CoreFailure("SAVE_RECOVERY_REQUIRED", "Self-check recovery error during cancellation.");
                }, cancel.Token).GetAwaiter().GetResult();
            if (recovery is not { Ok: false, Cancelled: false, Error.Code: "SAVE_RECOVERY_REQUIRED" })
                throw new InvalidDataException("The worker masked the save recovery error during cancellation.");

            var shaderSummary = converterCheck.ShaderCheck is { } shader
                ? $"hash={shader.SampleHashHex},gpu={shader.HardwareDeviceAvailable}"
                : "skipped(not-present)";

            Console.WriteLine(FormattableString.Invariant(
                $"AOT_SELF_CHECK_PASS (sqlite={converterCheck.SqliteVersion}, pcResources={pcResources.Count}, dsScenes={dsCheck.Scenes}, dsScnr={dsCheck.ScnrSlots}, dsSmallAssets={dsCheck.SmallAssets}, shader={shaderSummary}, duplex=Worker+Control+Saves, captureRelease=ok, recovery={recovery.Error.Code})"));
            return 0;
        }
        catch (CliArgumentException ex)
        {
            Console.Error.WriteLine($"ARGUMENT_ERROR: {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"AOT_SELF_CHECK_FAIL: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    public static async Task<int> RunCommandAsync(string[] args, CancellationToken ct)
    {
        var command = args[0];
        var (request, context, emitJson) = command switch
        {
            WorkerCommands.ConvertPc => ParseConvertPc(args),
            WorkerCommands.BuildDsOverlay or WorkerCommands.BuildDsStandalone => ParseBuildDs(args),
            WorkerCommands.VerifyCache => ParseVerifyCache(args),
            WorkerCommands.WgsSaves => ParseWgsSaves(args),
            _ => throw new CliArgumentException($"Unknown command '{command}'.")
        };

        var lastStage = string.Empty;
        var lastTick = 0L;
        var progressGate = new object();

        void OnProgress(ConversionProgressFrame frame)
        {
            if (emitJson)
                return;

            var now = Stopwatch.GetTimestamp();
            var stageChanged = !string.Equals(lastStage, frame.Stage, StringComparison.Ordinal);
            var isTerminal = frame.Total > 0 && frame.Completed >= frame.Total;
            if (!stageChanged && !isTerminal && Stopwatch.GetElapsedTime(lastTick).TotalMilliseconds < 250)
                return;

            lock (progressGate)
            {
                lastStage = frame.Stage;
                lastTick = now;
                var pct = frame.Fraction.HasValue
                    ? $"{frame.Fraction.Value * 100.0:F1}%"
                    : frame.Total > 0
                        ? $"{frame.Completed}/{frame.Total}"
                        : "...";
                var item = string.IsNullOrWhiteSpace(frame.CurrentItem) ? string.Empty : $" | {frame.CurrentItem}";
                Console.Out.WriteLine($"[{frame.StageIndex}/{frame.StageCount}] {frame.Stage} ({pct}){item}");
            }
        }

        var reply = await WorkerJobExecutor.ExecuteAsync(request, context, OnProgress, ct).ConfigureAwait(false);

        if (emitJson)
        {
            var json = JsonSerializer.Serialize(reply, WorkerJsonContext.Default.WorkerJobReply);
            Console.Out.WriteLine(json);
        }
        else if (reply.Ok)
        {
            Console.Out.WriteLine(reply.Message ?? $"{command} succeeded.");
        }
        else
        {
            var code = reply.Error?.Code ?? (reply.Cancelled ? "OPERATION_CANCELLED" : "WORKER_JOB_FAILED");
            Console.Error.WriteLine($"[{code}] {reply.Error?.Message ?? reply.Message ?? "Operation failed."}");
        }

        return reply.Ok ? 0 : reply.Cancelled ? 130 : 1;
    }

    private static void VerifyDuplexAndSavesAot()
    {
        var wJson = WorkerJsonContext.Default;
        var cJson = ControlJsonContext.Default;

        var saveReq = new WgsSaveRequest(
            Action: WgsSaveAction.List,
            BackupDirectory: @"C:\aot-check\backups",
            Controls: new ForgeControlEdit("self-check", SquadCommandKey: "x", SpartanScanKey: "c"));
        var jobReq = new WorkerJobRequest("aot-job", WorkerCommands.WgsSaves, WgsSave: saveReq);
        var reqFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, jobReq, wJson.WorkerJobRequest);
        var reqHeader = DuplexFrameHeader.Parse(reqFrame.AsSpan(0, DuplexFrameHeader.Size));
        var reqBack = DuplexControlProtocol.Decode(reqFrame.AsSpan(DuplexFrameHeader.Size), wJson.WorkerJobRequest);
        if (reqHeader.Kind != ControlFrameKind.Request || reqBack.JobId != jobReq.JobId || reqBack.Command != WorkerCommands.WgsSaves)
            throw new InvalidDataException("WorkerJobRequest duplex roundtrip failed.");

        var progress = new ConversionProgressFrame("aot-job", "self-check", 1, 1, 1, 1, 1.0, "ok", "ok");
        var progJson = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(progress, wJson.ConversionProgressFrame));
        if (!progJson.Contains("\"jobId\"", StringComparison.Ordinal) || !progJson.Contains("\"stageIndex\"", StringComparison.Ordinal))
            throw new InvalidDataException("WorkerJsonContext did not emit camelCase ConversionProgressFrame.");
        var progFrame = DuplexControlProtocol.Encode(ControlFrameKind.Push, progress, wJson.ConversionProgressFrame);
        if (DuplexControlProtocol.Decode(progFrame.AsSpan(DuplexFrameHeader.Size), wJson.ConversionProgressFrame) != progress)
            throw new InvalidDataException("ConversionProgressFrame duplex roundtrip failed.");

        var cancel = new WorkerCancelFrame("aot-job", "self-check");
        var cancelFrame = DuplexControlProtocol.Encode(ControlFrameKind.Cancel, cancel, wJson.WorkerCancelFrame);
        if (DuplexControlProtocol.Decode(cancelFrame.AsSpan(DuplexFrameHeader.Size), wJson.WorkerCancelFrame) != cancel)
            throw new InvalidDataException("WorkerCancelFrame duplex roundtrip failed.");

        var reply = new WorkerJobReply(
            JobId: "aot-job",
            Ok: true,
            Message: "ok",
            WgsSave: new WgsSaveResult(
                Action: WgsSaveAction.List,
                Locations: [new SaveLocation("loc1", @"C:\aot-check\wgs", ["p1"], true, 3, 1024)],
                Backups: [new BackupSummary("bk1", "CampaignWgs", "auto", DateTimeOffset.UnixEpoch, 3, 1024)],
                Recovery: [new SaveRecovery("rc1", "loc1", "bk1", "Committed")],
                BackupDirectory: @"C:\aot-check\backups",
                DiscoveryErrors: [],
                SelectedLocationId: "loc1",
                ControlsWrite: new ForgeControlWriteSummary("p1", @"C:\aot-check\blob", @"C:\aot-check\cb", false, new string('0', 64))));
        var replyFrame = DuplexControlProtocol.Encode(ControlFrameKind.Reply, reply, wJson.WorkerJobReply);
        var replyBack = DuplexControlProtocol.Decode(replyFrame.AsSpan(DuplexFrameHeader.Size), wJson.WorkerJobReply);
        if (!replyBack.Ok || replyBack.WgsSave is not { Locations.Length: 1, Backups.Length: 1, Recovery.Length: 1 })
            throw new InvalidDataException("WorkerJobReply duplex roundtrip failed.");

        var dsReq = new WorkerJobRequest(
            "aot-ds",
            WorkerCommands.BuildDsOverlay,
            BuildDs: new WorkerBuildDsRequest(@"C:\aot-check\x1", @"C:\aot-check\ds", AllowReplace: true));
        var dsReqFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, dsReq, wJson.WorkerJobRequest);
        var dsReqBack = DuplexControlProtocol.Decode(dsReqFrame.AsSpan(DuplexFrameHeader.Size), wJson.WorkerJobRequest);
        if (dsReqBack.BuildDs != dsReq.BuildDs)
            throw new InvalidDataException("WorkerBuildDsRequest duplex roundtrip failed.");

        var dsReply = new WorkerJobReply(
            JobId: "aot-ds",
            Ok: true,
            Message: "ok",
            DsBuild: new WorkerDsBuildResult(
                DsRuntimeKind.Overlay,
                @"C:\aot-check\ds",
                @"C:\aot-check\ds\ds-overlay-manifest.json",
                @"C:\aot-check\ds\payload",
                new string('0', 64),
                15,
                317,
                1024,
                1024,
                Warnings: ["sample-warning"], X1Root: @"C:ot-check\Mount"));
        var dsReplyFrame = DuplexControlProtocol.Encode(ControlFrameKind.Reply, dsReply, wJson.WorkerJobReply);
        var dsReplyBack = DuplexControlProtocol.Decode(dsReplyFrame.AsSpan(DuplexFrameHeader.Size), wJson.WorkerJobReply);
        if (!dsReplyBack.Ok || dsReplyBack.DsBuild is not { X1Root: @"C:ot-check\Mount", Warnings: ["sample-warning"] })
            throw new InvalidDataException("WorkerDsBuildResult duplex roundtrip failed.");

        var ctrlReq = new ControlRequest(
            RequestId: "aot-ctrl",
            Command: ControlCommands.CaptureForgeConversionInputs,
            ConversionCapture: new ForgeConversionCaptureRequest(@"C:\aot-check\cache", StagedMaps: []));
        var ctrlFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, ctrlReq, cJson.ControlRequest);
        var ctrlBack = DuplexControlProtocol.Decode(ctrlFrame.AsSpan(DuplexFrameHeader.Size), cJson.ControlRequest);
        if (ctrlBack.Command != ControlCommands.CaptureForgeConversionInputs || ctrlBack.ConversionCapture?.CacheRoot != @"C:\aot-check\cache")
            throw new InvalidDataException("ControlRequest duplex roundtrip failed.");

        var ctrlReply = new ControlReply(
            RequestId: "aot-ctrl",
            Ok: true,
            Outcome: CommandOutcomeKind.Applied,
            ConversionCapture: new ForgeConversionCaptureResult("pkg", @"C:\forge", new string('A', 64), 1, "schema.json", new string('B', 64), 1, [], [],
                ActivatedByCapture: true, CapturedForgePid: 1234, CapturedForgeCreationFileTime: 133_000_000L));
        var ctrlReplyFrame = DuplexControlProtocol.Encode(ControlFrameKind.Reply, ctrlReply, cJson.ControlReply);
        var ctrlReplyBack = DuplexControlProtocol.Decode(ctrlReplyFrame.AsSpan(DuplexFrameHeader.Size), cJson.ControlReply);
        if (!ctrlReplyBack.Ok || ctrlReplyBack.ConversionCapture is not { PackageFullName: "pkg", ActivatedByCapture: true, CapturedForgePid: 1234, CapturedForgeCreationFileTime: 133_000_000L })
            throw new InvalidDataException("ControlReply duplex roundtrip failed.");

        var releaseReq = new ControlRequest(
            RequestId: "aot-rel",
            Command: ControlCommands.ReleaseConversionForge,
            ReleaseConversionForge: new ForgeReleaseCaptureRequest(1234, 133_000_000L, 10_000));
        var releaseFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, releaseReq, cJson.ControlRequest);
        var releaseBack = DuplexControlProtocol.Decode(releaseFrame.AsSpan(DuplexFrameHeader.Size), cJson.ControlRequest);
        if (releaseBack.Command != ControlCommands.ReleaseConversionForge || releaseBack.ReleaseConversionForge != releaseReq.ReleaseConversionForge)
            throw new InvalidDataException("ReleaseConversionForge duplex roundtrip failed.");

        if (ForgeControlProfile.NameHash("ControlsComponent") == 0)
            throw new InvalidDataException("ForgeControlProfile.NameHash returned 0.");
        _ = new Win32ForgeProcessGate().IsForgeRunning();
    }

    private static (WorkerJobRequest Request, WorkerExecutionContext Context, bool EmitJson) ParseConvertPc(string[] args)
    {
        string? source = null, output = null, agentPipe = null, probeExe = null, injectorDir = null, forgeRoot = null, pkg = null;
        var language = "English(US)";
        var keepRebuild = false;
        var menuOnly = false;
        var allowReplace = false;
        var emitJson = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--source": source = RequireValue(args, ref i, "--source"); break;
                case "--output": output = RequireValue(args, ref i, "--output"); break;
                case "--agent-pipe": agentPipe = RequireValue(args, ref i, "--agent-pipe"); break;
                case "--probe-exe": probeExe = RequireValue(args, ref i, "--probe-exe"); break;
                case "--injector-dir": injectorDir = RequireValue(args, ref i, "--injector-dir"); break;
                case "--forge-root": forgeRoot = RequireValue(args, ref i, "--forge-root"); break;
                case "--package": pkg = RequireValue(args, ref i, "--package"); break;
                case "--language": language = RequireValue(args, ref i, "--language"); break;
                case "--keep-rebuild-data": keepRebuild = true; break;
                case "--no-keep-rebuild-data": keepRebuild = false; break;
                case "--menu-only": menuOnly = true; break;
                case "--replace": allowReplace = true; break;
                case "--json": emitJson = true; break;
                default: throw new CliArgumentException($"Unknown argument for convert-pc: '{args[i]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(output))
            throw new CliArgumentException("convert-pc requires --source <x1Root> and --output <pcOutDir>.");

        if (menuOnly && allowReplace)
            throw new CliArgumentException("--menu-only and --replace are mutually exclusive.");

        var req = new WorkerJobRequest(
            JobId: NewCliJobId("convert-pc"),
            Command: WorkerCommands.ConvertPc,
            ConvertPc: new WorkerConvertPcRequest(
                SourceRoot: source,
                CacheRoot: output,
                ForgeRoot: forgeRoot,
                PackageFullName: pkg,
                Language: language,
                KeepRebuildData: keepRebuild,
                AgentPipeName: agentPipe,
                InjectorDirectory: injectorDir,
                AllowReplace: allowReplace));
        var ctx = new WorkerExecutionContext(agentPipe, injectorDir, probeExe, menuOnly);
        return (req, ctx, emitJson);
    }

    private static (WorkerJobRequest Request, WorkerExecutionContext Context, bool EmitJson) ParseBuildDs(string[] args)
    {
        var command = args[0];
        string? source = null, output = null, dsRoot = null;
        var allowReplace = false;
        var emitJson = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--source" or "--output":
                    if (i + 1 == args.Length)
                        throw new CliArgumentException(WorkerJobExecutor.DsBuildRequiredInputs);
                    if (args[i++] == "--source")
                        source = args[i];
                    else
                        output = args[i];
                    break;
                case "--replace": allowReplace = true; break;
                case "--ds-base" when command == WorkerCommands.BuildDsStandalone:
                    dsRoot = RequireValue(args, ref i, "--ds-base"); break;
                case "--json": emitJson = true; break;
                default: throw new CliArgumentException($"Unknown argument for {command}: '{args[i]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(output))
            throw new CliArgumentException(WorkerJobExecutor.DsBuildRequiredInputs);

        var req = new WorkerJobRequest(
            JobId: NewCliJobId(command),
            Command: command,
            BuildDs: new WorkerBuildDsRequest(source, output, allowReplace, dsRoot));
        return (req, new WorkerExecutionContext(), emitJson);
    }

    private static (WorkerJobRequest Request, WorkerExecutionContext Context, bool EmitJson) ParseVerifyCache(string[] args)
    {
        string? kindRaw = null, targetPath = null, x1SourceRoot = null;
        var full = true;
        var emitJson = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--kind": kindRaw = RequireValue(args, ref i, "--kind"); break;
                case "--path": targetPath = RequireValue(args, ref i, "--path"); break;
                case "--x1-source": x1SourceRoot = RequireValue(args, ref i, "--x1-source"); break;
                case "--full": full = true; break;
                case "--fast": full = false; break;
                case "--json": emitJson = true; break;
                default: throw new CliArgumentException($"Unknown argument for verify-cache: '{args[i]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(kindRaw) || string.IsNullOrWhiteSpace(targetPath))
            throw new CliArgumentException("verify-cache requires --kind pc|ds-overlay|ds-standalone and --path <targetDir>.");

        var kind = kindRaw.ToLowerInvariant() switch
        {
            "pc" or "pc-campaign" or "pccampaign" => WorkerVerifyKind.PcCampaign,
            "ds-overlay" or "overlay" or "dsoverlay" => WorkerVerifyKind.DsOverlay,
            "ds-standalone" or "standalone" or "dsstandalone" => WorkerVerifyKind.DsStandalone,
            _ => throw new CliArgumentException($"Unsupported --kind '{kindRaw}'. Expected pc, ds-overlay, or ds-standalone.")
        };

        var req = new WorkerJobRequest(
            JobId: NewCliJobId("verify"),
            Command: WorkerCommands.VerifyCache,
            VerifyCache: new WorkerVerifyCacheRequest(kind, targetPath, full, x1SourceRoot));
        return (req, new WorkerExecutionContext(), emitJson);
    }

    private static (WorkerJobRequest Request, WorkerExecutionContext Context, bool EmitJson) ParseWgsSaves(string[] args)
    {
        string? actionRaw = null, backupDir = null, savePath = null, saveId = null, backupId = null, label = null;
        string? recoveryId = null, cacheId = null, pkgVer = null, squad = null, scan = null, revision = null;
        bool overwrite = false, emitJson = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--action": actionRaw = RequireValue(args, ref i, "--action"); break;
                case "--backup-dir": backupDir = RequireValue(args, ref i, "--backup-dir"); break;
                case "--save-path": savePath = RequireValue(args, ref i, "--save-path"); break;
                case "--save-id": saveId = RequireValue(args, ref i, "--save-id"); break;
                case "--backup-id": backupId = RequireValue(args, ref i, "--backup-id"); break;
                case "--label": label = RequireValue(args, ref i, "--label"); break;
                case "--recovery-id": recoveryId = RequireValue(args, ref i, "--recovery-id"); break;
                case "--cache-id": cacheId = RequireValue(args, ref i, "--cache-id"); break;
                case "--package-version": pkgVer = RequireValue(args, ref i, "--package-version"); break;
                case "--squad": squad = RequireValue(args, ref i, "--squad").Trim().ToLowerInvariant(); break;
                case "--scan": scan = RequireValue(args, ref i, "--scan").Trim().ToLowerInvariant(); break;
                case "--revision": revision = RequireValue(args, ref i, "--revision"); break;
                case "--overwrite": overwrite = true; break;
                case "--json": emitJson = true; break;
                default: throw new CliArgumentException($"Unknown argument for wgs-saves: '{args[i]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(actionRaw) || string.IsNullOrWhiteSpace(backupDir))
            throw new CliArgumentException("wgs-saves requires --action and --backup-dir <dir>.");

        var action = actionRaw.ToLowerInvariant() switch
        {
            "list" => WgsSaveAction.List,
            "backup" => WgsSaveAction.Backup,
            "restore" => WgsSaveAction.Restore,
            "delete" => WgsSaveAction.Delete,
            "recover" => WgsSaveAction.Recover,
            "controls-read" => WgsSaveAction.ControlsRead,
            "controls-apply" => WgsSaveAction.ControlsApply,
            "controls-repair" => WgsSaveAction.ControlsRepair,
            _ => throw new CliArgumentException($"Unsupported --action '{actionRaw}'.")
        };

        if (action == WgsSaveAction.ControlsApply && string.IsNullOrWhiteSpace(revision))
            throw new CliArgumentException("controls-apply requires --revision from controls-read.");
        ForgeControlEdit? controls = revision is null ? null : new(revision, squad, scan, overwrite);

        var req = new WorkerJobRequest(
            JobId: NewCliJobId("wgs"),
            Command: WorkerCommands.WgsSaves,
            WgsSave: new WgsSaveRequest(action, backupDir, savePath, saveId, backupId, label, recoveryId, cacheId, pkgVer, controls));
        return (req, new WorkerExecutionContext(), emitJson);
    }

    internal static string RequireValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
            throw new CliArgumentException($"Option '{optionName}' requires a value.");
        return args[++index];
    }

    private static string NewCliJobId(string prefix) =>
        string.Create(CultureInfo.InvariantCulture, $"cli-{prefix}-{Guid.NewGuid():N}");

    private static async Task VerifyAgentCaptureReleaseOwnershipAsync()
    {
        var name = "capture-fixture-" + Guid.NewGuid().ToString("N");
        await using var gateway = new AgentConversionGateway(name);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var json = ControlJsonContext.Default;
        var owner = new AgentSnapshot("owner", 1, 1, 10, "Detached", false, 0, 0, 0, null, null, null, DateTimeOffset.UnixEpoch);
        var target = new ForgeReleaseCaptureRequest(123, 456);
        NamedPipeServerStream Open() => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        async Task<ControlRequest> Receive(Stream pipe)
        {
            var hdr = new byte[DuplexFrameHeader.Size];
            await pipe.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
            var parsed = DuplexFrameHeader.Parse(hdr);
            if (parsed.Kind != ControlFrameKind.Request)
                throw new InvalidDataException($"Expected Request frame, got {parsed.Kind}.");
            var payload = new byte[parsed.PayloadLength];
            await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
            return DuplexControlProtocol.Decode(payload, json.ControlRequest);
        }

        async Task Reply(Stream pipe, ControlReply response) =>
            await pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Reply, response, json.ControlReply), ct).ConfigureAwait(false);

        await using (var first = Open())
        {
            var accept = first.WaitForConnectionAsync(ct);
            var capture = gateway.CaptureInputsAsync(new("fixture", ActivateIfNotRunning: false), ct);
            await accept.ConfigureAwait(false);
            var request = await Receive(first).ConfigureAwait(false);
            await Reply(first, new(request.RequestId, true, CommandOutcomeKind.Applied, Agent: owner,
                ConversionCapture: new("fixture", "fixture", null, 0, null, null, 0, [], [], true, target.Pid, target.CreationFileTime))).ConfigureAwait(false);
            await capture.ConfigureAwait(false);

            foreach (var code in new[] { "OPERATION_CONFLICT", "FORGE_EXIT_UNCONFIRMED" })
            {
                var release = gateway.ReleaseForgeSessionAsync(ct);
                var retry = await Receive(first).ConfigureAwait(false);
                if (retry.ReleaseConversionForge != target)
                    throw new InvalidDataException("Retry did not address the exact captured Forge tuple.");
                await Reply(first, new(retry.RequestId, false, CommandOutcomeKind.Failed, Error: new(code, "fixture"))).ConfigureAwait(false);
                try
                {
                    await release.ConfigureAwait(false);
                    throw new InvalidOperationException("Rejected cleanup was reported as successful.");
                }
                catch (CoreFailure ex) when (ex.Code == code) { }
            }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var interrupted = gateway.ReleaseForgeSessionAsync(cancel.Token);
            var interruptedReq = await Receive(first).ConfigureAwait(false);
            if (interruptedReq.ReleaseConversionForge != target)
                throw new InvalidDataException("Interrupted release did not retain capture identity.");
            cancel.Cancel();
            try
            {
                await interrupted.ConfigureAwait(false);
                throw new InvalidOperationException("Cancelled release did not throw OperationCanceledException.");
            }
            catch (OperationCanceledException) { }
        }

        foreach (var instance in new[] { "replacement", owner.InstanceId })
        {
            await using var peer = Open();
            var accept = peer.WaitForConnectionAsync(ct);
            var release = gateway.ReleaseForgeSessionAsync(ct);
            await accept.ConfigureAwait(false);
            await peer.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Push,
                new ControlPush("Snapshot", instance, 1, Agent: owner with { InstanceId = instance }), json.ControlPush), ct).ConfigureAwait(false);
            if (instance != owner.InstanceId)
            {
                try
                {
                    await release.ConfigureAwait(false);
                    throw new InvalidOperationException("A replacement daemon was allowed to confirm release.");
                }
                catch (CoreFailure) { }
                if (await peer.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("Replacement connection did not close without sending a command.");
                continue;
            }

            var retry = await Receive(peer).ConfigureAwait(false);
            if (retry.ReleaseConversionForge != target)
                throw new InvalidDataException("Reconnected owner did not receive the original tuple.");
            await Reply(peer, new(retry.RequestId, true, CommandOutcomeKind.AcceptedPending)).ConfigureAwait(false);
            if (release.IsCompleted)
                throw new InvalidDataException("AcceptedPending completed release prematurely.");
            await Reply(peer, new(retry.RequestId, true, CommandOutcomeKind.Applied)).ConfigureAwait(false);
            await release.WaitAsync(ct).ConfigureAwait(false);
        }

        await gateway.ReleaseForgeSessionAsync(ct).ConfigureAwait(false);
    }
}
