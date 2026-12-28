using System.Runtime.Versioning;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

[SupportedOSPlatform("windows")]
public sealed partial class ForgeAgentActor : ControlActor
{
    private readonly string? nativeDirectory;
    private readonly Func<(ForgeRuntimeState State, int Pid, long Creation)> probeRunningForge;
    private readonly Func<int, long, bool> isForgeProcessAlive;
    private ForgeEnvironmentStatus? environment;
    private (ForgeRuntimeState State, int Pid, long Creation) externalForge;
    private long environmentQuerySequence;
    private long appliedEnvironmentQuery;
    private ForgeSession? session;
    private CampaignBootstrap.Result? campaign;
    private string? phase;
    private string? snapshotId;
    private string? cacheRoot;
    private Task droppedSession = Task.CompletedTask;
    private (ForgeSession Session, CancellationTokenSource? FollowerStop, Task Follower)? deferredExitRelease;
    private CancellationTokenSource? followerStop;
    private Task follower = Task.CompletedTask;
    private ForgeAttempt? launchAttempt;
    private bool retainedBridge;
    private (int Pid, long CreationFileTime)? captureOwnedForge;

    /// <summary>Optional nonblocking sink for native lobby diagnostics.</summary>
    public Action<string>? NativeLobbyTrace { get; init; }

    public ForgeAgentActor(string? nativeDirectory = null)
        : this(new ForgeAgentOptions(NativeDirectory: nativeDirectory))
    {
    }

    internal ForgeAgentActor(ForgeAgentOptions? options)
        : base(DaemonRole.Agent, options?.TimeProvider)
    {
        nativeDirectory = options?.NativeDirectory;
        probeRunningForge = options?.ProbeRunningForge ?? WindowsPackages.ProbeRunningForge;
        isForgeProcessAlive = options?.IsForgeProcessAlive ?? WindowsPackages.IsForgeProcessAlive;
        coop = new CoopClientCoordinator(this, options);
    }

    private sealed record ForgeExited(ForgeSession Session, int Pid, long Creation) : MailboxEvent;
    private sealed record ForgeProcessObserved(ForgeAttempt Attempt, WindowsPackages.ForgeProcess Process) : MailboxEvent;
    private sealed record EnvironmentInspected(long Sequence, string RequestId, TaskCompletionSource<ControlReply> Reply,
        ForgeEnvironmentStatus? Status, (ForgeRuntimeState State, int Pid, long Creation) External, ControlError? Error) : MailboxEvent;
    private sealed record Attached(ForgeSession? Session, ForgeSliceResult Slice);
    private sealed record CapturedConversion(ForgeSession Session, ForgeConversionCaptureResult Capture);
    private sealed record Launched(ForgeSession Session, string Root, string SnapshotId, LaunchIntentMode Intent,
        CampaignBootstrap.Result Bootstrap);

    protected override ControlReply HandleCommand(Guid connection, ControlRequest request)
    {
        try
        {
            return request.Command switch
            {
                ControlCommands.LaunchCampaign => LaunchCampaign(connection, request),
                ControlCommands.ApplyLiveOptions => ApplyLiveOptions(connection, request),
                ControlCommands.ReadForgeSlice => ReadForgeSlice(connection, request),
                ControlCommands.CaptureForgeConversionInputs => CaptureForgeConversionInputs(connection, request),
                ControlCommands.ReleaseConversionForge => ReleaseConversionForge(connection, request),
                ControlCommands.JoinCoopRoom => HandleJoinCoopRoom(connection, request),
                ControlCommands.JoinLeaderSquad => HandleJoinLeaderSquad(connection, request),
                ControlCommands.RetestCoopUdp => HandleRetestCoopUdp(connection, request),
                ControlCommands.LeaveCoopRoom => HandleLeaveCoopRoom(connection, request),
                _ => base.HandleCommand(connection, request)
            };
        }
        catch (ForgeOperationException error) { return Fail(request.RequestId, error.Code, error.Message); }
        catch (ArgumentException error) { return Fail(request.RequestId, "FORGE_COMMAND_INVALID", error.Message); }
    }

