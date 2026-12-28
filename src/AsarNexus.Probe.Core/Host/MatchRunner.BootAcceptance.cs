using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.Probe.Core.Host;

public sealed partial class MatchRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record RootPreSnapshot(HashSet<string> RelativeFiles, string? RootDaclSddl);

    public async Task<DsBootAcceptanceResult> RunBootAcceptanceAsync(
        DsBootAcceptanceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        var targetLevel = ResolveBootAcceptanceLevel(request.Scenario);
        var runId = $"ds-boot-{Guid.NewGuid():N}"[..24];
        var runDir = Path.Combine(runsRootDirectory, runId);
        var reportPath = Path.Combine(runDir, "acceptance.json");
        var dsrLogPath = Path.Combine(runDir, "dsr1.jsonl");
        var isolatedTmsDir = Path.Combine(runDir, "tms");

        var created = new ActiveSession(
            request: null,
            runId: runId,
            runDirectory: runDir,
            matchId: Guid.NewGuid(),
            startupMatchSettingsBytes: [],
            initialHeartbeatBytes: [],
            initialExpectationBytes: [],
            mailbox: new SessionMailbox(reportMailboxCapacity, DefaultRosterCommandMailboxCapacity),
            sessionCts: new CancellationTokenSource());

        DsRuntimeLease? acquiredLease = null;
        Dictionary<(string RootKind, string RootDir), RootPreSnapshot>? preRootSnapshots = null;
        StreamWriter? dsrWriter = null;
        IDsProcessSession? process = null;

        bool bootPassed = false;
        string? loadedScenario = null;
        string? observedExePath = null;
        int dsrFrameCount = 0;
        ulong lastSequence = 0;
        uint finalFullMask = 0;
        string? bootErrorCode = null;
        string? bootErrorMessage = null;

        try
        {
            await ReserveAndAcquirePhysicalRunAsync(
                created,
                busyErrorCode: "DS_BOOT_ACCEPTANCE_BUSY",
                busyErrorMessage: "Another LocalDS match or boot acceptance run is already occupying the host.",
                acquireLease: ct =>
                {
                    var lease = bootLeaseAcquirerOverride is not null
                        ? bootLeaseAcquirerOverride(request, targetLevel)
                        : DsRuntimeLease.Acquire(request.Selection, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, ct);
                    acquiredLease = lease;
                    return lease;
                },
                launchProcess: (lease, onProcessCreated, onPipesBindReady, ct) =>
                    bootProcessLauncherOverride is not null
                        ? bootProcessLauncherOverride(lease, targetLevel, runDir, onPipesBindReady, ct)
                        : LaunchRealProcessAsync(
                            lease, targetLevel, DsMatchIntent.HeadlessNativeBoot, realRosterCount: 0,
                            runDir, onProcessCreated, onPipesBindReady, ct),
                createBridge: (pid, creation, uwpAcl) => new DsPipeBridge(
                    pid,
                    creation,
                    uwpAcl,
                    new TmsStore(isolatedTmsDir, timeProvider),
                    onReportAsync: (frame, ct) => created.Mailbox.WriteReportAsync(frame, ct),
                    onReportFault: created.Mailbox.PostReportFault,
                    reportFrameTimeout: reportFrameTimeout,
                    onBeforeStartStage: onBeforeBridgeStartStage),
                afterLeaseAttached: lease =>
                {
                    preRootSnapshots = CaptureReadableRootSnapshots(lease);
                    Directory.CreateDirectory(isolatedTmsDir);
                    dsrWriter = new StreamWriter(
                        new FileStream(dsrLogPath, FileMode.Create, FileAccess.Write, FileShare.Read),
                        Utf8NoBom);
                },
                cancellationToken).ConfigureAwait(false);

            process = created.Process!;
            var leaseRef = acquiredLease!;

            // Never backfill ExpectedProgramExecutablePath into ObservedProgramExecutablePath when observation fails or returns null.
            observedExePath = processImagePathQuerierOverride is not null
                ? processImagePathQuerierOverride(process.Pid, process.CreationFileTime)
                : DsProcessHost.TryQueryProcessImagePath(process.Pid, process.CreationFileTime);

            var expectedExePathNow = leaseRef.ProgramSource.ExecutablePath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(observedExePath))
            {
                bootErrorCode = "DS_IMAGE_OBSERVATION_MISSING";
                bootErrorMessage = $"Unable to observe executable path for LocalDS PID {process.Pid} (creation={process.CreationFileTime}).";
            }
            else if (!string.IsNullOrWhiteSpace(expectedExePathNow) &&
                     !AreEquivalentPaths(observedExePath, expectedExePathNow))
            {
                bootErrorCode = "DS_IMAGE_MISMATCH";
                bootErrorMessage = $"Expected LocalDS executable '{expectedExePathNow}', observed '{observedExePath}'.";
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, created.SessionCts.Token);
            var ct = linkedCts.Token;

            if (bootErrorCode is null)
            {
                var bootTimeout = TimeSpan.FromSeconds(Math.Clamp(request.StartupTimeoutSeconds, 10, 600));
                var holdDuration = TimeSpan.FromSeconds(Math.Clamp(request.HoldSeconds, 1, 60));
                var bootStartTicks = timeProvider.GetTimestamp();

                long? steadySinceTicks = null;
                ulong steadyGsg = 0;
                var steadyGameId = string.Empty;
                ulong readyStartUpdates = 0;
                int readyStartFrames = 0;
                bool hasAcceptedSeq = false;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (process.HasExited)
                    {
                        bootErrorCode = "DS_EXITED_UNEXPECTEDLY";
                        bootErrorMessage = $"LocalDS PID {process.Pid} exited before boot acceptance completed.";
                        break;
                    }

                    var elapsed = timeProvider.GetElapsedTime(bootStartTicks);
                    if (elapsed >= bootTimeout)
                    {
                        bootErrorCode = "DS_BOOT_TIMEOUT";
                        bootErrorMessage = $"LocalDS did not reach steady NativeBoot on '{targetLevel.Scenario}' within {bootTimeout.TotalSeconds:F0}s.";
                        break;
                    }

                    var waitSlice = bootTimeout - elapsed;
                    if (waitSlice > TimeSpan.FromMilliseconds(250))
                    {
                        waitSlice = TimeSpan.FromMilliseconds(250);
                    }

                    using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pollCts.CancelAfter(waitSlice);
                    bool canRead;
                    try
                    {
                        canRead = await created.Mailbox.WaitToReadAsync(pollCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && pollCts.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (!canRead)
                    {
                        break;
                    }

                    var finished = false;
                    while (created.Mailbox.TryDequeue(out var evt))
                    {
                        switch (evt)
                        {
                            case ProcessExitedEvent:
                                bootErrorCode = "DS_EXITED_UNEXPECTEDLY";
                                bootErrorMessage = $"LocalDS PID {process.Pid} exited before boot acceptance completed.";
                                finished = true;
                                break;

                            case ReportFaultEvent fault:
                                bootErrorCode = "DS_REPORT_PIPE_FAULT";
                                bootErrorMessage = fault.Exception.Message;
                                finished = true;
                                break;

                            case ReportEvent { Frame: var frame }:
                                if (frame.Pid != (uint)process.Pid || frame.Creation != process.CreationFileTime)
                                {
                                    break;
                                }

                                if (hasAcceptedSeq && frame.Sequence <= lastSequence)
                                {
                                    break;
                                }

                                hasAcceptedSeq = true;
                                lastSequence = frame.Sequence;
                                dsrFrameCount++;
                                finalFullMask = frame.ValidMask;
                                created.LastReportFrame = frame;
                                onReportFrame?.Invoke(frame);
                                onBeforeDsrLineWrite?.Invoke(frame);
                                WriteDsrJsonLine(dsrWriter!, frame);

                                var nowTicks = timeProvider.GetTimestamp();
                                if (!IsHeadlessBootReady(frame, targetLevel.Scenario))
                                {
                                    steadySinceTicks = null;
                                    steadyGsg = 0;
                                    steadyGameId = string.Empty;
                                    readyStartUpdates = 0;
                                    readyStartFrames = 0;
                                }
                                else if (steadySinceTicks is null ||
                                         steadyGsg != frame.HostObject ||
                                         !string.Equals(steadyGameId, frame.GameId16, StringComparison.Ordinal))
                                {
                                    steadySinceTicks = nowTicks;
                                    steadyGsg = frame.HostObject;
                                    steadyGameId = frame.GameId16;
                                    readyStartUpdates = frame.UpdateCount;
                                    readyStartFrames = dsrFrameCount;
                                    loadedScenario = frame.LoadedMap;
                                }
                                else if (timeProvider.GetElapsedTime(steadySinceTicks.Value) >= holdDuration &&
                                         dsrFrameCount > readyStartFrames &&
                                         frame.UpdateCount > readyStartUpdates &&
                                         !process.HasExited)
                                {
                                    loadedScenario = frame.LoadedMap;
                                    bootPassed = true;
                                    finished = true;
                                }
                                break;
                        }

                        if (finished)
                        {
                            break;
                        }
                    }

                    if (finished)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || created.IsDraining)
        {
            if (acquiredLease is null)
            {
                if (!created.IsFullyReleased)
                {
                    await StopSessionCoreAsync(created).ConfigureAwait(false);
                }

                throw;
            }

            bootErrorCode = "OPERATION_CANCELLED";
            bootErrorMessage = "Boot acceptance was cancelled.";
        }
        catch (ForgeOperationException ex) when (ex.Code != "DS_STOP_TIMEOUT")
        {
            if (acquiredLease is null)
            {
                throw;
            }

            bootErrorCode ??= ex.Code;
            bootErrorMessage ??= ex.Message;
        }
        catch (Exception ex) when (ex is not ForgeOperationException)
        {
            // Observer / directory / DSR1 writer IO faults MUST NEVER bypass StopSessionCoreAsync!
            if (acquiredLease is null)
            {
                if (!created.IsFullyReleased)
                {
                    await StopSessionCoreAsync(created).ConfigureAwait(false);
                }

                throw;
            }

            bootErrorCode ??= "DS_BOOT_OBSERVER_FAULT";
            bootErrorMessage ??= ex.Message;
        }
        finally
        {
            if (dsrWriter is not null)
            {
                try { await dsrWriter.DisposeAsync().ConfigureAwait(false); }
                catch (IOException) { }
            }
        }

        // acquiredLease is guaranteed non-null here (pre-lease errors or DS_STOP_TIMEOUT rethrew above after cleanup).
        var leaseMetadata = acquiredLease!;
        var expectedExePath = leaseMetadata.ProgramSource.ExecutablePath ?? string.Empty;
        var gracefulOverride = TimeSpan.FromSeconds(Math.Clamp(request.GracefulStopSeconds, 5, 120));
        DsImmutabilitySummary? immutability = null;
        DsProcessStopResult? stopResult;

        try
        {
            stopResult = await StopSessionCoreAsync(
                created,
                gracefulOverride,
                postExitInLeaseAction: async (heldLease, _) =>
                {
                    if (onBeforeBootImmutabilityCheckAsync is not null)
                    {
                        await onBeforeBootImmutabilityCheckAsync(heldLease).ConfigureAwait(false);
                    }

                    immutability = preRootSnapshots is not null
                        ? VerifyImmutability(heldLease, preRootSnapshots)
                        : CreateIncompleteImmutability(heldLease, "Boot did not capture pre-run root snapshots.");
                }).ConfigureAwait(false);
        }
        catch (ForgeOperationException ex) when (ex.Code == "DS_STOP_TIMEOUT")
        {
            var immutabilityOnTimeout = CreateIncompleteImmutability(
                leaseMetadata,
                "Boot stopped with DS_STOP_TIMEOUT; post-exit immutability check deferred while process remains alive.");
            var timeoutResult = new DsBootAcceptanceResult(
                RunId: runId,
                Passed: false,
                RuntimeKind: leaseMetadata.Kind,
                ActualTransport: leaseMetadata.PlannedTransport,
                ArtifactRoot: leaseMetadata.ArtifactRoot,
                PayloadRoot: leaseMetadata.PayloadRoot,
                ManifestSha256: leaseMetadata.ManifestSha256,
                ExpectedProgramExecutablePath: expectedExePath,
                ObservedProgramExecutablePath: observedExePath,
                HostedPid: process?.Pid ?? 0,
                HostedCreation: process?.CreationFileTime ?? 0,
                StorePackageFullName: leaseMetadata.ProgramSource.PackageFullName,
                TargetScenario: targetLevel.Scenario,
                LoadedScenario: loadedScenario,
                DsrFrameCount: dsrFrameCount,
                LastDsrSequence: (uint)Math.Min(lastSequence, uint.MaxValue),
                FinalFullMask: finalFullMask,
                NativeBootPassed: false,
                IdentityVerified: false,
                CleanExitVerified: false,
                StopExitCode: created.StopResult?.ExitCode,
                ForcedKill: created.StopResult?.ForcedKill ?? false,
                Immutability: immutabilityOnTimeout,
                AcceptanceReportPath: reportPath,
                DsrLogPath: dsrLogPath,
                ErrorCode: "DS_STOP_TIMEOUT",
                ErrorMessage: ex.Message);
            try { WriteAcceptanceReportAtomic(reportPath, timeoutResult); }
            catch (Exception reportEx) when (reportEx is IOException or UnauthorizedAccessException) { }
            throw;
        }

        immutability ??= CreateIncompleteImmutability(
            leaseMetadata,
            "Boot ended before post-exit immutability verification ran.");

        var identityVerified =
            process is not null &&
            process.Pid > 0 &&
            process.CreationFileTime != 0 &&
            !string.IsNullOrWhiteSpace(observedExePath) &&
            !string.IsNullOrWhiteSpace(expectedExePath) &&
            AreEquivalentPaths(observedExePath, expectedExePath);

        var nativeBootPassed =
            bootPassed &&
            finalFullMask == DsReportFrame.FullValidMask &&
            string.Equals(loadedScenario, targetLevel.Scenario, StringComparison.OrdinalIgnoreCase);

        var cleanExitVerified = process is not null && stopResult is { ForcedKill: false, ExitCode: 0 };

        if (bootErrorCode is null && !identityVerified)
        {
            bootErrorCode = string.IsNullOrWhiteSpace(observedExePath) ? "DS_IMAGE_OBSERVATION_MISSING" : "DS_IMAGE_MISMATCH";
            bootErrorMessage = $"Expected LocalDS executable '{expectedExePath}', observed '{observedExePath ?? "<unavailable>"}'.";
        }
        else if (bootErrorCode is null && !cleanExitVerified)
        {
            if (stopResult is { ForcedKill: true })
            {
                bootErrorCode = "DS_FORCED_KILL";
                bootErrorMessage = "LocalDS required forced termination instead of clean graceful exit.";
            }
            else if (stopResult?.ExitCode is { } nonZeroCode && nonZeroCode != 0)
            {
                bootErrorCode = "DS_NONZERO_EXIT";
                bootErrorMessage = $"LocalDS exited naturally with non-zero exit code {nonZeroCode} (0x{nonZeroCode:x8}).";
            }
            else
            {
                bootErrorCode = "DS_EXIT_CODE_UNAVAILABLE";
                bootErrorMessage = "LocalDS exited without a confirmed zero exit code.";
            }
        }
        else if (bootErrorCode is null && immutability.ChangedEntries > 0)
        {
            bootErrorCode = "DS_IMMUTABILITY_VIOLATED";
            bootErrorMessage = $"Detected {immutability.ChangedEntries} immutable runtime/source modification(s).";
        }

        var finalPassed =
            nativeBootPassed &&
            identityVerified &&
            cleanExitVerified &&
            bootErrorCode is null &&
            immutability.ChangedEntries == 0;

        var result = new DsBootAcceptanceResult(
            RunId: runId,
            Passed: finalPassed,
            RuntimeKind: leaseMetadata.Kind,
            ActualTransport: leaseMetadata.PlannedTransport,
            ArtifactRoot: leaseMetadata.ArtifactRoot,
            PayloadRoot: leaseMetadata.PayloadRoot,
            ManifestSha256: leaseMetadata.ManifestSha256,
            ExpectedProgramExecutablePath: expectedExePath,
            ObservedProgramExecutablePath: observedExePath,
            HostedPid: process?.Pid ?? 0,
            HostedCreation: process?.CreationFileTime ?? 0,
            StorePackageFullName: leaseMetadata.ProgramSource.PackageFullName,
            TargetScenario: targetLevel.Scenario,
            LoadedScenario: loadedScenario,
            DsrFrameCount: dsrFrameCount,
            LastDsrSequence: (uint)Math.Min(lastSequence, uint.MaxValue),
            FinalFullMask: finalFullMask,
            NativeBootPassed: nativeBootPassed,
            IdentityVerified: identityVerified,
            CleanExitVerified: cleanExitVerified,
            StopExitCode: stopResult?.ExitCode,
            ForcedKill: stopResult?.ForcedKill ?? false,
            Immutability: immutability,
            AcceptanceReportPath: reportPath,
            DsrLogPath: dsrLogPath,
            ErrorCode: bootErrorCode,
            ErrorMessage: !nativeBootPassed && bootErrorMessage is not null
                ? AppendX1AccessFailure(runDir, bootErrorMessage)
                : bootErrorMessage);

        onBeforeAcceptanceReportWrite?.Invoke(reportPath);
        WriteAcceptanceReportAtomic(reportPath, result);
        return result;
    }

    private static CampaignLevel ResolveBootAcceptanceLevel(string scenario)
    {
        if (string.IsNullOrWhiteSpace(scenario))
        {
            throw new ForgeOperationException("DS_SCENARIO_INVALID", "Target campaign scenario is required.");
        }

        var trimmed = scenario.Trim();
        if (!CampaignCatalog.BuiltIn.TryResolveBySceneName(trimmed, out var level) &&
            !CampaignCatalog.BuiltIn.TryResolveByScenario(trimmed, out level))
        {
            throw new ForgeOperationException("DS_SCENARIO_INVALID", $"Unknown campaign scenario '{trimmed}'.");
        }

        if (level is null || level.IsCinematic)
        {
            throw new ForgeOperationException("DS_SCENARIO_INVALID", $"Target scenario '{trimmed}' is cinematic or invalid for LocalDS boot.");
        }

        return level;
    }

    private static bool IsHeadlessBootReady(DsReportFrame frame, string expectedScenario) =>
        frame.Valid &&
        frame.HostObject != 0 &&
        IsNonZeroGameId(frame.GameId16) &&
        frame.Lifecycle == 13 &&
        frame.WorldState == 4 &&
        frame.Processed == 1 &&
        frame.HostState == 4 &&
        frame.Udp1343 &&
        frame.UpdateCount > 0 &&
        string.Equals(frame.LoadedMap, expectedScenario, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<(string RootKind, string RootDir), RootPreSnapshot> CaptureReadableRootSnapshots(DsRuntimeLease lease)
    {
        var map = new Dictionary<(string RootKind, string RootDir), RootPreSnapshot>();
        AddRoot("Payload", lease.PayloadRoot);
        if (lease.X1Root is { } x1)
            AddRoot("X1", x1);
        if (lease.PlannedTransport == DsLaunchTransport.Win32OverlayVfs &&
            lease.ProgramSource.ResolvedRoot is { } program)
            AddRoot("Program", program);

        return map;

        void AddRoot(string kind, string rootDir)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(rootDir))
            {
                foreach (var file in Directory.EnumerateFiles(rootDir, "*", new EnumerationOptions { RecurseSubdirectories = true }))
                {
                    var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                    set.Add(rel);
                }
            }
            map[(kind, rootDir)] = new RootPreSnapshot(set, TryReadDirectoryDaclSddl(rootDir));
        }
    }

    private static DsImmutabilitySummary CreateIncompleteImmutability(DsRuntimeLease lease, string reason)
    {
        var unknown = new List<string> { "descendant-file-acls", "post-check-unexecuted" };
        if (lease.EnumeratedUninspectedStoreEntries > 0 || lease.ProgramSource.SourceKind == OverlayProgramSource.StorePackage)
        {
            unknown.Add("store-package-uninspected-entries");
        }

        return new DsImmutabilitySummary(
            Verified: false,
            ImmutabilityVerificationIncomplete: true,
            VerifiedCount: 0,
            EnumeratedUninspectedStoreEntries: lease.EnumeratedUninspectedStoreEntries,
            UnhashedExistingEntries: 0,
            ChangedEntries: 0,
            ChangedRoutes: [],
            CoveredScopes: [],
            UnknownScopes: [.. unknown],
            IncompleteReason: reason);
    }

    private static DsImmutabilitySummary VerifyImmutability(
        DsRuntimeLease lease,
        Dictionary<(string RootKind, string RootDir), RootPreSnapshot> preRootSnapshots)
    {
        var changedRoutes = new List<string>();
        var verifiedCount = 0;
        var verifiedFullPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in lease.VerifiedEntries)
        {
            verifiedFullPaths.Add(NormalizePathKey(entry.FinalPath));
            var routeLabel = $"{entry.RootKind}:{entry.Route}";
            if (!File.Exists(entry.FinalPath))
            {
                changedRoutes.Add($"DELETED:{routeLabel}");
                continue;
            }

            try
            {
                var fi = new FileInfo(entry.FinalPath);
                if (fi.Length != entry.Bytes)
                {
                    changedRoutes.Add($"SIZE_CHANGED:{routeLabel}");
                    continue;
                }

                var actualSha = ComputeSha256Hex(entry.FinalPath);
                if (!string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    changedRoutes.Add($"HASH_CHANGED:{routeLabel}");
                    continue;
                }

                verifiedCount++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                changedRoutes.Add($"UNREADABLE:{routeLabel}");
            }
        }

        var unhashedExistingEntries = 0;
        var aclChecked = false;
        foreach (var ((kind, rootDir), preSnapshot) in preRootSnapshots)
        {
            if (!Directory.Exists(rootDir))
            {
                changedRoutes.Add($"DIR_MISSING:{kind}:{rootDir}");
                continue;
            }

            if (preSnapshot.RootDaclSddl is not null)
            {
                aclChecked = true;
                var postSddl = TryReadDirectoryDaclSddl(rootDir);
                if (!string.Equals(preSnapshot.RootDaclSddl, postSddl, StringComparison.Ordinal))
                {
                    changedRoutes.Add($"ACL_CHANGED:{kind}");
                }
            }

            try
            {
                var postSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in Directory.EnumerateFiles(rootDir, "*", new EnumerationOptions { RecurseSubdirectories = true }))
                {
                    var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                    postSet.Add(rel);
                    if (!preSnapshot.RelativeFiles.Contains(rel))
                    {
                        changedRoutes.Add($"ADDED:{kind}:{rel}");
                    }
                    else if (!verifiedFullPaths.Contains(NormalizePathKey(file)))
                    {
                        unhashedExistingEntries++;
                    }
                }

                foreach (var preRel in preSnapshot.RelativeFiles)
                {
                    if (!postSet.Contains(preRel))
                    {
                        var fullPre = Path.Combine(rootDir, preRel.Replace('/', Path.DirectorySeparatorChar));
                        if (!verifiedFullPaths.Contains(NormalizePathKey(fullPre)))
                        {
                            changedRoutes.Add($"DELETED:{kind}:{preRel}");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                changedRoutes.Add($"DIR_UNREADABLE:{kind}:{rootDir}");
            }
        }

        var coveredScopes = new List<string> { "verified-entries-sha256", "covered-roots-inventory" };
        if (aclChecked)
        {
            coveredScopes.Add("covered-roots-acl");
        }

        var unknownScopes = new List<string> { "descendant-file-acls" };
        var reasons = new List<string>();
        var isStoreSource = lease.EnumeratedUninspectedStoreEntries > 0 ||
                            lease.ProgramSource.SourceKind == OverlayProgramSource.StorePackage;
        if (isStoreSource)
        {
            unknownScopes.Add("store-package-uninspected-entries");
            reasons.Add($"Store package contained {lease.EnumeratedUninspectedStoreEntries} enumerated uninspected entry(ies) (not read-attempted).");
        }

        if (unhashedExistingEntries > 0)
        {
            unknownScopes.Add("unhashed-existing-files");
            reasons.Add($"Covered root(s) contained {unhashedExistingEntries} existing file(s) outside the SHA-256 verified set.");
        }

        var incomplete = isStoreSource || unhashedExistingEntries > 0;
        var verified = changedRoutes.Count == 0 && !incomplete && verifiedCount > 0;
        var incompleteReason = reasons.Count > 0 ? string.Join(" ", reasons) : null;

        return new DsImmutabilitySummary(
            Verified: verified,
            ImmutabilityVerificationIncomplete: incomplete,
            VerifiedCount: verifiedCount,
            EnumeratedUninspectedStoreEntries: lease.EnumeratedUninspectedStoreEntries,
            UnhashedExistingEntries: unhashedExistingEntries,
            ChangedEntries: changedRoutes.Count,
            ChangedRoutes: changedRoutes.ToArray(),
            CoveredScopes: [.. coveredScopes],
            UnknownScopes: [.. unknownScopes],
            IncompleteReason: incompleteReason);
    }

    private static string NormalizePathKey(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            full = @"\\" + full[8..];
        }
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            full = full[4..];
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string? TryReadDirectoryDaclSddl(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            return new DirectoryInfo(directory)
                .GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static string ComputeSha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static bool AreEquivalentPaths(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var fullLeft = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullRight = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullLeft, fullRight, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void WriteDsrJsonLine(StreamWriter writer, DsReportFrame frame)
    {
        var ports = string.Join(",", frame.UdpPorts.Where(static p => p != 0));
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","pid":{{frame.Pid}},"creation":"{{frame.Creation}}","seq":{{frame.Sequence}},"valid":{{(frame.Valid ? "true" : "false")}},"validMask":"0x{{frame.ValidMask:x}}","lifecycle":{{frame.Lifecycle}},"worldState":{{frame.WorldState}},"mapState":"0x{{frame.MapState:x}}","zones":{{frame.Zones}},"processed":{{frame.Processed}},"hostState":{{frame.HostState}},"udp1343":{{(frame.Udp1343 ? "true" : "false")}},"udpPorts":[{{ports}}],"members":{{frame.Members}},"updateCount":{{frame.UpdateCount}},"tickEntries":{{frame.TickEntries}},"hostObject":"0x{{frame.HostObject:x}}","gameId16":"{{frame.GameId16}}","loadedMap":{{JsonSerializer.Serialize(frame.LoadedMap, ControlJsonContext.Default.String)}},"error":"0x{{frame.Error:x}}"}""");
        writer.WriteLine(line);
        writer.Flush();
    }

    private static void WriteAcceptanceReportAtomic(string path, DsBootAcceptanceResult report)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(report, ControlJsonContext.Default.DsBootAcceptanceResult);
        var temp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
            }
        }
    }
}
