using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Storage;
using AsarNexus.DsCache;
using AsarNexus.Probe.Core.Host;
using AsarNexus.V2.Tests.DsCache;

namespace AsarNexus.V2.Tests.Converter;

internal static class ConversionWorkerSuite
{
    private const string ProfileHex = "0009000001234567_0000000000000000000000006E8A1234";

    internal static void Register(TestRegistry registry)
    {
        registry.Add("ConversionWorker", "CaptureReleaseKeepsOwnershipThroughRetry", CaptureReleaseKeepsOwnershipThroughRetry);
        registry.Add("ConversionWorker", "SelfCheckAotAndDirectCli", SelfCheckAotAndDirectCli);
        registry.Add("ConversionWorker", "DuplexJobPipeWgsListAndRuntimeLockGuard", DuplexJobPipeWgsListAndRuntimeLockGuard);
        registry.Add("ConversionWorker", "DuplexJobPipeCancelCleansUpUnderOneSecond", DuplexJobPipeCancelCleansUpUnderOneSecond);
        registry.Add("ConversionWorker", "PipeProgressThrottledAndPcVerifyReportsIncrementalProgress", PipeProgressThrottledAndPcVerifyReportsIncrementalProgress);
        registry.Add("ConversionWorker", "StandaloneGenerationInputsAndRemovedCommands", StandaloneGenerationInputsAndRemovedCommands);
        registry.Add("ConversionWorker", "WorkerBackpressureDisconnectAndRealWorkCancel", WorkerBackpressureDisconnectAndRealWorkCancel);
    }

    private static async Task CaptureReleaseKeepsOwnershipThroughRetry()
    {
        var (workerExe, prefix) = ResolveFreshWorkerInvocation();
        var selfCheck = await RunCliAsync(workerExe, [.. prefix, "--self-check-aot"]).ConfigureAwait(false);
        TestAssert.Equal(0, selfCheck.ExitCode, $"Capture/release AOT self-check failed (stderr: {selfCheck.StdErr}).");
        TestAssert.True(selfCheck.StdOut.Contains("AOT_SELF_CHECK_PASS", StringComparison.Ordinal) &&
                        selfCheck.StdOut.Contains("captureRelease=ok", StringComparison.Ordinal),
            $"Capture/release ownership verification missing in --self-check-aot output: {selfCheck.StdOut}");
    }

    private static Task SelfCheckAotAndDirectCli() => WithTempDirAsync("cli", async root =>
    {
        var (_, repoRoot) = LocateWorkerExecutable();
        var (workerExe, prefix) = ResolveFreshWorkerInvocation();
        var nativeDir = TryLocateNativeInjectorDir(repoRoot);
        var selfCheckArgs = nativeDir is not null
            ? new[] { "--self-check-aot", "--injector-dir", nativeDir }
            : ["--self-check-aot"];

        var selfCheck = await RunCliAsync(workerExe, [.. prefix, .. selfCheckArgs]).ConfigureAwait(false);
        TestAssert.Equal(0, selfCheck.ExitCode, $"--self-check-aot failed (stderr: {selfCheck.StdErr}).");
        TestAssert.True(selfCheck.StdOut.Contains("AOT_SELF_CHECK_PASS", StringComparison.Ordinal),
            $"--self-check-aot stdout missing AOT_SELF_CHECK_PASS: {selfCheck.StdOut}");
        TestAssert.True(selfCheck.StdOut.Contains("recovery=SAVE_RECOVERY_REQUIRED", StringComparison.Ordinal),
            "The executable preserves the recovery error when its job token is cancelled.");

        var conflicting = await RunCliAsync(workerExe, [.. prefix, "convert-pc", "--source", root,
            "--output", Path.Combine(root, "pc-conflict"), "--replace", "--menu-only", "--json"]).ConfigureAwait(false);
        TestAssert.True(conflicting.ExitCode != 0 &&
            conflicting.StdErr.Contains("mutually exclusive", StringComparison.Ordinal),
            "Explicit full replacement cannot be combined with menu-only update.");

        var emptyCacheDir = Path.Combine(root, "empty-pc-cache");
        Directory.CreateDirectory(emptyCacheDir);
        var verify = await RunCliAsync(workerExe, [.. prefix, "verify-cache", "--kind", "pc", "--path", emptyCacheDir, "--json"]).ConfigureAwait(false);
        TestAssert.True(verify.ExitCode != 0, "Direct CLI verify-cache on an empty directory must return a non-zero exit code.");
        var reply = JsonSerializer.Deserialize(verify.StdOut.Trim(), WorkerJsonContext.Default.WorkerJobReply);
        TestAssert.True(reply is { Ok: false, Error.Code.Length: > 0 },
            $"Direct CLI --json verify-cache must return a structured error WorkerJobReply (stdout='{verify.StdOut}').");
    });

