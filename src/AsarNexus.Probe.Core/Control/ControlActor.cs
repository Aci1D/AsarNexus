using System.Threading.Channels;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Control;

public abstract class ControlActor : IAsyncDisposable
{
    private readonly Channel<MailboxEvent> mailbox = Channel.CreateBounded<MailboxEvent>(new BoundedChannelOptions(256)
    {
        SingleReader = true
    });

    private readonly Task loop;
    private readonly string instanceId = Guid.NewGuid().ToString("N");
    private ulong epoch = 1;
    private ulong revision = 1;
    private ulong nextOperationId;
    private Operation? active;
    private TaskCompletionSource<ControlReply>? shutdown;
    private TaskCompletionSource<ControlReply>? disposeReply;
    private Task? disposeTask;
    private string? shutdownRequestId;
    private bool stopped;
    private ControlError? lastError;
    private ControlPush snapshot;
    private long discardedJobEvents;

    protected ControlActor(DaemonRole role, TimeProvider? timeProvider = null)
    {
        Role = role;
        TimeProvider = timeProvider ?? TimeProvider.System;
        snapshot = BuildDefaultSnapshot("Snapshot", role == DaemonRole.Agent ? "Detached" : "LocalStandby",
            cleanupInProgress: false, operationActive: false);
        loop = Task.Run(RunAsync);
    }

    public DaemonRole Role { get; }
    public ControlPush Snapshot => Volatile.Read(ref snapshot);
    public event Action<ControlPush>? SnapshotChanged;
    internal long DiscardedJobEvents => Interlocked.Read(ref discardedJobEvents);
    protected TimeProvider TimeProvider { get; }
    protected string InstanceId => instanceId;
    protected ulong SessionEpoch => epoch;
    protected ulong Revision => revision;
    protected ControlError? LastError => lastError;
    protected bool CanStartOperation => active is null && !stopped && shutdown is null;
    private protected bool IsRunningOperation(JobStamp stamp) =>
        active is { Cancellation: null, CleanupStarted: false } operation && operation.Stamp == stamp;

    private protected ControlReply? RepeatOperation(Guid owner, string requestId, string originalRequestId) =>
        active is { Cancellation: null, CleanupStarted: false } operation &&
        operation.Owner == owner && operation.RequestId == originalRequestId
            ? Reply(requestId, CommandOutcomeKind.AcceptedPending)
            : null;

    protected void CancelCurrentOperation()
    {
        if (active is { } operation)
            RequestCancellation(operation);
    }

    private protected void RetryCleanupAfterProcessExit()
    {
        if (active is not { CleanupStarted: true } operation)
            return;

        if (operation.IsShutdownCleanup)
            operation.RefreshShutdownCleanup = true;
        if (operation.CleanupFailed)
            StartCleanup(operation);
    }
    protected ControlReply? OperationConflict(string requestId) =>
        active is { Cancellation: not null } or { CleanupStarted: true }
            ? Fail(requestId, "CLEANUP_IN_PROGRESS", "The active operation is still being cleaned up.")
            : stopped || shutdown is not null
                ? Fail(requestId, "DAEMON_STOPPING", "The daemon is shutting down.")
                : active is not null
                    ? Fail(requestId, "OPERATION_IN_PROGRESS", "An exclusive operation is active.")
                    : null;
    protected void AdvanceSessionEpoch() => ++epoch;
    protected void ReportOperationFailure(string code, string message, string? detail = null) => lastError = new(code, message, detail);

    public Task<ControlReply> RequestAsync(Guid connection, ControlRequest request) =>
        Submit(new CommandEvent(connection, request, null, NewReply()));

    public Task<ControlReply> CancelAsync(Guid connection, ControlCancel cancel) =>
        Submit(new CommandEvent(connection, null, cancel, NewReply()));