    private protected override bool TryBeginReadOnlyCommand(ControlRequest request, TaskCompletionSource<ControlReply> reply)
    {
        if (request.Command != ControlCommands.QueryEnvironment) return false;
        var sequence = ++environmentQuerySequence;
        _ = Task.Run(async () =>
        {
            EnvironmentInspected result;
            try
            {
                var external = probeRunningForge();
                result = new(sequence, request.RequestId, reply, InspectEnvironment(request.Environment), external, null);
            }
            catch (Exception error)
            {
                result = new(sequence, request.RequestId, reply, null, default,
                    new(error is ForgeOperationException failure ? failure.Code : "OPERATION_FAILED", error.Message));
            }
            if (!await TryPostActorEventAsync(result).ConfigureAwait(false))
                CompleteDiscardedEnvironment(result);
        });
        return true;
    }

    private static ForgeEnvironmentStatus InspectEnvironment(ForgeEnvironmentRequest? paths)
    {
        var forge = WindowsPackages.InspectForge();
        var ds = WindowsPackages.InspectLocalDs();
        var bundle = new CampaignBundleStatus(false, paths?.CacheRoot, Error: "CACHE_PATH_MISSING");
        if (!string.IsNullOrWhiteSpace(paths?.CacheRoot))
        {
            try { bundle = CampaignBundleIndex.InspectBundle(paths.CacheRoot, CancellationToken.None); }
            catch (ForgeOperationException error) { bundle = bundle with { Error = error.Code }; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                bundle = bundle with { Error = error.Message };
            }
        }
        var dsSelection = new DsServerSelection(
            RuntimeRoot: paths?.DsRuntimeRoot,
            OverlayProgramSource: paths?.OverlayProgramSource ?? OverlayProgramSource.StorePackage,
            OverlayUnpackedProgramRoot: paths?.OverlayUnpackedProgramRoot,
            OverlayX1SourceRoot: paths?.OverlayX1SourceRoot);
        var runtime = DsRuntimeReader.InspectQuick(dsSelection, checkProgramSource: paths?.DsExpectedKind != DsRuntimeKind.Standalone && !string.IsNullOrWhiteSpace(paths?.DsRuntimeRoot));
        if (paths?.DsExpectedKind is { } expected && runtime.Kind is { } kind && kind != expected)
            runtime = runtime with { Ready = false, ErrorCode = "DS_ARTIFACT_KIND_MISMATCH", Error = "The selected runtime has a different kind." };
        var crash = WindowsPackages.ReadLatestCrashSummary(forge.LocalState);
        return new(forge, ds, bundle, runtime, crash, paths?.GetDsRuntimeQuery());
    }