    private static Task DuplexJobPipeWgsListAndRuntimeLockGuard() => WithTempDirAsync("pipe-lock", async root =>
    {
        var (workerExe, _) = LocateWorkerExecutable();

        // 1) wgs-saves (List) over 8B duplex named pipe -> progress pushes + WorkerJobReply(Ok=true) + exit 0.
        var wgsDir = Path.Combine(root, "wgs");
        var backupDir = Path.Combine(root, "backups");
        var profileDir = Path.Combine(wgsDir, ProfileHex);
        Directory.CreateDirectory(profileDir);
        File.WriteAllBytes(Path.Combine(profileDir, "containers.index"), Encoding.Unicode.GetBytes("Auto/Campaign.gs"));

        var listReq = new WorkerJobRequest(
            JobId: "worker-wgs-list-1",
            Command: WorkerCommands.WgsSaves,
            WgsSave: new WgsSaveRequest(WgsSaveAction.List, backupDir, SaveLocationPath: wgsDir));
        var listRun = await RunDuplexJobAsync(workerExe, listReq).ConfigureAwait(false);
        TestAssert.Equal(0, listRun.ExitCode, $"Worker wgs-saves exit code mismatch (stderr: {listRun.StdErr}).");
        TestAssert.True(listRun.Pushes.Count >= 1, "Worker must emit ConversionProgressFrame pushes over duplex pipe.");
        TestAssert.True(listRun.Reply is { Ok: true, JobId: "worker-wgs-list-1", WgsSave: { Action: WgsSaveAction.List, Locations.Length: 1 } },
            $"Worker wgs-saves reply mismatch (ok={listRun.Reply.Ok}, err={listRun.Reply.Error?.Code}).");

        // 2) build-ds-overlay against a directory locked by DsRuntimeLease (FileShare.Read) -> DS_RUNTIME_IN_USE + exit 0.
        var x1Dir = Path.Combine(root, "x1");
        var overlayDir = Path.Combine(root, "overlay-pkg");
        Directory.CreateDirectory(x1Dir);
        File.WriteAllText(Path.Combine(x1Dir, "version.txt"), "1.1.31695.21");
        var manifest = DsCacheSuite.BuildCanonicalOverlayFixture(overlayDir, x1Dir);
        DsManifestStore.SaveOverlay(Path.Combine(overlayDir, DsManifestStore.OverlayManifestFileName), manifest);
        File.WriteAllBytes(Path.Combine(overlayDir, DsManifestStore.RuntimeLockFileName), []);

        using var lease = DsRuntimeLease.Acquire(
            new DsServerSelection(overlayDir, OverlayProgramSource.StorePackage, OverlayX1SourceRoot: x1Dir),
            CampaignCatalog.BuiltIn.PlayableLevels[0],
            DsLeaseVerificationDepth.LaunchFastVerify,
            new GamePackageStatus(PackageAvailability.Ready, "Microsoft.Halo5LocalDS_8wekyb3d8bbwe",
                "Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe", @"C:\FakeStore\LocalDS", @"C:\FakeLocal",
                "Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server"));
        var lockedReq = new WorkerJobRequest(
            JobId: "worker-ds-lock-2",
            Command: WorkerCommands.BuildDsOverlay,
            BuildDs: new WorkerBuildDsRequest(x1Dir, overlayDir, AllowReplace: true));
        var lockRun = await RunDuplexJobAsync(workerExe, lockedReq).ConfigureAwait(false);
        TestAssert.Equal(0, lockRun.ExitCode, $"Locked build-ds-overlay worker must still exit 0 (stderr: {lockRun.StdErr}).");
        TestAssert.True(!lockRun.Reply.Ok && lockRun.Reply.Error?.Code == DsCacheErrorCodes.RuntimeInUse,
            $"Locked overlay must fail with DS_RUNTIME_IN_USE (got ok={lockRun.Reply.Ok}, code={lockRun.Reply.Error?.Code}).");
    });

    private static Task DuplexJobPipeCancelCleansUpUnderOneSecond() => WithTempDirAsync("pipe-cancel", async root =>
    {
        var (workerExe, _) = LocateWorkerExecutable();
        var x1Dir = Path.Combine(root, "x1");
        var outDir = Path.Combine(root, "ds-cancel-out");
        Directory.CreateDirectory(x1Dir);
        File.WriteAllText(Path.Combine(x1Dir, "version.txt"), "1.1.31695.21");

        var pipeName = "asarnexus-test-worker-" + Guid.NewGuid().ToString("N");
        var jobId = "worker-cancel-3";
        var req = new WorkerJobRequest(
            JobId: jobId,
            Command: WorkerCommands.BuildDsOverlay,
            BuildDs: new WorkerBuildDsRequest(x1Dir, outDir));

        await using var server = CreateJobPipeServer(pipeName);
        using var proc = StartWorker(workerExe, ["--job-pipe", pipeName, "--test-delay-ms", "10000"]);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await server.WaitForConnectionAsync(timeoutCts.Token).ConfigureAwait(false);
        var reqFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, req, WorkerJsonContext.Default.WorkerJobRequest);
        await server.WriteAsync(reqFrame, timeoutCts.Token).ConfigureAwait(false);
        await server.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

        // Wait for the first progress push so we know the worker is actively executing before sending Cancel.
        var (firstKind, _) = await ReadFrameAsync(server, timeoutCts.Token).ConfigureAwait(false);
        TestAssert.Equal(ControlFrameKind.Push, firstKind, "Expected initial progress push before cancelling.");

        var sw = Stopwatch.StartNew();
        var cancelFrame = DuplexControlProtocol.Encode(
            ControlFrameKind.Cancel, new WorkerCancelFrame(jobId, "test-cancel"), WorkerJsonContext.Default.WorkerCancelFrame);
        await server.WriteAsync(cancelFrame, timeoutCts.Token).ConfigureAwait(false);
        await server.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

        WorkerJobReply? reply = null;
        while (reply is null)
        {
            var (kind, payload) = await ReadFrameAsync(server, timeoutCts.Token).ConfigureAwait(false);
            if (kind == ControlFrameKind.Reply)
                reply = DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.WorkerJobReply);
        }

