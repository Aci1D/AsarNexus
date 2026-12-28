using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.V2.Tests.Live;

[SupportedOSPlatform("windows")]
internal static class LiveStep05BootRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly EnumerationOptions SafeRecurse = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };
    private static readonly string[] TargetProcesses = ["Halo5Forge", "halo5server", "NexusProbe", "AsarNexus.InjectorHost"];

    private sealed record Options(
        string Mode,
        string? CacheRoot,
        string? DsRuntimeRoot,
        OverlayProgramSource OverlayProgramSource,
        string? OverlayProgramRoot,
        string? OverlayX1SourceRoot,
        string? NativeDirectory,
        string OutputRoot,
        string Scenario,
        int StartupTimeoutSeconds,
        int HoldSeconds,
        int Runs);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (!TryParse(args, out var opt, out var parseError) || opt is null)
        {
            Console.Error.WriteLine(parseError);
            return 2;
        }

        var pre = CheckTargetResiduals();
        if (pre.Count > 0)
        {
            Console.Error.WriteLine($"[ABORT] Residual target processes before start: {pre.Description}");
            return 3;
        }

        Directory.CreateDirectory(opt.OutputRoot);
        using var log = new Step05Log(opt.OutputRoot);
        var overallTimeoutSec = opt.Mode == "pc-solo"
            ? opt.StartupTimeoutSeconds + 60
            : checked(opt.Runs * (opt.StartupTimeoutSeconds + opt.HoldSeconds + 90) + 30);
        using var userCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(overallTimeoutSec));
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, timeoutCts.Token);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            log.Line("CTRL+C", "Cancellation requested.");
            try { userCts.Cancel(); } catch { }
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            log.Line("TIMEOUT", $"Hard task timeout armed: {overallTimeoutSec}s (mode={opt.Mode}).");
            var code = opt.Mode == "pc-solo"
                ? await RunPcSoloAsync(opt, log, runCts.Token).ConfigureAwait(false)
                : await RunDsBootAsync(opt, log, runCts.Token).ConfigureAwait(false);
            if (timeoutCts.IsCancellationRequested && !userCts.IsCancellationRequested)
            {
                log.Line("TIMEOUT", $"Live boot task exceeded hard timeout ({overallTimeoutSec}s); returning exit code 124.");
                return 124;
            }
            return code;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task<int> RunPcSoloAsync(Options opt, Step05Log log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opt.CacheRoot) || !Directory.Exists(opt.CacheRoot))
        {
            log.Line("ABORT", $"PC campaign cache root not found: {opt.CacheRoot}");
            return 3;
        }

        var forgePkg = WindowsPackages.InspectForge();
        var preCrashes = SnapshotFiles(forgePkg.LocalState, IsCrashFile);
        var (agentNativeDir, _) = ResolveNativeDirectories(opt.NativeDirectory);
        log.Line("INIT", $"Mode=pc-solo CacheRoot={opt.CacheRoot} AgentNativeDir={agentNativeDir ?? "auto"} OutputRoot={opt.OutputRoot} BaselineCrashFiles={preCrashes.Count}");

        const string launchReqId = "step05-pc-solo";
        var (ownedPid, ownedCreation, gate) = (0, 0L, new object());
        var launchDone = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);

        void RecordAgent(ControlPush push)
        {
            if (push.Agent is not { } a) return;
            lock (gate)
            {
                if (ownedPid == 0 && a.AttachedForgePid > 0 && a.AttachedForgeCreation > 0)
                {
                    (ownedPid, ownedCreation) = (a.AttachedForgePid, a.AttachedForgeCreation);
                    log.Line("FORGE", $"Owned Forge attached: PID={ownedPid} Creation={ownedCreation} XUID={a.SignedInXuid}");
                }
            }
            var stage = push.ProgressStage is not null ? $" stage={push.ProgressStage}({push.ProgressFraction:F2})" : string.Empty;
            var err = a.LastError is { } e ? $" err={e.Code}:{e.Message}" : string.Empty;
            log.Line("AGENT", $"ev={push.EventKind} phase={a.Phase} active={a.OperationActive} pid={a.AttachedForgePid} xuid={a.SignedInXuid}{stage}{err}");
            if (string.Equals(push.OperationRequestId, launchReqId, StringComparison.Ordinal) && !a.OperationActive)
                launchDone.TrySetResult(push);
        }

        bool passed = false, menuPhaseOk = false, selectionAssetsOk = false, reportPhase3 = false, op12ErrorZero = false, forcedKill = false, stillAlive = false;
        uint menuPhaseVal = 0;
        ulong signedInXuid = 0;
        string latestOp12Raw = string.Empty, lastOp12Digest = string.Empty, stopDetail = "not-started";

        var agent = new ForgeAgentActor(new ForgeAgentOptions(NativeDirectory: agentNativeDir));
        agent.SnapshotChanged += RecordAgent;
        try
        {
            log.Line("FLOW", "Sending LaunchCampaign (Intent=MainMenu). A cold launch advances from the title screen to the Forge main menu.");
            var launchReply = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                launchReqId, ControlCommands.LaunchCampaign, LaunchCampaign: new ForgeLaunchRequest(opt.CacheRoot)))
                .WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!launchReply.Ok) throw new InvalidOperationException($"LaunchCampaign rejected: {launchReply.Error?.Code} {launchReply.Error?.Message}");
            if (agent.Snapshot is { Agent.OperationActive: false } cur && string.Equals(cur.OperationRequestId, launchReqId, StringComparison.Ordinal))
                launchDone.TrySetResult(cur);

            var completion = await launchDone.Task.WaitAsync(TimeSpan.FromSeconds(opt.StartupTimeoutSeconds), ct).ConfigureAwait(false);
            RecordAgent(completion);
            if (!string.Equals(completion.EventKind, "OperationApplied", StringComparison.Ordinal) ||
                completion.Agent is not { LastError: null, AttachedForgePid: > 0, AttachedForgeCreation: > 0 } readyAgent)
            {
                var err = completion.Agent?.LastError;
                throw new InvalidOperationException($"LaunchCampaign failed: ev={completion.EventKind} phase={completion.Agent?.Phase} err={err?.Code} {err?.Message}");
            }

            signedInXuid = readyAgent.SignedInXuid;
            log.Line("READY", $"LaunchCampaign applied: Phase={readyAgent.Phase} PID={readyAgent.AttachedForgePid} Creation={readyAgent.AttachedForgeCreation} XUID={signedInXuid}");

            var pollStart = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(pollStart) < TimeSpan.FromSeconds(45))
            {
                ct.ThrowIfCancellationRequested();
                if (!agent.HasLiveForgeSession) throw new InvalidOperationException("Forge exited unexpectedly during op 12 polling.");
                if (agent.TryGetActiveForge(out var transport, out var activeXuid, out _))
                {
                    signedInXuid = activeXuid;
                    try
                    {
                        var reply = await transport.ExchangeAsync(new ProbeFrame(12), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                        if (reply.Error == 0 && reply.Returned > 0)
                        {
                            latestOp12Raw = Encoding.UTF8.GetString(reply.Bytes, ProbeFrame.DataOffset, checked((int)reply.Returned));
                            using var doc = JsonDocument.Parse(latestOp12Raw);
                            var r = doc.RootElement;
                            menuPhaseVal = TryU32(r, "menuPhase") ?? 0;
                            (menuPhaseOk, selectionAssetsOk, reportPhase3, op12ErrorZero) =
                                (menuPhaseVal == 4, TryBool(r, "selectionAssets"), TryU32(r, "reportPhase") == 3, TryU32(r, "error") == 0);
                            var digest = $"node={Raw(r, "node")} screen={Raw(r, "screen")} menuPhase={Raw(r, "menuPhase")} reportPhase={Raw(r, "reportPhase")} selectionAssets={Raw(r, "selectionAssets")} postgameUi={Raw(r, "postgameUi")} err={Raw(r, "error")}";
                            if (!string.Equals(digest, lastOp12Digest, StringComparison.Ordinal))
                            {
                                lastOp12Digest = digest;
                                log.Line("OP12", digest);
                                log.JsonLine("op12.jsonl", $$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","op":12,"raw":{{latestOp12Raw}}}""");
                            }
                            if (menuPhaseOk && selectionAssetsOk && reportPhase3 && op12ErrorZero && signedInXuid > 0) break;
                        }
                    }
                    catch (ForgeSuspendedException) { }
                    catch (Exception ex) when (ex is IOException or TimeoutException or ForgeOperationException) { }
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            passed = ownedPid > 0 && ownedCreation > 0 && signedInXuid > 0 &&
                     menuPhaseOk && selectionAssetsOk && reportPhase3 && op12ErrorZero && agent.HasLiveForgeSession;
        }
        catch (Exception ex) { log.Line("ERROR", $"{ex.GetType().Name}: {ex.Message}"); passed = false; }
        finally
        {
            log.Line("TEARDOWN", "Disposing ForgeAgentActor (15s cap) and stopping owned Forge via WM_CLOSE (30s timeout)...");
            try { await agent.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (TimeoutException) { log.Line("TEARDOWN", "ForgeAgentActor.DisposeAsync timed out after 15s; continuing process cleanup."); }
            int pid; long creation;
            lock (gate) { (pid, creation) = (ownedPid, ownedCreation); }
            if (pid == 0 && WindowsPackages.FindRunning(wasAlreadyRunning: false) is { } orphan)
            {
                using (orphan) { (pid, creation) = (orphan.Pid, orphan.CreationFileTime); }
                lock (gate) { (ownedPid, ownedCreation) = (pid, creation); }
                log.Line("TEARDOWN", $"Captured mid-bootstrap Forge PID={pid} Creation={creation} for cleanup.");
            }
            if (pid > 0 && creation > 0)
            {
                var stopRes = await LiveProcessGuard.GracefulStopOwnedForgeAsync(pid, creation, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                (stopDetail, forcedKill, stillAlive) = (stopRes.Detail, stopRes.ForcedKill, stopRes.StillAlive);
                log.Line("TEARDOWN", $"Owned Forge PID={pid} Creation={creation} stop: {stopDetail}");
            }
        }

        var postResiduals = await WaitZeroResidualsAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        var newCrashes = DiffFiles(preCrashes, SnapshotFiles(forgePkg.LocalState, IsCrashFile), trackRemovals: false);
        log.Line("VERIFY", $"NewCrashFiles={newCrashes.Count} ({(newCrashes.Count == 0 ? "none" : string.Join(", ", newCrashes))}) Residuals={postResiduals.Count} ({postResiduals.Description})");
        if (forcedKill || stillAlive || postResiduals.Count > 0 || newCrashes.Count > 0) passed = false;

        var summary = $"""
            === STEP 05 PC-SOLO BOOT SUMMARY ===
            Verdict            : {(passed ? "PASS" : "FAIL")}
            CacheRoot          : {opt.CacheRoot}
            Forge Identity     : PID={ownedPid} Creation={ownedCreation} XUID={signedInXuid}
            op 12 Checks       : menuPhase={menuPhaseVal}(ok={menuPhaseOk}) selectionAssets={selectionAssetsOk} reportPhase3={reportPhase3} errorZero={op12ErrorZero}
            op 12 Digest       : {lastOp12Digest}
            Crash Dumps Added  : {newCrashes.Count}
            Teardown           : forcedKill={forcedKill} stillAlive={stillAlive} detail={stopDetail}
            Post Residuals     : {postResiduals.Count} ({postResiduals.Description})
            Latest op 12 Raw   : {(string.IsNullOrEmpty(latestOp12Raw) ? "missing" : latestOp12Raw)}
            """;
        log.WriteSummary(summary);
        log.Line("RESULT", "\n" + summary);
        return passed ? 0 : 1;
    }

    private static async Task<int> RunDsBootAsync(Options opt, Step05Log log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opt.DsRuntimeRoot))
        {
            log.Line("ABORT", "DS runtime root/manifest is required (--runtime or --ds-manifest).");
            return 3;
        }

        var (_, dsNativeDir) = ResolveNativeDirectories(opt.NativeDirectory);
        var runsRoot = Path.Combine(opt.OutputRoot, "ds-runs");
        var selection = new DsServerSelection(
            RuntimeRoot: opt.DsRuntimeRoot,
            OverlayProgramSource: opt.OverlayProgramSource,
            OverlayUnpackedProgramRoot: opt.OverlayProgramRoot,
            OverlayX1SourceRoot: opt.OverlayX1SourceRoot);

        log.Line("INIT", $"Mode=ds-boot RuntimeRoot={opt.DsRuntimeRoot} OverlaySource={opt.OverlayProgramSource} ProgramRoot={opt.OverlayProgramRoot ?? "auto"} X1Root={opt.OverlayX1SourceRoot ?? "auto"} Scenario={opt.Scenario} Runs={opt.Runs} DsNativeDir={dsNativeDir ?? "auto"}");

        var host = new RoomAuthorityActor(new RoomAuthorityOptions(
            NativeDirectory: dsNativeDir,
            DsRunsRootDirectory: runsRoot,
            OnDsReportFrame: frame => log.Line("DSR1",
                $"pid={frame.Pid} seq={frame.Sequence} lc={frame.Lifecycle} ws={frame.WorldState} validMask=0x{frame.ValidMask:x} udp1343={frame.Udp1343} upd={frame.UpdateCount} map={frame.LoadedMap} err=0x{frame.Error:x}")));

        var allPassed = true;
        var summaryBuilder = new StringBuilder();
        try
        {
            for (var iteration = 1; iteration <= opt.Runs; iteration++)
            {
                ct.ThrowIfCancellationRequested();
                var reqId = $"ds-boot-{iteration}-{Guid.NewGuid():N}"[..24];
                var doneTcs = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnSnapshot(ControlPush push)
                {
                    if (push.Host is null) return;
                    if (string.Equals(push.OperationRequestId, reqId, StringComparison.Ordinal) && !push.Host.OperationActive)
                        doneTcs.TrySetResult(push);
                }

                host.SnapshotChanged += OnSnapshot;
                DsBootAcceptanceResult? result = null;
                string? opError = null;
                try
                {
                    var req = new DsBootAcceptanceRequest(
                        Selection: selection,
                        Scenario: opt.Scenario,
                        StartupTimeoutSeconds: opt.StartupTimeoutSeconds,
                        HoldSeconds: opt.HoldSeconds);

                    var maxWait = TimeSpan.FromSeconds(opt.StartupTimeoutSeconds + opt.HoldSeconds + 90);
                    var reply = await host.RequestAsync(
                        Guid.NewGuid(),
                        new ControlRequest(reqId, ControlCommands.RunDsBootAcceptance, DsBootAcceptance: req))
                        .WaitAsync(maxWait, ct).ConfigureAwait(false);

                    result = reply.DsBootAcceptance;
                    if (!reply.Ok)
                    {
                        opError = $"{reply.Error?.Code}: {reply.Error?.Message}";
                    }
                    else
                    {
                        if (host.Snapshot is { Host.OperationActive: false } current &&
                            string.Equals(current.OperationRequestId, reqId, StringComparison.Ordinal))
                        {
                            doneTcs.TrySetResult(current);
                        }

                        var completed = await doneTcs.Task.WaitAsync(maxWait, ct).ConfigureAwait(false);
                        result ??= completed.Host?.LastBootAcceptance;
                        if (!string.Equals(completed.EventKind, "OperationApplied", StringComparison.Ordinal) ||
                            completed.Host?.LastError is { } err)
                        {
                            opError = $"{completed.Host?.LastError?.Code ?? completed.EventKind}: {completed.Host?.LastError?.Message}";
                        }
                    }
                }
                catch (Exception ex)
                {
                    opError = $"{ex.GetType().Name}: {ex.Message}";
                }
                finally
                {
                    host.SnapshotChanged -= OnSnapshot;
                }

                var residuals = await WaitZeroResidualsAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                var iterPassed = result is { Passed: true } && opError is null && residuals.Count == 0;
                allPassed &= iterPassed;

                var block = result is null
                    ? $"[Run {iteration}/{opt.Runs}] VERDICT=FAIL Error={opError ?? "missing acceptance result"} Residuals={residuals.Count} ({residuals.Description})"
                    : $"""
                      === STEP 05 DS-BOOT SUMMARY (Run {iteration}/{opt.Runs}) ===
                      Verdict            : {(iterPassed ? "PASS" : "FAIL")}
                      RunId              : {result.RunId}
                      Runtime            : Kind={result.RuntimeKind} Transport={result.ActualTransport} ManifestSha256={result.ManifestSha256}
                      Roots              : Artifact={result.ArtifactRoot} | Payload={result.PayloadRoot}
                      Program / Store    : ExpectedEXE={result.ExpectedProgramExecutablePath} | ObservedEXE={result.ObservedProgramExecutablePath ?? "<missing>"} | StorePkg={result.StorePackageFullName ?? "none"}
                      LocalDS Identity   : PID={result.HostedPid} Creation={result.HostedCreation} | IdentityVerified={result.IdentityVerified}
                      Scenario           : Target={result.TargetScenario} | Loaded={result.LoadedScenario ?? "none"} | NativeBootPassed={result.NativeBootPassed}
                      DSR1               : Frames={result.DsrFrameCount} LastSeq={result.LastDsrSequence} FinalMask=0x{result.FinalFullMask:x}
                      Teardown           : CleanExitVerified={result.CleanExitVerified} ForcedKill={result.ForcedKill} ExitCode={result.StopExitCode}
                      Immutability       : Verified={result.Immutability.Verified} Incomplete={result.Immutability.ImmutabilityVerificationIncomplete} Checked={result.Immutability.VerifiedCount} UnhashedExisting={result.Immutability.UnhashedExistingEntries} UninspectedStore={result.Immutability.EnumeratedUninspectedStoreEntries} Changed={result.Immutability.ChangedEntries} Unknown=[{string.Join(",", result.Immutability.UnknownScopes)}]
                      Artifacts          : Acceptance={result.AcceptanceReportPath} | DSR={result.DsrLogPath}
                      Residuals          : {residuals.Count} ({residuals.Description})
                      Error              : {opError ?? result.ErrorCode ?? "none"} {result.ErrorMessage}
                      """;

                summaryBuilder.AppendLine(block);
                log.Line(iterPassed ? "RUN-PASS" : "RUN-FAIL", "\n" + block);
                if (!iterPassed)
                    break;
            }
        }
        finally
        {
            try { await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (TimeoutException) { log.Line("TEARDOWN", "RoomAuthorityActor.DisposeAsync timed out after 15s."); }
        }

        log.WriteSummary(summaryBuilder.ToString());
        return allPassed ? 0 : 1;
    }

    private static bool TryParse(string[] args, out Options? options, out string? error)
    {
        (options, error) = (null, null);
        string? mode = null, cacheRoot = null, dsRuntimeRoot = null, programRoot = null, x1Root = null, nativeDir = null, outputRoot = null;
        var overlaySource = OverlayProgramSource.StorePackage;
        var scenario = "w2_campsite";
        var timeoutSec = 120;
        var holdSec = 5;
        var runs = 1;

        for (var i = 1; i < args.Length; i++)
        {
            if (i + 1 >= args.Length) { error = $"Missing value for '{args[i]}'."; return false; }
            switch (args[i])
            {
                case "--mode": mode = args[++i].Trim().ToLowerInvariant(); break;
                case "--cache-root": cacheRoot = Path.GetFullPath(args[++i]); break;
                case "--ds-manifest":
                case "--runtime": dsRuntimeRoot = Path.GetFullPath(args[++i]); break;
                case "--overlay-source":
                    var rawSrc = args[++i].Trim().ToLowerInvariant();
                    overlaySource = rawSrc switch
                    {
                        "store" or "storepackage" => OverlayProgramSource.StorePackage,
                        "unpacked" or "unpackeddirectory" => OverlayProgramSource.UnpackedDirectory,
                        _ => (OverlayProgramSource)(-1),
                    };
                    if (!Enum.IsDefined(overlaySource)) { error = $"Unsupported --overlay-source '{rawSrc}'. Expected 'store' or 'unpacked'."; return false; }
                    break;
                case "--program-root": programRoot = Path.GetFullPath(args[++i]); break;
                case "--x1-root": x1Root = Path.GetFullPath(args[++i]); break;
                case "--native-dir": nativeDir = Path.GetFullPath(args[++i]); break;
                case "--output-root": outputRoot = Path.GetFullPath(args[++i]); break;
                case "--scene":
                case "--scenario": scenario = args[++i].Trim(); break;
                case "--timeout":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out timeoutSec) || timeoutSec < 10)
                    {
                        error = "Invalid --timeout seconds (>= 10 required).";
                        return false;
                    }
                    break;
                case "--hold":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out holdSec) || holdSec < 1)
                    {
                        error = "Invalid --hold seconds (>= 1 required).";
                        return false;
                    }
                    break;
                case "--runs":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out runs) || runs < 1)
                    {
                        error = "Invalid --runs count (>= 1 required).";
                        return false;
                    }
                    break;
                default: error = $"Unknown argument '{args[i]}'."; return false;
            }
        }

        if (mode is not ("pc-solo" or "ds-boot") || string.IsNullOrWhiteSpace(outputRoot))
        {
            error = "Usage: AsarNexus.V2.Tests --live-boot-step05 --mode pc-solo|ds-boot (--cache-root <dir> | --runtime <dir|manifest>) [--overlay-source store|unpacked] [--program-root <dir>] [--x1-root <dir>] --native-dir <dir> --output-root <runDir> [--scene w2_campsite] [--timeout 120] [--hold 5] [--runs 1]";
            return false;
        }

        options = new Options(mode, cacheRoot, dsRuntimeRoot, overlaySource, programRoot, x1Root, nativeDir, outputRoot, scenario, timeoutSec, holdSec, runs);
        return true;
    }

    private static (string? AgentNativeDir, string? DsNativeDir) ResolveNativeDirectories(string? explicitDir)
    {
        if (string.IsNullOrWhiteSpace(explicitDir)) return (null, null);
        var full = Path.GetFullPath(explicitDir);
        var injectorRelease = Path.Combine(full, "injector", "Release");
        return Directory.Exists(injectorRelease) ? (injectorRelease, full) : (full, full);
    }

    private static async Task<(int Count, string Description)> WaitZeroResidualsAsync(TimeSpan maxWait)
    {
        var start = Stopwatch.GetTimestamp(); var check = CheckTargetResiduals();
        while (check.Count > 0 && Stopwatch.GetElapsedTime(start) < maxWait) { await Task.Delay(150).ConfigureAwait(false); check = CheckTargetResiduals(); }
        return check;
    }

    private static (int Count, string Description) CheckTargetResiduals()
    {
        var items = new List<string>();
        foreach (var name in TargetProcesses) { var procs = Process.GetProcessesByName(name); try { foreach (var p in procs) items.Add($"{name}(PID={p.Id})"); } finally { foreach (var p in procs) p.Dispose(); } }
        return (items.Count, items.Count == 0 ? "none" : string.Join(", ", items));
    }

    private static bool IsCrashFile(string path) =>
        path.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(path), "crash_info.txt", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, (long Length, long WriteTicks)> SnapshotFiles(string? root, Func<string, bool>? filter)
    {
        var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return map;
        foreach (var path in Directory.EnumerateFiles(root, "*", SafeRecurse))
            if (filter is null || filter(path)) { var fi = new FileInfo(path); map[Path.GetRelativePath(root, path)] = (fi.Length, fi.LastWriteTimeUtc.Ticks); }
        return map;
    }

    private static List<string> DiffFiles(Dictionary<string, (long, long)> before, Dictionary<string, (long, long)> after, bool trackRemovals)
    {
        var diffs = new List<string>();
        foreach (var (k, v) in after) if (!before.TryGetValue(k, out var bv)) diffs.Add("ADDED:" + k); else if (bv != v) diffs.Add("MODIFIED:" + k);
        if (trackRemovals) foreach (var k in before.Keys) if (!after.ContainsKey(k)) diffs.Add("REMOVED:" + k);
        return diffs;
    }

    private static uint? TryU32(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) && p.TryGetUInt32(out var v) ? v : null;
    private static bool TryBool(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    private static string Raw(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) ? p.GetRawText() : "missing";

    private sealed class Step05Log(string runDir) : IDisposable
    {
        private readonly object gate = new();
        private readonly StreamWriter consoleWriter = new(new FileStream(Path.Combine(runDir, "console.log"), FileMode.Create, FileAccess.Write, FileShare.Read), Utf8NoBom);
        internal void Line(string tag, string message) { var text = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] [{tag}] {message}"; lock (gate) { Console.WriteLine(text); consoleWriter.WriteLine(text); consoleWriter.Flush(); } }
        internal void JsonLine(string fileName, string line) { lock (gate) File.AppendAllText(Path.Combine(runDir, fileName), line + "\r\n", Utf8NoBom); }
        internal void WriteSummary(string content) => File.WriteAllText(Path.Combine(runDir, "summary.txt"), content, Utf8NoBom);
        public void Dispose() { lock (gate) consoleWriter.Dispose(); }
    }
}
