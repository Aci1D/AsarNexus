using System.Runtime.Versioning;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

[SupportedOSPlatform("windows")]
public sealed partial class ForgeAgentActor
{
    private readonly CoopClientCoordinator coop;
    private string? activeSuccessEvent;
    private ulong? connectingCoopGen;

    internal CoopClientPhase CurrentCoopPhase => coop.Phase;
    internal TmsClientSync? ActiveTmsSync => coop.ActiveTmsSync;
    internal int? ActiveRelayLocalPort => coop.ActiveRelayLocalPort;
    internal void ForceCloseActiveRelayRemoteSocketForTesting() => coop.ForceCloseActiveRelayRemoteSocketForTesting();
    internal long NativeLoopControllerInstanceId => coop.NativeLoopControllerInstanceId;
    internal ulong NativeLoopMailboxCursor => coop.NativeLoopMailboxCursor;
    internal int NativeLoopStartCount => coop.NativeLoopStartCount;
    internal bool IsCoopReconnecting => coop.IsReconnecting;
    internal LocalLobbyState LocalLobby => coop.LocalLobby;
    internal bool HasLiveForgeSession => session is { Process.HasExited: false };
    internal string? CurrentCacheRoot => cacheRoot;

    internal ValueTask PostCoopEventAsync(MailboxEvent item, CancellationToken ct = default) =>
        PostActorEventAsync(item, ct);

    internal ValueTask<bool> TryPostCoopEventAsync(MailboxEvent item, CancellationToken ct = default) =>
        TryPostActorEventAsync(item, ct);

    internal Task WaitForCoopBackgroundCleanupAsync() => coop.WaitForBackgroundCleanupAsync();

    internal void PublishCoop(string eventKind) => Publish(eventKind, attachActiveOperationId: false);

    internal void ReportCoopFailure(string code, string message) => ReportOperationFailure(code, message);

    internal bool IsActiveTransport(ForgeProbeTransport candidate) =>
        session is not null && ReferenceEquals(session.Transport, candidate);

    internal bool TryGetActiveForge(out ForgeProbeTransport transport, out ulong xuid, out ulong identityRevision)
    {
        if (session is { Process.HasExited: false } active && campaign is { } boot &&
            boot.Xuid != 0 && boot.IdentityRevision != 0)
        {
            transport = active.Transport;
            xuid = boot.Xuid;
            identityRevision = boot.IdentityRevision;
            return true;
        }

        transport = null!;
        xuid = 0;
        identityRevision = 0;
        return false;
    }

    private ControlReply HandleJoinCoopRoom(Guid owner, ControlRequest request)
    {
        var (code, message, target) = coop.ValidateJoinRequest(request);
        if (code is not null || target is null)
        {
            return Fail(request.RequestId, code ?? "COOP_JOIN_INVALID", message ?? "Invalid co-op join request.");
        }

        if (OperationConflict(request.RequestId) is { } conflict)
            return conflict;

        var gen = coop.BeginConnectingStaging();
        connectingCoopGen = gen;
        var hasLiveBundle = session is { Process.HasExited: false } && !string.IsNullOrWhiteSpace(cacheRoot);
        activeSuccessEvent = "OperationApplied";

        var reply = StartOperation(owner, request.RequestId, "ConnectingStaging", async (_, ct) =>
        {
            return await coop.ExecuteConnectAndStageAsync(gen, target, hasLiveBundle, ct).ConfigureAwait(false);
        }, () =>
        {
            return Task.CompletedTask;
        }, cleanUpOnFailure: false, replyOnCompletion: true);

        if (reply.Outcome != CommandOutcomeKind.AcceptedPending)
        {
            coop.AbortConnectingStaging(gen);
            connectingCoopGen = null;
        }

        return reply;
    }

