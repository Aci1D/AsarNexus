using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;

namespace AsarNexus.ConversionWorker;

/// <summary>
/// Short-lived 8-byte <see cref="DuplexControlProtocol"/> named-pipe worker host.
/// Connects to <c>--job-pipe</c>, executes exactly ONE <see cref="WorkerJobRequest"/>,
/// streams <see cref="ConversionProgressFrame"/> pushes, listens concurrently for
/// <see cref="ControlFrameKind.Cancel"/> to abort locks within &lt;1s, writes the final
/// <see cref="WorkerJobReply"/>, flushes, and returns so the process exits immediately
/// and releases 100% of physical RAM.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WorkerPipeHost
{
    private static readonly WorkerJsonContext Json = WorkerJsonContext.Default;
    private const int ConnectTimeoutMs = 15_000;
    private const int ReplyWriteTimeoutMs = 5_000;

    public static async Task<int> RunAsync(
        string jobPipeName,
        WorkerExecutionContext context,
        int testDelayMs,
        CancellationToken processCt)
    {
        if (string.IsNullOrWhiteSpace(jobPipeName))
            throw new ArgumentException("Job pipe name is required.", nameof(jobPipeName));

        await using var pipe = new NamedPipeClientStream(
            ".",
            jobPipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(processCt))
        {
            connectCts.CancelAfter(ConnectTimeoutMs);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
        }

        var (kind, payload) = await ReadInitialFrameAsync(pipe, processCt).ConfigureAwait(false);
        if (kind != ControlFrameKind.Request)
            throw new InvalidDataException($"Expected initial Request frame on job pipe, got '{kind}'.");

        var request = DuplexControlProtocol.Decode(payload, Json.WorkerJobRequest);

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(processCt);
        using var cancelReaderCts = CancellationTokenSource.CreateLinkedTokenSource(processCt);
        using var progressWriterCts = CancellationTokenSource.CreateLinkedTokenSource(processCt);

        var progressChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

        const double ProgressThrottleMs = 100.0;
        var progressGate = new object();
        var hasEmittedProgress = false;
        var lastStage = string.Empty;
        var lastStageIndex = -1;
        var lastEmitTimestamp = 0L;
        var jobCompleted = 0;

        void EmitProgress(ConversionProgressFrame frame)
        {
            var now = Stopwatch.GetTimestamp();
            var isTerminal = (frame.Total > 0 && frame.Completed >= frame.Total) ||
                             frame.Fraction is >= 1.0;

            lock (progressGate)
            {
                var stageChanged = !hasEmittedProgress ||
                                   lastStageIndex != frame.StageIndex ||
                                   !string.Equals(lastStage, frame.Stage, StringComparison.Ordinal);
                if (!stageChanged && !isTerminal &&
                    Stopwatch.GetElapsedTime(lastEmitTimestamp, now).TotalMilliseconds < ProgressThrottleMs)
                {
                    return;
                }

                hasEmittedProgress = true;
                lastStage = frame.Stage;
                lastStageIndex = frame.StageIndex;
                lastEmitTimestamp = now;
            }

            try
            {
                var encoded = DuplexControlProtocol.Encode(ControlFrameKind.Push, frame, Json.ConversionProgressFrame);
                progressChannel.Writer.TryWrite(encoded);
            }
            catch (InvalidDataException)
            {
                // Drop oversized advisory progress frame rather than failing the job.
            }
        }

        var writerTask = RunProgressWriterAsync(
            pipe, progressChannel.Reader, jobCts, () => Volatile.Read(ref jobCompleted) != 0, progressWriterCts.Token);
        var cancelReaderTask = RunCancelListenerAsync(pipe, request.JobId, jobCts, cancelReaderCts.Token);

        WorkerJobReply reply;
        try
        {
            if (testDelayMs > 0)
            {
                EmitProgress(new ConversionProgressFrame(
                    JobId: request.JobId,
                    Stage: "waiting",
                    StageIndex: 0,
                    StageCount: 1,
                    Completed: 0,
                    Total: testDelayMs,
                    Fraction: 0.0,
                    Message: "Waiting before job execution"));
                await Task.Delay(testDelayMs, jobCts.Token).ConfigureAwait(false);
            }

            reply = await WorkerJobExecutor.ExecuteAsync(request, context, EmitProgress, jobCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            reply = new WorkerJobReply(
                JobId: string.IsNullOrWhiteSpace(request.JobId) ? "unknown" : request.JobId,
                Ok: false,
                Cancelled: true,
                Error: new ControlError("OPERATION_CANCELLED", "The worker job was cancelled."),
                Message: "The worker job was cancelled.");
        }

        Volatile.Write(ref jobCompleted, 1);
        progressChannel.Writer.TryComplete();
        progressWriterCts.CancelAfter(ReplyWriteTimeoutMs);
        var progressDrained = await writerTask.ConfigureAwait(false);

        await cancelReaderCts.CancelAsync().ConfigureAwait(false);
        await cancelReaderTask.ConfigureAwait(false);

        if (!progressDrained || !pipe.IsConnected)
        {
            Console.Error.WriteLine("WORKER_REPLY_UNDELIVERED: Job pipe stalled or closed before terminal reply could be sent.");
            return 1;
        }

        var replyFrame = DuplexControlProtocol.Encode(ControlFrameKind.Reply, reply, Json.WorkerJobReply);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(processCt);
        writeCts.CancelAfter(ReplyWriteTimeoutMs);
        try
        {
            await pipe.WriteAsync(replyFrame, writeCts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"WORKER_REPLY_UNDELIVERED: Failed to deliver terminal reply: {ex.Message}");
            return 1;
        }
    }

    private static async Task<bool> RunProgressWriterAsync(
        NamedPipeClientStream pipe,
        ChannelReader<byte[]> reader,
        CancellationTokenSource jobCts,
        Func<bool> isJobCompleted,
        CancellationToken writerCt)
    {
        try
        {
            while (await reader.WaitToReadAsync(writerCt).ConfigureAwait(false))
            {
                byte[]? frame = null;
                while (reader.TryRead(out var next))
                {
                    frame = next;
                    if (!isJobCompleted())
                        break;
                }

                if (frame is null)
                    continue;
                if (!pipe.IsConnected)
                    return false;
                await pipe.WriteAsync(frame, writerCt).ConfigureAwait(false);
            }

            return true;
        }
        catch (IOException)
        {
            // Pipe disconnected by parent; abort the active job promptly.
            TryCancel(jobCts);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static async Task RunCancelListenerAsync(
        NamedPipeClientStream pipe,
        string activeJobId,
        CancellationTokenSource jobCts,
        CancellationToken ct)
    {
        var headerBytes = new byte[DuplexFrameHeader.Size];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var first = await pipe.ReadAsync(headerBytes.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (first == 0)
                {
                    // Clean EOF while job is running means the parent disappeared.
                    TryCancel(jobCts);
                    return;
                }

                await pipe.ReadExactlyAsync(headerBytes.AsMemory(1), ct).ConfigureAwait(false);
                var header = DuplexFrameHeader.Parse(headerBytes);
                var payload = new byte[header.PayloadLength];
                await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);

                if (header.Kind != ControlFrameKind.Cancel)
                    continue;

                var cancel = DuplexControlProtocol.Decode(payload, Json.WorkerCancelFrame);
                if (string.IsNullOrWhiteSpace(cancel.JobId) ||
                    string.Equals(cancel.JobId, activeJobId, StringComparison.Ordinal))
                {
                    TryCancel(jobCts);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            TryCancel(jobCts);
        }
    }

    private static async Task<(ControlFrameKind Kind, byte[] Payload)> ReadInitialFrameAsync(
        Stream stream,
        CancellationToken ct)
    {
        var headerBytes = new byte[DuplexFrameHeader.Size];
        try { await stream.ReadExactlyAsync(headerBytes, ct).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new IOException("Job pipe closed before sending WorkerJobRequest.", ex); }

        var header = DuplexFrameHeader.Parse(headerBytes);
        var payload = new byte[header.PayloadLength];
        try { await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new IOException("Job pipe closed mid-request.", ex); }

        return (header.Kind, payload);
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
