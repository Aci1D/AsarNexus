using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.Probe.Core.Host;

internal sealed record MatchRunnerOptions(
    TmsStore? TmsStore = null,
    string? NativeDirectory = null,
    string? RunsRootDirectory = null,
    TimeProvider? TimeProvider = null,
    TimeSpan? PregameStabilityDuration = null,
    TimeSpan? StartupTimeout = null,
    TimeSpan? TransitionLoadingTimeout = null,
    TimeSpan? LivenessStallTimeout = null,
    TimeSpan? PlatformConfirmTimeout = null,
    TimeSpan? GracefulStopTimeout = null,
    TimeSpan? ForceKillTimeout = null,
    TimeSpan? AcquisitionStopTimeout = null,
    TimeSpan? ReportFrameTimeout = null,
    int? ReportMailboxCapacity = null,
    Func<ulong, ulong, CancellationToken, ValueTask>? OnMatchInGame = null,
    Func<ulong, ulong, bool, CampaignLevel?, ControlError, CancellationToken, ValueTask>? OnMatchEnded = null,
    Action<ulong, ulong, CoopTmsBlobMetadata>? OnHostTmsCommitted = null,
    Action<DsReportFrame>? OnReportFrame = null,
    Func<DsRuntimeLease, MatchLaunchRequest, string, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>>? ProcessLauncherOverride = null,
    Func<DsRuntimeLease, MatchLaunchRequest, string, Action<IDsProcessSession>, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>>? ProcessLauncherWithEarlyAttachOverride = null,
    Func<MatchLaunchRequest, DsRuntimeLease>? LeaseAcquirerOverride = null,
    Func<DsRuntimeLease, CampaignLevel, string, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>>? BootProcessLauncherOverride = null,
    Func<DsBootAcceptanceRequest, CampaignLevel, DsRuntimeLease>? BootLeaseAcquirerOverride = null,
    Action<string, int>? OnBeforeBridgeStartStage = null,
    Func<DsRuntimeLease, Task>? OnBeforeBootImmutabilityCheckAsync = null,
    Action<string>? OnBeforeAcceptanceReportWrite = null,
    Func<int, ulong, string?>? ProcessImagePathQuerierOverride = null,
    Action<DsReportFrame>? OnBeforeDsrLineWrite = null,
    Func<ulong, ulong, DsMissionAdvanceRequest, CancellationToken, ValueTask>? OnMissionAdvance = null,
    TimeSpan? MissionAdvanceTimeout = null);