    private static TaskCompletionSource<ControlReply> NewReply() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<ControlReply> Submit(CommandEvent command)
    {
        if (!mailbox.Writer.TryWrite(command))
        {
            var code = command.Cancel is null ? "CONTROL_QUEUE_FULL" : "CANCEL_QUEUE_FULL";
            return Task.FromResult(Fail(command.RequestId, code, "The control mailbox is unavailable or full."));
        }
        return command.Reply.Task;
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var item in mailbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    switch (item)
                    {
                        case CommandEvent command:
                            Handle(command);
                            break;
                        case JobEvent job:
                            FinishJob(job);
                            break;
                        case JobProgress progress:
                            ApplyOperationProgress(progress.Stamp, progress.Stage, progress.Fraction);
                            break;
                        default:
                            HandleActorEvent(item);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    if (item is CommandEvent failedCommand)
                    {
                        if (ReferenceEquals(shutdown, failedCommand.Reply))
                            shutdown = null;
                        if (ReferenceEquals(disposeReply, failedCommand.Reply))
                            disposeReply = null;
                        var message = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                        failedCommand.Reply.TrySetResult(Fail(failedCommand.RequestId, "ACTOR_INTERNAL_ERROR", message));
                    }
                    else
                    {
                        try
                        {
                            Console.Error.WriteLine($"[ControlActor:{Role}] Unhandled exception processing {item.GetType().Name}: {ex}");
                        }
                        catch { }
                    }
                }
            }
        }
        finally
        {
            mailbox.Writer.TryComplete();
            var terminalError = new ControlError("ACTOR_STOPPED", "The control actor loop has terminated.");
            while (mailbox.Reader.TryRead(out var remaining))
            {
                if (remaining is CommandEvent pendingCommand)
                    pendingCommand.Reply.TrySetResult(Reply(pendingCommand.RequestId, CommandOutcomeKind.Failed, terminalError));
                else
                    OnMailboxEventDiscarded(remaining);
            }

            if (active?.FinalReply is { } finalReply)
            {
                finalReply.TrySetResult(Reply(active.RequestId, CommandOutcomeKind.Failed, terminalError));
                active.FinalReply = null;
            }

            if (shutdown is { } pendingShutdown)
            {
                pendingShutdown.TrySetResult(Reply(shutdownRequestId ?? "shutdown", CommandOutcomeKind.Failed, terminalError));
                shutdown = null;
            }

            if (disposeReply is { } pendingDispose)
            {
                pendingDispose.TrySetResult(Reply("dispose", CommandOutcomeKind.Failed, terminalError));
                disposeReply = null;
            }
        }
    }

    private void Handle(CommandEvent command)
    {
        var id = command.RequestId;
        if (command.Cancel is not null)
        {
            command.Reply.TrySetResult(HandleCancel(command.Connection, id));
            return;
        }

        var request = command.Request!;
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            command.Reply.TrySetResult(Fail(id, "REQUEST_ID_INVALID", "A bounded request ID is required."));
            return;
        }
        if (request.ProtocolVersion != DuplexControlProtocol.Version)
        {
            command.Reply.TrySetResult(Fail(id, "PROTOCOL_VERSION_UNSUPPORTED", "The request protocol version is unsupported."));
            return;
        }
        if (request.Command == ControlCommands.Shutdown)
        {
            BeginShutdown(command);
            return;
        }
        if (TryBeginReadOnlyCommand(request, command.Reply))
            return;

        var reply = request.Command switch
        {
            ControlCommands.QueryStatus or ControlCommands.Subscribe or ControlCommands.Ping =>
                Reply(id, CommandOutcomeKind.Applied),
            _ => HandleCommand(command.Connection, request)
        };
        if (reply.Outcome == CommandOutcomeKind.AcceptedPending &&
            active is { ReplyOnCompletion: true, FinalReply: null } pending && pending.Owner == command.Connection && pending.RequestId == id)
            pending.FinalReply = command.Reply;
        else
            command.Reply.TrySetResult(reply);
    }

    protected virtual ControlReply HandleCommand(Guid connection, ControlRequest request) =>
        Fail(request.RequestId, "COMMAND_UNSUPPORTED", "The command is unavailable for this role.");

    private protected virtual bool TryBeginReadOnlyCommand(ControlRequest request, TaskCompletionSource<ControlReply> reply) => false;

    protected ControlReply StartOperation(
        Guid owner, string requestId, string activePhase, Func<CancellationToken, Task> execute, Func<Task> cleanUp) =>
        StartOperation(owner, requestId, activePhase, async (_, ct) =>
        {
            await execute(ct).ConfigureAwait(false);
            return null;
        }, cleanUp);

    private protected ControlReply StartOperation(Guid owner, string requestId, string activePhase,
        Func<JobStamp, CancellationToken, Task<object?>> execute, Func<Task> cleanUp,
        bool cleanUpOnFailure = false, bool replyOnCompletion = false)
    {
        if (string.IsNullOrWhiteSpace(activePhase))
            throw new ArgumentException("An active operation phase is required.", nameof(activePhase));
        if (OperationConflict(requestId) is { } conflict)
            return conflict;

        var stamp = new JobStamp(instanceId, epoch, ++nextOperationId);
        var operation = new Operation(owner, requestId, activePhase, stamp, cleanUp, cleanUpOnFailure, replyOnCompletion);
        active = operation;
        lastError = null;
        Publish("OperationAccepted");
        _ = Task.Run(() => ObserveJobAsync(stamp, cleanup: false, () => execute(stamp, operation.Source.Token)));
        return Reply(requestId, CommandOutcomeKind.AcceptedPending);
    }

    private ControlReply HandleCancel(Guid owner, string id)
    {
        if (active is not { } operation || operation.Owner != owner || operation.RequestId != id)
            return Fail(id, "CANCEL_TARGET_NOT_ACTIVE", "The operation is not active on this connection.");
        RequestCancellation(operation);
        return Reply(id, CommandOutcomeKind.CancelAccepted);
    }

    private void RequestCancellation(Operation operation)
    {
        if (operation.CleanupFailed)
        {
            operation.Cancellation ??= operation.Source.CancelAsync();
            StartCleanup(operation);
            return;
        }
        if (operation.CleanupStarted || operation.Cancellation is not null)
            return;
        operation.Cancellation = operation.Source.CancelAsync();
        Publish("CancellationAccepted");
    }

    private void BeginShutdown(CommandEvent command)
    {
        if (shutdown is not null && command.Connection == Guid.Empty)
        {
            disposeReply = command.Reply;
            return;
        }
        if (stopped || shutdown is not null)
        {
            command.Reply.TrySetResult(Fail(command.RequestId, "DAEMON_STOPPING", "Daemon shutdown is already in progress."));
            return;
        }
        shutdown = command.Reply;
        shutdownRequestId = command.RequestId;
        if (active is { } operation)
            RequestCancellation(operation);
        else if (CreateShutdownCleanup() is { } cleanup)
            StartShutdownCleanup(cleanup);
        else
            FinishShutdown();
    }

    private void StartShutdownCleanup(Func<Task> cleanUp)
    {
        var stamp = new JobStamp(instanceId, epoch, ++nextOperationId);
        var operation = new Operation(Guid.Empty, shutdownRequestId!, "Stopping", stamp, cleanUp,
            cleanUpOnFailure: false, replyOnCompletion: false, isShutdownCleanup: true);
        active = operation;
        StartCleanup(operation);
    }

    private void FinishShutdown()
    {
        stopped = true;
        Publish("ShutdownApplied");
        CompleteShutdown(Reply(shutdownRequestId!, CommandOutcomeKind.Applied));
    }

    private void CompleteShutdown(ControlReply reply)
    {
        shutdown?.TrySetResult(reply);
        shutdown = null;
        disposeReply?.TrySetResult(reply);
        disposeReply = null;
    }

    private async Task ObserveJobAsync(JobStamp stamp, bool cleanup, Func<Task<object?>> work)
    {
        ControlError? error = null;
        object? result = null;
        try { result = await work().ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cleanup)
        {
            error = new("OPERATION_CANCELLED", "The worker was cancelled.");
        }
        catch (ForgeOperationException failure)
        {
            error = new(cleanup ? "CLEANUP_FAILED" : failure.Code, failure.Message);
        }
        catch (Exception failure)
        {
            error = new(cleanup ? "CLEANUP_FAILED" : "OPERATION_FAILED",
                cleanup ? "The worker could not confirm resource cleanup." : failure.Message);
        }
        await ReportJobEventAsync(new JobEvent(stamp, cleanup, error, result)).ConfigureAwait(false);
    }

    internal ValueTask ReportJobEventAsync(JobEvent completion) => PostActorEventAsync(completion);

    private protected bool TryPostActorEvent(MailboxEvent item) => mailbox.Writer.TryWrite(item);

    private protected async ValueTask<bool> TryPostActorEventAsync(MailboxEvent item, CancellationToken cancellationToken = default)
    {
        try
        {
            await mailbox.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private protected async ValueTask PostActorEventAsync(MailboxEvent item, CancellationToken cancellationToken = default)
    {
        _ = await TryPostActorEventAsync(item, cancellationToken).ConfigureAwait(false);
    }

    private protected virtual void HandleActorEvent(MailboxEvent item) { }
    private protected virtual void OnMailboxEventDiscarded(MailboxEvent item) { }
    private protected void ApplyOperationProgress(JobStamp stamp, string stage, double fraction)
    {
        if (!IsRunningOperation(stamp))
            return;
        active!.Phase = stage;
        Publish("OperationProgress", stage, fraction);
    }

    protected virtual ControlError? ValidateOperationResult(object? result) => null;
    protected virtual ForgeSliceResult? ApplyOperationResult(object? result) => null;
    protected virtual ControlReply BuildOperationReply(string requestId, object? result, ForgeSliceResult? slice) =>
        Reply(requestId, CommandOutcomeKind.Applied) with { ForgeSlice = slice };
    protected virtual void OperationSettled() { }
    protected virtual string OperationSuccessEvent => "OperationApplied";
    protected virtual string CleanupCompletionEvent => "CleanupCompleted";
    protected virtual Func<Task>? CreateShutdownCleanup() => null;
    protected virtual void OnCleanupCompleted(bool shutdownCleanup) { }
    protected virtual ValueTask DisposeActorStateAsync() => ValueTask.CompletedTask;

    private void FinishJob(JobEvent completion)
    {
        if (active is not { } operation || completion.Stamp != operation.Stamp ||
            completion.Stamp.InstanceId != instanceId || completion.Stamp.SessionEpoch != epoch ||
            completion.Cleanup != operation.CleanupStarted)
        {
            Interlocked.Increment(ref discardedJobEvents);
            return;
        }

        try
        {
            SettleJob(operation, completion);
        }
        catch (Exception ex)
        {
            operation.Source.Dispose();
            active?.Source.Dispose();
            active = null;
            if (epoch == completion.Stamp.SessionEpoch)
                ++epoch;
            lastError = new("ACTOR_INTERNAL_ERROR", ex.Message);
            try { Publish("OperationFailed", requestId: operation.RequestId); }
            finally
            {
                operation.FinalReply?.TrySetResult(Reply(operation.RequestId, CommandOutcomeKind.Failed, lastError));
                if (shutdown is not null)
                    CompleteShutdown(Reply(shutdownRequestId!, CommandOutcomeKind.Failed, lastError));
            }
        }
    }

    private void SettleJob(Operation operation, JobEvent completion)
    {
        var resultError = completion.Error;
        if (!completion.Cleanup && operation.Cancellation is null && resultError is null)
            resultError = ValidateOperationResult(completion.Result);

        if (!completion.Cleanup && (operation.Cancellation is not null || operation.CleanUpOnFailure && resultError is not null))
        {
            operation.CleanupCause = operation.Cancellation is not null
                ? new("OPERATION_CANCELLED", "The operation was cancelled.") : resultError;
            StartCleanup(operation);
            return;
        }

        lastError = resultError ?? (completion.Cleanup ? operation.CleanupCause : null);
        if (completion.Cleanup && completion.Error is not null)
        {
            if (operation.RefreshShutdownCleanup)
            {
                StartCleanup(operation);
                return;
            }
            // Keep the exclusive operation reserved until cleanup is confirmed.
            operation.CleanupFailed = true;
            Publish("CleanupFailed");
            operation.FinalReply?.TrySetResult(Fail(operation.RequestId, completion.Error.Code, completion.Error.Message));
            if (shutdown is not null)
                CompleteShutdown(Fail(shutdownRequestId!, completion.Error.Code, completion.Error.Message));
            return;
        }

        operation.Source.Dispose();
        var slice = !completion.Cleanup && resultError is null ? ApplyOperationResult(completion.Result) : null;
        if (completion.Cleanup)
            OnCleanupCompleted(operation.IsShutdownCleanup);
        var successEvent = OperationSuccessEvent;
        active = null;
        OperationSettled();
        ++epoch;
        Publish(completion.Cleanup ? CleanupCompletionEvent : lastError is null ? successEvent : "OperationFailed",
            requestId: operation.RequestId);
        operation.FinalReply?.TrySetResult(lastError is { } error
            ? Reply(operation.RequestId, CommandOutcomeKind.Failed, error)
            : BuildOperationReply(operation.RequestId, completion.Result, slice));
        if (shutdown is not null)
        {
            if (CreateShutdownCleanup() is { } residentCleanup)
                StartShutdownCleanup(residentCleanup);
            else
                FinishShutdown();
        }
    }

    private void StartCleanup(Operation operation)
    {
        if (operation.RefreshShutdownCleanup)
        {
            operation.RefreshShutdownCleanup = false;
            operation.CleanUp = CreateShutdownCleanup() ?? (static () => Task.CompletedTask);
        }
        var cleanUp = operation.CleanUp;
        operation.CleanupFailed = false;
        operation.CleanupStarted = true;
        var cleanupStamp = new JobStamp(instanceId, epoch, ++nextOperationId);
        operation.Stamp = cleanupStamp;
        var cancellation = operation.Cancellation;
        Publish("CleanupStarted");
        _ = Task.Run(() => ObserveJobAsync(cleanupStamp, cleanup: true, async () =>
        {
            if (cancellation is not null)
            {
                try { await cancellation.ConfigureAwait(false); }
                catch (AggregateException) { /* Cleanup still runs if a cancellation callback failed. */ }
            }
            await cleanUp().ConfigureAwait(false);
            return null;
        }));
    }

    protected void Publish(string eventKind, string? progressStage = null, double? progressFraction = null,
        string? requestId = null, bool attachActiveOperationId = true)
    {
        ++revision;
        var next = CreateSnapshot(eventKind) with
        {
            ProgressStage = progressStage, ProgressFraction = progressFraction,
            OperationRequestId = requestId ?? (attachActiveOperationId ? active?.RequestId : null)
        };
        Volatile.Write(ref snapshot, next);
        foreach (var observer in Delegate.EnumerateInvocationList(SnapshotChanged))
        {
            try { observer(next); }
            catch (Exception ex)
            {
                try { Console.Error.WriteLine($"[ControlActor:{Role}] Snapshot observer failed: {ex}"); }
                catch (IOException) { }
            }
        }
    }

    private ControlPush CreateSnapshot(string eventKind)
    {
        var operationActive = active is not null;
        var cleanup = active is { Cancellation: not null } or { CleanupStarted: true };
        var phase = stopped ? "Stopped" : cleanup ? "Cancelling" : active?.Phase ??
            (Role == DaemonRole.Agent ? "Detached" : "LocalStandby");
        return BuildSnapshot(eventKind, phase, cleanup, operationActive);
    }

    private ControlPush BuildDefaultSnapshot(string eventKind, string phase, bool cleanupInProgress, bool operationActive)
    {
        var now = TimeProvider.GetUtcNow();
        return Role == DaemonRole.Agent
            ? new(eventKind, instanceId, revision, Agent: new AgentSnapshot(instanceId, epoch, revision,
                System.Environment.ProcessId, phase, cleanupInProgress, 0, 0, 0, null, null, lastError, now,
                JoinedRoom: null, OperationActive: operationActive))
            : new(eventKind, instanceId, revision, Host: new HostSnapshot(instanceId, 0, revision,
                0, System.Environment.ProcessId, phase, cleanupInProgress, null, null, 0, 0, lastError, now,
                Room: null, OperationActive: operationActive));
    }

    protected virtual ControlPush BuildSnapshot(string eventKind, string phase, bool cleanupInProgress, bool operationActive) =>
        BuildDefaultSnapshot(eventKind, phase, cleanupInProgress, operationActive);

    protected ControlReply Reply(string id, CommandOutcomeKind outcome, ControlError? error = null)
    {
        var current = Snapshot;
        return new(id, outcome != CommandOutcomeKind.Failed, outcome, Agent: current.Agent, Host: current.Host, Error: error);
    }

    protected ControlReply Fail(string id, string code, string message) =>
        Reply(id, CommandOutcomeKind.Failed, new ControlError(code, message));

    public ValueTask DisposeAsync()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = Interlocked.CompareExchange(ref disposeTask, started.Task, null);
        if (existing is not null)
            return new ValueTask(existing);
        _ = DisposeCoreAsync(started);
        return new ValueTask(started.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource done)
    {
        try
        {
            var entry = new CommandEvent(Guid.Empty, new ControlRequest("dispose", ControlCommands.Shutdown), null, NewReply());
            var queued = false;
            try
            {
                await mailbox.Writer.WriteAsync(entry).ConfigureAwait(false);
                queued = true;
            }
            catch (ChannelClosedException) { }

            if (queued)
                await entry.Reply.Task.ConfigureAwait(false);
            mailbox.Writer.TryComplete();
            await loop.ConfigureAwait(false);
            active?.Source.Dispose();
            await DisposeActorStateAsync().ConfigureAwait(false);
            done.TrySetResult();
        }
        catch (Exception ex) { done.TrySetException(ex); }
    }

    internal abstract record MailboxEvent;

    private sealed record CommandEvent(Guid Connection, ControlRequest? Request, ControlCancel? Cancel,
        TaskCompletionSource<ControlReply> Reply) : MailboxEvent
    {
        public string RequestId => Request?.RequestId ?? Cancel?.TargetRequestId ?? "";
    }

    private sealed class Operation(Guid owner, string requestId, string phase, JobStamp stamp, Func<Task> cleanUp,
        bool cleanUpOnFailure, bool replyOnCompletion, bool isShutdownCleanup = false)
    {
        public Guid Owner { get; } = owner;
        public string RequestId { get; } = requestId;
        public string Phase { get; set; } = phase;
        public JobStamp Stamp { get; set; } = stamp;
        public Func<Task> CleanUp { get; set; } = cleanUp;
        public CancellationTokenSource Source { get; } = new();
        public Task? Cancellation { get; set; }
        public bool CleanupStarted { get; set; }
        public bool CleanupFailed { get; set; }
        public bool RefreshShutdownCleanup { get; set; }
        public bool CleanUpOnFailure { get; } = cleanUpOnFailure;
        public bool ReplyOnCompletion { get; } = replyOnCompletion;
        public bool IsShutdownCleanup { get; } = isShutdownCleanup;
        public TaskCompletionSource<ControlReply>? FinalReply { get; set; }
        public ControlError? CleanupCause { get; set; }
    }

    internal readonly record struct JobStamp(string InstanceId, ulong SessionEpoch, ulong OperationId);
    internal sealed record JobEvent(JobStamp Stamp, bool Cleanup, ControlError? Error, object? Result = null) : MailboxEvent;
    internal sealed record JobProgress(JobStamp Stamp, string Stage, double Fraction) : MailboxEvent;
}