    private ControlReply HandleJoinLeaderSquad(Guid owner, ControlRequest request)
    {
        if (coop.JoinSquadRequestId is { } currentId &&
            RepeatOperation(owner, request.RequestId, currentId) is { } repeated)
        {
            return repeated;
        }

        if (OperationConflict(request.RequestId) is { } conflict)
            return conflict;

        var (code, message, alreadyInLobby) = coop.ValidateJoinLeaderSquadOnActor();
        if (code is not null)
            return Fail(request.RequestId, code, message ?? "Cannot join leader squad.");
        if (alreadyInLobby)
            return Reply(request.RequestId, CommandOutcomeKind.Applied);

        var existing = UsableSession();
        var ready = existing is not null && campaign is { StorageReady: true, Xuid: not 0, IdentityRevision: not 0 } boot
            ? new Launched(existing, cacheRoot!, snapshotId!, LaunchIntentMode.StandbyLocal, boot)
            : null;
        var attempt = new ForgeAttempt(existing);
        var priorRelease = droppedSession;
        var previousId = existing is not null ? snapshotId : null;
        var previousRoot = existing is not null ? cacheRoot : null;
        var join = coop.BeginJoinSquadOnActor(request.RequestId);
        var reply = StartOperation(owner, request.RequestId, ready is null ? "ActivatingForge" : "BindingForgeIdentity",
            async (stamp, ct) =>
            {
                join.Cancellation = ct;
                var launched = ready;
                if (launched is null)
                {
                    if (coop.TryGetCustomForgeLauncher() is { } customLauncher)
                    {
                        var custom = await customLauncher(join.Launch, ct).ConfigureAwait(false);
                        await PostActorEventAsync(new ForgeProcessObserved(attempt, custom.Process)).ConfigureAwait(false);
                        attempt.Session = custom.Session ?? new ForgeSession(custom.Process, custom.Transport);
                        launched = new Launched(attempt.Session, custom.CacheRoot, custom.SnapshotId, join.Launch.Intent, custom.Bootstrap);
                    }
                    else
                    {
                        launched = await LaunchOrReuseForgeCoreAsync(join.Launch, attempt, priorRelease, previousId, previousRoot,
                            (stage, fraction) => Report(stamp, stage, fraction), ct).ConfigureAwait(false);
                    }

                    ct.ThrowIfCancellationRequested();
                    var adoption = new JoinForgeReady(join, stamp, launched, attempt);
                    if (!await TryPostActorEventAsync(adoption).ConfigureAwait(false))
                        throw new ForgeOperationException("ACTOR_STOPPED", "The Forge agent stopped during co-op launch.");
                    await adoption.Applied.Task.ConfigureAwait(false);
                }
                else if (coop.CustomForgeLoopbackCheck is { } ensureLoopback)
                {
                    ensureLoopback(LaunchIntentMode.StandbyLocal);
                }
                else if (coop.TryGetCustomForgeLauncher() is null)
                {
                    EnsureForgeLoopbackForIntent(LaunchIntentMode.StandbyLocal);
                }

                await Report(stamp, "BindingForgeIdentity", 0.86).ConfigureAwait(false);
                var process = launched.Session.Process;
                return await coop.ExecuteJoinSquadAsync(join, stamp, process.Pid, process.CreationFileTime,
                    launched.Bootstrap, launched.Session.Transport, ct).ConfigureAwait(false);
            },
            async () =>
            {
                await coop.CleanupJoinSquadAsync(join).ConfigureAwait(false);
                await attempt.CleanupAsync().ConfigureAwait(false);
            }, cleanUpOnFailure: true, replyOnCompletion: request.WaitForJoinCompletion);
        launchAttempt = attempt;
        return reply;
    }

    private sealed record JoinForgeReady(
        CoopClientCoordinator.JoinSquadWork Join, JobStamp Stamp, Launched Result, ForgeAttempt Attempt) : MailboxEvent
    {
        public TaskCompletionSource Applied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void ApplyJoinForgeReady(JoinForgeReady ready)
    {
        if (!CanApplyJoin(ready.Join, ready.Stamp) || ready.Result.Session.Process.HasExited)
        {
            ready.Applied.TrySetException(new ForgeOperationException("COOP_JOIN_SUPERSEDED",
                "The co-op room or Forge process changed before bootstrap could be adopted."));
            return;
        }

        try
        {
            ApplyOperationResult(ready.Result);
            if (!ReferenceEquals(session, ready.Result.Session))
                throw new ForgeOperationException("FORGE_EXITED", "Forge exited before co-op bootstrap adoption.");
            ready.Attempt.TransferSession();
            coop.ArmPersistentSquadOnActor();
            Publish("ForgeAttached");
            ready.Applied.TrySetResult();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(session, ready.Result.Session))
                ready.Attempt.TransferSession();
            if (!ready.Applied.TrySetException(ex))
                throw;
        }
    }

