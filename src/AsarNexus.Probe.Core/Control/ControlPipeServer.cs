using System.IO.Pipes;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;

namespace AsarNexus.Probe.Core.Control;

public sealed class ControlPipeServer(string pipeName, ControlActor actor)
{
    private static readonly ControlJsonContext Json = ControlJsonContext.Default;

    public async Task ServeAsync(CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clients = new HashSet<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var listener = new NamedPipeServerStream(pipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await listener.WaitForConnectionAsync(stopping.Token).ConfigureAwait(false); }
                catch
                {
                    await listener.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                foreach (var finished in clients.Where(task => task.IsCompleted).ToArray())
                {
                    try { await finished.ConfigureAwait(false); }
                    catch { }
                    clients.Remove(finished);
                }
                clients.Add(ServeConnectionAsync(listener, stopping));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(clients).ConfigureAwait(false); }
            catch { }
        }
    }

    internal async Task ServeConnectionAsync(Stream pipe, CancellationTokenSource stopping)
    {
        await using var ownership = pipe;
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        var ct = disconnected.Token;
        var pushChannel = Channel.CreateBounded<OutboundPush>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        var replyChannel = Channel.CreateBounded<OutboundReply>(new BoundedChannelOptions(128)
        {
            SingleReader = true
        });
        var wakeup = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        long outboundSeq = 0;
        var connectionId = Guid.NewGuid();
        var responses = new HashSet<Task>();
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnSnapshot(ControlPush push)
        {
            pushChannel.Writer.TryWrite(new OutboundPush(Interlocked.Increment(ref outboundSeq), push));
            wakeup.Writer.TryWrite(0);
        }

        // Reserve the first frame before acquiring the live subscription. Re-read
        // after subscribing to close the gap between the snapshot and subscription.
        var initial = actor.Snapshot;
        OnSnapshot(initial);
        actor.SnapshotChanged += OnSnapshot;
        var latest = actor.Snapshot;
        if (latest.Revision != initial.Revision)
            OnSnapshot(latest);

        var writer = WriteAsync();
        var reader = ReadAsync();
        try
        {
            var finished = await Task.WhenAny(reader, writer, abort.Task).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            actor.SnapshotChanged -= OnSnapshot;
            await disconnected.CancelAsync().ConfigureAwait(false);
            pushChannel.Writer.TryComplete();
            replyChannel.Writer.TryComplete();
            wakeup.Writer.TryComplete();
            try { await Task.WhenAll(reader, writer).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            await Task.WhenAll(responses).ConfigureAwait(false);
        }

        async Task ReadAsync()
        {
            var headerBytes = new byte[DuplexFrameHeader.Size];
            while (!ct.IsCancellationRequested)
            {
                var first = await pipe.ReadAsync(headerBytes.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (first == 0)
                    return;
                try { await pipe.ReadExactlyAsync(headerBytes.AsMemory(1), ct).ConfigureAwait(false); }
                catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated control frame header.", ex); }
                var header = DuplexFrameHeader.Parse(headerBytes);
                if (header.Kind is not (ControlFrameKind.Request or ControlFrameKind.Cancel))
                    throw new InvalidDataException("Unexpected frame kind from the control client.");

                var payload = new byte[header.PayloadLength];
                await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);

                foreach (var finished in responses.Where(task => task.IsCompleted).ToArray())
                {
                    await finished.ConfigureAwait(false);
                    responses.Remove(finished);
                }
                if (responses.Count >= 64)
                    throw new IOException("The control client exceeded its outstanding request budget.");

                if (header.Kind == ControlFrameKind.Cancel)
                {
                    var cancel = DuplexControlProtocol.Decode(payload, Json.ControlCancel);
                    responses.Add(QueueReplyAsync(actor.CancelAsync(connectionId, cancel), isShutdown: false));
                }
                else
                {
                    var request = DuplexControlProtocol.Decode(payload, Json.ControlRequest);
                    responses.Add(QueueReplyAsync(actor.RequestAsync(connectionId, request), request.Command == ControlCommands.Shutdown));
                }
            }
        }

        async Task QueueReplyAsync(Task<ControlReply> pending, bool isShutdown)
        {
            ControlReply reply;
            try
            {
                reply = await pending.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (isShutdown)
                {
                    _ = pending.ContinueWith(
                        static (t, state) =>
                        {
                            if (t.IsFaulted)
                            {
                                _ = t.Exception;
                                return;
                            }

                            if (t.IsCompletedSuccessfully && t.Result.Ok)
                                TryCancel((CancellationTokenSource)state!);
                        },
                        stopping,
                        CancellationToken.None,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default);
                }
                else
                {
                    _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }

                return;
            }

            var stop = isShutdown && reply.Ok;
            var written = stop ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            try
            {
                if (!replyChannel.Writer.TryWrite(new OutboundReply(Interlocked.Increment(ref outboundSeq), reply, written)))
                    abort.TrySetResult();
                else
                {
                    wakeup.Writer.TryWrite(0);
                    if (written is not null)
                        await written.Task.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (TimeoutException) when (stop) { /* The actor already applied shutdown. */ }
            finally
            {
                if (stop)
                    await stopping.CancelAsync().ConfigureAwait(false);
            }
        }

        async Task WriteAsync()
        {
            var initialSent = false;
            while (await wakeup.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (wakeup.Reader.TryRead(out _)) { }

                while (true)
                {
                    if (!initialSent && pushChannel.Reader.TryRead(out var firstPush))
                    {
                        initialSent = true;
                        await WritePushAsync(firstPush.Push).ConfigureAwait(false);
                        continue;
                    }

                    if (replyChannel.Reader.TryPeek(out var nextReply))
                    {
                        if (nextReply.Written is not null &&
                            pushChannel.Reader.TryPeek(out var priorPush) &&
                            priorPush.Seq < nextReply.Seq &&
                            pushChannel.Reader.TryRead(out var drainedPush))
                        {
                            await WritePushAsync(drainedPush.Push).ConfigureAwait(false);
                            continue;
                        }

                        if (replyChannel.Reader.TryRead(out var reply))
                        {
                            await WriteReplyAsync(reply).ConfigureAwait(false);
                            continue;
                        }
                    }

                    if (pushChannel.Reader.TryRead(out var nextPush))
                    {
                        initialSent = true;
                        await WritePushAsync(nextPush.Push).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }
            }
        }

        async Task WritePushAsync(ControlPush push)
        {
            var frame = DuplexControlProtocol.Encode(ControlFrameKind.Push, push, Json.ControlPush);
            await pipe.WriteAsync(frame, ct).ConfigureAwait(false);
        }

        async Task WriteReplyAsync(OutboundReply item)
        {
            var frame = DuplexControlProtocol.Encode(ControlFrameKind.Reply, item.Reply, Json.ControlReply);
            await pipe.WriteAsync(frame, ct).ConfigureAwait(false);
            if (item.Written is { } written)
            {
                await pipe.FlushAsync(ct).ConfigureAwait(false);
                written.TrySetResult();
            }
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            if (!cts.IsCancellationRequested)
                cts.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    private readonly record struct OutboundPush(long Seq, ControlPush Push);
    private readonly record struct OutboundReply(long Seq, ControlReply Reply, TaskCompletionSource? Written);
}
