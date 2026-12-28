using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.V2.Tests.Coop;

public static class DsLifecycleConvergenceSuite
{
    private const ulong LeaderXuid = 2535430000430099ul;
    private const ulong FixedGsg = 0x000001BB66CC2000ul;
    private const string FixedGameId16 = "abcdef0123456789abcdef0123456789";

    public static void Register(TestRegistry registry)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        registry.Add("Coop.DsLifecycle", "TL1_StopDuringAcquisitionTimeoutRetainsSlotAndCleansLateResolutionOnce", TL1_StopDuringAcquisitionTimeoutRetainsSlotAndCleansLateResolutionOnce);
        registry.Add("Coop.DsLifecycle", "TL2_PartialPipeBridgeStartFailuresReleaseAllCreatedPipesAndTasks", TL2_PartialPipeBridgeStartFailuresReleaseAllCreatedPipesAndTasks);
        registry.Add("Coop.DsLifecycle", "TL3_Win32LaunchFaultAtEveryStepOwnsHandleResumesAtMostOnceAndRequiresExit", TL3_Win32LaunchFaultAtEveryStepOwnsHandleResumesAtMostOnceAndRequiresExit);
        registry.Add("Coop.DsLifecycle", "TL4_StopRetriesAfterIdentityFailureAndDisposeFaultReleasesRemainingResourcesOnce", TL4_StopRetriesAfterIdentityFailureAndDisposeFaultReleasesRemainingResourcesOnce);
        registry.Add("Coop.DsLifecycle", "TL5_UwpHandoffMatrixCoversBothPathsCancelCrashAndNeverKillsUnverifiedHandle", TL5_UwpHandoffMatrixCoversBothPathsCancelCrashAndNeverKillsUnverifiedHandle);
        registry.Add("Coop.DsLifecycle", "TL6_BootImmutabilityRunsInsideLeaseAndReportIoFaultStillReleases", TL6_BootImmutabilityRunsInsideLeaseAndReportIoFaultStillReleases);
        registry.Add("Coop.DsLifecycle", "TL7_X1AccessFailurePreservesNativeDetail", TL7_X1AccessFailurePreservesNativeDetail);
        registry.Add("Coop.DsLifecycle", "TL8_BoundedMailboxBackpressurePreservesBadFrameResetAndTerminalPreemption", TL8_BoundedMailboxBackpressurePreservesBadFrameResetAndTerminalPreemption);
        registry.Add("Coop.DsLifecycle", "TB1_BootObserverFaultsPreLeaseCancelAndWriterIoNeverBypassTeardown", TB1_BootObserverFaultsPreLeaseCancelAndWriterIoNeverBypassTeardown);
        registry.Add("Coop.DsLifecycle", "TB2_BootIdentityNeverBackfillsAndEnforcesMaskTargetAndZeroExitCode", TB2_BootIdentityNeverBackfillsAndEnforcesMaskTargetAndZeroExitCode);
        registry.Add("Coop.DsLifecycle", "TB3_BootImmutabilityReportsCoverageDeletesAddsRootAclAndHonestStoreUnknowns", TB3_BootImmutabilityReportsCoverageDeletesAddsRootAclAndHonestStoreUnknowns);
        registry.Add("Coop.DsLifecycle", "TB4_BootAcceptanceIsolatedFromHostTmsStoreAndCoopMatchFlow", TB4_BootAcceptanceIsolatedFromHostTmsStoreAndCoopMatchFlow);
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL1_StopDuringAcquisitionTimeoutRetainsSlotAndCleansLateResolutionOnce()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl1");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");

            var enteredLauncher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStuckLauncher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            StubProcessSession? lateProcess = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                AcquisitionStopTimeout: TimeSpan.FromMilliseconds(100),
                GracefulStopTimeout: TimeSpan.FromMilliseconds(80),
                ForceKillTimeout: TimeSpan.FromMilliseconds(80),
                ProcessLauncherWithEarlyAttachOverride: async (_, _, runDir, onProcessCreated, onPipesBindReady, _) =>
                {
                    var pid = Random.Shared.Next(51000, 52999);
                    var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 101ul;
                    lateProcess = new StubProcessSession(pid, creation, runDir);
                    onProcessCreated(lateProcess);
                    onPipesBindReady(pid, creation, false);
                    enteredLauncher.TrySetResult();

                    // Deliberately ignore ct to simulate a hung OS launcher call while holding handle.
                    await releaseStuckLauncher.Task.ConfigureAwait(false);
                    return lateProcess;
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var req1 = CreateLaunchRequest(manifestPath, level, matchGeneration: 1);
            var startTask = runner.StartMatchAsync(req1, ct);
            await enteredLauncher.Task.WaitAsync(ct);

            TestAssert.True(IsWriteLockBlocked(lockPath), "T-L1: runtime.lock held during in-flight acquisition");

            // Concurrent StopMatchAsync MUST fail boundedly with DS_STOP_TIMEOUT and retain slot + lease!
            var stopErr = await AssertThrowsForgeAsync(() => runner.StopMatchAsync(1, ct), "DS_STOP_TIMEOUT", "T-L1 stuck acquisition stop");
            TestAssert.Equal("DS_STOP_TIMEOUT", stopErr.Code, "T-L1 bounded acquisition timeout code");
            TestAssert.True(runner.HasActiveSession && IsWriteLockBlocked(lockPath), "T-L1 unknown acquisition retains slot and runtime.lock");
            TestAssert.Equal(0, lateProcess!.StopCount, "T-L1 did not bypass unsettled acquisition");
            TestAssert.Equal(0, lateProcess.DisposeCount, "T-L1 did not dispose unexited process");

            // Second StartMatchAsync MUST remain blocked while slot is retained.
            _ = await AssertThrowsForgeAsync(
                () => runner.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 2), ct),
                "DS_MATCH_ALREADY_ACTIVE",
                "T-L1 blocks second start while first acquisition unsettled");

            // Now release the stuck launcher -> acquisition settles, cleanup runs EXACTLY ONCE!
            releaseStuckLauncher.TrySetResult();
            try { _ = await startTask.WaitAsync(ct); }
            catch (Exception ex) when (ex is OperationCanceledException or ForgeOperationException) { }

            // Retry StopMatchAsync is idempotent and leaves everything cleaned up exactly once.
            await runner.StopMatchAsync(1, ct);
            TestAssert.Equal(1, lateProcess.StopCount, "T-L1 late-settled process stopped exactly once");
            TestAssert.Equal(1, lateProcess.DisposeCount, "T-L1 late-settled process disposed exactly once");
            TestAssert.True(!runner.HasActiveSession && !IsWriteLockBlocked(lockPath), "T-L1 slot and runtime.lock freed after settlement");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL2_PartialPipeBridgeStartFailuresReleaseAllCreatedPipesAndTasks()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl2");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");

            (string Stage, int Index)[] failurePoints =
            [
                ("report-pipe", 0),
                ("platform-pipe", 0),
                ("state-pipe", 0),
                ("state-task", 0),
                ("report-task", 0),
                ("tms-pipe", 0),
                ("tms-task", 0),
                ("tms-pipe", 2),
                ("tms-task", 3),
            ];

            var basePid = Random.Shared.Next(53000, 54000);
            var baseCreation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 202ul;

            foreach (var (failStage, failIndex) in failurePoints)
            {
                var pid = basePid++;
                var creation = baseCreation++;
                var createdHandles = new List<Microsoft.Win32.SafeHandles.SafePipeHandle>();

                // 1) Standalone DsPipeBridge partial Start failure + DisposeAsync leaves ZERO open pipes.
                var bridge = new DsPipeBridge(
                    pid,
                    creation,
                    uwpAcl: false,
                    tmsStore,
                    onReportAsync: static (_, _) => ValueTask.CompletedTask,
                    onReportFault: static _ => { },
                    pipeFactory: (name, max, uwp) =>
                    {
                        var stream = AppContainerSecurity.CreateLocalDsPipe(name, max, uwp);
                        createdHandles.Add(stream.SafePipeHandle);
                        return stream;
                    },
                    onBeforeStartStage: (stage, idx) =>
                    {
                        if (stage == failStage && idx == failIndex)
                        {
                            throw new IOException($"Injected bridge failure at {stage}:{idx}");
                        }
                    });

                var threw = false;
                try { bridge.Start(); }
                catch (IOException) { threw = true; }
                TestAssert.True(threw, $"T-L2 standalone threw at {failStage}:{failIndex}");
                await bridge.DisposeAsync();

                foreach (var handle in createdHandles)
                {
                    TestAssert.True(handle.IsClosed, $"T-L2 standalone pipe closed after failure at {failStage}:{failIndex}");
                }

                // Rebinding exact same pipe names immediately MUST succeed (proves kernel handles were freed).
                await using var rebind = new DsPipeBridge(
                    pid, creation, uwpAcl: false, tmsStore,
                    static (_, _) => ValueTask.CompletedTask, static _ => { });
                rebind.Start();
            }

            // 2) Integrated inside MatchRunner: failure mid-Start() disposes already-registered bridge, stops early process, releases lease.
            var mrPid = basePid++;
            var mrCreation = baseCreation++;
            StubProcessSession? earlyProc = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                OnBeforeBridgeStartStage: static (stage, idx) =>
                {
                    if (stage == "tms-task" && idx == 2)
                    {
                        throw new IOException("Injected MatchRunner mid-bridge failure");
                    }
                },
                ProcessLauncherWithEarlyAttachOverride: (_, _, runDir, onProcessCreated, onPipesBindReady, _) =>
                {
                    earlyProc = new StubProcessSession(mrPid, mrCreation, runDir);
                    onProcessCreated(earlyProc);
                    onPipesBindReady(mrPid, mrCreation, false);
                    return Task.FromResult<IDsProcessSession>(earlyProc);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var mrThrew = false;
            try { _ = await runner.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 1), ct); }
            catch (IOException) { mrThrew = true; }
            TestAssert.True(mrThrew, "T-L2 MatchRunner propagated bridge.Start IOException");
            TestAssert.Equal(1, earlyProc!.StopCount, "T-L2 MatchRunner stopped early-attached process");
            TestAssert.Equal(1, earlyProc.DisposeCount, "T-L2 MatchRunner disposed early-attached process");
            TestAssert.True(!runner.HasActiveSession && !IsWriteLockBlocked(lockPath), "T-L2 MatchRunner released slot and runtime.lock");

            // Immediate reuse of same pipe names proves zero leaked server pipe instances from MatchRunner.
            await using var mrRebind = new DsPipeBridge(
                mrPid, mrCreation, uwpAcl: false, tmsStore,
                static (_, _) => ValueTask.CompletedTask, static _ => { });
            mrRebind.Start();
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL3_Win32LaunchFaultAtEveryStepOwnsHandleResumesAtMostOnceAndRequiresExit()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl3");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var dummyProbe = Path.Combine(root, "dummy-probe.dll");
            File.WriteAllBytes(dummyProbe, [0x4D, 0x5A]);

            async Task RunFaultStepAsync(
                string label,
                Func<DsProcessHost, ulong>? queryCreation,
                Action<DsProcessHost>? attachJob,
                Func<string, IReadOnlyList<string>, CancellationToken, Task<(int, JsonElement)>>? runEarlyInit,
                bool resumeResult,
                bool cancelDuringInit,
                bool refuseFirstExit,
                int expectedResumeCalls)
            {
                var exited = false;
                var gracefulCalls = 0;
                var forceCalls = 0;
                var resumeCalls = 0;
                Action signalExit = static () => { };
                DsProcessHost? createdHost = null;
                using var launchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                await using var runner = new MatchRunner(new MatchRunnerOptions(
                    TmsStore: tmsStore,
                    RunsRootDirectory: Path.Combine(root, "runs-" + label),
                    GracefulStopTimeout: TimeSpan.FromMilliseconds(50),
                    ForceKillTimeout: TimeSpan.FromMilliseconds(60),
                    ProcessLauncherWithEarlyAttachOverride: async (lease, req, runDir, onProcessCreated, onPipesBindReady, innerCt) =>
                    {
                        var plan = new DsLaunchPlan(DsLaunchTransport.Win32OverlayVfs, null, null);
                        var ops = new DsProcessHost.Win32LaunchOps(
                            CreateSuspendedProcess: (_, _, _) =>
                            {
                                createdHost = DsProcessHost.CreateForTest(
                                    pid: Random.Shared.Next(55000, 56000),
                                    creationFileTime: 0,
                                    hasExited: () => Volatile.Read(ref exited),
                                    onGracefulClose: () => Interlocked.Increment(ref gracefulCalls),
                                    onForceTerminate: () =>
                                    {
                                        Interlocked.Increment(ref forceCalls);
                                        if (!refuseFirstExit)
                                        {
                                            Volatile.Write(ref exited, true);
                                            signalExit();
                                        }
                                    },
                                    getExitCode: () => Volatile.Read(ref exited) ? 1 : null,
                                    out signalExit,
                                    ownsOriginalHandle: true,
                                    initiallyResumed: false,
                                    onResume: () =>
                                    {
                                        Interlocked.Increment(ref resumeCalls);
                                        return resumeResult;
                                    });
                                return createdHost;
                            },
                            QueryCreationTime: queryCreation ?? (static _ => (ulong)DateTime.UtcNow.ToFileTimeUtc() + 303ul),
                            AttachJob: attachJob ?? (static _ => { }),
                            DisableEcoQos: static _ => { },
                            RunEarlyInitAsync: runEarlyInit ?? (async (_, args, initCt) =>
                            {
                                // Remote init args stay alive & point to existing staged files in runDir.
                                TestAssert.True(args.Count == 6 && File.Exists(args[3]) && File.Exists(args[4]),
                                    $"T-L3 [{label}] remote init files remain alive during early init");
                                if (cancelDuringInit)
                                {
                                    await launchCts.CancelAsync();
                                }
                                using var doc = JsonDocument.Parse("""{"ok":true,"earlyInitResult":0,"attachPath":"win32-suspended-early-init"}""");
                                return (0, doc.RootElement.Clone());
                            }));

                        return await DsProcessHost.StartWin32DirectAsync(
                            lease, plan, req.TargetLevel, DsMatchIntent.CoopMatch, req.StartupRoster.Count,
                            runDir, dummyProbe, "dummy-injector.exe", onProcessCreated, onPipesBindReady, innerCt, ops);
                    },
                    LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

                Exception? caught = null;
                try
                {
                    _ = await runner.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 1), launchCts.Token);
                }
                catch (Exception ex)
                {
                    caught = ex;
                }

                TestAssert.True(caught is not null, $"T-L3 [{label}] failed as expected");
                TestAssert.True(createdHost is not null, $"T-L3 [{label}] created raw host handle");
                TestAssert.Equal(expectedResumeCalls, resumeCalls, $"T-L3 [{label}] resume call count");
                TestAssert.Equal(0, gracefulCalls, $"T-L3 [{label}] pre-resume failure bypassed 30s WM_CLOSE wait");
                TestAssert.Equal(1, forceCalls, $"T-L3 [{label}] force terminated owned suspended process");

                if (refuseFirstExit)
                {
                    TestAssert.True(caught is ForgeOperationException { Code: "DS_STOP_TIMEOUT" }, $"T-L3 [{label}] propagated DS_STOP_TIMEOUT");
                    TestAssert.True(runner.HasActiveSession && IsWriteLockBlocked(lockPath), $"T-L3 [{label}] held runtime.lock until real exit");
                    Volatile.Write(ref exited, true);
                    signalExit();
                    await runner.StopMatchAsync(1, ct);
                }

                TestAssert.True(!runner.HasActiveSession && !IsWriteLockBlocked(lockPath), $"T-L3 [{label}] released slot and runtime.lock after confirmed exit");
            }

            // 1. Creation query fails (returns 0) -> raw handle still owned & terminated cleanly.
            await RunFaultStepAsync("creation-fail", queryCreation: static _ => 0ul, attachJob: null, runEarlyInit: null,
                resumeResult: true, cancelDuringInit: false, refuseFirstExit: false, expectedResumeCalls: 0);

            // 2. Job attach fails -> raw handle still owned & terminated cleanly.
            await RunFaultStepAsync("job-fail", queryCreation: null, attachJob: static _ => throw new InvalidOperationException("job failed"),
                runEarlyInit: null, resumeResult: true, cancelDuringInit: false, refuseFirstExit: false, expectedResumeCalls: 0);

            // 3. EarlyInit returns non-zero -> raw handle owned, bridge cleaned, never resumed.
            await RunFaultStepAsync("earlyinit-nonzero", queryCreation: null, attachJob: null,
                runEarlyInit: static (_, _, _) =>
                {
                    using var doc = JsonDocument.Parse("""{"ok":false,"earlyInitResult":5}""");
                    return Task.FromResult((1, doc.RootElement.Clone()));
                },
                resumeResult: true, cancelDuringInit: false, refuseFirstExit: false, expectedResumeCalls: 0);

            // 4. Cancelled right after EarlyInit before ResumeOnce -> never resumed!
            await RunFaultStepAsync("cancel-before-resume", queryCreation: null, attachJob: null, runEarlyInit: null,
                resumeResult: true, cancelDuringInit: true, refuseFirstExit: false, expectedResumeCalls: 0);

            // 5. ResumeOnce fails -> invoked at most once, process stopped & cleaned!
            await RunFaultStepAsync("resume-fail", queryCreation: null, attachJob: null, runEarlyInit: null,
                resumeResult: false, cancelDuringInit: false, refuseFirstExit: false, expectedResumeCalls: 1);

            // 6. Stop exit wait times out -> lease remains held until real exit!
            await RunFaultStepAsync("exit-timeout", queryCreation: null, attachJob: null, runEarlyInit: null,
                resumeResult: false, cancelDuringInit: false, refuseFirstExit: true, expectedResumeCalls: 1);

            // 7. Calling ResumeOnce twice invokes underlying resume at most once.
            var doubleResumeCount = 0;
            await using var resumeTestHost = DsProcessHost.CreateForTest(
                pid: 55999, creationFileTime: 123456ul,
                hasExited: static () => true, onGracefulClose: static () => { }, onForceTerminate: static () => { },
                getExitCode: static () => 0, out _, initiallyResumed: false,
                onResume: () => { Interlocked.Increment(ref doubleResumeCount); return true; });
            resumeTestHost.ResumeOnce();
            resumeTestHost.ResumeOnce();
            TestAssert.Equal(1, doubleResumeCount, "T-L3 ResumeOnce invoked underlying ResumeThread strictly once");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL4_StopRetriesAfterIdentityFailureAndDisposeFaultReleasesRemainingResourcesOnce()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl4");
        try
        {
            // Part A: DsProcessHost identity query fails while alive -> MUST throw DS_STOP_TIMEOUT, NOT call close/terminate, NOT cache!
            var identityOk = false;
            var exited = false;
            var gracefulCalls = 0;
            var forceCalls = 0;
            Action signalExit = static () => { };
            var host = DsProcessHost.CreateForTest(
                pid: 56001,
                creationFileTime: 999888777ul,
                hasExited: () => Volatile.Read(ref exited),
                onGracefulClose: () =>
                {
                    Interlocked.Increment(ref gracefulCalls);
                    Volatile.Write(ref exited, true);
                    signalExit();
                },
                onForceTerminate: () => Interlocked.Increment(ref forceCalls),
                getExitCode: () => Volatile.Read(ref exited) ? 0 : null,
                out signalExit,
                verifyCreation: () => Volatile.Read(ref identityOk));

            _ = await AssertThrowsForgeAsync(
                () => host.StopAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), ct),
                "DS_STOP_TIMEOUT",
                "T-L4 identity query failure while alive throws DS_STOP_TIMEOUT");
            TestAssert.Equal(0, gracefulCalls, "T-L4 identity failure did not post WM_CLOSE");
            TestAssert.Equal(0, forceCalls, "T-L4 identity failure did not call TerminateProcess");

            // Identity recovers -> second StopAsync truly retries and succeeds!
            Volatile.Write(ref identityOk, true);
            var stopResult = await host.StopAsync(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50), ct);
            TestAssert.True(!stopResult.ForcedKill && stopResult.ExitCode == 0, "T-L4 retry after identity recovery succeeded cleanly");
            TestAssert.Equal(1, gracefulCalls, "T-L4 retry posted WM_CLOSE once");
            await host.DisposeAsync();

            // Part B: DisposeAsync of DsProcessHost does NOT execute a second stop/terminate bypass!
            var bypassGraceful = 0;
            var bypassForce = 0;
            var noBypassHost = DsProcessHost.CreateForTest(
                pid: 56002, creationFileTime: 999888778ul,
                hasExited: static () => false,
                onGracefulClose: () => Interlocked.Increment(ref bypassGraceful),
                onForceTerminate: () => Interlocked.Increment(ref bypassForce),
                getExitCode: static () => null, out _);
            await noBypassHost.DisposeAsync();
            TestAssert.Equal(0, bypassGraceful, "T-L4 DisposeAsync did not run second graceful stop bypass");
            TestAssert.Equal(0, bypassForce, "T-L4 DisposeAsync did not run second terminate bypass");

            // Part C: MatchRunner confirmed-exited process whose DisposeAsync throws STILL releases runtime.lock & slot and never double-disposes!
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            StubProcessSession? throwingProc = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                ProcessLauncherWithEarlyAttachOverride: (_, _, runDir, onProcessCreated, onPipesBindReady, _) =>
                {
                    var pid = Random.Shared.Next(56100, 56999);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 404ul;
                    throwingProc = new StubProcessSession(pid, cre, runDir) { ThrowOnDispose = true };
                    onProcessCreated(throwingProc);
                    onPipesBindReady(pid, cre, false);
                    return Task.FromResult<IDsProcessSession>(throwingProc);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            var startTask = runner.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 1), ct);
            await WaitUntilAsync(() => runner.ActivePid > 0, ct, "T-L4 process attached");

            var disposeThrew = false;
            try { await runner.StopMatchAsync(1, ct); }
            catch (IOException) { disposeThrew = true; }
            TestAssert.True(disposeThrew, "T-L4 StopMatchAsync surfaced resource DisposeAsync error instead of swallowing");
            TestAssert.True(!runner.HasActiveSession && !IsWriteLockBlocked(lockPath),
                "T-L4 confirmed-exited run still released runtime.lock and cleared slot despite DisposeAsync error");
            TestAssert.Equal(1, throwingProc!.DisposeCount, "T-L4 process disposed once");

            // Retry StopMatchAsync is a clean no-op and NEVER double-disposes!
            await runner.StopMatchAsync(1, ct);
            TestAssert.Equal(1, throwingProc.DisposeCount, "T-L4 retry did not double-dispose process");
            try { _ = await startTask; } catch { }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL5_UwpHandoffMatrixCoversBothPathsCancelCrashAndNeverKillsUnverifiedHandle()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl5");
        try
        {
            var overlayRoot = Path.Combine(root, "overlay");
            var x1Root = Path.Combine(root, "x1");
            var pkgRoot = Path.Combine(root, "pkg");
            Directory.CreateDirectory(overlayRoot);
            var x1Source = Directory.CreateDirectory(Path.Combine(x1Root, "deploy", "any"));
            var x1Acl = x1Source.GetAccessControl(AccessControlSections.Access);
            x1Acl.AddAccessRule(new FileSystemAccessRule(AppContainerSecurity.DeriveLocalDsSid(),
                FileSystemRights.Read, AccessControlType.Deny));
            x1Source.SetAccessControl(x1Acl);
            var originalX1Acl = x1Source.GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            Directory.CreateDirectory(pkgRoot);
            var dummyProbe = Path.Combine(root, "dummy-probe.dll");
            File.WriteAllBytes(dummyProbe, [0x4D, 0x5A]);

            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var fakePkg = new GamePackageStatus(
                PackageAvailability.Ready, WindowsPackages.DsFamily, WindowsPackages.DsFullName,
                pkgRoot, Path.Combine(root, "localstate"), WindowsPackages.DsAumid);
            var plan = new DsLaunchPlan(DsLaunchTransport.UwpVfs, overlayRoot, x1Root);

            // Helper factory to run one UWP handoff scenario cleanly.
            async Task RunUwpCaseAsync(
                string label,
                string attachPath,
                string handoffJson,
                bool openSucceeds,
                bool cancelBeforeAck,
                bool failPipesBind,
                bool helperCrashesAfterAck,
                bool expectedAck,
                bool expectedHostOwned,
                bool expectedDebugReleaseCalled)
            {
                using var lease = DsRuntimeLease.AcquireLockOnlyForTest(manifestPath, level, DsRuntimeKind.Overlay);
                var runDir = Path.Combine(root, "uwp-run-" + label);
                var hostTerminateCalls = 0;
                var debugReleaseCalls = 0;
                var observedAck = false;
                var helperObservedDecisionBeforeExit = false;
                IDsProcessSession? attachedHost = null;
                var pipesBound = false;
                using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                var ops = new DsProcessHost.UwpHandoffOps(
                    RunActivationWithHandoffAsync: async (_, args, onHandoff, innerCt) =>
                    {
                        TestAssert.True(args.Contains("--handoff-ack", StringComparer.Ordinal), $"T-L5 [{label}] passed --handoff-ack");
                        // Proof file / startup cfg readable while helper is alive.
                        using var doc = JsonDocument.Parse(handoffJson);
                        var accepted = false;
                        Exception? err = null;
                        try
                        {
                            accepted = await onHandoff(doc.RootElement.Clone(), innerCt);
                        }
                        catch (Exception ex)
                        {
                            accepted = false;
                            err = ex;
                        }

                        observedAck = accepted;
                        helperObservedDecisionBeforeExit = true; // Proves zero ACK<->exit deadlock!

                        if (!accepted && err is not null)
                        {
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();
                        }

                        if (helperCrashesAfterAck)
                        {
                            throw new ForgeOperationException("FORGE_INJECTOR_OUTPUT", "Simulated helper crash after ACK");
                        }

                        using var finalDoc = JsonDocument.Parse(
                            $$"""{"kind":"localds.activate","processId":57001,"creation":123456789,"hresult":0,"stage":"resume","attachPath":"{{attachPath}}","resumeHresult":0,"debuggingRestored":true,"ownershipTransferred":{{(accepted ? "true" : "false")}},"terminatedByHelper":{{(accepted ? "false" : "true")}}}""");
                        return new WindowsPackages.InjectorHandoffRunResult(accepted ? 0 : 1, finalDoc.RootElement.Clone(), true, accepted);
                    },
                    OpenAndVerifyProcess: (pid, creation, _, rd, sd, inj) =>
                    {
                        if (!openSucceeds)
                        {
                            // Identity mismatch / PID reuse -> throws WITHOUT terminating!
                            throw new ForgeOperationException("LOCALDS_IDENTITY_MISMATCH", "Simulated PID reuse mismatch");
                        }

                        var exited = false;
                        Action signalExit = static () => { };
                        return DsProcessHost.CreateForTest(
                            pid, creation,
                            hasExited: () => Volatile.Read(ref exited),
                            onGracefulClose: () => { Volatile.Write(ref exited, true); signalExit(); },
                            onForceTerminate: () => { Interlocked.Increment(ref hostTerminateCalls); Volatile.Write(ref exited, true); signalExit(); },
                            getExitCode: () => Volatile.Read(ref exited) ? 0 : null,
                            out signalExit,
                            uwpAcl: true,
                            overlayStartupDir: sd,
                            overlayInjectorHost: inj,
                            overlayDebuggingNeedsRelease: true,
                            releaseLocalDsDebugging: _ => { Interlocked.Increment(ref debugReleaseCalls); return Task.CompletedTask; });
                    },
                     ReleaseLocalDsDebuggingAsync: _ => { Interlocked.Increment(ref debugReleaseCalls); return Task.CompletedTask; });

                DsProcessHost? returned = null;
                Exception? caught = null;
                try
                {
                    returned = await DsProcessHost.StartUwpAsync(
                        fakePkg, plan, lease, level, DsMatchIntent.CoopMatch, 1,
                        runDir, dummyProbe, "dummy-injector.exe",
                        onProcessCreated: h => attachedHost = h,
                        onPipesBindReady: (_, _, uwp) =>
                        {
                            TestAssert.True(uwp, $"T-L5 [{label}] bound UWP ACL pipes");
                            if (failPipesBind) throw new IOException("Simulated pipe bind failure");
                            pipesBound = true;
                            if (cancelBeforeAck) runCts.Cancel();
                        },
                        runCts.Token,
                        ops);
                }
                catch (Exception ex)
                {
                    caught = ex;
                }

                TestAssert.True(helperObservedDecisionBeforeExit, $"T-L5 [{label}] delivered ACK/ABORT while helper alive");
                TestAssert.Equal(originalX1Acl, x1Source.GetAccessControl(AccessControlSections.Access)
                    .GetSecurityDescriptorSddlForm(AccessControlSections.Access),
                    $"T-L5 [{label}] left the external X1 source ACL unchanged and delegated access to LocalDS");
                TestAssert.Equal(expectedAck, observedAck, $"T-L5 [{label}] ACK/ABORT decision");
                TestAssert.Equal(expectedHostOwned, attachedHost is not null, $"T-L5 [{label}] host ownership state");

                if (attachedHost is not null)
                {
                    if (helperCrashesAfterAck)
                    {
                        TestAssert.True(caught is not null, $"T-L5 [{label}] surfaced post-ACK helper crash");
                        TestAssert.True(((DsProcessHost)attachedHost).OverlayDebuggingNeedsRelease,
                            $"T-L5 [{label}] kept OverlayDebuggingNeedsRelease=true on post-ACK helper crash");
                    }
                    else
                    {
                        TestAssert.True(returned is not null && pipesBound, $"T-L5 [{label}] succeeded with pipes bound before ACK");
                        TestAssert.True(!((DsProcessHost)attachedHost).OverlayDebuggingNeedsRelease,
                            $"T-L5 [{label}] cleared debug release flag after confirmed helper restore");
                    }

                    _ = await attachedHost.StopAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), ct);
                    await attachedHost.DisposeAsync();
                }
                else
                {
                    TestAssert.True(caught is not null, $"T-L5 [{label}] rejected invalid/aborted handoff");
                    TestAssert.Equal(0, hostTerminateCalls, $"T-L5 [{label}] NEVER terminated unverified/unowned handle");
                }

                if (expectedDebugReleaseCalled)
                {
                    TestAssert.True(debugReleaseCalls >= 1, $"T-L5 [{label}] released PLM debugging state");
                }
            }

            // 1. Happy path: post-activate-attach
            await RunUwpCaseAsync("post-attach-ok", "post-activate-attach",
                """{"kind":"localds.handoff","processId":57001,"creation":123456789,"attachPath":"post-activate-attach"}""",
                openSucceeds: true, cancelBeforeAck: false, failPipesBind: false, helperCrashesAfterAck: false,
                expectedAck: true, expectedHostOwned: true, expectedDebugReleaseCalled: false);

            // 2. Happy path: debugger-callback
            await RunUwpCaseAsync("debugger-cb-ok", "debugger-callback",
                """{"kind":"localds.handoff","processId":57002,"creation":123456790,"attachPath":"debugger-callback"}""",
                openSucceeds: true, cancelBeforeAck: false, failPipesBind: false, helperCrashesAfterAck: false,
                expectedAck: true, expectedHostOwned: true, expectedDebugReleaseCalled: false);

            // 3. creation == 0 -> ABORT, zero terminate, debug released!
            await RunUwpCaseAsync("zero-creation", "post-activate-attach",
                """{"kind":"localds.handoff","processId":57003,"creation":0,"attachPath":"post-activate-attach"}""",
                openSucceeds: true, cancelBeforeAck: false, failPipesBind: false, helperCrashesAfterAck: false,
                expectedAck: false, expectedHostOwned: false, expectedDebugReleaseCalled: true);

            // 4. Missing creation field -> ABORT, zero terminate!
            await RunUwpCaseAsync("missing-creation", "debugger-callback",
                """{"kind":"localds.handoff","processId":57004,"attachPath":"debugger-callback"}""",
                openSucceeds: true, cancelBeforeAck: false, failPipesBind: false, helperCrashesAfterAck: false,
                expectedAck: false, expectedHostOwned: false, expectedDebugReleaseCalled: true);

            // 5. PID reuse / creation mismatch -> ABORT, zero terminate!
            await RunUwpCaseAsync("pid-reuse-mismatch", "post-activate-attach",
                """{"kind":"localds.handoff","processId":57005,"creation":123456791,"attachPath":"post-activate-attach"}""",
                openSucceeds: false, cancelBeforeAck: false, failPipesBind: false, helperCrashesAfterAck: false,
                expectedAck: false, expectedHostOwned: false, expectedDebugReleaseCalled: true);

            // 6. Pipe bind failure before ACK -> candidate disposed WITHOUT terminating, ABORT sent!
            await RunUwpCaseAsync("pipe-bind-fail-pre-ack", "post-activate-attach",
                """{"kind":"localds.handoff","processId":57006,"creation":123456792,"attachPath":"post-activate-attach"}""",
                openSucceeds: true, cancelBeforeAck: false, failPipesBind: true, helperCrashesAfterAck: false,
                expectedAck: false, expectedHostOwned: false, expectedDebugReleaseCalled: true);

            // 7. Cancel right before ACK -> ABORT sent, helper retains kill responsibility!
            await RunUwpCaseAsync("cancel-pre-ack", "debugger-callback",
                """{"kind":"localds.handoff","processId":57007,"creation":123456793,"attachPath":"debugger-callback"}""",
                openSucceeds: true, cancelBeforeAck: true, failPipesBind: false, helperCrashesAfterAck: false,
                expectedAck: false, expectedHostOwned: false, expectedDebugReleaseCalled: true);

            // 8. Helper crashes AFTER ACK -> MatchRunner owns host, stops it, and releases debugging!
            await RunUwpCaseAsync("crash-post-ack", "post-activate-attach",
                """{"kind":"localds.handoff","processId":57008,"creation":123456794,"attachPath":"post-activate-attach"}""",
                openSucceeds: true, cancelBeforeAck: false, failPipesBind: false, helperCrashesAfterAck: true,
                expectedAck: true, expectedHostOwned: true, expectedDebugReleaseCalled: true);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL6_BootImmutabilityRunsInsideLeaseAndReportIoFaultStillReleases()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl6");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var selection = new DsServerSelection(manifestPath);

            // Case 1: Post-check runs AFTER confirmed exit AND WHILE runtime.lock is STILL HELD!
            var enteredPostCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePostCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lockWasHeldInPostCheck = false;
            var procExitedBeforePostCheck = false;
            StubProcessSession? proc1 = null;

            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-1"),
                OnBeforeBootImmutabilityCheckAsync: async _ =>
                {
                    procExitedBeforePostCheck = proc1!.HasExited;
                    lockWasHeldInPostCheck = IsWriteLockBlocked(lockPath);
                    enteredPostCheck.TrySetResult();
                    await releasePostCheck.Task.WaitAsync(ct);
                },
                BootLeaseAcquirerOverride: static (req, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(req.Selection.RuntimeRoot!, lvl),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(58000, 58100);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 601ul;
                    onPipesReady(pid, cre, false);
                    proc1 = new StubProcessSession(pid, cre, runDir);
                    proc1.SignalExitedImmediately();
                    return Task.FromResult<IDsProcessSession>(proc1);
                })))
            {
                var bootTask = runner.RunBootAcceptanceAsync(
                    new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: 10, HoldSeconds: 1, GracefulStopSeconds: 5), ct);

                await enteredPostCheck.Task.WaitAsync(ct);
                TestAssert.True(procExitedBeforePostCheck, "T-L6 process confirmed exit before immutability post-check");
                TestAssert.True(lockWasHeldInPostCheck && IsWriteLockBlocked(lockPath), "T-L6 runtime.lock STILL held while post-check paused");

                releasePostCheck.TrySetResult();
                _ = await bootTask.WaitAsync(ct);
                TestAssert.True(!IsWriteLockBlocked(lockPath) && !runner.HasActiveSession, "T-L6 runtime.lock and slot released after post-check");
            }

            // Case 2: Post-check exception STILL releases runtime.lock & slot in finally!
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-2"),
                OnBeforeBootImmutabilityCheckAsync: static _ => throw new IOException("Simulated post-check IO failure"),
                BootLeaseAcquirerOverride: static (req, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(req.Selection.RuntimeRoot!, lvl),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(58101, 58200);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 602ul;
                    onPipesReady(pid, cre, false);
                    var proc = new StubProcessSession(pid, cre, runDir);
                    proc.SignalExitedImmediately();
                    return Task.FromResult<IDsProcessSession>(proc);
                })))
            {
                var threw = false;
                try
                {
                    _ = await runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario), ct);
                }
                catch (IOException) { threw = true; }
                TestAssert.True(threw, "T-L6 propagated post-check IO failure");
                TestAssert.True(!IsWriteLockBlocked(lockPath) && !runner.HasActiveSession, "T-L6 released runtime.lock & slot despite post-check exception");
            }

            // Case 3: Report JSON write failure STILL leaves runtime.lock & slot released!
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-3"),
                OnBeforeAcceptanceReportWrite: static _ => throw new IOException("Simulated report write failure"),
                BootLeaseAcquirerOverride: static (req, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(req.Selection.RuntimeRoot!, lvl),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(58201, 58300);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 603ul;
                    onPipesReady(pid, cre, false);
                    var proc = new StubProcessSession(pid, cre, runDir);
                    proc.SignalExitedImmediately();
                    return Task.FromResult<IDsProcessSession>(proc);
                })))
            {
                var threw = false;
                try
                {
                    _ = await runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario), ct);
                }
                catch (IOException) { threw = true; }
                TestAssert.True(threw, "T-L6 propagated report write IO failure");
                TestAssert.True(!IsWriteLockBlocked(lockPath) && !runner.HasActiveSession, "T-L6 released runtime.lock & slot despite report write failure");
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task TL7_X1AccessFailurePreservesNativeDetail()
    {
        var root = CreateTempDirectory("cc03-tl7");
        try
        {
            const string startupFailure = "LocalDS exited during startup.";
            const string nativeFailure = @"X1 access failed (CreateFileW, Win32 5) E:\映像\Mount\deploy\any\levels\campaign\mission.module";
            TestAssert.Equal(startupFailure, MatchRunner.AppendX1AccessFailure(root, startupFailure),
                "A missing trace preserves the original startup error");
            File.WriteAllLines(Path.Combine(root, "dsprobe.log"), ["[ms=1] VFS installed", nativeFailure]);
            TestAssert.Equal(startupFailure + "\n" + nativeFailure, MatchRunner.AppendX1AccessFailure(root, startupFailure),
                "X1 access failure retains the Win32 code and complete UTF-8 path");
            return Task.CompletedTask;
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TL8_BoundedMailboxBackpressurePreservesBadFrameResetAndTerminalPreemption()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc03-tl8");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var lockPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "runtime.lock");
            var tmsStore = new TmsStore(Path.Combine(root, "tms"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");

            // Part A: Intermediate bad frame resets Pregame stability (NEVER dropped or coalesced into latest!).
            var pidA = Random.Shared.Next(59000, 59499);
            var creA = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 801ul;
            PipeOnlyFakeDs? dsA = null;
            var observedFramesA = 0;

            await using (var runnerA = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs-a"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(220),
                StartupTimeout: TimeSpan.FromSeconds(10),
                ReportMailboxCapacity: 4,
                OnReportFrame: _ => Interlocked.Increment(ref observedFramesA),
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pidA, creA, false);
                    dsA = new PipeOnlyFakeDs(pidA, creA, runDir);
                    dsA.StartPipes();
                    return Task.FromResult<IDsProcessSession>(dsA);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel))))
            {
                var startA = runnerA.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 1), ct);
                await WaitUntilAsync(() => dsA is { Connected: true }, ct, "T-L8A pipes connected");

                // Send initial valid Pregame frame, wait 150ms, inject ONE bad frame (lifecycle=12), then immediate valid frame at +155ms.
                await dsA!.SendReportAsync(MakeFrame(pidA, creA, seq: 1, lifecycle: 13, worldState: 4, updateCount: 10, scenario: level.Scenario), ct);
                await WaitUntilAsync(() => Volatile.Read(ref observedFramesA) >= 1, ct, "T-L8 frame 1 delivered");
                await Task.Delay(150, ct);
                await dsA.SendReportAsync(MakeFrame(pidA, creA, seq: 2, lifecycle: 12, worldState: 1, updateCount: 11, scenario: level.Scenario), ct);
                await dsA.SendReportAsync(MakeFrame(pidA, creA, seq: 3, lifecycle: 13, worldState: 4, updateCount: 12, scenario: level.Scenario), ct);
                await WaitUntilAsync(() => Volatile.Read(ref observedFramesA) >= 3, ct, "T-L8 frames 2 and 3 delivered");
                await Task.Delay(80, ct);

                TestAssert.True(!startA.IsCompleted, "T-L8 intermediate bad frame reset Pregame stability timer (not coalesced)");

                // Wait out fresh stability window after the bad frame -> now StartMatchAsync MUST complete!
                for (ulong seq = 4; seq <= 20 && !startA.IsCompleted; seq++)
                {
                    await Task.Delay(40, ct);
                    await dsA.SendReportAsync(MakeFrame(pidA, creA, seq: seq, lifecycle: 13, worldState: 4, updateCount: 10 + seq, scenario: level.Scenario), ct);
                }
                var ticketA = await startA.WaitAsync(TimeSpan.FromSeconds(5), ct);
                TestAssert.Equal(1ul, ticketA.MatchGeneration, "T-L8 reached ready after fresh post-reset stability window");

                await runnerA.StopMatchAsync(1, ct);
            }

            // Part B: Full bounded mailbox (cap=4) with paused consumer -> ProcessExited preempts backlog and Stop completes cleanly!
            var pidB = Random.Shared.Next(59500, 59999);
            var creB = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 802ul;
            PipeOnlyFakeDs? dsB = null;
            using var pauseConsumer = new ManualResetEventSlim(initialState: false);
            var consumerEnteredPause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deliveredCountB = 0;

            await using (var runnerB = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(root, "runs-b"),
                PregameStabilityDuration: TimeSpan.FromSeconds(30),
                StartupTimeout: TimeSpan.FromSeconds(15),
                ReportMailboxCapacity: 4,
                OnReportFrame: _ =>
                {
                    var n = Interlocked.Increment(ref deliveredCountB);
                    if (n == 1)
                    {
                        consumerEnteredPause.TrySetResult();
                        pauseConsumer.Wait(TimeSpan.FromSeconds(5));
                    }
                },
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pidB, creB, false);
                    dsB = new PipeOnlyFakeDs(pidB, creB, runDir);
                    dsB.StartPipes();
                    return Task.FromResult<IDsProcessSession>(dsB);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel))))
            {
                var startB = runnerB.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 2), ct);
                await WaitUntilAsync(() => dsB is { Connected: true }, ct, "T-L8B pipes connected");

                // Frame 1 enters consumer and blocks inside OnReportFrame; flood 12 more frames to saturate cap=4 bounded mailbox.
                await dsB!.SendReportAsync(MakeFrame(pidB, creB, seq: 1, lifecycle: 13, worldState: 4, updateCount: 1, scenario: level.Scenario), ct);
                await consumerEnteredPause.Task.WaitAsync(ct);

                var floodTask = Task.Run(async () =>
                {
                    for (ulong i = 2; i <= 15; i++)
                    {
                        await dsB.SendReportAsync(MakeFrame(pidB, creB, seq: i, lifecycle: 13, worldState: 4, updateCount: i, scenario: level.Scenario), ct);
                    }
                }, ct);

                await Task.Delay(80, ct);

                // Signal process exit while mailbox is full -> release consumer -> ProcessExited MUST preempt backlog immediately!
                dsB.TriggerUnexpectedExit();
                pauseConsumer.Set();

                var exitErr = await AssertThrowsForgeAsync(() => startB.WaitAsync(TimeSpan.FromSeconds(8), ct),
                    "DS_EXITED_UNEXPECTEDLY", "T-L8 ProcessExited preempted saturated report mailbox");
                TestAssert.Equal("DS_EXITED_UNEXPECTEDLY", exitErr.Code, "T-L8 critical terminal event delivered without starvation");
                TestAssert.True(Volatile.Read(ref deliveredCountB) < 15,
                    $"T-L8 ProcessExited preempted buffered frames (delivered={Volatile.Read(ref deliveredCountB)} < 15)");

                try { await floodTask.WaitAsync(TimeSpan.FromSeconds(3), ct); } catch { }
                TestAssert.True(!runnerB.HasActiveSession && !IsWriteLockBlocked(lockPath), "T-L8 drained and released runtime.lock cleanly");
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TB1_BootObserverFaultsPreLeaseCancelAndWriterIoNeverBypassTeardown()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc04-tb1");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var artifactRoot = Path.GetDirectoryName(manifestPath)!;
            var lockPath = Path.Combine(artifactRoot, "runtime.lock");
            var exePath = Path.Combine(artifactRoot, "runtime", "halo5server.exe");
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var selection = new DsServerSelection(manifestPath);

            // 1. Pre-lease cancellation MUST NOT throw NullReferenceException on lease! and MUST leave slot free.
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-pre"),
                BootLeaseAcquirerOverride: static (_, _) => throw new OperationCanceledException("Cancelled before lease"))))
            {
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                var threwCancel = false;
                try { _ = await runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario), cancelled.Token); }
                catch (OperationCanceledException) { threwCancel = true; }
                TestAssert.True(threwCancel && !runner.HasActiveSession && !IsWriteLockBlocked(lockPath),
                    "T-B1 pre-lease cancel exited cleanly without NRE or stuck slot");
            }

            // 2. Run directory creation failure (RunsRootDirectory collides with an existing file) releases lease & slot cleanly!
            var blockingFile = Path.Combine(root, "runs-blocked-file");
            File.WriteAllText(blockingFile, "not-a-dir");
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: blockingFile,
                BootLeaseAcquirerOverride: static (req, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(req.Selection.RuntimeRoot!, lvl))))
            {
                var failedResult = await runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario), ct)
                    .ContinueWith(t => (t.Exception?.InnerException, t.IsCompletedSuccessfully ? t.Result : null), ct);
                TestAssert.True(failedResult.InnerException is IOException || failedResult.Item2 is { Passed: false },
                    "T-B1 directory creation failure surfaced cleanly");
                TestAssert.True(!runner.HasActiveSession && !IsWriteLockBlocked(lockPath),
                    "T-B1 directory creation failure still released runtime.lock and slot");
            }

            // 3. DSR1 writer IOException mid-sampling STILL stops process, releases runtime.lock & slot, and reports DS_BOOT_OBSERVER_FAULT!
            PipeOnlyFakeDs? dsWriterFault = null;
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-writer-io"),
                ProcessImagePathQuerierOverride: (_, _) => exePath,
                OnBeforeDsrLineWrite: static _ => throw new IOException("Injected disk full on DSR1 log"),
                BootLeaseAcquirerOverride: static (req, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(req.Selection.RuntimeRoot!, lvl),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(60000, 60499);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 901ul;
                    onPipesReady(pid, cre, false);
                    dsWriterFault = new PipeOnlyFakeDs(pid, cre, runDir);
                    dsWriterFault.StartPipes();
                    return Task.FromResult<IDsProcessSession>(dsWriterFault);
                })))
            {
                var bootTask = runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: 10, HoldSeconds: 1), ct);
                await WaitUntilAsync(() => dsWriterFault is { Connected: true }, ct, "T-B1 writer fault DS connected");
                await dsWriterFault!.SendReportAsync(MakeFrame(dsWriterFault.Pid, dsWriterFault.CreationFileTime, 1, 13, 4, 10, level.Scenario), ct);

                var res = await bootTask.WaitAsync(ct);
                TestAssert.True(!res.Passed && res.ErrorCode == "DS_BOOT_OBSERVER_FAULT", "T-B1 writer IO fault recorded DS_BOOT_OBSERVER_FAULT");
                TestAssert.True(dsWriterFault.HasExited && !runner.HasActiveSession && !IsWriteLockBlocked(lockPath),
                    "T-B1 writer IO fault still ran StopSessionCoreAsync and released runtime.lock & slot");
            }

            // 4. Sampling cancellation stops process cleanly and releases runtime.lock & slot!
            PipeOnlyFakeDs? dsCancel = null;
            using var sampleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-sample-cancel"),
                ProcessImagePathQuerierOverride: (_, _) => exePath,
                BootLeaseAcquirerOverride: static (req, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(req.Selection.RuntimeRoot!, lvl),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(60500, 60999);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 902ul;
                    onPipesReady(pid, cre, false);
                    dsCancel = new PipeOnlyFakeDs(pid, cre, runDir);
                    dsCancel.StartPipes();
                    return Task.FromResult<IDsProcessSession>(dsCancel);
                })))
            {
                var bootTask = runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: 15, HoldSeconds: 5), sampleCts.Token);
                await WaitUntilAsync(() => dsCancel is { Connected: true }, ct, "T-B1 cancel DS connected");
                await sampleCts.CancelAsync();

                var res = await bootTask.WaitAsync(ct);
                TestAssert.True(!res.Passed && res.ErrorCode == "OPERATION_CANCELLED", "T-B1 sampling cancel recorded OPERATION_CANCELLED");
                TestAssert.True(dsCancel!.HasExited && !runner.HasActiveSession && !IsWriteLockBlocked(lockPath),
                    "T-B1 sampling cancel stopped process and released runtime.lock & slot");
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TB2_BootIdentityNeverBackfillsAndEnforcesMaskTargetAndZeroExitCode()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc04-tb2");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var artifactRoot = Path.GetDirectoryName(manifestPath)!;
            var exePath = Path.Combine(artifactRoot, "runtime", "halo5server.exe");
            var allEntries = CollectAllVerifiedEntries(Path.Combine(artifactRoot, "runtime"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var selection = new DsServerSelection(manifestPath);

            async Task<DsBootAcceptanceResult> RunCaseAsync(
                string label,
                string? observedExe,
                Func<int, ulong, DsReportFrame[]> framesFactory,
                DsProcessStopResult stopReturn,
                int timeoutSec = 10)
            {
                PipeOnlyFakeDs? ds = null;
                await using var runner = new MatchRunner(new MatchRunnerOptions(
                    RunsRootDirectory: Path.Combine(root, "runs-" + label),
                    ProcessImagePathQuerierOverride: (_, _) => observedExe,
                    BootLeaseAcquirerOverride: (_, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(manifestPath, lvl, DsRuntimeKind.Standalone, allEntries),
                    BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                    {
                        var pid = Random.Shared.Next(61000, 61999);
                        var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + (ulong)Random.Shared.Next(100, 999);
                        onPipesReady(pid, cre, false);
                        ds = new PipeOnlyFakeDs(pid, cre, runDir) { StopReturn = stopReturn };
                        ds.StartPipes();
                        return Task.FromResult<IDsProcessSession>(ds);
                    }));

                var bootTask = runner.RunBootAcceptanceAsync(
                    new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: timeoutSec, HoldSeconds: 1, GracefulStopSeconds: 5), ct);
                await WaitUntilAsync(() => ds is { Connected: true } || bootTask.IsCompleted, ct, $"T-B2 [{label}] connected or failed early");
                // Invalid image identity terminates before the report loop and may close
                // the pipe immediately after connection.
                if (string.Equals(observedExe, exePath, StringComparison.OrdinalIgnoreCase) &&
                    ds is { Connected: true } && !bootTask.IsCompleted)
                {
                    var frames = framesFactory(ds.Pid, ds.CreationFileTime);
                    for (var i = 0; i < frames.Length && !bootTask.IsCompleted; i++)
                    {
                        if (i > 0) await Task.Delay(1100, ct);
                        await ds.SendReportAsync(frames[i], ct);
                    }
                }

                return await bootTask.WaitAsync(ct);
            }

            // 1. Missing observed exe path -> ObservedProgramExecutablePath MUST remain null (NEVER backfilled with Expected!).
            var missingObs = await RunCaseAsync("missing-obs", observedExe: null,
                (p, c) => [MakeFrame(p, c, 1, 13, 4, 10, level.Scenario)],
                new DsProcessStopResult(false, 0));
            TestAssert.Equal(exePath, missingObs.ExpectedProgramExecutablePath, "T-B2 missing-obs keeps Expected");
            TestAssert.True(missingObs.ObservedProgramExecutablePath is null, "T-B2 missing-obs NEVER backfills Expected into Observed");
            TestAssert.True(!missingObs.IdentityVerified && !missingObs.Passed && missingObs.ErrorCode == "DS_IMAGE_OBSERVATION_MISSING",
                "T-B2 missing-obs fails IdentityVerified with DS_IMAGE_OBSERVATION_MISSING");

            // 2. Wrong observed exe path -> DS_IMAGE_MISMATCH with both Expected and Observed distinct.
            var wrongExe = @"C:\wrong\halo5server.exe";
            var wrongObs = await RunCaseAsync("wrong-obs", observedExe: wrongExe,
                (p, c) => [MakeFrame(p, c, 1, 13, 4, 10, level.Scenario)],
                new DsProcessStopResult(false, 0));
            TestAssert.Equal(exePath, wrongObs.ExpectedProgramExecutablePath, "T-B2 wrong-obs Expected");
            TestAssert.Equal(wrongExe, wrongObs.ObservedProgramExecutablePath, "T-B2 wrong-obs Observed");
            TestAssert.True(!wrongObs.IdentityVerified && !wrongObs.Passed && wrongObs.ErrorCode == "DS_IMAGE_MISMATCH",
                "T-B2 wrong-obs reports DS_IMAGE_MISMATCH");

            // 3. Natural NON-ZERO exit code (ForcedKill=false, ExitCode=1) -> NativeBootPassed=true, IdentityVerified=true, CleanExitVerified=false, Passed=false!
            var nonZero = await RunCaseAsync("nonzero-exit", observedExe: exePath,
                (p, c) => [MakeFrame(p, c, 1, 13, 4, 10, level.Scenario), MakeFrame(p, c, 2, 13, 4, 20, level.Scenario)],
                new DsProcessStopResult(ForcedKill: false, ExitCode: 1));
            TestAssert.True(nonZero.NativeBootPassed && nonZero.IdentityVerified, "T-B2 nonzero-exit keeps native boot & identity green separately");
            TestAssert.True(!nonZero.CleanExitVerified && !nonZero.Passed && nonZero.ErrorCode == "DS_NONZERO_EXIT" && nonZero.StopExitCode == 1 && !nonZero.ForcedKill,
                "T-B2 natural non-zero exit fails CleanExitVerified with DS_NONZERO_EXIT");

            // 4. ForcedKill -> CleanExitVerified=false, DS_FORCED_KILL, ForcedKill=true!
            var forced = await RunCaseAsync("forced-kill", observedExe: exePath,
                (p, c) => [MakeFrame(p, c, 1, 13, 4, 10, level.Scenario), MakeFrame(p, c, 2, 13, 4, 20, level.Scenario)],
                new DsProcessStopResult(ForcedKill: true, ExitCode: 1));
            TestAssert.True(forced.NativeBootPassed && forced.IdentityVerified && !forced.CleanExitVerified && !forced.Passed && forced.ErrorCode == "DS_FORCED_KILL" && forced.ForcedKill,
                "T-B2 forced kill fails CleanExitVerified with DS_FORCED_KILL");

            // 5. Partial ValidMask (0x1FFFF) and wrong scenario NEVER satisfy NativeBootPassed!
            var partialMaskFrame = MakeFrame(1, 1, 1, 13, 4, 10, level.Scenario) with { ValidMask = 0x1FFFFu };
            var wrongMapFrame = MakeFrame(1, 1, 2, 13, 4, 20, "levels/campaignworld030/w3_halsey/w3_halsey");
            PipeOnlyFakeDs? dsBadMask = null;
            using var badCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using (var runner = new MatchRunner(new MatchRunnerOptions(
                RunsRootDirectory: Path.Combine(root, "runs-bad-mask"),
                ProcessImagePathQuerierOverride: (_, _) => exePath,
                BootLeaseAcquirerOverride: (_, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(manifestPath, lvl, DsRuntimeKind.Standalone, allEntries),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(62000, 62499);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 910ul;
                    onPipesReady(pid, cre, false);
                    dsBadMask = new PipeOnlyFakeDs(pid, cre, runDir);
                    dsBadMask.StartPipes();
                    return Task.FromResult<IDsProcessSession>(dsBadMask);
                })))
            {
                var bootTask = runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: 10, HoldSeconds: 1), badCts.Token);
                await WaitUntilAsync(() => dsBadMask is { Connected: true }, ct, "T-B2 bad-mask connected");
                await dsBadMask!.SendReportAsync(partialMaskFrame with { Pid = (uint)dsBadMask.Pid, Creation = dsBadMask.CreationFileTime }, ct);
                await Task.Delay(1100, ct);
                await dsBadMask.SendReportAsync(wrongMapFrame with { Pid = (uint)dsBadMask.Pid, Creation = dsBadMask.CreationFileTime }, ct);
                await Task.Delay(100, ct);
                TestAssert.True(!bootTask.IsCompleted, "T-B2 partial mask & wrong scenario did NOT pass NativeBoot");
                await badCts.CancelAsync();
                var res = await bootTask.WaitAsync(ct);
                TestAssert.True(!res.NativeBootPassed && !res.Passed, "T-B2 NativeBootPassed remained false");
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TB3_BootImmutabilityReportsCoverageDeletesAddsRootAclAndHonestStoreUnknowns()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc04-tb3");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-overlay"));
            var artifactRoot = Path.GetDirectoryName(manifestPath)!;
            var payloadRoot = Path.Combine(artifactRoot, "runtime");
            var progRoot = Path.Combine(root, "unpacked-program");
            var x1Root = Path.Combine(root, "x1-root");
            Directory.CreateDirectory(progRoot);
            Directory.CreateDirectory(x1Root);

            var progExe = Path.Combine(progRoot, "halo5server.exe");
            File.WriteAllBytes(progExe, [1, 2, 3, 4]);
            var uncoveredProgFile = Path.Combine(progRoot, "extra-uncovered.bin");
            File.WriteAllBytes(uncoveredProgFile, [9, 8, 7, 6]);
            var x1File = Path.Combine(x1Root, "shared.bin");
            File.WriteAllBytes(x1File, [5, 5, 5, 5]);

            // A moved/protected file may lack the SID even after the parent is granted.
            var movedFile = Path.Combine(payloadRoot, "moved.module");
            var stagedFile = Path.Combine(root, "moved.module");
            File.WriteAllBytes(stagedFile, [1, 2, 3]);
            var localDsSid = AppContainerSecurity.DeriveLocalDsSid();
            var restricted = new FileSecurity();
            restricted.SetAccessRuleProtection(true, false);
            restricted.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(stagedFile).SetAccessControl(restricted);
            File.Move(stagedFile, movedFile);

            var verifiedEntries = CollectAllVerifiedEntries(payloadRoot)
                .Append(new DsVerifiedFileEntry("program-exe", "halo5server.exe", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(progExe))), 4, progExe))
                .Append(new DsVerifiedFileEntry("x1-any", "shared.bin", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(x1File))), 4, x1File))
                .ToArray();

            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var selection = new DsServerSelection(manifestPath);

            var overlayManifest = new DsOverlayManifestDto(
                DsOverlayManifestDto.ExpectedSchema, DateTimeOffset.UtcNow, "", "", "", "runtime", "receipts", "",
                verifiedEntries.Where(static e => e.RootKind == "Payload")
                    .Select(static e => new DsManifestRecordDto(e.Route, e.Sha256, e.Bytes, "base")).ToArray(),
                [], [], []);

            async Task<DsBootAcceptanceResult> RunOverlayBootAsync(
                string label,
                DsProgramSourceDiscovery progSource,
                DsLaunchTransport transport,
                int storeEnumerated,
                Action? mutateDuringRun)
            {
                PipeOnlyFakeDs? ds = null;
                await using var runner = new MatchRunner(new MatchRunnerOptions(
                    RunsRootDirectory: Path.Combine(root, "runs-" + label),
                    ProcessImagePathQuerierOverride: (_, _) => progSource.ExecutablePath,
                    BootLeaseAcquirerOverride: (_, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(
                        manifestPath, lvl, DsRuntimeKind.Overlay, verifiedEntries, x1Root, progSource, transport, storeEnumerated, overlayManifest: overlayManifest),
                    BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                    {
                        var pid = Random.Shared.Next(62500, 63499);
                        var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + (ulong)Random.Shared.Next(100, 999);
                        onPipesReady(pid, cre, false);
                        ds = new PipeOnlyFakeDs(pid, cre, runDir);
                        ds.StartPipes();
                        return Task.FromResult<IDsProcessSession>(ds);
                    }));

                var bootTask = runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: 10, HoldSeconds: 1), ct);
                var connected = WaitUntilAsync(() => ds is { Connected: true }, ct, $"T-B3 [{label}] connected");
                if (await Task.WhenAny(bootTask, connected) == bootTask)
                {
                    var early = await bootTask;
                    throw new InvalidOperationException($"T-B3 [{label}] failed before connecting: {early.ErrorCode}: {early.ErrorMessage}");
                }
                await connected;
                await ds!.SendReportAsync(MakeFrame(ds.Pid, ds.CreationFileTime, 1, 13, 4, 10, level.Scenario), ct);
                mutateDuringRun?.Invoke();
                await Task.Delay(1100, ct);
                await ds.SendReportAsync(MakeFrame(ds.Pid, ds.CreationFileTime, 2, 13, 4, 20, level.Scenario), ct);
                return await bootTask.WaitAsync(ct);
            }

            var unpackedProg = new DsProgramSourceDiscovery(true, OverlayProgramSource.UnpackedDirectory, progRoot, progRoot, progExe);

            // 1. Existing uncovered file in Program root -> honestly marks UnhashedExistingEntries=1, Verified=false, UnknownScopes contains "unhashed-existing-files"!
            var partialRes = await RunOverlayBootAsync("unhashed-existing", unpackedProg, DsLaunchTransport.Win32OverlayVfs, 0, mutateDuringRun: null);
            TestAssert.True(partialRes.Passed && !partialRes.Immutability.Verified && partialRes.Immutability.ImmutabilityVerificationIncomplete,
                "T-B3 uncovered existing file prevents false Verified=true");
            TestAssert.Equal(1, partialRes.Immutability.UnhashedExistingEntries, "T-B3 counts exact unhashed existing file");
            TestAssert.True(partialRes.Immutability.UnknownScopes.Contains("unhashed-existing-files") &&
                            partialRes.Immutability.UnknownScopes.Contains("descendant-file-acls"),
                "T-B3 explicitly lists unknown scopes");

            // 2. Deleting an uncovered existing file in Program root MUST be detected as DELETED:Program:... !
            var delRes = await RunOverlayBootAsync("delete-uncovered", unpackedProg, DsLaunchTransport.Win32OverlayVfs, 0,
                mutateDuringRun: () => File.Delete(uncoveredProgFile));
            TestAssert.True(!delRes.Passed && delRes.ErrorCode == "DS_IMMUTABILITY_VIOLATED" &&
                            delRes.Immutability.ChangedRoutes.Any(r => r.StartsWith("DELETED:Program:extra-uncovered.bin", StringComparison.OrdinalIgnoreCase)),
                "T-B3 detected deletion of uncovered program file");
            File.WriteAllBytes(uncoveredProgFile, [9, 8, 7, 6]);

            // 3. Adding a new file to X1 root MUST be detected as ADDED:X1:... !
            var addedFile = Path.Combine(x1Root, "unexpected-drop.tmp");
            var addRes = await RunOverlayBootAsync("add-file", unpackedProg, DsLaunchTransport.Win32OverlayVfs, 0,
                mutateDuringRun: () => File.WriteAllBytes(addedFile, [1]));
            TestAssert.True(!addRes.Passed && addRes.ErrorCode == "DS_IMMUTABILITY_VIOLATED" &&
                            addRes.Immutability.ChangedRoutes.Any(r => r.StartsWith("ADDED:X1:unexpected-drop.tmp", StringComparison.OrdinalIgnoreCase)),
                "T-B3 detected newly added file in X1 root");
            File.Delete(addedFile);

            // 4. Mutating covered root directory ACL during run MUST be detected as ACL_CHANGED:X1 !
            var origX1Acl = new DirectoryInfo(x1Root).GetAccessControl(AccessControlSections.Access);
            var aclRes = await RunOverlayBootAsync("acl-change", unpackedProg, DsLaunchTransport.Win32OverlayVfs, 0,
                mutateDuringRun: () =>
                {
                    var mod = new DirectoryInfo(x1Root).GetAccessControl(AccessControlSections.Access);
                    mod.AddAccessRule(new FileSystemAccessRule(
                        AppContainerSecurity.DeriveLocalDsSid(), FileSystemRights.Read,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    new DirectoryInfo(x1Root).SetAccessControl(mod);
                });
            new DirectoryInfo(x1Root).SetAccessControl(origX1Acl);
            TestAssert.True(!aclRes.Passed && aclRes.ErrorCode == "DS_IMMUTABILITY_VIOLATED" &&
                            aclRes.Immutability.ChangedRoutes.Contains("ACL_CHANGED:X1"),
                "T-B3 detected covered root directory ACL change");

            // 5. StorePackage transport with 42 enumerated uninspected entries -> honest count & reason (NEVER mislabelled as read failures!).
            var storeProg = new DsProgramSourceDiscovery(true, OverlayProgramSource.StorePackage, progRoot, progRoot, progExe, WindowsPackages.DsFullName);
            var externalFile = Path.Combine(root, "external.module");
            var unlistedLink = Path.Combine(payloadRoot, "unlisted.module");
            File.WriteAllBytes(externalFile, [4, 5, 6]);
            TestAssert.True(CreateHardLinkW(unlistedLink, externalFile, 0), "T-B3 create unlisted shared file");
            var externalAcl = new FileInfo(externalFile).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
            var storeRes = await RunOverlayBootAsync("store-uninspected", storeProg, DsLaunchTransport.UwpVfs, storeEnumerated: 42, mutateDuringRun: null);
            TestAssert.True(storeRes.Passed, "T-B3 first legitimate Payload grant must not fail boot acceptance");
            TestAssert.True(externalAcl.AsSpan().SequenceEqual(new FileInfo(externalFile)
                .GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm()),
                "T-B3 scoped directory grant must not propagate to an unlisted shared file");
            ForgeOperationException? sharedError = null;
            try { AppContainerSecurity.EnsureOverlayResourcesReadable(payloadRoot, ["unlisted.module"], localDsSid, ct); }
            catch (ForgeOperationException ex) { sharedError = ex; }
            TestAssert.True(sharedError is { Code: "DS_PHYSICAL_INDEPENDENCE_FAILED" } &&
                externalAcl.AsSpan().SequenceEqual(new FileInfo(externalFile).GetAccessControl(AccessControlSections.Access)
                    .GetSecurityDescriptorBinaryForm()), "T-B3 grant must reject a shared file without touching its ACL");
            var movedAcl = new FileInfo(movedFile).GetAccessControl(AccessControlSections.Access);
            TestAssert.True(movedAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(e => localDsSid.Equals(e.IdentityReference) && e.AccessControlType == AccessControlType.Allow &&
                    (e.FileSystemRights & FileSystemRights.Read) == FileSystemRights.Read), "T-B3 protected moved file received LocalDS read ACE");
            var payloadAcl = new DirectoryInfo(payloadRoot).GetAccessControl(AccessControlSections.Access);
            var repeat = await RunOverlayBootAsync("store-repeat", storeProg, DsLaunchTransport.UwpVfs, 42, mutateDuringRun: null);
            TestAssert.True(repeat.Passed && payloadAcl.GetSecurityDescriptorBinaryForm().AsSpan().SequenceEqual(
                new DirectoryInfo(payloadRoot).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm()) &&
                movedAcl.GetSecurityDescriptorBinaryForm().AsSpan().SequenceEqual(new FileInfo(movedFile)
                    .GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm()), "T-B3 repeated boot must not rewrite covered DACLs");
            var payloadMutation = await RunOverlayBootAsync("store-payload-mutation", storeProg, DsLaunchTransport.UwpVfs, 42, mutateDuringRun: () =>
            {
                var changed = new DirectoryInfo(payloadRoot).GetAccessControl(AccessControlSections.Access);
                changed.AddAccessRule(new FileSystemAccessRule(localDsSid, FileSystemRights.Write, AccessControlType.Allow));
                new DirectoryInfo(payloadRoot).SetAccessControl(changed);
            });
            new DirectoryInfo(payloadRoot).SetAccessControl(payloadAcl);
            TestAssert.True(!payloadMutation.Passed && payloadMutation.Immutability.ChangedRoutes.Contains("ACL_CHANGED:Payload"),
                "T-B3 unauthorized Payload ACL change during run still fails");
            TestAssert.Equal(42, storeRes.Immutability.EnumeratedUninspectedStoreEntries, "T-B3 reports exact enumerated uninspected Store entry count");
            TestAssert.True(!storeRes.Immutability.Verified && storeRes.Immutability.ImmutabilityVerificationIncomplete &&
                            storeRes.Immutability.UnknownScopes.Contains("store-package-uninspected-entries") &&
                            (storeRes.Immutability.IncompleteReason?.Contains("not read-attempted", StringComparison.OrdinalIgnoreCase) ?? false),
                "T-B3 distinguishes Store enumeration from read failure");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task TB4_BootAcceptanceIsolatedFromHostTmsStoreAndCoopMatchFlow()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = testCts.Token;
        var root = CreateTempDirectory("cc04-tb4");
        try
        {
            var manifestPath = CreateValidStandaloneFixture(Path.Combine(root, "ds-runtime"));
            var artifactRoot = Path.GetDirectoryName(manifestPath)!;
            var exePath = Path.Combine(artifactRoot, "runtime", "halo5server.exe");
            var allEntries = CollectAllVerifiedEntries(Path.Combine(artifactRoot, "runtime"));
            var hostTmsDir = Path.Combine(root, "host-tms");
            var hostTmsStore = new TmsStore(hostTmsDir);
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var selection = new DsServerSelection(manifestPath);

            var hostTmsCommits = 0;
            var inGameCallbacks = 0;
            var endedCallbacks = 0;
            PipeOnlyFakeDs? activeDs = null;

            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: hostTmsStore,
                RunsRootDirectory: Path.Combine(root, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(100),
                ProcessImagePathQuerierOverride: (_, _) => exePath,
                OnHostTmsCommitted: (_, _, _) => Interlocked.Increment(ref hostTmsCommits),
                OnMatchInGame: (_, _, _) => { Interlocked.Increment(ref inGameCallbacks); return ValueTask.CompletedTask; },
                OnMatchEnded: (_, _, _, _, _, _) => { Interlocked.Increment(ref endedCallbacks); return ValueTask.CompletedTask; },
                BootLeaseAcquirerOverride: (_, lvl) => DsRuntimeLease.AcquireLockOnlyForTest(manifestPath, lvl, DsRuntimeKind.Standalone, allEntries),
                BootProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(63500, 63999);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 950ul;
                    onPipesReady(pid, cre, false);
                    activeDs = new PipeOnlyFakeDs(pid, cre, runDir);
                    activeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(activeDs);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel),
                ProcessLauncherOverride: (_, _, runDir, onPipesReady, _) =>
                {
                    var pid = Random.Shared.Next(64000, 64499);
                    var cre = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 951ul;
                    onPipesReady(pid, cre, false);
                    activeDs = new PipeOnlyFakeDs(pid, cre, runDir);
                    activeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(activeDs);
                }));

            // 1. Run headless boot acceptance -> MUST NOT touch host TmsStore or match callbacks!
            var bootTask = runner.RunBootAcceptanceAsync(new DsBootAcceptanceRequest(selection, level.Scenario, StartupTimeoutSeconds: 10, HoldSeconds: 1), ct);
            await WaitUntilAsync(() => activeDs is { Connected: true }, ct, "T-B4 boot DS connected");
            var bootDs = activeDs!;
            await bootDs.SendReportAsync(MakeFrame(bootDs.Pid, bootDs.CreationFileTime, 1, 13, 4, 10, level.Scenario), ct);
            await Task.Delay(1100, ct);
            await bootDs.SendReportAsync(MakeFrame(bootDs.Pid, bootDs.CreationFileTime, 2, 13, 4, 20, level.Scenario), ct);
            var bootRes = await bootTask.WaitAsync(ct);

            TestAssert.True(bootRes.Passed && bootRes.NativeBootPassed && bootRes.IdentityVerified && bootRes.CleanExitVerified && bootRes.Immutability.Verified,
                "T-B4 boot acceptance passed all dimensions cleanly");
            TestAssert.Equal(0, hostTmsCommits, "T-B4 boot acceptance did not trigger host TMS commit");
            TestAssert.Equal(0, inGameCallbacks, "T-B4 boot acceptance did not trigger OnMatchInGame");
            TestAssert.Equal(0, endedCallbacks, "T-B4 boot acceptance did not trigger OnMatchEnded");
            TestAssert.True(!Directory.Exists(hostTmsDir) || Directory.GetFiles(hostTmsDir, "*", SearchOption.AllDirectories).Length == 0,
                "T-B4 boot acceptance wrote zero files into host TmsStore");

            // 2. Immediately run a normal CoopMatch on the SAME MatchRunner -> full DSC1/DPA1/ticket flow works cleanly!
            var matchTask = runner.StartMatchAsync(CreateLaunchRequest(manifestPath, level, matchGeneration: 1), ct);
            await WaitUntilAsync(() => activeDs is { Connected: true } d && !ReferenceEquals(d, bootDs), ct, "T-B4 match DS connected");
            var matchDs = activeDs!;
            for (ulong seq = 1; seq <= 15 && !matchTask.IsCompleted; seq++)
            {
                await matchDs.SendReportAsync(MakeFrame(matchDs.Pid, matchDs.CreationFileTime, seq, 13, 4, seq * 10, level.Scenario), ct);
                await Task.Delay(30, ct);
            }

            var ticket = await matchTask.WaitAsync(ct);
            TestAssert.Equal(1ul, ticket.MatchGeneration, "T-B4 normal CoopMatch succeeded after boot acceptance");
            await runner.StopMatchAsync(1, ct);
            TestAssert.True(!runner.HasActiveSession, "T-B4 normal CoopMatch released slot cleanly");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    private static DsVerifiedFileEntry[] CollectAllVerifiedEntries(string runtimeDir) =>
        Directory.EnumerateFiles(runtimeDir, "*", new EnumerationOptions { RecurseSubdirectories = true })
            .Select(path =>
            {
                var bytes = File.ReadAllBytes(path);
                var rel = Path.GetRelativePath(runtimeDir, path).Replace('\\', '/');
                return new DsVerifiedFileEntry("Payload", rel, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, path);
            })
            .ToArray();

    private static MatchLaunchRequest CreateLaunchRequest(string manifestPath, CampaignLevel level, ulong matchGeneration)
    {
        var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
        {
            MissionId = (int)level.Mission,
            GameVariantDefinition = ForgeCampaignCodec.DefaultVariantDefinition,
            GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0),
            LevelOffset = (int)level.Sublevel,
            SaveGameVersion = 19,
        });
        return new MatchLaunchRequest(
            RoomId: Guid.NewGuid(),
            RoomGeneration: 1,
            MatchGeneration: matchGeneration,
            SharedPartyGuid: Guid.NewGuid(),
            DsSelection: new DsServerSelection(manifestPath),
            TargetLevel: level,
            PreludeLevel: null,
            VariantDefinition: ForgeCampaignCodec.DefaultVariantDefinition,
            VariantOptions: new CampaignVariantOptions(1, 0, true),
            CampaignClientStateBytes: campaignBytes,
            StarterXuid: LeaderXuid,
            StartupRoster: [new LocalLobbyCampaignMember(LeaderXuid, 0, true)],
            VerifiedResume: null);
    }

    private static DsReportFrame MakeFrame(
        int pid, ulong creation, ulong seq, uint lifecycle, uint worldState, ulong updateCount, string scenario) =>
        new()
        {
            Pid = (uint)pid,
            Flags = 0x300u,
            Creation = creation,
            Sequence = seq,
            Qpc = seq * 100000ul,
            Frequency = 10_000_000ul,
            HostObject = FixedGsg,
            UpdateCount = updateCount,
            TickEntries = 0,
            WorldState = worldState,
            Lifecycle = lifecycle,
            HostState = 4,
            Processed = 1,
            Udp1343 = true,
            ValidMask = DsReportFrame.FullValidMask,
            GameId16 = FixedGameId16,
            LoadedMap = scenario,
        };

    private static string CreateValidStandaloneFixture(string dir)
    {
        var runtimeDir = Path.Combine(dir, "runtime");
        Directory.CreateDirectory(runtimeDir);
        var dummyBytes = new byte[32];
        var dummySha = Convert.ToHexStringLower(SHA256.HashData(dummyBytes));
        File.WriteAllBytes(Path.Combine(runtimeDir, "halo5server.exe"), dummyBytes);

        var records = new List<DsManifestRecordDto> { new("halo5server.exe", dummySha, dummyBytes.Length, "base") };
        var scenes = new List<DsStandaloneSceneDto>();
        foreach (var level in CampaignCatalog.BuiltIn.PlayableLevels)
        {
            var modRel = $"deploy/any/levels/{level.SceneName}.module";
            var metaRel = $"campaign/metadata/{level.SceneName}.mapinfo";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, modRel))!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, metaRel))!);
            File.WriteAllBytes(Path.Combine(runtimeDir, modRel), dummyBytes);
            File.WriteAllBytes(Path.Combine(runtimeDir, metaRel), dummyBytes);
            records.Add(new(modRel, dummySha, dummyBytes.Length, "campaign"));
            records.Add(new(metaRel, dummySha, dummyBytes.Length, "campaign"));
            scenes.Add(new(level.SceneName, level.Scenario, level.MapId, "standard", [modRel], metaRel, $"__cms__/rtx/variants/{level.SceneName}.mvar", "ok", dummySha));
        }

        var manifest = new DsStandaloneManifestDto(
            DsStandaloneManifestDto.ExpectedSchema, DateTimeOffset.UtcNow, "97230-1", "standard", dummySha,
            "runtime", "receipts", records.ToArray(), scenes.ToArray(), []);
        var manifestPath = Path.Combine(dir, "runtime-manifest.json");
        File.WriteAllBytes(Path.Combine(dir, DsRuntimeReader.RuntimeLockFileName), []);
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, DsWireJsonContext.Default.DsStandaloneManifestDto));
        return manifestPath;
    }

    private static async Task<ForgeOperationException> AssertThrowsForgeAsync(Func<Task> action, string expectedCode, string label)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (ForgeOperationException ex) when (ex.Code == expectedCode)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{label}: expected ForgeOperationException({expectedCode}), got {ex.GetType().Name}: {ex.Message}", ex);
        }

        throw new InvalidOperationException($"{label}: expected ForgeOperationException({expectedCode}), but succeeded.");
    }

    private static bool IsWriteLockBlocked(string lockPath)
    {
        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string desc)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {desc}");
            await Task.Delay(15, ct);
        }
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"asarnexus-v2-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private sealed class StubProcessSession(int pid, ulong creation, string runDir) : IDsProcessSession
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int stopCount;
        private int disposeCount;

        public int Pid { get; } = pid;
        public ulong CreationFileTime { get; } = creation;
        public bool UwpAcl => false;
        public string RunDirectory { get; } = runDir;
        public bool HasExited => exitTcs.Task.IsCompleted;
        public Task ExitTask => exitTcs.Task;
        public int StopCount => Volatile.Read(ref stopCount);
        public int DisposeCount => Volatile.Read(ref disposeCount);
        public bool ThrowOnDispose { get; set; }

        public void SignalExitedImmediately() => exitTcs.TrySetResult();

        public Task<DsProcessStopResult> StopAsync(TimeSpan gracefulTimeout, TimeSpan forceKillTimeout, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref stopCount);
            exitTcs.TrySetResult();
            return Task.FromResult(new DsProcessStopResult(false, 0));
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCount);
            exitTcs.TrySetResult();
            if (ThrowOnDispose)
            {
                throw new IOException("Injected process DisposeAsync IOException");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class PipeOnlyFakeDs(int pid, ulong creation, string runDir) : IDsProcessSession
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource cts = new();
        private NamedPipeClientStream? reportPipe;
        private NamedPipeClientStream? platformPipe;
        private volatile bool connected;
        private DsProtocolCommandV2? latestProtocol;

        public int Pid { get; } = pid;
        public ulong CreationFileTime { get; } = creation;
        public bool UwpAcl => false;
        public string RunDirectory { get; } = runDir;
        public bool HasExited => exitTcs.Task.IsCompleted;
        public Task ExitTask => exitTcs.Task;
        public bool Connected => connected;
        public DsProcessStopResult StopReturn { get; set; } = new(false, 0);

        public void StartPipes()
        {
            var token = cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    reportPipe = new NamedPipeClientStream(".", DsReportFrame.PipeName(Pid, CreationFileTime), PipeDirection.InOut, PipeOptions.Asynchronous);
                    platformPipe = new NamedPipeClientStream(".", DsPlatformWire.PipeName(Pid, CreationFileTime), PipeDirection.InOut, PipeOptions.Asynchronous);
                    await reportPipe.ConnectAsync(5000, token);
                    await platformPipe.ConnectAsync(5000, token);
                    connected = true;
                    _ = Task.Run(() => ReadProtocolLoopAsync(reportPipe, token), CancellationToken.None);
                    _ = Task.Run(() => RunPlatformLoopAsync(platformPipe, token), CancellationToken.None);
                }
                catch { }
            });
        }

        private async Task ReadProtocolLoopAsync(NamedPipeClientStream pipe, CancellationToken token)
        {
            var buf = new byte[DsProtocolCommandV2.Size];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await pipe.ReadExactlyAsync(buf, token);
                    Volatile.Write(ref latestProtocol, DsProtocolCommandV2.Decode(buf));
                }
            }
            catch { }
        }

        private async Task RunPlatformLoopAsync(NamedPipeClientStream pipe, CancellationToken token)
        {
            var hdrBuf = new byte[DsPlatformHeaderV4.Size];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await pipe.ReadExactlyAsync(hdrBuf, token);
                    var hdr = DsPlatformHeaderV4.Decode(hdrBuf);
                    var expBuf = new byte[hdr.Base.ExpectationBytes];
                    var hbBuf = new byte[hdr.Base.HeartbeatBytes];
                    var stBuf = new byte[hdr.Base.SettingsBytes];
                    await pipe.ReadExactlyAsync(expBuf, token);
                    await pipe.ReadExactlyAsync(hbBuf, token);
                    await pipe.ReadExactlyAsync(stBuf, token);
                    var proto = Volatile.Read(ref latestProtocol);
                    var protoEnabled = proto?.Enabled ?? false;
                    var protoSeq = proto?.Sequence ?? 0ul;
                    var protoPeers = proto?.PeerIpv4s ?? Array.Empty<string>();
                    var matched = hdr.ExpectedProtocolEnabled
                        ? (protoEnabled && protoSeq >= hdr.ExpectedProtocolSequence && protoPeers.SequenceEqual(hdr.ExpectedPeerIpv4s))
                        : !protoEnabled;
                    var ack = new DsPlatformAckV4(
                        new DsPlatformAck(DsPlatformHeader.V4Version, DsPlatformAckV4.Size, (uint)Pid, Flags: 31u, Error: 0u,
                            CreationFileTime, hdr.Base.Gsg, hdr.Base.Revision, hdr.Base.GameId16),
                        ProtocolSequence: protoSeq,
                        ProtocolEnabled: protoEnabled,
                        ProtocolMatchedFlags: matched ? 1u : 0u,
                        ProtocolPeers: protoPeers);
                    await pipe.WriteAsync(ack.Encode(), token);
                    await pipe.FlushAsync(token);
                }
            }
            catch { }
        }

        public async Task SendReportAsync(DsReportFrame frame, CancellationToken ct)
        {
            var bytes = frame.Encode();
            await reportPipe!.WriteAsync(bytes, ct);
            await reportPipe.FlushAsync(ct);
        }

        public void TriggerUnexpectedExit() => exitTcs.TrySetResult();

        public Task<DsProcessStopResult> StopAsync(TimeSpan gracefulTimeout, TimeSpan forceKillTimeout, CancellationToken cancellationToken)
        {
            exitTcs.TrySetResult();
            return Task.FromResult(StopReturn);
        }

        public async ValueTask DisposeAsync()
        {
            exitTcs.TrySetResult();
            await cts.CancelAsync();
            if (reportPipe is not null) await reportPipe.DisposeAsync();
            if (platformPipe is not null) await platformPipe.DisposeAsync();
            cts.Dispose();
        }
    }
}
