using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.Launcher.Client;

public sealed class BackendSupervisor : IBackendSupervisor
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly int[] BackoffMs = [75, 150, 300, 600, 1200, 2000];
    private static readonly ControlJsonContext Json = ControlJsonContext.Default;
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly DaemonChannelSupervisor agent;
    private readonly DaemonChannelSupervisor host;
    private readonly string probePath;
    private readonly Action<DaemonRole, Process>? onDaemonStarted;
    private readonly Func<ProcessStartInfo, Process?> startDaemon;
    private WorkspaceSnapshot workspace = new(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null);
    private Task? disposeTask;
    private int inFlight;

    public BackendSupervisor(string sid, string probePath) : this(sid, probePath, null) { }

    internal BackendSupervisor(string sid, string probePath, Action<DaemonRole, Process>? onDaemonStarted,
        Func<ProcessStartInfo, Process?>? startDaemon = null)
    {
        this.probePath = probePath;
        this.onDaemonStarted = onDaemonStarted;
        this.startDaemon = startDaemon ?? Process.Start;
        agent = new(DaemonRole.Agent, PipeNames.ForDaemon(DaemonRole.Agent, sid).Pipe);
        host = new(DaemonRole.Host, PipeNames.ForDaemon(DaemonRole.Host, sid).Pipe);
    }

    public WorkspaceSnapshot Snapshot => Volatile.Read(ref workspace);
    public event Action? Changed;
    public event Action<ControlPush>? PushReceived;

    public string AgentPipeName => agent.Pipe;
    public string HostPipeName => host.Pipe;

    public long DroppedStaleSnapshots
    {
        get { lock (gate) return agent.Revisions.DroppedStaleSnapshots + host.Revisions.DroppedStaleSnapshots; }
    }

    public Task AttachExistingAsync(CancellationToken ct = default) => Task.WhenAll(
        EnsureAsync(agent, false, ct), EnsureAsync(host, false, ct));

    public async Task<ControlReply> RequestAsync(DaemonRole role, ControlRequest request,
        bool launchIfMissing = true, CancellationToken ct = default)
    {
        var slot = GetSlot(role);
        var trackActivity = request.Command != ControlCommands.QueryEnvironment;
        if (trackActivity) MarkInFlight(1);
        try
        {
            var connection = await EnsureAsync(slot, launchIfMissing, ct).ConfigureAwait(false);
            if (connection is null)
            {
                lock (gate) return Unavailable(request.RequestId, slot.LastError);
            }
            return await connection.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (IOException ex) { return Unavailable(request.RequestId, new("CONTROL_CONNECTION_LOST", ex.Message)); }
        finally { if (trackActivity) MarkInFlight(-1); }
    }

    public async Task<ControlReply> CancelAsync(DaemonRole role, string targetRequestId, CancellationToken ct = default)
    {
        DuplexControlConnection? connection;
        lock (gate) connection = GetSlot(role).Connection;
        // Cancellation is scoped to the physical connection that sent the request.
        if (connection is null)
            return Unavailable(targetRequestId, null);
        try { return await connection.CancelAsync(targetRequestId, ct).ConfigureAwait(false); }
        catch (IOException ex) { return Unavailable(targetRequestId, new("CONTROL_CONNECTION_LOST", ex.Message)); }
    }

    public async Task<ControlError?> StopServicesAsync(CancellationToken ct = default)
    {
        foreach (var role in new[] { DaemonRole.Host, DaemonRole.Agent })
        {
            var snapshot = Snapshot;
            if (role == DaemonRole.Host ? snapshot.Host is null : snapshot.Agent is null)
                continue;
            if (role == DaemonRole.Host ? snapshot.Host?.Phase == "Stopped" : snapshot.Agent?.Phase == "Stopped")
                continue;
            var reply = await RequestAsync(role, new(Guid.NewGuid().ToString("N"), ControlCommands.Shutdown),
                launchIfMissing: false, ct).ConfigureAwait(false);
            if (reply is { Ok: true, Outcome: CommandOutcomeKind.Applied } &&
                (reply.Host is { Phase: "Stopped", CleanupInProgress: false } ||
                 reply.Agent is { Phase: "Stopped", CleanupInProgress: false }))
                continue;
            return reply.Error ?? new("SHUTDOWN_UNCONFIRMED", "Backend cleanup has not been confirmed.");
        }
        return null;
    }

    public void RouteInvite(string inviteUri)
    {
        CoopInviteWire.ParseInviteUri(inviteUri, DateTimeOffset.UtcNow);
        lock (gate) SetWorkspace(workspace with { PendingIncomingInviteUri = inviteUri });
        NotifyChanged();
    }

    public void ClearPendingInvite()
    {
        bool cleared;
        lock (gate)
        {
            cleared = workspace.PendingIncomingInviteUri is not null;
            if (cleared)
                SetWorkspace(workspace with { PendingIncomingInviteUri = null });
        }
        if (cleared)
            NotifyChanged();
    }

    private DaemonChannelSupervisor GetSlot(DaemonRole role) => role switch
    {
        DaemonRole.Agent => agent,
        DaemonRole.Host => host,
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    private async Task<DuplexControlConnection?> EnsureAsync(
        DaemonChannelSupervisor slot, bool launch, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; ++attempt)
        {
            TaskCompletionSource<DuplexControlConnection?>? start = null;
            Task<DuplexControlConnection?> attemptTask;
            CancellationTokenSource? cancelReconnect = null;
            bool waitingForLaunch;
            lock (gate)
            {
                if (disposeTask is not null)
                    return null;
                if (slot.Connection is { } connection)
                    return connection;
                if (slot.Connecting is null)
                {
                    start = NewConnectionAttempt();
                    slot.Connecting = start.Task;
                    slot.IsLaunching = launch;
                    if (launch)
                        SetLink(slot, ChannelLinkState.Starting);
                }
                else if (launch && !slot.IsLaunching && slot.ReconnectCts is { } existingReconnect)
                {
                    cancelReconnect = existingReconnect;
                }
                attemptTask = slot.Connecting;
                waitingForLaunch = slot.IsLaunching;
            }
            if (cancelReconnect is not null)
            {
                try { cancelReconnect.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            if (start is not null)
            {
                _ = ConnectRoleAsync(slot, start, launch, reconnect: false, reconnectCts: null);
                if (launch)
                    NotifyChanged();
            }

            var attached = await attemptTask.WaitAsync(ct).ConfigureAwait(false);
            if (attached is not null || !launch || waitingForLaunch)
                return attached;
        }
        return null;
    }

    private static TaskCompletionSource<DuplexControlConnection?> NewConnectionAttempt() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task ConnectRoleAsync(DaemonChannelSupervisor slot,
        TaskCompletionSource<DuplexControlConnection?> attempt, bool launch, bool reconnect,
        CancellationTokenSource? reconnectCts)
    {
        var ct = reconnectCts?.Token ?? lifetime.Token;
        Process? launched = null;
        DuplexControlConnection? connection = null;
        ControlError? error = null;
        ControlError? accessError = null;
        try
        {
            var handshake = await TryOpenAsync().ConfigureAwait(false);
            if (handshake is null && launch)
            {
                var start = new ProcessStartInfo(probePath) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("--role");
                start.ArgumentList.Add(PipeNames.RoleArgument(slot.Role));
                launched = startDaemon(start);
                if (launched is not null)
                    onDaemonStarted?.Invoke(slot.Role, launched);
                handshake = await TryOpenAsync().ConfigureAwait(false);
            }
            if (handshake is null && (launch || reconnect))
            {
                foreach (var delay in BackoffMs)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    handshake = await TryOpenAsync().ConfigureAwait(false);
                    if (handshake is not null)
                        break;
                    if (launched is { HasExited: true } && launched.ExitCode != PipeNames.ExitCodeAlreadyRunning)
                    {
                        error = new("DAEMON_START_FAILED", "NexusProbe exited before its control pipe was ready.",
                            FormattableString.Invariant($"Exit code {launched.ExitCode}"));
                        break;
                    }
                }
                if (handshake is null)
                {
                    var role = PipeNames.RoleArgument(slot.Role);
                    error ??= launched is { HasExited: true, ExitCode: PipeNames.ExitCodeAlreadyRunning }
                        ? new("DAEMON_ALREADY_RUNNING",
                            $"The {role} daemon is already running and its control pipe is inaccessible. Close the existing AsarNexus.NexusProbe ({role}) from the original session and retry.",
                            accessError?.Detail)
                        : accessError ?? new("DAEMON_UNREACHABLE", "The daemon control pipe did not become ready.");
                }
            }
            if (handshake is { } opened)
            {
                connection = new DuplexControlConnection(opened.Pipe);
                TaskCompletionSource monitor = new(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate)
                {
                    slot.Connection = connection;
                    slot.Monitor = monitor.Task;
                    slot.Revisions.Bind(opened.Initial.InstanceId);
                    ApplySnapshot(slot, opened.Initial.Agent, opened.Initial.Host);
                    SetLink(slot, ChannelLinkState.Connected);
                }
                _ = MonitorAsync(slot, connection, monitor);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            error = new("DAEMON_CONNECTION_FAILED", "The daemon control connection could not be opened.", ex.Message);
        }
        finally
        {
            launched?.Dispose();
            lock (gate)
            {
                if (ReferenceEquals(slot.ReconnectCts, reconnectCts))
                    slot.ReconnectCts = null;
                if (ReferenceEquals(slot.Connecting, attempt.Task))
                    slot.Connecting = null;
                if (connection is null)
                {
                    error ??= accessError;
                    SetLink(slot, error is null || reconnect ? ChannelLinkState.Detached : ChannelLinkState.Faulted, error);
                }
            }
            reconnectCts?.Dispose();
            attempt.TrySetResult(connection);
        }
        NotifyChanged();

        async Task<(NamedPipeClientStream Pipe, ControlPush Initial)?> TryOpenAsync()
        {
            var pipe = new NamedPipeClientStream(".", slot.Pipe, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            var keep = false;
            try
            {
                await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                using var firstFrame = CancellationTokenSource.CreateLinkedTokenSource(ct);
                firstFrame.CancelAfter(TimeSpan.FromSeconds(5));
                var (kind, payload) = await DuplexControlConnection.ReadFrameAsync(
                    pipe, new byte[DuplexFrameHeader.Size], firstFrame.Token).ConfigureAwait(false);
                if (kind != ControlFrameKind.Push)
                    throw new InvalidDataException("The daemon did not send an initial control snapshot.");
                var initial = DuplexControlProtocol.Decode(payload, Json.ControlPush);
                ValidatePush(slot.Role, initial);
                keep = true;
                return (pipe, initial);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            catch (IOException) when (!ct.IsCancellationRequested) { return null; }
            catch (UnauthorizedAccessException ex) when (!ct.IsCancellationRequested)
            {
                accessError = new("DAEMON_CONNECTION_FAILED", "The daemon control connection could not be opened.", ex.Message);
                return null;
            }
            finally
            {
                if (!keep)
                    await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task MonitorAsync(DaemonChannelSupervisor slot, DuplexControlConnection connection, TaskCompletionSource monitor)
    {
        ControlError? error = null;
        try
        {
            error = await connection.RunAsync(
                push =>
                {
                    ValidatePush(slot.Role, push);
                    ReceiveSnapshot(slot, connection, push.Agent, push.Host);
                    NotifyPushReceived(push);
                },
                reply => ReceiveSnapshot(slot, connection, reply.Agent, reply.Host)).ConfigureAwait(false);
        }
        finally
        {
            TaskCompletionSource<DuplexControlConnection?>? retry = null;
            CancellationTokenSource? reconnectCts = null;
            lock (gate)
            {
                if (slot.Connection == connection)
                {
                    slot.Connection = null;
                    var stopped = slot.Role == DaemonRole.Agent
                        ? workspace.Agent?.Phase == "Stopped"
                        : workspace.Host?.Phase == "Stopped";
                    if (disposeTask is null && !stopped)
                    {
                        retry = NewConnectionAttempt();
                        reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        slot.Connecting = retry.Task;
                        slot.IsLaunching = false;
                        slot.ReconnectCts = reconnectCts;
                        SetLink(slot, ChannelLinkState.Reconnecting, error);
                    }
                    else
                    {
                        SetLink(slot, ChannelLinkState.Detached);
                    }
                }
            }
            monitor.TrySetResult();
            NotifyChanged();
            if (retry is not null)
                await ConnectRoleAsync(slot, retry, launch: false, reconnect: true, reconnectCts).ConfigureAwait(false);
        }
    }

    private static void ValidatePush(DaemonRole role, ControlPush push)
    {
        var valid = role == DaemonRole.Agent
            ? push.Host is null && push.Agent is { } a && a.InstanceId == push.InstanceId && a.Revision == push.Revision
            : push.Agent is null && push.Host is { } h && h.InstanceId == push.InstanceId && h.Revision == push.Revision;
        if (!valid || string.IsNullOrEmpty(push.InstanceId) || push.Revision == 0)
            throw new InvalidDataException("Invalid daemon snapshot envelope.");
    }

    private void ReceiveSnapshot(DaemonChannelSupervisor slot, DuplexControlConnection connection, AgentSnapshot? a, HostSnapshot? h)
    {
        bool changed;
        lock (gate)
            changed = slot.Connection == connection && ApplySnapshot(slot, a, h);
        if (changed)
            NotifyChanged();
    }

    private void NotifyChanged()
    {
        var handlers = Changed;
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch (Exception) { }
        }
    }

    private void NotifyPushReceived(ControlPush push)
    {
        var handlers = PushReceived;
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<ControlPush>)handler)(push); }
            catch (Exception) { }
        }
    }

    private bool ApplySnapshot(DaemonChannelSupervisor slot, AgentSnapshot? a, HostSnapshot? h)
    {
        if (slot.Role == DaemonRole.Agent && a is not null && h is null && slot.Revisions.TryApply(a.InstanceId, a.Revision))
        {
            SetWorkspace(workspace with { Agent = a });
            return true;
        }
        if (slot.Role == DaemonRole.Host && h is not null && a is null && slot.Revisions.TryApply(h.InstanceId, h.Revision))
        {
            SetWorkspace(workspace with { Host = h });
            return true;
        }
        return false;
    }

    private void SetLink(DaemonChannelSupervisor slot, ChannelLinkState state, ControlError? error = null)
    {
        var next = slot.Role == DaemonRole.Agent ? workspace with { AgentLink = state } : workspace with { HostLink = state };
        slot.LastError = error;
        SetWorkspace(next with { BannerError = agent.LastError ?? host.LastError });
    }

    private void SetWorkspace(WorkspaceSnapshot next) => Volatile.Write(ref workspace, next with
    {
        HasInFlightCommand = inFlight > 0 ||
            (next.AgentLink == ChannelLinkState.Connected && next.Agent is { OperationActive: true } or { CleanupInProgress: true }) ||
            (next.HostLink == ChannelLinkState.Connected && next.Host is { OperationActive: true } or { CleanupInProgress: true })
    });

    private void MarkInFlight(int delta)
    {
        lock (gate)
        {
            inFlight += delta;
            SetWorkspace(workspace);
        }
        NotifyChanged();
    }

    private static ControlReply Unavailable(string id, ControlError? error) =>
        new(id, false, CommandOutcomeKind.Failed, Error: error ?? new("DAEMON_UNAVAILABLE", "The daemon is not connected."));

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? start = null;
        Task task;
        lock (gate)
        {
            if (disposeTask is null)
            {
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask = start.Task;
            }
            task = disposeTask;
        }
        if (start is not null)
            _ = DisposeCoreAsync(start);
        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource done)
    {
        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(CloseRoleAsync(agent), CloseRoleAsync(host)).ConfigureAwait(false);
            lifetime.Dispose();
            done.TrySetResult();
        }
        catch (Exception ex) { done.TrySetException(ex); }
    }

    private async Task CloseRoleAsync(DaemonChannelSupervisor slot)
    {
        Task<DuplexControlConnection?>? connecting;
        lock (gate) connecting = slot.Connecting;
        if (connecting is not null)
            await connecting.ConfigureAwait(false);

        DuplexControlConnection? connection;
        Task? monitor;
        lock (gate)
        {
            connection = slot.Connection;
            monitor = slot.Monitor;
        }
        connection?.Stop();
        if (monitor is not null)
            await monitor.ConfigureAwait(false);
    }

    private sealed class DaemonChannelSupervisor(DaemonRole role, string pipe)
    {
        public DaemonRole Role { get; } = role;
        public string Pipe { get; } = pipe;
        public SnapshotRevisionGuard Revisions { get; } = new();
        public DuplexControlConnection? Connection { get; set; }
        public Task<DuplexControlConnection?>? Connecting { get; set; }
        public CancellationTokenSource? ReconnectCts { get; set; }
        public Task? Monitor { get; set; }
        public bool IsLaunching { get; set; }
        public ControlError? LastError { get; set; }
    }
}
