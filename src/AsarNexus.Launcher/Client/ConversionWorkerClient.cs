using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using AsarNexus.Contracts.Control;
using AsarNexus.Diagnostics;

namespace AsarNexus.Launcher.Client;

/// <summary>
/// Short-lived 8-byte <see cref="DuplexControlProtocol"/> parent-side job client for
/// <c>AsarNexus.ConversionWorker.exe --job-pipe &lt;pipeName&gt;</c>.
/// Spawns the worker on demand, streams <see cref="ConversionProgressFrame"/> pushes,
/// forwards <see cref="ControlFrameKind.Cancel"/> frames cleanly, and ensures the worker exits
/// promptly after completion or cancellation so zero converter RAM stays resident.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ConversionWorkerClient : IConversionWorkerClient
{
    private static readonly WorkerJsonContext Json = WorkerJsonContext.Default;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CancelGraceTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitWaitTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ForcedExitTimeout = TimeSpan.FromSeconds(2);

    private readonly string? configuredWorkerPath;
    private readonly string? defaultAgentPipeName;
    private readonly string? defaultProbePath;
    private readonly string? defaultInjectorDirectory;
    private readonly Lock sync = new();

    private ActiveWorkerSession? activeSession;
    private bool disposed;

    public ConversionWorkerClient(
        string? workerExecutablePath = null,
        string? agentPipeName = null,
        string? probePath = null,
        string? injectorDirectory = null)
    {
        configuredWorkerPath = workerExecutablePath;
        defaultAgentPipeName = agentPipeName;
        defaultProbePath = probePath;
        defaultInjectorDirectory = injectorDirectory;
    }

    public bool IsRunning
    {
        get
        {
            lock (sync)
                return activeSession is not null;
        }
    }

    public string? ActiveJobId
    {
        get
        {
            lock (sync)
                return activeSession?.JobId;
        }
    }

    public event Action<ConversionProgressFrame>? ProgressReceived;

    public event Action<bool>? RunningChanged;

    internal RollingDiagnosticLog? DiagnosticLog { private get; init; }

    public async Task<WorkerJobReply> RunJobAsync(
        WorkerJobRequest request,
        Action<ConversionProgressFrame>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var jobId = string.IsNullOrWhiteSpace(request.JobId)
            ? $"job-{Guid.NewGuid():N}"
            : request.JobId;
        var effectiveRequest = request.JobId == jobId ? request : request with { JobId = jobId };

        var workerPath = ResolveWorkerExecutablePath();
        if (workerPath is null || !File.Exists(workerPath))
        {
            return FailureReply(
                jobId,
                "WORKER_NOT_FOUND",
                "AsarNexus.ConversionWorker.exe was not found.",
                workerPath ?? configuredWorkerPath ?? AppContext.BaseDirectory);
        }

        var pipeName = PipeNames.ForWorker(Guid.NewGuid());
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var session = new ActiveWorkerSession(jobId, server);
        lock (sync)
        {
            if (disposed)
                return FailureReply(jobId, "WORKER_DISPOSED", "Conversion worker client has been disposed.");
            if (activeSession is not null)
                return FailureReply(jobId, "WORKER_BUSY", "Another conversion worker job is already running.");
            activeSession = session;
        }

        Process? process = null;
        Task<string>? stdErrTask = null;
        Task<string>? stdOutTask = null;

        try
        {
            NotifyRunningChanged(true);
            if (session.CancelRequested || ct.IsCancellationRequested)
                return FailureReply(jobId, "OPERATION_CANCELLED", "The worker job was cancelled before starting.", cancelled: true);

            process = StartWorkerProcess(workerPath, pipeName, effectiveRequest);
            var workerExited = session.AttachProcess(process);
            stdOutTask = DrainOutputAsync(process.StandardOutput, "stdout", jobId, retainErrorTail: false);
            stdErrTask = DrainOutputAsync(process.StandardError, "stderr", jobId, retainErrorTail: true);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, session.CancelToken);
            connectCts.CancelAfter(ConnectTimeout);

            var connected = await WaitForWorkerConnectionAsync(server, workerExited, connectCts.Token).ConfigureAwait(false);
            connectCts.Cancel();
            if (!connected)
            {
                var wasCancelled = ct.IsCancellationRequested || session.CancelRequested;
                var errOutput = await SafeReadAsync(stdErrTask).ConfigureAwait(false);
                var exitDetail = process.HasExited
                    ? string.Create(CultureInfo.InvariantCulture, $"ExitCode={process.ExitCode}")
                    : "ConnectTimeout";
                return FailureReply(
                    jobId,
                    wasCancelled ? "OPERATION_CANCELLED" : "WORKER_START_FAILED",
                    wasCancelled
                        ? "The worker job was cancelled before connecting."
                        : "The conversion worker exited or timed out before connecting to the job pipe.",
                    string.IsNullOrWhiteSpace(errOutput) ? exitDetail : $"{exitDetail}; {errOutput.Trim()}",
                    cancelled: wasCancelled);
            }

            if (session.CancelRequested || ct.IsCancellationRequested)
            {
                return FailureReply(jobId, "OPERATION_CANCELLED", "The worker job was cancelled.", cancelled: true);
            }

            // Send initial 8-byte duplex WorkerJobRequest frame.
            var requestFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, effectiveRequest, Json.WorkerJobRequest);
            await session.WriteFrameAsync(requestFrame, ct).ConfigureAwait(false);

            // When caller cancels ct or invokes CancelActiveJobAsync, send an 8-byte Cancel frame
            // so the worker can release file/runtime locks cleanly within <1s and emit its cancelled reply.
            using var readAbortCts = new CancellationTokenSource();
            session.AttachReadAbort(readAbortCts);
            using var cancelRegistration = ct.Register(() => _ = session.CancelWithGraceAsync("caller-cancelled"));

            var headerBuffer = new byte[DuplexFrameHeader.Size];
            WorkerJobReply? reply = null;

            while (reply is null)
            {
                var (kind, payload) = await DuplexControlConnection.ReadFrameAsync(server, headerBuffer, readAbortCts.Token)
                    .ConfigureAwait(false);

                switch (kind)
                {
                    case ControlFrameKind.Push:
                        var frame = DuplexControlProtocol.Decode(payload, Json.ConversionProgressFrame);
                        onProgress?.Invoke(frame);
                        ProgressReceived?.Invoke(frame);
                        break;

                    case ControlFrameKind.Reply:
                        reply = DuplexControlProtocol.Decode(payload, Json.WorkerJobReply);
                        break;

                    default:
                        throw new InvalidDataException($"Unexpected duplex frame kind '{kind}' from conversion worker.");
                }
            }

            if (reply.Error is { } error)
                DiagnosticLog?.WriteError(error, jobId);
            return reply;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || session.CancelRequested)
        {
            return FailureReply(jobId, "OPERATION_CANCELLED", "The worker job was cancelled.", cancelled: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            var errOutput = await SafeReadAsync(stdErrTask).ConfigureAwait(false);
            var detail = string.IsNullOrWhiteSpace(errOutput) ? ex.Message : $"{ex.Message}; {errOutput.Trim()}";
            return FailureReply(
                jobId,
                session.CancelRequested ? "OPERATION_CANCELLED" : "WORKER_IO_FAILED",
                session.CancelRequested
                    ? "The worker job was cancelled."
                    : "Communication with the conversion worker failed.",
                detail,
                cancelled: session.CancelRequested);
        }
        finally
        {
            session.SignalStartupFinished();
            var exited = await session.EnsureWorkerExitedAsync(CancellationToken.None).ConfigureAwait(false);
            _ = await SafeReadAsync(stdOutTask).ConfigureAwait(false);
            _ = await SafeReadAsync(stdErrTask).ConfigureAwait(false);
            if (exited)
                ReleaseSession(session, process);
            else if (process is not null)
                _ = ReleaseOnExitAsync(session, process);
        }
    }

    private async Task ReleaseOnExitAsync(ActiveWorkerSession session, Process process)
    {
        try
        {
            await session.WaitForExitAsync().ConfigureAwait(false);
            ReleaseSession(session, process);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Keep the active slot if the exit signal cannot be observed.
        }
    }

    private void ReleaseSession(ActiveWorkerSession session, Process? process)
    {
        process?.Dispose();
        lock (sync)
            activeSession = null;
        session.Dispose();
        NotifyRunningChanged(false);
    }

    private void NotifyRunningChanged(bool running)
    {
        var handlers = RunningChanged;
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<bool>)handler)(running); }
            catch (Exception) { }
        }
    }

    public async Task<bool> CancelActiveJobAsync(string? reason = null, CancellationToken ct = default)
    {
        ActiveWorkerSession? session;
        lock (sync)
            session = activeSession;

        if (session is null)
            return false;

        return await session.CancelWithGraceAsync(reason, ct).ConfigureAwait(false);
    }

    public async Task<bool> StopActiveWorkerAsync(string? reason, CancellationToken ct)
    {
        ActiveWorkerSession? session;
        lock (sync)
            session = activeSession;
        if (session is null)
            return true;

        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stopCts.CancelAfter(CancelGraceTimeout + ExitWaitTimeout + ForcedExitTimeout);
        try
        {
            await session.CancelWithGraceAsync(reason, stopCts.Token).ConfigureAwait(false);
            return await session.EnsureWorkerExitedAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
        }

        await StopActiveWorkerAsync("launcher-disposing", CancellationToken.None).ConfigureAwait(false);
    }

    public string? ResolveWorkerExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(configuredWorkerPath))
            return configuredWorkerPath;

        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        string[] directCandidates =
        [
            Path.Combine(baseDir.FullName, "bin", "AsarNexus.ConversionWorker.exe"),
            Path.Combine(baseDir.FullName, "AsarNexus.ConversionWorker.exe"),
        ];
        foreach (var candidate in directCandidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        // Staging layout: artifacts/aot/launcher -> artifacts/aot/worker/AsarNexus.ConversionWorker.exe
        if (baseDir.Name.Equals("launcher", StringComparison.OrdinalIgnoreCase) &&
            baseDir.Parent is { Name: "aot" } aotDir)
        {
            var staged = Path.Combine(aotDir.FullName, "worker", "AsarNexus.ConversionWorker.exe");
            if (File.Exists(staged))
                return staged;
        }

        // Dev tree walk-up to AsarNexus.slnx
        for (var dir = baseDir; dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "AsarNexus.slnx")))
                continue;

            string[] repoCandidates =
            [
                Path.Combine(dir.FullName, "artifacts", "aot", "worker", "AsarNexus.ConversionWorker.exe"),
                Path.Combine(dir.FullName, "artifacts", "dist", "AsarNexus", "bin", "AsarNexus.ConversionWorker.exe"),
                Path.Combine(dir.FullName, "src", "AsarNexus.ConversionWorker", "bin", "Release", "net10.0", "win-x64", "AsarNexus.ConversionWorker.exe"),
                Path.Combine(dir.FullName, "src", "AsarNexus.ConversionWorker", "bin", "Release", "net10.0", "AsarNexus.ConversionWorker.exe"),
            ];
            foreach (var candidate in repoCandidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            break;
        }

        return directCandidates[0];
    }

    private Process StartWorkerProcess(string workerPath, string pipeName, WorkerJobRequest request)
    {
        var psi = new ProcessStartInfo(workerPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("--job-pipe");
        psi.ArgumentList.Add(pipeName);

        var agentPipe = request.ConvertPc?.AgentPipeName ?? defaultAgentPipeName;
        if (!string.IsNullOrWhiteSpace(agentPipe))
        {
            psi.ArgumentList.Add("--agent-pipe");
            psi.ArgumentList.Add(agentPipe);
        }

        var injectorDir = request.ConvertPc?.InjectorDirectory ?? defaultInjectorDirectory;
        if (!string.IsNullOrWhiteSpace(injectorDir))
        {
            psi.ArgumentList.Add("--injector-dir");
            psi.ArgumentList.Add(injectorDir);
        }

        if (!string.IsNullOrWhiteSpace(defaultProbePath) && File.Exists(defaultProbePath))
        {
            psi.ArgumentList.Add("--probe-exe");
            psi.ArgumentList.Add(defaultProbePath);
        }

        return Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch worker process '{workerPath}'.");
    }

    private static async Task<bool> WaitForWorkerConnectionAsync(
        NamedPipeServerStream server,
        Task exitTask,
        CancellationToken ct)
    {
        var connectTask = server.WaitForConnectionAsync(ct);
        try
        {
            var finished = await Task.WhenAny(connectTask, exitTask).ConfigureAwait(false);
            if (ReferenceEquals(finished, connectTask))
            {
                await connectTask.ConfigureAwait(false);
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<string> SafeReadAsync(Task<string>? task)
    {
        if (task is null)
            return string.Empty;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    internal async Task<string> DrainOutputAsync(StreamReader reader, string stream, string jobId, bool retainErrorTail)
    {
        const int maxErrorTail = 32 * 1024;
        var maxLineTail = maxErrorTail - Environment.NewLine.Length;
        var errorTail = retainErrorTail ? new StringBuilder() : null;
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                DiagnosticLog?.WriteConsoleLine(stream, line, jobId);
                if (errorTail is null)
                    continue;

                var lineTail = line.AsSpan(Math.Max(0, line.Length - maxLineTail));
                var countToRemove = errorTail.Length + lineTail.Length - maxLineTail;
                if (countToRemove > 0)
                    errorTail.Remove(0, countToRemove);
                errorTail.Append(lineTail).AppendLine();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            DiagnosticLog?.WriteError(new("WORKER_CONSOLE_READ_FAILED", ex.Message), jobId);
        }
        return errorTail?.ToString() ?? string.Empty;
    }

    private WorkerJobReply FailureReply(
        string jobId,
        string code,
        string message,
        string? detail = null,
        bool cancelled = false)
    {
        var error = new ControlError(code, message, detail);
        DiagnosticLog?.WriteError(error, jobId);
        return new(
            JobId: jobId,
            Ok: false,
            Cancelled: cancelled,
            Error: error,
            Message: message);
    }

    private sealed class ActiveWorkerSession(string jobId, NamedPipeServerStream pipe) : IDisposable
    {
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private readonly SemaphoreSlim exitGate = new(1, 1);
        private readonly CancellationTokenSource sessionCancelCts = new();
        private readonly TaskCompletionSource<(Process Process, Task Exited)?> startup =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? readAbortCts;
        private int cancelRequested;
        private int cancelSent;
        private int graceScheduled;
        private bool disposed;

        public string JobId { get; } = jobId;
        public bool CancelRequested => Volatile.Read(ref cancelRequested) != 0;
        public CancellationToken CancelToken => sessionCancelCts.Token;

        public Task AttachProcess(Process process)
        {
            var exited = process.WaitForExitAsync();
            startup.SetResult((process, exited));
            return exited;
        }

        public void SignalStartupFinished() => startup.TrySetResult(null);

        public async Task WaitForExitAsync()
        {
            var worker = await startup.Task.ConfigureAwait(false);
            if (worker is { } active)
                await active.Exited.ConfigureAwait(false);
        }

        public async Task<bool> EnsureWorkerExitedAsync(CancellationToken ct)
        {
            var worker = await startup.Task.WaitAsync(ct).ConfigureAwait(false);
            if (worker is not { } active)
                return true;

            await exitGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                try
                {
                    await active.Exited.WaitAsync(ExitWaitTimeout, ct).ConfigureAwait(false);
                    return true;
                }
                catch (TimeoutException) { }

                try { active.Process.Kill(entireProcessTree: false); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
                {
                    // Even a failed tree kill may have terminated the worker.
                }

                await active.Exited.WaitAsync(ForcedExitTimeout, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or Win32Exception)
            {
                return active.Exited.IsCompletedSuccessfully;
            }
            finally
            {
                exitGate.Release();
            }
        }

        public void AttachReadAbort(CancellationTokenSource abortCts)
        {
            Volatile.Write(ref readAbortCts, abortCts);
            if (CancelRequested)
                ScheduleGraceAbort(abortCts);
        }

        public async Task WriteFrameAsync(byte[] frame, CancellationToken ct)
        {
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (disposed || !pipe.IsConnected)
                    throw new IOException("Worker job pipe is no longer connected.");
                await pipe.WriteAsync(frame, ct).ConfigureAwait(false);
                await pipe.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }

        public async Task<bool> CancelWithGraceAsync(string? reason, CancellationToken ct = default)
        {
            SignalCancelRequested();
            var sent = await TrySendCancelAsync(reason, ct).ConfigureAwait(false);
            ScheduleGraceAbort(Volatile.Read(ref readAbortCts));
            return sent;
        }

        public async Task<bool> TrySendCancelAsync(string? reason, CancellationToken ct)
        {
            SignalCancelRequested();
            if (Volatile.Read(ref cancelSent) != 0)
                return true;

            try
            {
                var frame = DuplexControlProtocol.Encode(
                    ControlFrameKind.Cancel,
                    new WorkerCancelFrame(JobId, reason),
                    Json.WorkerCancelFrame);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(CancelGraceTimeout);
                await WriteFrameAsync(frame, timeoutCts.Token).ConfigureAwait(false);
                Volatile.Write(ref cancelSent, 1);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                return false;
            }
        }

        private void SignalCancelRequested()
        {
            Volatile.Write(ref cancelRequested, 1);
            try { sessionCancelCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void ScheduleGraceAbort(CancellationTokenSource? abortCts)
        {
            if (abortCts is null || Interlocked.Exchange(ref graceScheduled, 1) != 0)
                return;

            try { abortCts.CancelAfter(CancelGraceTimeout); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            disposed = true;
            try { sessionCancelCts.Cancel(); }
            catch (ObjectDisposedException) { }
            sessionCancelCts.Dispose();
            writeGate.Dispose();
        }
    }
}