    private ControlReply LaunchCampaign(Guid owner, ControlRequest request)
    {
        if (request.LaunchCampaign is not { CacheRoot: { Length: > 0 } } launch ||
            !Path.IsPathFullyQualified(launch.CacheRoot) || !Enum.IsDefined(launch.Intent))
            return Fail(request.RequestId, "CAMPAIGN_REQUEST_INVALID", "A fully qualified campaign cache and supported intent are required.");
        _ = CampaignBootstrap.ValidateDisplay(launch.Display ?? new());
        _ = CampaignBootstrap.SpartanFrame(launch.Spartans ?? new());
        if (launch.PerfOverlay is { } perfOverlay) _ = CampaignBootstrap.PerfOverlayFrame(perfOverlay);

        if (coop.Phase is CoopClientPhase.ArmingHandoff or CoopClientPhase.InDedicatedMatch ||
            coop.JoinedRoom?.Phase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            return Fail(request.RequestId, "COOP_MATCH_ACTIVE", "Leave the co-op match before starting solo.");
        }
        if (OperationConflict(request.RequestId) is { } conflict)
            return conflict;

        var previousId = session?.Process.HasExited == false ? snapshotId : null;
        var previousRoot = previousId is not null ? cacheRoot : null;
        var existing = session is { } attached && coop.HasPendingTransportDisarm(attached.Transport)
            ? attached : UsableSession();
        var attempt = new ForgeAttempt(existing);
        var priorRelease = droppedSession;
        var reply = StartOperation(owner, request.RequestId, "ActivatingForge", async (stamp, ct) =>
        {
            if (existing is not null &&
                await coop.HasCoopTransportOrRetiredPartyAsync(existing.Transport, ct).ConfigureAwait(false))
                throw new ForgeOperationException("CLEANUP_IN_PROGRESS",
                    "Forge is still releasing the previous co-op session. Try again when the frontend has recovered.");

            if (coop.TryGetCustomForgeLauncher() is { } customLauncher)
            {
                if (existing is not null && campaign is not null)
                {
                    return new Launched(existing, cacheRoot ?? launch.CacheRoot, snapshotId ?? string.Empty, launch.Intent, campaign);
                }

                var custom = await customLauncher(launch, ct).ConfigureAwait(false);
                await PostActorEventAsync(new ForgeProcessObserved(attempt, custom.Process)).ConfigureAwait(false);
                var customSession = custom.Session ?? new ForgeSession(custom.Process, custom.Transport);
                attempt.Session = customSession;
                return new Launched(customSession, custom.CacheRoot, custom.SnapshotId, launch.Intent, custom.Bootstrap);
            }

            return await LaunchOrReuseForgeCoreAsync(
                launch, attempt, priorRelease, previousId, previousRoot,
                (stage, value) => Report(stamp, stage, value), ct).ConfigureAwait(false);
        }, attempt.CleanupAsync, cleanUpOnFailure: true);
        if (reply.Outcome == CommandOutcomeKind.AcceptedPending)
            launchAttempt = attempt;
        return reply;
    }

    private async Task<Launched> LaunchOrReuseForgeCoreAsync(
        ForgeLaunchRequest launch,
        ForgeAttempt attempt,
        Task priorRelease,
        string? previousId,
        string? previousRoot,
        Func<string, double, ValueTask> reportProgress,
        CancellationToken ct)
    {
        var display = CampaignBootstrap.ValidateDisplay(launch.Display ?? new());
        await priorRelease.ConfigureAwait(false);
        var (bundle, status) = CampaignBundleIndex.LoadOrMaterializeBundle(launch.CacheRoot, ct);
        if (previousId is not null && (bundle.SnapshotId != previousId ||
            !string.Equals(status.Root, previousRoot, StringComparison.OrdinalIgnoreCase)))
            throw new ForgeOperationException("FORGE_CACHE_ALREADY_BOUND", "This Forge process already holds a different campaign bundle.");

        var package = RequireForgePackage();
        if (bundle.PackageFullName != package.FullName)
            throw new ForgeOperationException("CACHE_PACKAGE_MISMATCH", "The cache and installed Forge package identities differ.");
        var sid = AppContainerSecurity.DeriveForgeSid();
        AppContainerSecurity.EnsureCacheDirectoriesReadable(
            status.Root!,
            sid,
            bundle.Assets.Select(static a => a.CachePath).Concat(bundle.Inputs.Select(static i => i.CachePath)));
        EnsureForgeLoopbackForIntent(launch.Intent);
        if (attempt.Session is null)
        {
            var product = NativeDirectory();
            var injector = Path.Combine(product, "AsarNexus.InjectorHost.exe");
            ct.ThrowIfCancellationRequested();
            // Activation and Attach may already have crossed into Forge when cancellation arrives.
            // Wait for their existing bounded result before releasing this operation's ownership.
            var process = await WindowsPackages.FindOrActivateForgeAsync(injector, package, display.ResolutionHeight, CancellationToken.None)
                .ConfigureAwait(false);
            await ObserveForgeProcessAsync(attempt, process).ConfigureAwait(false);
            await reportProgress("AttachingProbe", 0.15).ConfigureAwait(false);
            await AttachAsync(attempt, process, product, package, sid, ct, drainOnCancellation: true).ConfigureAwait(false);
        }
        var attached = attempt.Session!;
        attempt.BindingRoot = status.Root;
        attempt.BindingSnapshot = bundle.SnapshotId;
        await reportProgress("Bootstrapping", 0.22).ConfigureAwait(false);
        attempt.Bootstrap = new(attached.Transport);
        var native = await attempt.Bootstrap.RunAsync(status.Root!, bundle, launch, attached.Process.Pid,
            attached.Process.CreationFileTime, reportProgress, ct).ConfigureAwait(false);
        if (attached.Process.HasExited) throw new ForgeOperationException("FORGE_EXITED", "Forge exited during bootstrap.");
        return new Launched(attached, status.Root!, bundle.SnapshotId, launch.Intent, native);
    }