/// <summary>
/// Dual-mode LocalDS lifecycle runner implementing <see cref="IMatchBackend"/>.
/// Owns a single physical acquisition, bounded session mailbox, confirmed exit stop path,
/// and release algorithm shared across normal co-op matches and boot acceptance runs.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MatchRunner : IMatchBackend, IAsyncDisposable
{
    public const string DefaultSessionTemplate = "asarnexus-local-campaign";
    public const int DefaultReportMailboxCapacity = 64;
    public const int DefaultRosterCommandMailboxCapacity = 16;
    public static readonly TimeSpan DefaultPregameStability = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan DefaultTransitionLoadingTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultMissionAdvanceTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DefaultLivenessStallTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultPlatformConfirmTimeout = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan DefaultGracefulStopTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultForceKillTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultAcquisitionStopTimeout = TimeSpan.FromSeconds(15);

    private readonly TmsStore tmsStore;
    private readonly string? nativeDirectory;
    private readonly string runsRootDirectory;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan pregameStabilityDuration;
    private readonly TimeSpan startupTimeout;
    private readonly TimeSpan transitionLoadingTimeout;
    private readonly TimeSpan missionAdvanceTimeout;
    private readonly TimeSpan livenessStallTimeout;
    private readonly TimeSpan platformConfirmTimeout;
    private readonly TimeSpan gracefulStopTimeout;
    private readonly TimeSpan forceKillTimeout;
    private readonly TimeSpan acquisitionStopTimeout;
    private readonly TimeSpan reportFrameTimeout;
    private readonly int reportMailboxCapacity;
    private readonly Func<ulong, ulong, CancellationToken, ValueTask>? onMatchInGame;
    private readonly Func<ulong, ulong, bool, CampaignLevel?, ControlError, CancellationToken, ValueTask>? onMatchEnded;
    private readonly Func<ulong, ulong, DsMissionAdvanceRequest, CancellationToken, ValueTask>? onMissionAdvance;
    private readonly Action<ulong, ulong, CoopTmsBlobMetadata>? onHostTmsCommitted;
    private readonly Action<DsReportFrame>? onReportFrame;
    private readonly Func<DsRuntimeLease, MatchLaunchRequest, string, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>>? processLauncherOverride;
    private readonly Func<DsRuntimeLease, MatchLaunchRequest, string, Action<IDsProcessSession>, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>>? processLauncherWithEarlyAttachOverride;
    private readonly Func<MatchLaunchRequest, DsRuntimeLease>? leaseAcquirerOverride;
    private readonly Func<DsRuntimeLease, CampaignLevel, string, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>>? bootProcessLauncherOverride;
    private readonly Func<DsBootAcceptanceRequest, CampaignLevel, DsRuntimeLease>? bootLeaseAcquirerOverride;
    private readonly Action<string, int>? onBeforeBridgeStartStage;
    private readonly Func<DsRuntimeLease, Task>? onBeforeBootImmutabilityCheckAsync;
    private readonly Action<string>? onBeforeAcceptanceReportWrite;
    private readonly Func<int, ulong, string?>? processImagePathQuerierOverride;
    private readonly Action<DsReportFrame>? onBeforeDsrLineWrite;

    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private ActiveSession? activeSession;
    private int disposed;

    public MatchRunner() : this(options: null)
    {
    }

    internal MatchRunner(MatchRunnerOptions? options)
    {
        timeProvider = options?.TimeProvider ?? TimeProvider.System;
        tmsStore = options?.TmsStore ?? new TmsStore(TmsStore.DefaultRootDirectory, timeProvider);
        nativeDirectory = options?.NativeDirectory;
        runsRootDirectory = options?.RunsRootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AsarNexus",
            "ds-runs");
        pregameStabilityDuration = options?.PregameStabilityDuration ?? DefaultPregameStability;
        startupTimeout = options?.StartupTimeout ?? DefaultStartupTimeout;
        transitionLoadingTimeout = options?.TransitionLoadingTimeout ?? DefaultTransitionLoadingTimeout;
        livenessStallTimeout = options?.LivenessStallTimeout ?? DefaultLivenessStallTimeout;
        platformConfirmTimeout = options?.PlatformConfirmTimeout ?? DefaultPlatformConfirmTimeout;
        gracefulStopTimeout = options?.GracefulStopTimeout ?? DefaultGracefulStopTimeout;
        forceKillTimeout = options?.ForceKillTimeout ?? DefaultForceKillTimeout;
        acquisitionStopTimeout = options?.AcquisitionStopTimeout ?? DefaultAcquisitionStopTimeout;
        reportFrameTimeout = options?.ReportFrameTimeout ?? DsPipeBridge.DefaultReportFrameTimeout;
        reportMailboxCapacity = Math.Max(1, options?.ReportMailboxCapacity ?? DefaultReportMailboxCapacity);
        onMatchInGame = options?.OnMatchInGame;
        onMatchEnded = options?.OnMatchEnded;
        onMissionAdvance = options?.OnMissionAdvance;
        missionAdvanceTimeout = options?.MissionAdvanceTimeout ?? DefaultMissionAdvanceTimeout;
        onHostTmsCommitted = options?.OnHostTmsCommitted;
        onReportFrame = options?.OnReportFrame;
        processLauncherOverride = options?.ProcessLauncherOverride;
        processLauncherWithEarlyAttachOverride = options?.ProcessLauncherWithEarlyAttachOverride;
        leaseAcquirerOverride = options?.LeaseAcquirerOverride;
        bootProcessLauncherOverride = options?.BootProcessLauncherOverride;
        bootLeaseAcquirerOverride = options?.BootLeaseAcquirerOverride;
        onBeforeBridgeStartStage = options?.OnBeforeBridgeStartStage;
        onBeforeBootImmutabilityCheckAsync = options?.OnBeforeBootImmutabilityCheckAsync;
        onBeforeAcceptanceReportWrite = options?.OnBeforeAcceptanceReportWrite;
        processImagePathQuerierOverride = options?.ProcessImagePathQuerierOverride;
        onBeforeDsrLineWrite = options?.OnBeforeDsrLineWrite;
    }

    internal TmsStore Store => tmsStore;
    internal int ActivePid => Volatile.Read(ref activeSession)?.Process?.Pid ?? 0;
    internal ulong ActiveCreationFileTime => Volatile.Read(ref activeSession)?.Process?.CreationFileTime ?? 0;
    internal string? ActiveRunDirectory => Volatile.Read(ref activeSession)?.RunDirectory;
    internal string? ActiveLeaseLockPath => Volatile.Read(ref activeSession)?.Lease?.LockFilePath;
    internal DsReportFrame? LastReportFrame => Volatile.Read(ref activeSession)?.LastReportFrame;
    internal DsPlatformAckV4? LastPlatformAck => Volatile.Read(ref activeSession)?.LastPlatformAck;
    internal bool HasActiveSession => Volatile.Read(ref activeSession) is not null;

    internal DsNativeMembershipSnapshot ReadActiveNativeMembership()
    {
        var session = Volatile.Read(ref activeSession);
        if (session?.Process is not { } process)
        {
            throw new ForgeOperationException("DS_NO_ACTIVE_MATCH", "No active LocalDS match session is running.");
        }
        return DsProcessHost.ReadNativeMembership(process.Pid, process.CreationFileTime);
    }

    public async Task<MatchReadyTicket> StartMatchAsync(MatchLaunchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ValidateLaunchRequest(request);

        var runId = $"ds-{request.MatchGeneration}-{Guid.NewGuid():N}"[..24];
        var matchId = Guid.NewGuid();
        var runDir = Path.Combine(runsRootDirectory, runId);
        DsStartupCheckpoint? startupCheckpoint = null;
        var matchSettingsBytes = BuildPlatformMatchSettings(request, matchId);
        var heartbeatBytes = BuildPlatformHeartbeat(request.StartupRoster, request.SharedPartyGuid, matchId);
        var expectationBytes = BuildExpectation(matchId, request.SharedPartyGuid, request.StartupRoster, request.TargetLevel, request.StarterXuid);

        var created = new ActiveSession(
            request,
            runId,
            runDir,
            matchId,
            matchSettingsBytes,
            heartbeatBytes,
            expectationBytes,
            new SessionMailbox(reportMailboxCapacity, DefaultRosterCommandMailboxCapacity),
            new CancellationTokenSource());

        await ReserveAndAcquirePhysicalRunAsync(
            created,
            busyErrorCode: "DS_MATCH_ALREADY_ACTIVE",
            busyErrorMessage: "A LocalDS match session is already active.",
            acquireLease: ct => leaseAcquirerOverride is not null
                ? leaseAcquirerOverride(request)
                : DsRuntimeLease.Acquire(request.DsSelection, request.TargetLevel, DsLeaseVerificationDepth.LaunchFastVerify, ct),
            launchProcess: (lease, onProcessCreated, onPipesBindReady, ct) =>
                processLauncherWithEarlyAttachOverride is not null
                    ? processLauncherWithEarlyAttachOverride(lease, request, runDir, onProcessCreated, onPipesBindReady, ct)
                    : processLauncherOverride is not null
                        ? processLauncherOverride(lease, request, runDir, onPipesBindReady, ct)
                        : LaunchRealProcessAsync(
                            lease, request.TargetLevel, DsMatchIntent.CoopMatch, request.StartupRoster.Count,
                            runDir, onProcessCreated, onPipesBindReady, ct),
            createBridge: (pid, creation, uwpAcl) => new DsPipeBridge(
                pid,
                creation,
                uwpAcl,
                tmsStore,
                onReportAsync: (frame, ct) => created.Mailbox.WriteReportAsync(frame, ct),
                onReportFault: created.Mailbox.PostReportFault,
                onHostTmsCommitted: meta => onHostTmsCommitted?.Invoke(request.RoomGeneration, request.MatchGeneration, meta),
                reportFrameTimeout: reportFrameTimeout,
                onBeforeStartStage: onBeforeBridgeStartStage,
                onStateAsync: created.Mailbox.WriteStateAsync,
                startupCheckpoint: startupCheckpoint),
            afterLeaseAttached: lease =>
            {
                DsProcessHost.VerifyRunDirectory(lease, lease.ProgramSource.ResolvedRoot, runDir);
                startupCheckpoint = DsStartupCheckpoint.Prepare(request, matchSettingsBytes, tmsStore, runDir);
            },
            cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(startupTimeout);
        try
        {
            return await created.ReadyTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await StopSessionCoreAsync(created).ConfigureAwait(false);
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                if (timeoutCts.IsCancellationRequested)
                {
                    throw new ForgeOperationException(
                        "DS_STARTUP_TIMEOUT",
                        AppendX1AccessFailure(created.RunDirectory,
                            $"LocalDS did not reach stable Pregame and platform readiness within {startupTimeout.TotalSeconds:F0}s."),
                        ex);
                }

                if (created.IsDraining)
                {
                    throw new ForgeOperationException(
                        "DS_MATCH_STOPPED",
                        "LocalDS match was stopped before startup completed.",
                        ex);
                }
            }

            if (ex is ForgeOperationException failure)
            {
                var message = AppendX1AccessFailure(created.RunDirectory, failure.Message);
                if (message != failure.Message)
                    throw new ForgeOperationException(failure.Code, message, failure);
            }

            throw;
        }
    }

    private async Task<IDsProcessSession> LaunchRealProcessAsync(
        DsRuntimeLease lease,
        CampaignLevel targetLevel,
        DsMatchIntent intent,
        int realRosterCount,
        string runDir,
        Action<IDsProcessSession> onProcessCreated,
        Action<int, ulong, bool> onPipesBindReady,
        CancellationToken ct) =>
        await DsProcessHost.LaunchAsync(
            lease, targetLevel, intent, realRosterCount, runDir, nativeDirectory,
            onProcessCreated, onPipesBindReady, ct).ConfigureAwait(false);

    /// <summary>
    /// Single physical acquisition algorithm shared by <see cref="StartMatchAsync"/> and <see cref="RunBootAcceptanceAsync"/>.
    /// Registers a finite <see cref="ActiveSession.AcquisitionTask"/> in the single run slot before any external side effect,
    /// attaches each resource (Lease, Process, Bridge) before its fallible startup action, and routes failures through
    /// <see cref="StopSessionCoreAsync"/>.
    /// </summary>
    private async Task ReserveAndAcquirePhysicalRunAsync(
        ActiveSession created,
        string busyErrorCode,
        string busyErrorMessage,
        Func<CancellationToken, DsRuntimeLease> acquireLease,
        Func<DsRuntimeLease, Action<IDsProcessSession>, Action<int, ulong, bool>, CancellationToken, Task<IDsProcessSession>> launchProcess,
        Func<int, ulong, bool, DsPipeBridge> createBridge,
        Action<DsRuntimeLease>? afterLeaseAttached,
        CancellationToken cancellationToken)
    {
        var slotPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task RunAcquisitionAsync()
        {
            await slotPublished.Task.ConfigureAwait(false);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, created.SessionCts.Token);
            var ct = linkedCts.Token;
            ct.ThrowIfCancellationRequested();

            var lease = acquireLease(ct);
            created.AttachLease(lease);
            ct.ThrowIfCancellationRequested();

            DsProcessHost.PreparePayloadAccess(lease, ct);
            afterLeaseAttached?.Invoke(lease);
            ct.ThrowIfCancellationRequested();

            void AttachProcessOnce(IDsProcessSession proc)
            {
                if (created.TryAttachProcess(proc))
                {
                    _ = proc.ExitTask.ContinueWith(
                        static (_, state) => ((SessionMailbox)state!).PostProcessExited(),
                        created.Mailbox,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }

            void BindPipes(int pid, ulong creation, bool uwpAcl)
            {
                var bridge = createBridge(pid, creation, uwpAcl);
                created.AttachBridge(bridge);
                bridge.Start(created.Process is DsProcessHost { ExternalWin32LowIntegrity: true });
            }

            var process = await launchProcess(lease, AttachProcessOnce, BindPipes, ct).ConfigureAwait(false);
            AttachProcessOnce(process);
            if (created.Bridge is null)
            {
                throw new ForgeOperationException("DS_PIPES_NOT_BOUND", "Process launcher did not invoke pipe binding callback.");
            }

            ct.ThrowIfCancellationRequested();
            if (created.Request is not null)
                created.LoopTask = Task.Run(() => RunSessionLoopAsync(created, created.SessionCts.Token));
        }

        // Occupy the single physical ActiveSession slot and publish the finite AcquisitionTask BEFORE any external resource is created.
        Task acquisitionTask;
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (activeSession is not null)
            {
                created.SessionCts.Dispose();
                throw new ForgeOperationException(busyErrorCode, busyErrorMessage);
            }

            acquisitionTask = RunAcquisitionAsync();
            created.SetAcquisitionTask(acquisitionTask);
            Volatile.Write(ref activeSession, created);
        }
        finally
        {
            lifecycleGate.Release();
        }

        slotPublished.TrySetResult();

        try
        {
            await acquisitionTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await StopSessionCoreAsync(created).ConfigureAwait(false);
            if (created.Request is not null && ex is ForgeOperationException failure)
            {
                var message = AppendX1AccessFailure(created.RunDirectory, failure.Message);
                if (message != failure.Message)
                    throw new ForgeOperationException(failure.Code, message, failure);
            }

            throw;
        }
    }

    internal static string AppendX1AccessFailure(string runDirectory, string message)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(runDirectory, "dsprobe.log"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (var i = 0; i < 4096 && reader.ReadLine() is { } line; i++)
            {
                if (line.StartsWith("X1 access failed (", StringComparison.Ordinal))
                    return $"{message}\n{line}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostic output is optional and must not replace the original failure.
        }

        return message;
    }

    public async Task UpdateActiveRosterAsync(
        ulong matchGeneration,
        IReadOnlyList<LocalLobbyCampaignMember> activeRoster,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activeRoster);
        var session = Volatile.Read(ref activeSession);
        if (session?.Request is not { } activeReq || activeReq.MatchGeneration != matchGeneration)
        {
            throw new ForgeOperationException("DS_MATCH_GENERATION_MISMATCH", "No active match matches the requested generation.");
        }

        if (session.IsDraining)
        {
            throw new ForgeOperationException("DS_MATCH_STOPPING", "Match session is no longer accepting runtime commands.");
        }

        // Queue synchronously before the first await when capacity permits so the room actor defines update order.
        ValidateRuntimeRosterShrinkage(activeReq.StartupRoster, activeReq.StarterXuid, activeRoster);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cmd = new UpdateRosterCommand(activeRoster.ToArray(), reply);
        if (!session.Mailbox.TryEnqueueCommand(cmd))
        {
            await session.Mailbox.EnqueueCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
        }

        await reply.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> ApplyMissionAdvanceAsync(MissionAdvanceRequest request, CancellationToken cancellationToken)
    {
        var session = Volatile.Read(ref activeSession);
        if (session?.Request is not { } active ||
            active.RoomGeneration != request.RoomGeneration || active.MatchGeneration != request.MatchGeneration)
            throw new ForgeOperationException("DS_MATCH_GENERATION_MISMATCH", "No active match matches the mission advance.");
        if (session.IsDraining)
            throw new ForgeOperationException("DS_MATCH_STOPPING", "Match session is no longer accepting mission updates.");

        cancellationToken.ThrowIfCancellationRequested();
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = new AdvanceMissionCommand(request with { ActiveRoster = request.ActiveRoster.ToArray() }, reply);
        if (!session.Mailbox.TryEnqueueCommand(command))
            await session.Mailbox.EnqueueCommandAsync(command, cancellationToken).ConfigureAwait(false);
        return await reply.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopMatchAsync(ulong matchGeneration, CancellationToken cancellationToken)
    {
        ActiveSession? target;
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            target = activeSession;
            if (target is null || (matchGeneration != 0 && target.Request?.MatchGeneration != matchGeneration))
            {
                return;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }

        _ = await StopSessionCoreAsync(target).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref disposed, 1);

        ActiveSession? target;
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            target = activeSession;
        }
        finally
        {
            lifecycleGate.Release();
        }

        if (target is not null)
        {
            try
            {
                _ = await StopSessionCoreAsync(target).ConfigureAwait(false);
            }
            catch (ForgeOperationException ex) when (ex.Code == "DS_STOP_TIMEOUT")
            {
                // Preserve unexited process handle & lease ownership cleanly instead of force-disposing while alive.
            }
        }
    }

    private async Task<DsProcessStopResult?> StopSessionCoreAsync(
        ActiveSession target,
        TimeSpan? gracefulTimeoutOverride = null,
        Func<DsRuntimeLease, DsProcessStopResult?, Task>? postExitInLeaseAction = null)
    {
        await target.StopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (target.IsFullyReleased)
            {
                return target.StopResult;
            }

            target.MarkDraining();
            target.ReadyTcs.TrySetCanceled();
            try { await target.SessionCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }

            // 1. Bounded wait for the finite physical AcquisitionTask to settle (never waits on Start/Boot/SessionLoop).
            var acquisitionTask = target.AcquisitionTask;
            if (!acquisitionTask.IsCompleted)
            {
                try
                {
                    await acquisitionTask.WaitAsync(acquisitionStopTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    throw new ForgeOperationException(
                        "DS_STOP_TIMEOUT",
                        $"LocalDS physical acquisition did not settle within {acquisitionStopTimeout.TotalSeconds:F0}s.",
                        ex);
                }
                catch
                {
                    // Acquisition faulted or was cancelled; proceed to stop any resources already attached to this run.
                }
            }

            // 2. Stop the owned process and confirm kernel exit before tearing down pipes, post-checking, or releasing Lease.
            var proc = target.Process;
            if (proc is not null && !target.ProcessStopped)
            {
                var stopRes = await proc
                    .StopAsync(gracefulTimeoutOverride ?? gracefulStopTimeout, forceKillTimeout, CancellationToken.None)
                    .ConfigureAwait(false);

                if (!proc.HasExited)
                {
                    throw new ForgeOperationException(
                        "DS_STOP_TIMEOUT",
                        $"Owned LocalDS PID {proc.Pid} has not confirmed exit.");
                }

                target.StopResult = stopRes;
                target.ProcessStopped = true;
            }

            // 3. Process exit is confirmed (or none was created). Release each resource independently at most once
            //    so a disposal error on one resource never prevents releasing remaining handles, Lease, or the slot.
            Exception? resourceDisposeError = null;

            var bridge = target.Bridge;
            if (proc is not null && bridge is not null && !target.DisconnectSent)
            {
                target.DisconnectSent = true;
                try
                {
                    var seq = target.NextProtocolSequence();
                    await bridge.SendProtocolCommandAsync(
                        DsProtocolCommandV2.ForDisconnect(proc.Pid, proc.CreationFileTime, seq),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
                {
                    // The report pipe normally closes with the process.
                }
            }

            target.Mailbox.Complete();
            try { await target.LoopTask.ConfigureAwait(false); }
            catch { }

            target.Mailbox.DrainPendingCommands();

            if (target.TakeBridge() is { } ownedBridge)
            {
                try { await ownedBridge.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { resourceDisposeError ??= ex; }
            }

            if (target.TakeProcess() is { } ownedProcess)
            {
                try { await ownedProcess.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { resourceDisposeError ??= ex; }
            }

            // 4. Execute optional post-exit inspection (e.g., boot immutability verification) WHILE Lease is still held,
            //    and ALWAYS release Lease, SessionCts, and slot in finally.
            Exception? postActionError = null;
            try
            {
                if (postExitInLeaseAction is not null && target.Lease is { } heldLease)
                {
                    await postExitInLeaseAction(heldLease, target.StopResult).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                postActionError = ex;
            }
            finally
            {
                if (target.TakeLease() is { } ownedLease)
                {
                    try { ownedLease.Dispose(); }
                    catch (Exception ex) { resourceDisposeError ??= ex; }
                }

                if (target.TryTakeSessionCtsDispose())
                {
                    try { target.SessionCts.Dispose(); }
                    catch (Exception ex) { resourceDisposeError ??= ex; }
                }

                target.MarkFullyReleased();

                await lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(activeSession, target))
                    {
                        Volatile.Write(ref activeSession, null);
                    }
                }
                finally
                {
                    lifecycleGate.Release();
                }
            }

            if (postActionError is not null)
            {
                ExceptionDispatchInfo.Capture(postActionError).Throw();
            }

            if (resourceDisposeError is not null)
            {
                ExceptionDispatchInfo.Capture(resourceDisposeError).Throw();
            }

            return target.StopResult;
        }
        finally
        {
            target.StopGate.Release();
        }
    }

    internal static byte[] BuildPlatformMatchSettings(MatchLaunchRequest request, Guid matchId)
    {
        var defaultDef = string.IsNullOrWhiteSpace(request.VariantDefinition)
            ? ForgeCampaignCodec.DefaultVariantDefinition
            : request.VariantDefinition;
        var campaignStateBytes = ForgeCampaignCodec.EnsureVariantDefinition(request.CampaignClientStateBytes, defaultDef);
        var decoded = ForgeCampaignCodec.DecodeCampaignClientState(campaignStateBytes);
        if (decoded.CampaignSlotId is { } slotId &&
            slotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
        {
            throw new ForgeOperationException("DS_RESUME_SLOT_NOT_COOP", $"CampaignSlotId {slotId} is outside co-op slots 5..9.");
        }

        // Explicitly permit ActiveZoneSet == "" (native engine emits "zi":"" for co-op resume).
        var settings = ForgeMatchCodec.DefaultMatchSettings();
        settings["matchId"] = matchId.ToString("D", CultureInfo.InvariantCulture);
        settings["gameHostActivity"] = ForgeMatchCodec.GameHostActivity.Campaign;
        settings["gameHostHeartbeatIntervalMs"] = 1000u;
        settings["userWhoHitStart"] = request.StarterXuid.ToString(CultureInfo.InvariantCulture);
        var moduleStack = (WireObject)settings["moduleStack"]!;
        ((WireObject)moduleStack["scenarioName"]!)["name"] = request.TargetLevel.Scenario;
        moduleStack["scenarioGlobalId"] = unchecked((int)request.TargetLevel.MapId);
        settings["gameRoster"] = BuildGameMemberRoster(request.StartupRoster, request.SharedPartyGuid);
        settings["campaignUi"] = ForgeMatchCodec.NewCampaignUi(campaignStateBytes, null);
        return ForgeMatchCodec.EncodeMatchSettings(settings);
    }

    internal static byte[] BuildPlatformHeartbeat(
        IReadOnlyList<LocalLobbyCampaignMember> roster,
        Guid sharedPartyGuid,
        Guid matchId)
    {
        var heartbeat = ForgeMatchCodec.DefaultGameHostHeartbeatResponse();
        heartbeat["gameRoster"] = BuildGameMemberRoster(roster, sharedPartyGuid);
        heartbeat["serviceRecovering"] = false;
        heartbeat["matchId"] = matchId.ToString("D", CultureInfo.InvariantCulture);
        heartbeat["gameSessionActivationNonce"] = 1;
        return ForgeMatchCodec.EncodeGameHostHeartbeatResponse(heartbeat);
    }

    internal static byte[] BuildExpectation(
        Guid matchId,
        Guid sharedPartyGuid,
        IReadOnlyList<LocalLobbyCampaignMember> roster,
        CampaignLevel targetLevel,
        ulong starterXuid) =>
        new DsPlatformExpectation(
            MatchId: matchId,
            PartyId: sharedPartyGuid,
            IntervalMs: 1000u,
            Activity: (uint)ForgeMatchCodec.GameHostActivity.Campaign,
            Xuids: roster.Select(static m => m.Xuid).ToArray(),
            MapId: targetLevel.MapId,
            StarterXuid: starterXuid,
            Scenario: targetLevel.Scenario).Encode();

    internal static (byte[] Bytes, string GrainId, string Scid, string Template, string SessionName) BuildGameSessionStateBytes(
        string runId,
        Guid matchId,
        string gameId16,
        IReadOnlyList<LocalLobbyCampaignMember> roster,
        byte[] matchSettingsBytes,
        int? campaignMissionNonce = null,
        byte[]? campaignClientState = null)
    {
        var grainId = new Guid(Convert.FromHexString(gameId16)).ToString("D", CultureInfo.InvariantCulture);
        const string scid = CoopTmsConstants.ClientScid;
        const string template = DefaultSessionTemplate;
        var sessionName = $"asarnexus-{runId}";

        var hostState = ForgeMatchCodec.DefaultGameHostStateUpdate();
        hostState["state"] = ForgeMatchCodec.GameHostState.InGame;
        hostState["sequenceId"] = (short)1;
        hostState["matchId"] = matchId.ToString("D", CultureInfo.InvariantCulture);
        if (campaignMissionNonce is { } nonce && campaignClientState is not null)
        {
            hostState["campaignMissionUpdate"] = new WireObject
            {
                ["campaignMissionNonce"] = nonce,
                ["clientData"] = campaignClientState,
            };
        }
        hostState["gameSession"] = new WireObject
        {
            ["scid"] = scid,
            ["template"] = template,
            ["name"] = sessionName,
        };
        var hostRoster = new RosterList();
        foreach (var member in roster.OrderBy(static m => m.Slot))
        {
            var xuidText = member.Xuid.ToString(CultureInfo.InvariantCulture);
            hostRoster.Add(new RosterEntry(xuidText, new WireObject
            {
                ["xuid"] = xuidText,
                ["connectivity"] = 1,
            }));
        }

        hostState["gameRoster"] = hostRoster;
        var sessionDetails = ForgeMatchCodec.EncodeGameHostStateUpdate(hostState);
        var stateBytes = ForgeGameSessionCodec.EncodeGameSessionState(new GameSessionState
        {
            State = GameSessionStage.InGame,
            MultiplayerSessionReference = new SessionReference
            {
                Scid = scid,
                Template = template,
                Name = sessionName,
            },
            SessionDetails = sessionDetails,
            MatchSettings = matchSettingsBytes,
            GameSessionGrainId = grainId,
            GameSessionActivationNonce = 1,
        });

        return (stateBytes, grainId, scid, template, sessionName);
    }

    private static DsPlatformHeaderV4 BuildPlatformHeaderV4(
        int pid,
        ulong creation,
        ulong gsg,
        ulong revision,
        string gameId16,
        ulong expectedProtocolSequence,
        bool expectedProtocolEnabled,
        IReadOnlyList<string> expectedPeers) =>
        new(
            new DsPlatformHeader(
                Version: DsPlatformHeader.V4Version,
                Bytes: DsPlatformHeaderV4.Size,
                Pid: checked((uint)pid),
                ExpectationBytes: DsPlatformExpectation.Size,
                Creation: creation,
                Gsg: gsg,
                Revision: revision,
                GameId16: gameId16,
                HeartbeatBytes: 0,
                SettingsBytes: 0),
            expectedProtocolSequence,
            expectedProtocolEnabled,
            expectedPeers);

    private static RosterList BuildGameMemberRoster(IReadOnlyList<LocalLobbyCampaignMember> roster, Guid sharedPartyGuid)
    {
        var partyId = sharedPartyGuid.ToString("D", CultureInfo.InvariantCulture);
        var list = new RosterList();
        foreach (var member in roster.OrderBy(static m => m.Slot))
        {
            var xuidText = member.Xuid.ToString(CultureInfo.InvariantCulture);
            // Omit teamId & mmr and set keyId=0 so DsPlatform matchesIntent passes cleanly.
            list.Add(new RosterEntry(xuidText, new WireObject
            {
                ["xuid"] = xuidText,
                ["partyId"] = partyId,
                ["keyId"] = (byte)0,
            }));
        }

        return list;
    }

    private static void ValidateLaunchRequest(MatchLaunchRequest request)
    {
        if (request.SharedPartyGuid == Guid.Empty)
        {
            throw new ForgeOperationException("DS_LAUNCH_PARTY_INVALID", "SharedPartyGuid is required.");
        }

        if (request.StartupRoster is null || request.StartupRoster.Count is < 1 or > 4)
        {
            throw new ForgeOperationException("DS_LAUNCH_ROSTER_INVALID", "StartupRoster must contain 1..4 members.");
        }

        if (request.StarterXuid == 0 || !request.StartupRoster.Any(m => m.Xuid == request.StarterXuid))
        {
            throw new ForgeOperationException("DS_LAUNCH_STARTER_INVALID", "StarterXuid must be present in StartupRoster.");
        }
    }

    private static void ValidateRuntimeRosterShrinkage(
        IReadOnlyList<LocalLobbyCampaignMember> startupRoster,
        ulong starterXuid,
        IReadOnlyList<LocalLobbyCampaignMember> activeRoster)
    {
        if (activeRoster.Count is < 1 or > 4 || activeRoster.Count > startupRoster.Count)
        {
            throw new ForgeOperationException("DS_ROSTER_SHRINK_INVALID", "Updated roster must be a non-empty subset of StartupRoster.");
        }

        var startupByXuid = startupRoster.ToDictionary(static m => m.Xuid);
        var seen = new HashSet<ulong>();
        var starterPresent = false;
        foreach (var member in activeRoster)
        {
            if (member.Xuid == 0 || !seen.Add(member.Xuid) ||
                !startupByXuid.TryGetValue(member.Xuid, out var baseline) ||
                baseline.Slot != member.Slot ||
                baseline.Leader != member.Leader)
            {
                throw new ForgeOperationException(
                    "DS_ROSTER_SHRINK_UNEXPECTED_MEMBER",
                    $"Updated roster member XUID {member.Xuid} is not an unchanged member of StartupRoster.");
            }

            if (member.Xuid == starterXuid)
            {
                starterPresent = true;
            }
        }

        if (!starterPresent)
        {
            throw new ForgeOperationException("DS_ROSTER_STARTER_MISSING", "StarterXuid must remain present for runtime roster updates.");
        }
    }

    private static bool IsNonZeroGameId(string? hex) =>
        hex is { Length: 32 } && hex.Any(static c => c != '0');

    private abstract record SessionEvent;
    private sealed record ReportEvent(DsReportFrame Frame) : SessionEvent;
    private sealed record StateEvent(DsStateEventFrame Frame) : SessionEvent;
    private sealed record ReportFaultEvent(Exception Exception) : SessionEvent;
    private sealed record ProcessExitedEvent : SessionEvent;
    private abstract record SessionCommand : SessionEvent
    {
        internal abstract void Reject(Exception error);
    }
    private sealed record UpdateRosterCommand(LocalLobbyCampaignMember[] ActiveRoster, TaskCompletionSource Reply) : SessionCommand
    {
        internal override void Reject(Exception error) => Reply.TrySetException(error);
    }
    private sealed record AdvanceMissionCommand(MissionAdvanceRequest Request, TaskCompletionSource<byte[]> Reply) : SessionCommand
    {
        internal override void Reject(Exception error) => Reply.TrySetException(error);
    }

    /// <summary>
    /// Bounded session mailbox separating backpressured DSR1 frames and roster commands from
    /// lock-free sticky terminal latches (<c>ReportFault</c>, <c>ProcessExited</c>).
    /// Never drops intermediate report frames or critical terminal events.
    /// </summary>
    private sealed class SessionMailbox
    {
        private readonly Channel<DsReportFrame> reports;
        private readonly Channel<DsStateEventFrame> stateEvents = Channel.CreateBounded<DsStateEventFrame>(
            new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true });
        private readonly Channel<SessionCommand> commands;
        private readonly Channel<byte> wakeups = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        private Exception? reportFault;
        private int reportFaultDelivered;
        private int processExited;
        private int processExitedDelivered;
        private int completed;

        internal SessionMailbox(int reportCapacity, int rosterCommandCapacity)
        {
            reports = Channel.CreateBounded<DsReportFrame>(new BoundedChannelOptions(Math.Max(1, reportCapacity))
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
            commands = Channel.CreateBounded<SessionCommand>(new BoundedChannelOptions(Math.Max(1, rosterCommandCapacity))
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        internal async ValueTask WriteReportAsync(DsReportFrame frame, CancellationToken ct)
        {
            if (Volatile.Read(ref completed) != 0)
            {
                return;
            }

            try
            {
                await reports.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
                wakeups.Writer.TryWrite(1);
            }
            catch (ChannelClosedException)
            {
            }
        }

        internal void PostReportFault(Exception ex)
        {
            if (Interlocked.CompareExchange(ref reportFault, ex, null) is null)
            {
                wakeups.Writer.TryWrite(1);
            }
        }

        internal async ValueTask WriteStateAsync(DsStateEventFrame frame, CancellationToken ct)
        {
            try
            {
                await stateEvents.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
                wakeups.Writer.TryWrite(1);
            }
            catch (ChannelClosedException)
            {
            }
        }

        internal void PostProcessExited()
        {
            if (Interlocked.Exchange(ref processExited, 1) == 0)
            {
                wakeups.Writer.TryWrite(1);
            }
        }

        internal bool TryEnqueueCommand(SessionCommand cmd)
        {
            if (Volatile.Read(ref completed) != 0)
            {
                throw new ForgeOperationException("DS_MATCH_STOPPING", "Match session is no longer accepting runtime commands.");
            }

            if (commands.Writer.TryWrite(cmd))
            {
                wakeups.Writer.TryWrite(1);
                return true;
            }

            return false;
        }

        internal async ValueTask EnqueueCommandAsync(SessionCommand cmd, CancellationToken ct)
        {
            if (Volatile.Read(ref completed) != 0)
            {
                throw new ForgeOperationException("DS_MATCH_STOPPING", "Match session is no longer accepting runtime commands.");
            }

            try
            {
                await commands.Writer.WriteAsync(cmd, ct).ConfigureAwait(false);
                wakeups.Writer.TryWrite(1);
            }
            catch (ChannelClosedException ex)
            {
                throw new ForgeOperationException("DS_MATCH_STOPPING", "Match session is no longer accepting runtime commands.", ex);
            }
        }

        internal bool TryDequeue(out SessionEvent? evt)
        {
            // Critical terminal facts always preempt buffered data frames so faults/exits are never starved.
            if (Volatile.Read(ref reportFault) is { } fault && Interlocked.Exchange(ref reportFaultDelivered, 1) == 0)
            {
                evt = new ReportFaultEvent(fault);
                return true;
            }

            if (Volatile.Read(ref processExited) != 0 && Interlocked.Exchange(ref processExitedDelivered, 1) == 0)
            {
                evt = new ProcessExitedEvent();
                return true;
            }

            if (commands.Reader.TryRead(out var command))
            {
                evt = command;
                return true;
            }

            if (stateEvents.Reader.TryRead(out var state))
            {
                evt = new StateEvent(state);
                return true;
            }

            if (reports.Reader.TryRead(out var frame))
            {
                evt = new ReportEvent(frame);
                return true;
            }

            evt = null;
            return false;
        }

        internal async ValueTask<bool> WaitToReadAsync(CancellationToken ct)
        {
            while (true)
            {
                if (HasPendingItem())
                {
                    return true;
                }

                if (Volatile.Read(ref completed) != 0)
                {
                    return false;
                }

                if (!await wakeups.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    return HasPendingItem();
                }

                while (wakeups.Reader.TryRead(out _))
                {
                }
            }
        }

        internal void Complete()
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
            {
                return;
            }

            reports.Writer.TryComplete();
            stateEvents.Writer.TryComplete();
            commands.Writer.TryComplete();
            wakeups.Writer.TryComplete();
        }

        internal void DrainPendingCommands()
        {
            while (commands.Reader.TryRead(out var command))
            {
                command.Reject(
                    new ForgeOperationException("DS_MATCH_STOPPING", "Match session stopped before the command could be applied."));
            }
        }

        private bool HasPendingItem() =>
            (Volatile.Read(ref reportFault) is not null && Volatile.Read(ref reportFaultDelivered) == 0) ||
            (Volatile.Read(ref processExited) != 0 && Volatile.Read(ref processExitedDelivered) == 0) ||
            commands.Reader.Count > 0 ||
            stateEvents.Reader.Count > 0 ||
            reports.Reader.Count > 0;
    }

    private sealed class ActiveSession(
        MatchLaunchRequest? request,
        string runId,
        string runDirectory,
        Guid matchId,
        byte[] startupMatchSettingsBytes,
        byte[] initialHeartbeatBytes,
        byte[] initialExpectationBytes,
        SessionMailbox mailbox,
        CancellationTokenSource sessionCts)
    {
        private DsRuntimeLease? lease;
        private IDsProcessSession? process;
        private DsPipeBridge? bridge;
        private Task acquisitionTask = Task.CompletedTask;
        private long protocolSequence;
        private int draining;
        private int sessionCtsDisposed;
        private int fullyReleased;
        private DsReportFrame? lastReportFrame;
        private DsPlatformAckV4? lastPlatformAck;

        internal SemaphoreSlim StopGate { get; } = new(1, 1);
        internal MatchLaunchRequest? Request { get; } = request;
        internal string RunId { get; } = runId;
        internal string RunDirectory { get; } = runDirectory;
        internal Guid MatchId { get; } = matchId;
        internal DsRuntimeLease? Lease => Volatile.Read(ref lease);
        internal IDsProcessSession? Process => Volatile.Read(ref process);
        internal DsPipeBridge? Bridge => Volatile.Read(ref bridge);
        internal Task AcquisitionTask => Volatile.Read(ref acquisitionTask);
        internal void SetAcquisitionTask(Task task) => Volatile.Write(ref acquisitionTask, task);
        internal void AttachLease(DsRuntimeLease value) => Volatile.Write(ref lease, value);
        internal bool TryAttachProcess(IDsProcessSession value) => Interlocked.CompareExchange(ref process, value, null) is null;
        internal void AttachBridge(DsPipeBridge value) => Volatile.Write(ref bridge, value);
        internal DsRuntimeLease? TakeLease() => Interlocked.Exchange(ref lease, null);
        internal IDsProcessSession? TakeProcess() => Interlocked.Exchange(ref process, null);
        internal DsPipeBridge? TakeBridge() => Interlocked.Exchange(ref bridge, null);
        internal byte[] CurrentMatchSettingsBytes { get; set; } = startupMatchSettingsBytes;
        internal byte[] CurrentHeartbeatBytes { get; set; } = initialHeartbeatBytes;
        internal byte[] CurrentExpectationBytes { get; set; } = initialExpectationBytes;
        internal SessionMailbox Mailbox { get; } = mailbox;
        internal CancellationTokenSource SessionCts { get; } = sessionCts;
        internal TaskCompletionSource<MatchReadyTicket> ReadyTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task LoopTask { get; set; } = Task.CompletedTask;
        internal DsProcessStopResult? StopResult { get; set; }
        internal bool ProcessStopped { get; set; }
        internal bool DisconnectSent { get; set; }

        internal bool IsDraining => Volatile.Read(ref draining) != 0;
        internal bool IsFullyReleased => Volatile.Read(ref fullyReleased) != 0;
        internal void MarkDraining() => Interlocked.Exchange(ref draining, 1);
        internal bool TryTakeSessionCtsDispose() => Interlocked.Exchange(ref sessionCtsDisposed, 1) == 0;
        internal void MarkFullyReleased() => Interlocked.Exchange(ref fullyReleased, 1);
        internal ulong NextProtocolSequence() => unchecked((ulong)Interlocked.Increment(ref protocolSequence));
        internal ulong CurrentProtocolSequence => unchecked((ulong)Volatile.Read(ref protocolSequence));

        internal DsReportFrame? LastReportFrame
        {
            get => Volatile.Read(ref lastReportFrame);
            set => Volatile.Write(ref lastReportFrame, value);
        }

        internal DsPlatformAckV4? LastPlatformAck
        {
            get => Volatile.Read(ref lastPlatformAck);
            set => Volatile.Write(ref lastPlatformAck, value);
        }
    }
}