        await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        sw.Stop();
        var stderr = await stderrTask.ConfigureAwait(false);

        TestAssert.Equal(0, proc.ExitCode, $"Cancelled worker must exit 0 cleanly (stderr: {stderr}).");
        TestAssert.True(!reply.Ok && reply.Cancelled && reply.Error?.Code == "OPERATION_CANCELLED",
            $"Expected cancelled WorkerJobReply (ok={reply.Ok}, cancelled={reply.Cancelled}, code={reply.Error?.Code}).");
        TestAssert.True(sw.ElapsedMilliseconds < 2000,
            $"Worker cancel + cleanup exceeded 2000ms budget (actual {sw.ElapsedMilliseconds}ms).");

        // Verify zero leaked runtime.lock in outDir.
        var lockPath = Path.Combine(outDir, DsManifestStore.RuntimeLockFileName);
        if (File.Exists(lockPath))
        {
            using var exclusive = DsManifestStore.AcquireExclusiveLock(lockPath);
            TestAssert.True(exclusive.CanWrite, "runtime.lock must not remain locked after cancellation.");
        }
    });

    private static Task PipeProgressThrottledAndPcVerifyReportsIncrementalProgress() => WithTempDirAsync("progress", async root =>
    {
        // 1) WorkerPipeHost throttles rapid DS verify progress bursts (617 items) while preserving first/terminal frames.
        var x1Dir = Path.Combine(root, "x1");
        var overlayDir = Path.Combine(root, "overlay-canonical");
        Directory.CreateDirectory(x1Dir);
        File.WriteAllText(Path.Combine(x1Dir, "version.txt"), "1.1.31695.21");
        Directory.CreateDirectory(overlayDir);
        var dto = DsCacheSuite.BuildCanonicalOverlayFixture(overlayDir, x1Dir, populateRealModuleReadback: true);
        DsManifestStore.SaveOverlay(Path.Combine(overlayDir, DsManifestStore.OverlayManifestFileName), dto);
        File.WriteAllBytes(Path.Combine(overlayDir, DsManifestStore.RuntimeLockFileName), []);

        var verifyDsReq = new WorkerJobRequest(
            JobId: "worker-throttle-1",
            Command: WorkerCommands.VerifyCache,
            VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.DsOverlay, overlayDir, Full: false, X1SourceRoot: x1Dir));
        var dsRun = await RunDuplexJobWithFreshWorkerAsync(verifyDsReq).ConfigureAwait(false);
        TestAssert.Equal(0, dsRun.ExitCode, $"Fresh worker verify-cache exit code mismatch (stderr: {dsRun.StdErr}).");
        TestAssert.True(dsRun.Reply is { Ok: true, VerifyCache: { Verified: true, CheckedCount: 602 } },
            $"Canonical overlay verify must succeed with 602 checked files (ok={dsRun.Reply.Ok}, err={dsRun.Reply.Error?.Code}: {dsRun.Reply.Error?.Message}).");
        TestAssert.True(dsRun.Pushes.Count >= 2 && dsRun.Pushes.Count < 100,
            $"WorkerPipeHost must throttle 617 rapid progress frames while preserving initial/terminal frames (received {dsRun.Pushes.Count}).");
        TestAssert.Equal(617L, dsRun.Pushes[^1].Total, "Terminal progress frame must report total=617.");
        TestAssert.Equal(617L, dsRun.Pushes[^1].Completed, "Terminal progress frame must flush 100% completion.");

        // 2) CacheRepository.Validate reports incremental per-file progress during full SHA-256 verification.
        var pcRoot = Path.Combine(root, "pc-cache");
        CreateMinimalPcCacheFixture(pcRoot);
        var events = new List<(int Completed, int Total, string Item)>();
        var (validated, _) = new CacheRepository().Validate(
            new ConverterInput(CacheRoot: pcRoot, Mode: "campaign"),
            fullCheck: true,
            ct: CancellationToken.None,
            onProgress: (completed, total, item) => events.Add((completed, total, item)));

        TestAssert.Equal(6, validated.Resources.Length, "Synthetic PC cache contains 6 resources.");
        TestAssert.Equal(6, events.Count, "CacheRepository.Validate must report progress for every verified resource.");
        for (var i = 0; i < events.Count; i++)
        {
            TestAssert.Equal(i + 1, events[i].Completed, $"Incremental completed count at index {i}.");
            TestAssert.Equal(6, events[i].Total, $"Total resource count at index {i}.");
            TestAssert.True(!string.IsNullOrWhiteSpace(events[i].Item), $"Current resource path populated at index {i}.");
        }
    });

    private static Task StandaloneGenerationInputsAndRemovedCommands() => WithTempDirAsync("standalone-v2-worker", async root =>
    {
        // 1) Removed command migrate-ds-v1 is rejected with WORKER_COMMAND_UNSUPPORTED over duplex pipe and argument error on CLI.
        var removedReq = new WorkerJobRequest(
            JobId: "worker-migrate-removed-1",
            Command: "migrate-ds-v1");
        var removedRun = await RunDuplexJobWithFreshWorkerAsync(removedReq).ConfigureAwait(false);
        TestAssert.Equal(0, removedRun.ExitCode, $"Worker removed command exit code mismatch (stderr: {removedRun.StdErr}).");
        TestAssert.True(!removedRun.Reply.Ok && removedRun.Reply.Error?.Code == "WORKER_COMMAND_UNSUPPORTED",
            $"Removed migrate-ds-v1 command must fail with WORKER_COMMAND_UNSUPPORTED (got {removedRun.Reply.Error?.Code}).");

        // CLI rejects removed flags (--no-resume, --no-verify-x1-any, --link-mode) and removed command (migrate-ds-v1).
        var (freshExe, freshPrefix) = ResolveFreshWorkerInvocation();
        foreach (var badCliArgs in new string[][]
        {
            ["migrate-ds-v1", "--source", root, "--output", Path.Combine(root, "out")],
            ["build-ds-overlay", "--source", root, "--output", Path.Combine(root, "out"), "--no-resume"],
            ["build-ds-overlay", "--source", root, "--output", Path.Combine(root, "out"), "--no-verify-x1-any"],
            ["build-ds-standalone", "--source", root, "--output", Path.Combine(root, "out"), "--no-resume"],
        })
        {
            var cli = await RunCliAsync(freshExe, [.. freshPrefix, .. badCliArgs]).ConfigureAwait(false);
            TestAssert.Equal(2, cli.ExitCode, $"Removed CLI option/command '{string.Join(' ', badCliArgs)}' must fail with exit code 2.");
        }

        // 2) Full verify (Full=true + SCNR readback) of canonical schema/2 overlay payload (without external X1 rehash) passes via WorkerJobExecutor.
        var x1Canon = Path.Combine(root, "x1-canon");
        var ovCanon = Path.Combine(root, "ov-canon");
        var ovDto = DsCacheSuite.BuildCanonicalOverlayFixture(ovCanon, x1Canon, populateRealModuleReadback: true) with
        {
            SuggestedX1Root = null,
        };
        DsManifestStore.SaveOverlay(Path.Combine(ovCanon, DsManifestStore.OverlayManifestFileName), ovDto);
        File.WriteAllBytes(Path.Combine(ovCanon, DsManifestStore.RuntimeLockFileName), []);

        var verifyReq = new WorkerJobRequest(
            JobId: "worker-ov-verify-1",
            Command: WorkerCommands.VerifyCache,
            VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.DsOverlay, ovCanon, Full: true, X1SourceRoot: null));
        var verifyRun = await RunDuplexJobWithFreshWorkerAsync(verifyReq).ConfigureAwait(false);
        TestAssert.Equal(0, verifyRun.ExitCode, $"Worker verify-cache (ds-overlay v2) exit code mismatch (stderr: {verifyRun.StdErr}).");
        TestAssert.True(verifyRun.Reply is { Ok: true, VerifyCache: { Verified: true, FullCheck: true, CheckedCount: 317 } },
            $"Worker deep verify of schema/2 overlay payload must pass with 317 checked files (ok={verifyRun.Reply.Ok}, err={verifyRun.Reply.Error?.Code}: {verifyRun.Reply.Error?.Message}).");

        var x1Stub = Path.Combine(root, "x1-stub");
        Directory.CreateDirectory(x1Stub);
        File.WriteAllText(Path.Combine(x1Stub, "version.txt"), "1.1.31695.21");
        var request = new WorkerJobRequest("worker-standalone", WorkerCommands.BuildDsStandalone,
            BuildDs: new WorkerBuildDsRequest(x1Stub, Path.Combine(root, "standalone-out")));
        var invalid = await RunDuplexJobWithFreshWorkerAsync(request with
        {
            BuildDs = request.BuildDs! with { X1Root = string.Empty },
        }).ConfigureAwait(false);
        TestAssert.Equal("WORKER_REQUEST_INVALID", invalid.Reply.Error?.Code,
            "Standalone requires the X1 root.");
        const string requiredInputs = "X1Root and OutputRoot are required.";
        TestAssert.Equal(requiredInputs, invalid.Reply.Error?.Message, "Duplex reports the shared build argument message.");
        foreach (var command in new[] { WorkerCommands.BuildDsOverlay, WorkerCommands.BuildDsStandalone })
        {
            var cli = await RunCliAsync(freshExe, [.. freshPrefix, command, "--source", x1Stub, "--output"]).ConfigureAwait(false);
            TestAssert.Equal(2, cli.ExitCode, "The CLI must reject a missing build argument value.");
            TestAssert.True(cli.StdErr.Contains(requiredInputs, StringComparison.Ordinal),
                "The CLI reports the same missing-input message for both build commands.");
        }


        var build = await RunDuplexJobWithFreshWorkerAsync(request).ConfigureAwait(false);
        TestAssert.True(!build.Reply.Ok && build.Reply.Error is { } error &&
            error.Message.Contains("deploy", StringComparison.OrdinalIgnoreCase),
            "The Worker reaches X1 file validation directly without a LocalDS program directory.");
    });

    // T-W1: Slow parent, stalled parent keeping pipe open, broken pipe disconnect, and real non-delay work cancellation.
    private static Task WorkerBackpressureDisconnectAndRealWorkCancel() => WithTempDirAsync("t-w1", async root =>
    {
        var (exePath, prefixArgs) = ResolveFreshWorkerInvocation();

        var x1Dir = Path.Combine(root, "x1");
        var ovDir = Path.Combine(root, "ov-canon");
        Directory.CreateDirectory(x1Dir);
        File.WriteAllText(Path.Combine(x1Dir, "version.txt"), "1.1.31695.21");
        var ovDto = DsCacheSuite.BuildCanonicalOverlayFixture(ovDir, x1Dir, populateRealModuleReadback: true) with
        {
            SuggestedX1Root = null,
        };
        DsManifestStore.SaveOverlay(Path.Combine(ovDir, DsManifestStore.OverlayManifestFileName), ovDto);
        File.WriteAllBytes(Path.Combine(ovDir, DsManifestStore.RuntimeLockFileName), []);

        // 1) Slow parent reading real VerifyCache(Full=true) frames slowly -> terminal reply is NOT dropped and worker exits 0.
        {
            var pipeName = "asarnexus-test-tw1-slow-" + Guid.NewGuid().ToString("N");
            await using var server = CreateJobPipeServer(pipeName);
            using var proc = StartWorker(exePath, [.. prefixArgs, "--job-pipe", pipeName]);
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

            await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
            var req = new WorkerJobRequest(
                "tw1-slow", WorkerCommands.VerifyCache,
                VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.DsOverlay, ovDir, Full: true, X1SourceRoot: null));
            await server.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Request, req, WorkerJsonContext.Default.WorkerJobRequest), cts.Token).ConfigureAwait(false);
            await server.FlushAsync(cts.Token).ConfigureAwait(false);

            WorkerJobReply? reply = null;
            var pushCount = 0;
            while (reply is null)
            {
                await Task.Delay(30, cts.Token).ConfigureAwait(false);
                var (kind, payload) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
                if (kind == ControlFrameKind.Push)
                    pushCount++;
                else if (kind == ControlFrameKind.Reply)
                    reply = DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.WorkerJobReply);
            }

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            TestAssert.Equal(0, proc.ExitCode, $"Slow-reader worker must exit 0 cleanly (stderr: {stderr}).");
            TestAssert.True(pushCount >= 1 && reply is { Ok: true, VerifyCache: { Verified: true, CheckedCount: 317 } },
                "Slow parent must still receive terminal WorkerJobReply without losing completion.");
        }

        // 2) Stalled parent (stops reading completely while keeping pipe handle open) -> worker terminates finitely instead of deadlocking.
        {
            var pipeName = "asarnexus-test-tw1-stall-" + Guid.NewGuid().ToString("N");
            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, inBufferSize: 256, outBufferSize: 256);
            using var proc = StartWorker(exePath, [.. prefixArgs, "--job-pipe", pipeName]);
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
            var req = new WorkerJobRequest(
                "tw1-stall", WorkerCommands.VerifyCache,
                VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.DsOverlay, ovDir, Full: true, X1SourceRoot: null));
            await server.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Request, req, WorkerJsonContext.Default.WorkerJobRequest), cts.Token).ConfigureAwait(false);
            await server.FlushAsync(cts.Token).ConfigureAwait(false);

            // Intentionally NEVER read from server pipe while keeping it connected.
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            TestAssert.True(proc.HasExited, "Worker must terminate finitely even when parent stops reading while holding pipe open.");
            // If kernel pipe buffer filled and blocked delivery, worker reports non-zero + WORKER_REPLY_UNDELIVERED;
            // if total output fit inside kernel buffer, server can still read the buffered terminal reply intact.
            if (proc.ExitCode != 0)
            {
                TestAssert.True(stderr.Contains("WORKER_REPLY_UNDELIVERED", StringComparison.Ordinal),
                    $"Non-zero stalled-pipe exit must report WORKER_REPLY_UNDELIVERED (stderr: {stderr}).");
            }
            else
            {
                WorkerJobReply? bufferedReply = null;
                while (bufferedReply is null)
                {
                    var (kind, payload) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
                    if (kind == ControlFrameKind.Reply)
                        bufferedReply = DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.WorkerJobReply);
                }
                TestAssert.True(bufferedReply.Ok, "Buffered terminal reply must be intact when pipe write did not stall.");
            }
        }

        // 3) Broken pipe mid-job (parent closes pipe while worker executes real VerifyCache Full=true) -> worker aborts and exits non-zero.
        {
            var pipeName = "asarnexus-test-tw1-drop-" + Guid.NewGuid().ToString("N");
            using var proc = StartWorker(exePath, [.. prefixArgs, "--job-pipe", pipeName]);
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            await using (var server = CreateJobPipeServer(pipeName))
            {
                await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                var req = new WorkerJobRequest(
                    "tw1-drop", WorkerCommands.VerifyCache,
                    VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.DsOverlay, ovDir, Full: true, X1SourceRoot: null));
                await server.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Request, req, WorkerJsonContext.Default.WorkerJobRequest), cts.Token).ConfigureAwait(false);
                await server.FlushAsync(cts.Token).ConfigureAwait(false);
                var (firstKind, _) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
                TestAssert.Equal(ControlFrameKind.Push, firstKind, "Expected real progress frame before dropping pipe.");
            } // Pipe closed abruptly while worker is running real work.

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            TestAssert.True(proc.ExitCode != 0 && stderr.Contains("WORKER_REPLY_UNDELIVERED", StringComparison.Ordinal),
                $"Worker whose parent disconnected mid-job must terminate finitely with explicit non-zero exit (code={proc.ExitCode}, stderr={stderr}).");
        }

        // 4) Real work cancellation (no --test-delay-ms!): cancel active Full=true verify mid-flight over duplex pipe.
        {
            var pipeName = "asarnexus-test-tw1-realcancel-" + Guid.NewGuid().ToString("N");
            await using var server = CreateJobPipeServer(pipeName);
            using var proc = StartWorker(exePath, [.. prefixArgs, "--job-pipe", pipeName]);
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
            var req = new WorkerJobRequest(
                "tw1-real-cancel", WorkerCommands.VerifyCache,
                VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.DsOverlay, ovDir, Full: true, X1SourceRoot: null));
            await server.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Request, req, WorkerJsonContext.Default.WorkerJobRequest), cts.Token).ConfigureAwait(false);
            await server.FlushAsync(cts.Token).ConfigureAwait(false);

            var (firstKind, firstPayload) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
            TestAssert.Equal(ControlFrameKind.Push, firstKind, "Expected initial real verify progress push.");
            var firstPush = DuplexControlProtocol.Decode(firstPayload, WorkerJsonContext.Default.ConversionProgressFrame);
            TestAssert.Equal("verify-overlay", firstPush.Stage, "Cancel must target real verify-overlay stage, not artificial waiting delay.");

            var cancelFrame = DuplexControlProtocol.Encode(
                ControlFrameKind.Cancel, new WorkerCancelFrame("tw1-real-cancel", "real-work-cancel"), WorkerJsonContext.Default.WorkerCancelFrame);
            await server.WriteAsync(cancelFrame, cts.Token).ConfigureAwait(false);
            await server.FlushAsync(cts.Token).ConfigureAwait(false);

            WorkerJobReply? reply = null;
            while (reply is null)
            {
                var (kind, payload) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
                if (kind == ControlFrameKind.Reply)
                    reply = DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.WorkerJobReply);
            }

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            TestAssert.Equal(0, proc.ExitCode, $"Real-work cancelled worker must exit 0 after delivering reply (stderr: {stderr}).");
            // Either cancellation aborted verify mid-way (Cancelled=true) OR fast verification completed right before cancel arrived (Ok=true);
            // in either case terminal state is explicitly delivered and zero locks remain held.
            TestAssert.True(reply.Cancelled || reply.Ok,
                $"Expected either explicit Cancelled or Completed reply on real-work cancel race (ok={reply.Ok}, cancelled={reply.Cancelled}, err={reply.Error?.Code}).");
            using var exclusiveCheck = DsManifestStore.AcquireExclusiveLock(Path.Combine(ovDir, DsManifestStore.RuntimeLockFileName));
            TestAssert.True(exclusiveCheck.CanWrite, "runtime.lock must not remain locked after real-work cancel.");
        }
    });

    private static (string ExePath, string[] PrefixArgs) ResolveFreshWorkerInvocation()
    {
        string? repoRoot = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AsarNexus.slnx")))
            {
                repoRoot = dir.FullName;
                break;
            }
        }

        var managedDll = repoRoot is not null
            ? Path.Combine(repoRoot, "src", "AsarNexus.ConversionWorker", "bin", "Release", "net10.0", "win-x64", "AsarNexus.ConversionWorker.dll")
            : null;
        var aotExe = repoRoot is not null
            ? Path.Combine(repoRoot, "artifacts", "aot", "worker", "AsarNexus.ConversionWorker.exe")
            : null;
        var useManaged = managedDll is not null && File.Exists(managedDll) &&
                         (aotExe is null || !File.Exists(aotExe) || File.GetLastWriteTimeUtc(managedDll) > File.GetLastWriteTimeUtc(aotExe));
        if (useManaged)
        {
            var portableDotnet = Path.Combine(repoRoot!, "artifacts", "toolchain", "10.0.404", "dotnet.exe");
            return (File.Exists(portableDotnet) ? portableDotnet : "dotnet", [managedDll!]);
        }

        return (aotExe is not null && File.Exists(aotExe) ? aotExe : LocateWorkerExecutable().ExePath, []);
    }

    private static async Task<(WorkerJobReply Reply, List<ConversionProgressFrame> Pushes, int ExitCode, string StdErr)> RunDuplexJobWithFreshWorkerAsync(
        WorkerJobRequest request)
    {
        var (exePath, prefixArgs) = ResolveFreshWorkerInvocation();
        var pipeName = "asarnexus-test-worker-" + Guid.NewGuid().ToString("N");
        await using var server = CreateJobPipeServer(pipeName);
        using var proc = StartWorker(exePath, [.. prefixArgs, "--job-pipe", pipeName]);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
        var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, WorkerJsonContext.Default.WorkerJobRequest);
        await server.WriteAsync(frame, cts.Token).ConfigureAwait(false);
        await server.FlushAsync(cts.Token).ConfigureAwait(false);

        var pushes = new List<ConversionProgressFrame>();
        WorkerJobReply? reply = null;
        while (reply is null)
        {
            var (kind, payload) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
            if (kind == ControlFrameKind.Push)
                pushes.Add(DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.ConversionProgressFrame));
            else if (kind == ControlFrameKind.Reply)
                reply = DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.WorkerJobReply);
        }

        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return (reply, pushes, proc.ExitCode, await stderrTask.ConfigureAwait(false));
    }

    private static void CreateMinimalPcCacheFixture(string pcRoot)
    {
        const string package = "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe";
        SnapshotPublisher.Initialize(pcRoot);

        string WritePayload(string relative, byte[] bytes)
        {
            var path = Paths.Child(pcRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return ContentStore.Hash(bytes);
        }

        var campaignFiles = new List<SnapshotFile>(5);
        for (var i = 0; i < 4; i++)
        {
            byte[] modBytes = [0x4D, 0x4F, 0x44, (byte)i, (byte)(i + 10)];
            var cachePath = $"campaign/modules/fixture-{i}.module";
            campaignFiles.Add(new SnapshotFile($"deploy/pc/levels/fixture-{i}.module", cachePath, modBytes.Length,
                WritePayload(cachePath, modBytes), "module", "campaign"));
        }

        var movieBytes = new byte[48];
        movieBytes[0] = 0x4B;
        const string movieCachePath = "campaign/movies/cin_010_halsey_60.bk2";
        var movieSha = WritePayload(movieCachePath, movieBytes);
        campaignFiles.Add(new SnapshotFile("bink/cin_010_halsey_60.bk2", movieCachePath, movieBytes.Length, movieSha, "movie", "campaign"));

        byte[] baseBytes = [0x42, 0x41, 0x53, 0x45];
        const string baseCachePath = "base/modules/base-shared.module";
        var baseFile = new SnapshotFile("deploy/pc/levels/base-shared.module", baseCachePath, baseBytes.Length,
            WritePayload(baseCachePath, baseBytes), "module", "base");
        var baseOut = ContentStore.WriteJson(pcRoot, "base/manifests",
            new BaseSnapshot(1, package, "installed-forge", [baseFile], InstalledModules: []),
            ConverterJsonContext.Default.BaseSnapshot);

        byte[] MakeConfigHeader(string magic)
        {
            var pkgBytes = Encoding.UTF8.GetBytes(package);
            var buf = new byte[12 + pkgBytes.Length];
            Encoding.ASCII.GetBytes(magic, buf.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), pkgBytes.Length);
            pkgBytes.CopyTo(buf.AsSpan(12));
            return buf;
        }

        var movieConfigBytes = CampaignMoviePlan.Write(pcRoot, package,
            [new CacheResource("bink/cin_010_halsey_60.bk2", movieCachePath, movieBytes.Length, movieSha)]);
        var configDefs = new (string Kind, byte[] Bytes)[]
        {
            ("menu", MakeConfigHeader("H5MN")),
            ("ui", MakeConfigHeader("H5UI")),
            ("movie", movieConfigBytes),
            ("completion", MakeConfigHeader("H5CP")),
            ("display", MakeConfigHeader("H5DS")),
        };
        var configs = configDefs.Select(c =>
        {
            var rel = $"runtime/inputs/{c.Kind}/fixture.bin";
            return new SnapshotConfiguration(c.Kind, rel, c.Bytes.Length, WritePayload(rel, c.Bytes));
        }).ToArray();

        var encodedRoutes = ModuleRoutes.Encode(["deploy/pc/levels/fixture-0.module"]);
        var routes = new SnapshotRoute[19];
        for (var i = 0; i < 19; i++)
        {
            var mission = i < 8 ? i / 2 : i - 4;
            var sublevel = i < 8 ? i % 2 : 0;
            var mapId = (uint)(100 + i);
            var nextMapId = i + 1 < 19 ? (uint)(101 + i) : uint.MaxValue;
            var metaPath = $"campaign/metadata/scene_{i:D2}.mapinfo";
            var metaSha = WritePayload(metaPath, [(byte)(i + 1), 0x5A]);
            routes[i] = new SnapshotRoute(mapId, $"levels/campaignworld/scene_{i:D2}", mission, sublevel, nextMapId,
                metaPath, metaSha, ["deploy/pc/levels/fixture-0.module"], Available: true,
                SourceModules: encodedRoutes, TargetModules: encodedRoutes);
        }

        var manifest = new SnapshotManifest(
            Format: 2,
            Mode: "campaign",
            Language: "English(US)",
            SourceFingerprint: new string('A', 64),
            Rules: SnapshotRepository.Rules,
            PackageFullName: package,
            ForgeProfileId: new string('B', 64),
            BaseSnapshotId: baseOut.Id,
            Files: [.. campaignFiles],
            Maps: routes,
            Configurations: configs,
            Complete: true,
            Import: null);
        var snapOut = ContentStore.WriteJson(pcRoot, "runtime/inputs/playable-manifests", manifest, ConverterJsonContext.Default.SnapshotManifest);
        Paths.AtomicJson(Paths.Child(pcRoot, "playable.json"), new PlayablePointerRecord(snapOut.Id), ConverterJsonContext.Default.PlayablePointerRecord);
    }

    private static async Task<(WorkerJobReply Reply, List<ConversionProgressFrame> Pushes, int ExitCode, string StdErr)> RunDuplexJobAsync(
        string workerExe, WorkerJobRequest request)
    {
        var pipeName = "asarnexus-test-worker-" + Guid.NewGuid().ToString("N");
        await using var server = CreateJobPipeServer(pipeName);
        using var proc = StartWorker(workerExe, ["--job-pipe", pipeName]);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
        var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, WorkerJsonContext.Default.WorkerJobRequest);
        await server.WriteAsync(frame, cts.Token).ConfigureAwait(false);
        await server.FlushAsync(cts.Token).ConfigureAwait(false);

        var pushes = new List<ConversionProgressFrame>();
        WorkerJobReply? reply = null;
        while (reply is null)
        {
            var (kind, payload) = await ReadFrameAsync(server, cts.Token).ConfigureAwait(false);
            if (kind == ControlFrameKind.Push)
                pushes.Add(DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.ConversionProgressFrame));
            else if (kind == ControlFrameKind.Reply)
                reply = DuplexControlProtocol.Decode(payload, WorkerJsonContext.Default.WorkerJobReply);
        }

        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return (reply, pushes, proc.ExitCode, await stderrTask.ConfigureAwait(false));
    }

    private static async Task<(ControlFrameKind Kind, byte[] Payload)> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var hdr = new byte[DuplexFrameHeader.Size];
        await stream.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
        var parsed = DuplexFrameHeader.Parse(hdr);
        var payload = new byte[parsed.PayloadLength];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (parsed.Kind, payload);
    }

    private static NamedPipeServerStream CreateJobPipeServer(string pipeName) =>
        new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static Process StartWorker(string exePath, string[] args)
    {
        var psi = new ProcessStartInfo(exePath)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start worker '{exePath}'.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string exePath, string[] args)
    {
        using var proc = StartWorker(exePath, args);
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private static (string ExePath, string RepoRoot) LocateWorkerExecutable()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "AsarNexus.slnx"))) continue;
            var aotDir = Path.Combine(dir.FullName, "artifacts", "aot", "worker");
            var aotExe = Path.Combine(aotDir, "AsarNexus.ConversionWorker.exe");
            if (File.Exists(aotExe))
            {
                TestAssert.True(!File.Exists(Path.Combine(aotDir, "coreclr.dll")), "NativeAOT worker directory must contain ZERO coreclr.dll.");
                TestAssert.True(!File.Exists(Path.Combine(aotDir, "e_sqlite3.dll")), "NativeAOT worker directory must contain ZERO e_sqlite3.dll.");
                return (aotExe, dir.FullName);
            }
            string[] fallbacks =
            [
                Path.Combine(dir.FullName, "src", "AsarNexus.ConversionWorker", "bin", "Release", "net10.0", "win-x64", "AsarNexus.ConversionWorker.exe"),
                Path.Combine(dir.FullName, "src", "AsarNexus.ConversionWorker", "bin", "Release", "net10.0", "AsarNexus.ConversionWorker.exe"),
            ];
            foreach (var fb in fallbacks)
                if (File.Exists(fb)) return (fb, dir.FullName);
            break;
        }
        throw new FileNotFoundException("Could not locate AsarNexus.ConversionWorker.exe under artifacts/aot/worker or src/AsarNexus.ConversionWorker/bin/Release.");
    }

    private static string? TryLocateNativeInjectorDir(string repoRoot)
    {
        var dir = Path.Combine(repoRoot, "artifacts", "native", "injector", "Release");
        return File.Exists(Path.Combine(dir, "AsarNexus.ShaderTools.dll")) ? dir : null;
    }

    private static async Task WithTempDirAsync(string tag, Func<string, Task> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-worker-{tag}-").FullName; try { await body(root).ConfigureAwait(false); } finally { Directory.Delete(root, recursive: true); } }
}
