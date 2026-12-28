using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;

namespace AsarNexus.Launcher.Client;

internal sealed class DuplexControlConnection(NamedPipeClientStream pipe)
{
    private static readonly ControlJsonContext Json = ControlJsonContext.Default;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ControlReply>> requests = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ControlReply>> cancels = new();
    private readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true
    });
    private readonly TaskCompletionSource stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<ControlReply> SendAsync(ControlRequest request, CancellationToken ct) =>
        EnqueueAsync(request.RequestId,
            DuplexControlProtocol.Encode(ControlFrameKind.Request, request, Json.ControlRequest),
            requests, ct);

    public async Task<ControlReply> CancelAsync(string targetRequestId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetRequestId) || targetRequestId.Length > 128)
            throw new ArgumentException("A unique, bounded request ID is required.", nameof(targetRequestId));

        var candidate = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = cancels.GetOrAdd(targetRequestId, candidate);
        if (ReferenceEquals(response, candidate))
        {
            try
            {
                var frame = DuplexControlProtocol.Encode(ControlFrameKind.Cancel, new ControlCancel(targetRequestId), Json.ControlCancel);
                await outbound.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException ex)
            {
                cancels.TryRemove(new(targetRequestId, response));
                response.TrySetException(new IOException("The backend control connection has closed.", ex));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancels.TryRemove(new(targetRequestId, response));
                response.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                cancels.TryRemove(new(targetRequestId, response));
                response.TrySetException(ex);
            }
        }

        return await response.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<ControlReply> EnqueueAsync(string id, byte[] frame,
        ConcurrentDictionary<string, TaskCompletionSource<ControlReply>> pending, CancellationToken ct)
    {
        var response = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !pending.TryAdd(id, response))
            throw new ArgumentException("A unique, bounded request ID is required.", nameof(id));

        try { await outbound.Writer.WriteAsync(frame, ct).ConfigureAwait(false); }
        catch (ChannelClosedException ex)
        {
            pending.TryRemove(id, out _);
            throw new IOException("The backend control connection has closed.", ex);
        }
        catch
        {
            pending.TryRemove(id, out _);
            throw;
        }
        // Keep the correlation registered even if the caller stops waiting.
        return await response.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void Stop() => stopRequested.TrySetResult();

    public async Task<ControlError?> RunAsync(Action<ControlPush> onPush, Action<ControlReply> onReply)
    {
        using var stopping = new CancellationTokenSource();
        var ct = stopping.Token;
        var reader = ReadPumpAsync(onPush, onReply, ct);
        var writer = WritePumpAsync(ct);
        ControlError? error = null;
        try
        {
            var finished = await Task.WhenAny(reader, writer, stopRequested.Task).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            error = new("CONTROL_CONNECTION_LOST", "The backend control connection closed.", ex.Message);
        }
        finally
        {
            outbound.Writer.TryComplete();
            try
            {
                await stopping.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(reader, writer).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { }
            }
            finally
            {
                var closed = new IOException("The backend control connection has closed.");
                foreach (var pending in new[] { requests, cancels })
                    foreach (var id in pending.Keys)
                        if (pending.TryRemove(id, out var completion))
                            completion.TrySetException(closed);
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
        return error;
    }

    private async Task ReadPumpAsync(Action<ControlPush> onPush, Action<ControlReply> onReply, CancellationToken ct)
    {
        var header = new byte[DuplexFrameHeader.Size];
        while (true)
        {
            var (kind, payload) = await ReadFrameAsync(pipe, header, ct).ConfigureAwait(false);
            if (kind == ControlFrameKind.Push)
            {
                onPush(DuplexControlProtocol.Decode(payload, Json.ControlPush));
                continue;
            }
            if (kind != ControlFrameKind.Reply)
                throw new InvalidDataException("Unexpected frame kind from the daemon.");

            var reply = DuplexControlProtocol.Decode(payload, Json.ControlReply);
            if (reply.ProtocolVersion != DuplexControlProtocol.Version || string.IsNullOrEmpty(reply.RequestId))
                throw new InvalidDataException("Invalid control reply envelope.");

            var isCancel = reply.Outcome == CommandOutcomeKind.CancelAccepted ||
                reply.Error?.Code.StartsWith("CANCEL_", StringComparison.Ordinal) == true;
            var pending = isCancel ? cancels : requests;
            if (!pending.TryRemove(reply.RequestId, out var completion))
                throw new InvalidDataException("Uncorrelated control reply.");
            try
            {
                onReply(reply);
                completion.TrySetResult(reply);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
                throw;
            }
        }
    }

    private async Task WritePumpAsync(CancellationToken ct)
    {
        await foreach (var frame in outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            await pipe.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    public static async Task<(ControlFrameKind Kind, byte[] Payload)> ReadFrameAsync(
        Stream stream, byte[] headerBytes, CancellationToken ct)
    {
        try { await stream.ReadExactlyAsync(headerBytes, ct).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new IOException("The control pipe ended while reading a frame header.", ex); }
        var header = DuplexFrameHeader.Parse(headerBytes);
        var payload = new byte[header.PayloadLength];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (header.Kind, payload);
    }
}