    private ValueTask ObserveForgeProcessAsync(ForgeAttempt attempt, WindowsPackages.ForgeProcess process)
    {
        if (!process.WasAlreadyRunning) attempt.ActivatedProcess = process;
        return PostActorEventAsync(new ForgeProcessObserved(attempt, process));
    }

    private ControlReply ApplyLiveOptions(Guid owner, ControlRequest request)
    {
        if (retainedBridge || campaign is null || session is not { Process.HasExited: false } attached)
            return Fail(request.RequestId, "FORGE_NOT_BOOTSTRAPPED", "A prepared Forge session is required.");
        if (request.LiveOptions is not { } options ||
            options is { Spartans: null, ResolutionHeight: null, PerfOverlay: null })
            return Fail(request.RequestId, "FORGE_OPTIONS_MISSING", "Supply Spartan, control, resolution, or perf overlay settings.");
        if (options.Spartans is { } spartans) _ = CampaignBootstrap.SpartanFrame(spartans);
        if (options.PerfOverlay is { } perfOverlay) _ = CampaignBootstrap.PerfOverlayFrame(perfOverlay);
        if (options.ResolutionHeight is { } height && !ForgeDisplayOptions.PresetResolutionHeights.Contains(height))
            return Fail(request.RequestId, "FORGE_WINDOW_RESIZE", "The requested resolution is unsupported.");
        return StartOperation(owner, request.RequestId, "ApplyingLiveOptions", async (_, ct) =>
        {
            await new CampaignBootstrap(attached.Transport).ApplyLiveOptionsAsync(options, ct).ConfigureAwait(false);
            return null;
        }, () => Task.CompletedTask, replyOnCompletion: true);
    }

    internal static LoopbackExemptionResult EnsureForgeLoopbackForIntent(
        LaunchIntentMode intent,
        Func<LoopbackExemptionResult>? ensureLoopback = null,
        Action<string>? warn = null)
    {
        var result = (ensureLoopback ?? (() => AppContainerSecurity.EnsureForgeLoopbackExempt()))();
        if (result.IsReady) return result;
        if (intent == LaunchIntentMode.StandbyLocal)
            throw new ForgeOperationException("FORGE_LOOPBACK_EXEMPTION_REQUIRED",
                $"Halo 5 Forge requires a UWP loopback exemption for co-op networking ({result.Detail}). " +
                "Run 'CheckNetIsolation LoopbackExempt -a -n=microsoft.halo5forge_8wekyb3d8bbwe' as administrator.");
        (warn ?? Console.Error.WriteLine)(
            $"Warning: Forge UWP loopback exemption check failed for {intent} ({result.Detail}); continuing offline launch.");
        return result;
    }

    private static GamePackageStatus RequireForgePackage()
    {
        var package = WindowsPackages.InspectForge();
        if (package is not { Availability: PackageAvailability.Ready, LocalState: not null })
            throw new ForgeOperationException("FORGE_PACKAGE_UNAVAILABLE", package.Error ?? "Halo 5 Forge is not installed.");
        WindowsPackages.VerifyForgeImage(package);
        return package;
    }

    private ForgeSession? UsableSession()
    {
        if (CanStartOperation && session is { } attached && (attached.Process.HasExited || attached.Transport.IsFaulted))
            DropSession();
        return session;
    }