    internal bool CanApplyJoin(CoopClientCoordinator.JoinSquadWork join, JobStamp stamp) =>
        IsRunningOperation(stamp) && coop.IsCurrentJoin(join);

    internal void PublishJoinProgress(JobStamp stamp, string stage, double fraction) =>
        ApplyOperationProgress(stamp, stage, fraction);

    protected override ControlError? ValidateOperationResult(object? result) => result switch
    {
        CoopClientCoordinator.JoinSquadResult joined => coop.ValidateJoinSquadResult(joined),
        CoopClientCoordinator.LeaveCompletedResult left => coop.ApplyLeaveResult(left),
        _ => null,
    };

    internal void CancelJoinOperation() => CancelCurrentOperation();

    private ControlReply HandleRetestCoopUdp(Guid owner, ControlRequest request)
    {
        var (code, message, work) = coop.PrepareRetestCoopUdp();
        if (code is not null || work is null)
        {
            return Fail(request.RequestId, code ?? "COOP_NOT_STAGED", message ?? "Not seated in a co-op room.");
        }

        activeSuccessEvent = "OperationApplied";
        return StartOperation(owner, request.RequestId, "RetestingCoopUdp", async (_, ct) =>
        {
            return await work(ct).ConfigureAwait(false);
        }, static () => Task.CompletedTask, cleanUpOnFailure: false, replyOnCompletion: true);
    }

    private ControlReply HandleLeaveCoopRoom(Guid owner, ControlRequest request)
    {
        if (!coop.IsActiveSession && !coop.CleanupInProgress)
        {
            return Reply(request.RequestId, CommandOutcomeKind.Applied);
        }

        if (coop.CleanupInProgress)
        {
            return Fail(request.RequestId, "CLEANUP_IN_PROGRESS", "Co-op room leave cleanup is already in progress.");
        }

        if (coop.TryLeaveDuringJoin("USER_LEAVE", voluntary: true))
            return Reply(request.RequestId, CommandOutcomeKind.AcceptedPending);

        if (OperationConflict(request.RequestId) is { } conflict)
            return conflict;

        var leaveWork = coop.BeginLeaveOnActor(voluntary: true, reason: "USER_LEAVE");
        Task<CoopClientCoordinator.LeaveCompletedResult>? leaveTask = null;
        Publish("CoopLeaving");
        activeSuccessEvent = "CleanupCompleted";

        return StartOperation(owner, request.RequestId, "LeavingToStandby",
            async (_, ct) => await (leaveTask = leaveWork(ct)).ConfigureAwait(false),
            async () =>
            {
                var result = await leaveTask!.ConfigureAwait(false);
                var applied = new TaskCompletionSource<ControlError?>(TaskCreationOptions.RunContinuationsAsynchronously);
                await PostCoopEventAsync(new CoopClientCoordinator.LeaveFinishedEvent(result, applied)).ConfigureAwait(false);
                if (await applied.Task.ConfigureAwait(false) is { } error)
                    throw new ForgeOperationException(error.Code, error.Message);
            },
            cleanUpOnFailure: false, replyOnCompletion: true);
    }

    private void ApplyCoopOperationResult(object? result)
    {
        switch (result)
        {
            case CoopClientCoordinator.JoinSquadResult joined:
                coop.ApplyJoinSquadResult(joined);
                break;
            case CoopClientCoordinator.JoinStagedResult staged:
                connectingCoopGen = null;
                coop.ApplyJoinStaged(staged);
                break;
            case CoopClientCoordinator.UdpRetestResult udp:
                coop.ApplyUdpRetestResult(udp);
                break;
        }
    }

    private void SettleCoopOperation()
    {
        coop.SettleJoinSquadOnActor();
        activeSuccessEvent = null;
        if (connectingCoopGen is { } failedGen)
        {
            connectingCoopGen = null;
            coop.AbortConnectingStaging(failedGen);
        }
    }

    private void EnsureBorderlessFollowerStarted(ForgeSession attached, CampaignBootstrap.Result boot)
    {
        if (boot.ScreenShared != 0 && followerStop is null)
        {
            followerStop = new();
            follower = RunBorderlessFollowerAsync(attached.Process, boot.ScreenShared, followerStop.Token);
        }
    }
}