    private string NativeDirectory()
    {
        var configured = nativeDirectory ?? System.Environment.GetEnvironmentVariable("ASARNEXUS_V2_NATIVE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        var bundled = Path.Combine(AppContext.BaseDirectory, "native");
        if (Directory.Exists(bundled)) return bundled;
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "AsarNexus.slnx")))
                return Path.Combine(current.FullName, "artifacts", "native", "injector", "Release");
        return bundled;
    }

    private static async Task AttachAsync(ForgeAttempt attempt, WindowsPackages.ForgeProcess process, string product,
        GamePackageStatus package, System.Security.Principal.SecurityIdentifier forgeSid, CancellationToken ct,
        bool drainOnCancellation = false)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var staged = ProbeStager.Stage(product, package.LocalState!, forgeSid);
            var transport = await ForgeProbeTransport.AttachAsync(process, staged, forgeSid,
                drainOnCancellation ? CancellationToken.None : ct).ConfigureAwait(false);
            attempt.Session = new(process, transport);
        }
        catch
        {
            if (!ReferenceEquals(attempt.ActivatedProcess, process))
                process.Dispose();
            throw;
        }
    }

    private ValueTask Report(JobStamp stamp, string stage, double fraction) => PostActorEventAsync(new JobProgress(stamp, stage, fraction));

    protected override ForgeSliceResult? ApplyOperationResult(object? result)
    {
        switch (result)
        {
            case ReleasedConversionForge released when captureOwnedForge == (released.Pid, released.CreationFileTime):
                captureOwnedForge = null;
                if (session?.Process is { } releasedProcess &&
                    releasedProcess.Pid == released.Pid && releasedProcess.CreationFileTime == released.CreationFileTime)
                    DropSession();
                break;
            case Launched launched:
                if (launched.Session.Process.HasExited)
                {
                    if (ReferenceEquals(session, launched.Session)) DropSession();
                    else if (deferredExitRelease is null || !ReferenceEquals(deferredExitRelease.Value.Session, launched.Session))
                        ChainDropped(launched.Session.DisposeAsync().AsTask());
                    ReportOperationFailure("FORGE_EXITED", "Forge exited before the launch result was published.");
                    break;
                }
                Adopt(launched.Session);
                retainedBridge = false;
                captureOwnedForge = null;
                campaign = launched.Bootstrap;
                snapshotId = launched.SnapshotId;
                cacheRoot = launched.Root;
                phase = launched.Intent == LaunchIntentMode.StandbyLocal ? "StandbyLocal" : "SoloReady";
                EnsureBorderlessFollowerStarted(launched.Session, launched.Bootstrap);
                // E-02: Start the single process-scoped native bridge immediately on Forge adoption,
                // independent of whether a co-op room or peer session exists.
                coop.OnForgeSessionAdoptedOnActor(
                    launched.Session.Process.Pid,
                    launched.Session.Process.CreationFileTime,
                    launched.Session.Transport,
                    launched.Bootstrap);
                break;
            case Attached attached:
                if (attached.Session is not null)
                {
                    if (attached.Session.Process.HasExited)
                    {
                        if (ReferenceEquals(session, attached.Session)) DropSession();
                        else if (deferredExitRelease is null || !ReferenceEquals(deferredExitRelease.Value.Session, attached.Session))
                            ChainDropped(attached.Session.DisposeAsync().AsTask());
                        ReportOperationFailure("FORGE_EXITED", "Forge exited before the slice result was published.");
                        break;
                    }
                    Adopt(attached.Session);
                }
                return attached.Slice;
            case CapturedConversion captured:
                if (captured.Session.Process.HasExited)
                {
                    if (ReferenceEquals(session, captured.Session)) DropSession();
                    else if (deferredExitRelease is null || !ReferenceEquals(deferredExitRelease.Value.Session, captured.Session))
                        ChainDropped(captured.Session.DisposeAsync().AsTask());
                    captureOwnedForge = null;
                    ReportOperationFailure("FORGE_EXITED", "Forge exited before the conversion capture was published.");
                    break;
                }
                Adopt(captured.Session);
                var identity = (captured.Session.Process.Pid, captured.Session.Process.CreationFileTime);
                if (captured.Capture.ActivatedByCapture) captureOwnedForge = identity;
                else if (captureOwnedForge != identity) captureOwnedForge = null;
                return null;
            default:
                ApplyCoopOperationResult(result);
                if (coop.IsActiveSession) captureOwnedForge = null;
                break;
        }
        return null;
    }

    protected override ControlReply BuildOperationReply(string requestId, object? result, ForgeSliceResult? slice) =>
        result is CapturedConversion captured
            ? Reply(requestId, CommandOutcomeKind.Applied) with { ConversionCapture = captured.Capture }
            : base.BuildOperationReply(requestId, result, slice);

    protected override void OperationSettled()
    {
        if (deferredExitRelease is { } deferred)
        {
            deferredExitRelease = null;
            ChainDropped(ReleaseAsync(deferred.Session, deferred.FollowerStop, deferred.Follower));
        }
        if (LastError is not null && launchAttempt is { Bootstrap.BridgeInstalled: true, Session: { } attached } pending &&
            !attached.Process.HasExited)
        {
            Adopt(attached);
            captureOwnedForge = null;
            cacheRoot = pending.BindingRoot;
            snapshotId = pending.BindingSnapshot;
            retainedBridge = true;
        }
        launchAttempt = null;
        SettleCoopOperation();
    }

    protected override string OperationSuccessEvent => activeSuccessEvent ?? "OperationApplied";
    protected override string CleanupCompletionEvent => retainedBridge ? "BridgeRetained" : "CleanupCompleted";
    protected override Func<Task>? CreateShutdownCleanup() => coop.CreateShutdownCleanup();

    protected override void OnCleanupCompleted(bool shutdownCleanup)
    {
        if (shutdownCleanup)
            coop.ApplyLeaveCompleted(null, restartLocalStandbyLoop: false);
    }

    private void Adopt(ForgeSession attached)
    {
        if (ReferenceEquals(session, attached)) return;
        session = attached;
        attached.Watch = WatchForgeAsync(attached);
    }

    private async Task WatchForgeAsync(ForgeSession attached)
    {
        try
        {
            await attached.Process.WaitForExitAsync(attached.Stop.Token).ConfigureAwait(false);
            await PostActorEventAsync(new ForgeExited(attached, attached.Process.Pid, attached.Process.CreationFileTime),
                attached.Stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (attached.Stop.IsCancellationRequested) { }
    }

    private protected override void HandleActorEvent(MailboxEvent item)
    {
        if (item is EnvironmentInspected inspected)
        {
            if (inspected.Status is { } status && inspected.Sequence > appliedEnvironmentQuery)
            {
                appliedEnvironmentQuery = inspected.Sequence;
                environment = status;
                externalForge = inspected.External;
                Publish("EnvironmentUpdated", attachActiveOperationId: false);
            }
            var reply = Reply(inspected.RequestId,
                inspected.Error is null ? CommandOutcomeKind.Applied : CommandOutcomeKind.Failed, inspected.Error);
            inspected.Reply.TrySetResult(reply with { Agent = reply.Agent! with { Environment = inspected.Status } });
            return;
        }
        if (item is ForgeProcessObserved observed)
        {
            if (ReferenceEquals(launchAttempt, observed.Attempt))
            {
                observed.Attempt.ObservedProcess = observed.Process;
                Publish("ForgeProcessObserved");
            }
            return;
        }
        if (item is JoinForgeReady ready)
        {
            ApplyJoinForgeReady(ready);
            return;
        }

        if (item is ForgeExited exited)
        {
            if (captureOwnedForge is { } owned && owned.Pid == exited.Pid && owned.CreationFileTime == exited.Creation)
                captureOwnedForge = null;
            if (session is not { } current || !ReferenceEquals(exited.Session, current) ||
                current.Process.Pid != exited.Pid || current.Process.CreationFileTime != exited.Creation)
                return;
            captureOwnedForge = null;
            DropSession(deferDisposal: !CanStartOperation);
            if (CanStartOperation)
                AdvanceSessionEpoch();
            coop.OnForgeExited(exited.Pid, exited.Creation);
            RetryCleanupAfterProcessExit();
            Publish("ForgeExited");
            return;
        }

        coop.HandleEvent(item);
    }

    private protected override void OnMailboxEventDiscarded(MailboxEvent item)
    {
        if (item is EnvironmentInspected inspected)
            CompleteDiscardedEnvironment(inspected);
        if (item is JoinForgeReady ready)
            ready.Applied.TrySetException(new ForgeOperationException("ACTOR_STOPPED", "The Forge agent stopped during co-op launch."));
        coop.HandleDiscardedEvent(item);
    }

    private void CompleteDiscardedEnvironment(EnvironmentInspected inspected) =>
        inspected.Reply.TrySetResult(Fail(inspected.RequestId, "ACTOR_STOPPED", "The Forge agent stopped during environment inspection."));

    protected override ControlPush BuildSnapshot(string eventKind, string phase, bool cleanupInProgress, bool operationActive)
    {
        var effectiveCleanup = cleanupInProgress || coop.CleanupInProgress;
        var resolved = phase == "Detached"
            ? (coop.Phase != CoopClientPhase.LocalStandby
                ? coop.Phase.ToString()
                : this.phase ?? (session is null ? "Detached" : "Attached"))
            : phase;
        var (forgeState, pid, creation) = GetForgeRuntime();
        return new(eventKind, InstanceId, Revision, Agent: new(InstanceId, SessionEpoch, Revision,
            System.Environment.ProcessId, resolved, effectiveCleanup,
            pid, creation, campaign?.Xuid ?? 0,
            coop.ActivePartyGuid, phase == "Detached" ? null : phase, LastError, TimeProvider.GetUtcNow(),
            JoinedRoom: coop.JoinedRoom, Environment: environment, OperationActive: operationActive,
            LocalSeatSlot: coop.LocalSeatSlot, LocalServiceReady: coop.LocalServiceReady, ForgeState: forgeState));
    }

    private (ForgeRuntimeState State, int Pid, long Creation) GetForgeRuntime()
    {
        if (session?.Process is { HasExited: false } attached)
        {
            var state = retainedBridge ? ForgeRuntimeState.BridgeRetained :
                campaign is not null ? ForgeRuntimeState.Ready : ForgeRuntimeState.AttachingOrBootstrapping;
            return (state, attached.Pid, attached.CreationFileTime);
        }
        var observed = launchAttempt?.Session?.Process is { HasExited: false } attachedAttempt ? attachedAttempt :
            launchAttempt?.ActivatedProcess is { HasExited: false } activeAttempt ? activeAttempt : launchAttempt?.ObservedProcess;
        if (observed is { HasExited: false })
            return (ForgeRuntimeState.AttachingOrBootstrapping, observed.Pid, observed.CreationFileTime);
        if (externalForge.State == ForgeRuntimeState.RunningExternal &&
            !isForgeProcessAlive(externalForge.Pid, externalForge.Creation))
            externalForge = default;
        return externalForge;
    }

    private void DropSession(bool deferDisposal = false)
    {
        var active = session;
        var followerSource = followerStop;
        var oldFollower = follower;
        session = null;
        campaign = null;
        retainedBridge = false;
        snapshotId = cacheRoot = phase = null;
        if (active is { Process.HasExited: true } &&
            captureOwnedForge == (active.Process.Pid, active.Process.CreationFileTime)) captureOwnedForge = null;
        followerStop = null;
        follower = Task.CompletedTask;
        if (active is not null)
        {
            followerSource?.Cancel();
            if (deferDisposal)
            {
                if (deferredExitRelease is { } previous)
                    ChainDropped(ReleaseAsync(previous.Session, previous.FollowerStop, previous.Follower));
                deferredExitRelease = (active, followerSource, oldFollower);
            }
            else
            {
                ChainDropped(ReleaseAsync(active, followerSource, oldFollower));
            }
        }
    }

    private void ChainDropped(Task next)
    {
        var previous = droppedSession;
        droppedSession = previous.IsCompleted ? next : AwaitBothAsync(previous, next);

        static async Task AwaitBothAsync(Task first, Task second)
        {
            try { await first.ConfigureAwait(false); }
            catch { }
            try { await second.ConfigureAwait(false); }
            catch { }
        }
    }

    private static async Task ReleaseAsync(ForgeSession session, CancellationTokenSource? follow, Task follower)
    {
        try { await follower.ConfigureAwait(false); }
        catch { }
        finally
        {
            follow?.Dispose();
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
    }

    protected override async ValueTask DisposeActorStateAsync()
    {
        captureOwnedForge = null;
        await coop.DisposeAsync().ConfigureAwait(false);
        DropSession();
        if (deferredExitRelease is { } deferred)
        {
            deferredExitRelease = null;
            ChainDropped(ReleaseAsync(deferred.Session, deferred.FollowerStop, deferred.Follower));
        }
        try { await droppedSession.ConfigureAwait(false); }
        catch { }
        if (launchAttempt is { } pending) await pending.DisposeUnclaimedAsync().ConfigureAwait(false);
    }

    private sealed class ForgeAttempt(ForgeSession? existing)
    {
        private readonly ForgeSession? previous = existing;
        internal ForgeSession? Session { get; set; } = existing;
        internal CampaignBootstrap? Bootstrap { get; set; }
        internal WindowsPackages.ForgeProcess? ActivatedProcess { get; set; }
        internal WindowsPackages.ForgeProcess? ObservedProcess { get; set; }
        internal string? BindingRoot { get; set; }
        internal string? BindingSnapshot { get; set; }

        internal void TransferSession()
        {
            Session = null;
            Bootstrap = null;
            ActivatedProcess = null;
            ObservedProcess = null;
        }

        internal async Task CleanupAsync()
        {
            try
            {
                if (Bootstrap is not null) await Bootstrap.RollbackAsync().ConfigureAwait(false);
            }
            catch (ForgeOperationException failure) when (ActivatedProcess is not null &&
                failure.Code == "CAMPAIGN_ROLLBACK_UNCONFIRMED")
            {
                // Process exit reclaims the native state owned by this launch attempt.
            }
            if (ActivatedProcess is { } owned)
            {
                await StopOwnedForgeProcessAsync(owned.Pid, owned.CreationFileTime, gracefulTimeoutMs: 30_000,
                    CancellationToken.None).ConfigureAwait(false);
                if (!owned.HasExited)
                    throw new ForgeOperationException("FORGE_EXIT_UNCONFIRMED", "The Forge process activated by this operation has not exited.");

                ActivatedProcess = null;
                if (!ReferenceEquals(Session?.Process, owned))
                    owned.Dispose();
            }
            if (Bootstrap?.BridgeInstalled == true && Session?.Process.HasExited == false) return;
            await DisposeUnclaimedAsync().ConfigureAwait(false);
        }

        internal async Task DisposeUnclaimedAsync()
        {
            if (ActivatedProcess is { } activated && !ReferenceEquals(Session?.Process, activated))
            {
                ActivatedProcess = null;
                activated.Dispose();
            }
            if (Session is { } unclaimed && !ReferenceEquals(unclaimed, previous))
            {
                Session = null;
                await unclaimed.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal sealed class ForgeSession(WindowsPackages.ForgeProcess process, ForgeProbeTransport transport) : IAsyncDisposable
    {
        private int disposed;
        internal WindowsPackages.ForgeProcess Process { get; } = process;
        internal ForgeProbeTransport Transport { get; } = transport;
        internal CancellationTokenSource Stop { get; } = new();
        internal Task? Watch { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            await Stop.CancelAsync().ConfigureAwait(false);
            try
            {
                if (Watch is not null) await Watch.ConfigureAwait(false);
                await Transport.DisposeAsync().ConfigureAwait(false);
            }
            finally { Stop.Dispose(); Process.Dispose(); }
        }
    }
}
