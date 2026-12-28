using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Saves;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Host;

/// <summary>
/// Server-side bridge owning the independent LocalDS native pipes:
/// <list type="number">
///   <item><c>asarnexus-ds-&lt;pid&gt;-&lt;creation&gt;</c> (508B <c>DSR1</c> reader + 80B <c>DSC1 v2</c> writer)</item>
///   <item><c>asarnexus-ds-platform-&lt;pid&gt;-&lt;creation&gt;</c> (96B <c>DPC1 v4</c> + 356B Expectation + bodies -&gt; 96B <c>DPA1 v4</c>)</item>
///   <item><c>asarnexus-ds-tms-&lt;pid&gt;-&lt;creation&gt;</c> (4-instance concurrent <c>DTMS</c>/<c>DTMR</c> bridge to <see cref="TmsStore"/>)</item>
///   <item><c>asarnexus-ds-state-&lt;pid&gt;-&lt;creation&gt;</c> (inbound <c>DSU1</c> events)</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DsPipeBridge : IAsyncDisposable
{
    public const int TmsWorkerConcurrency = 4;
    public static readonly TimeSpan DefaultReportFrameTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultControlWriteTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultPlatformExchangeTimeout = TimeSpan.FromSeconds(5);

    private readonly int pid;
    private readonly ulong creation;
    private readonly bool uwpAcl;
    private readonly TmsStore tmsStore;
    internal DsStartupCheckpoint? StartupCheckpoint { get; }
    private readonly Func<DsReportFrame, CancellationToken, ValueTask> onReportAsync;
    private readonly Func<DsStateEventFrame, CancellationToken, ValueTask>? onStateAsync;
    private readonly Action<Exception> onReportFault;
    private readonly Action<CoopTmsBlobMetadata>? onHostTmsCommitted;
    private readonly TimeSpan reportFrameTimeout;
    private bool externalWin32LowIntegrity;
    private readonly Func<string, int, bool, NamedPipeServerStream>? pipeFactory;
    private readonly Action<string, int>? onBeforeStartStage;

    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim controlWriteGate = new(1, 1);
    private readonly SemaphoreSlim platformGate = new(1, 1);
    private readonly List<Task> tmsWorkers = new(TmsWorkerConcurrency);

    private NamedPipeServerStream? reportPipe;
    private NamedPipeServerStream? platformPipe;
    private NamedPipeServerStream? statePipe;
    private Task stateLoopTask = Task.CompletedTask;
    private Task reportLoopTask = Task.CompletedTask;
    private int disposed;

    internal DsPipeBridge(
        int pid,
        ulong creation,
        bool uwpAcl,
        TmsStore tmsStore,
        Func<DsReportFrame, CancellationToken, ValueTask> onReportAsync,
        Action<Exception> onReportFault,
        Action<CoopTmsBlobMetadata>? onHostTmsCommitted = null,
        TimeSpan? reportFrameTimeout = null,
        Func<string, int, bool, NamedPipeServerStream>? pipeFactory = null,
        Action<string, int>? onBeforeStartStage = null,
        Func<DsStateEventFrame, CancellationToken, ValueTask>? onStateAsync = null,
        DsStartupCheckpoint? startupCheckpoint = null)
    {
        if (pid <= 0 || creation == 0)
        {
            throw new ArgumentException("Valid LocalDS (pid, creation) identity is required.");
        }

        this.pid = pid;
        this.creation = creation;
        this.uwpAcl = uwpAcl;
        this.tmsStore = tmsStore ?? throw new ArgumentNullException(nameof(tmsStore));
        this.onReportAsync = onReportAsync ?? throw new ArgumentNullException(nameof(onReportAsync));
        this.onStateAsync = onStateAsync;
        StartupCheckpoint = startupCheckpoint;
        this.onReportFault = onReportFault ?? throw new ArgumentNullException(nameof(onReportFault));
        this.onHostTmsCommitted = onHostTmsCommitted;
        this.reportFrameTimeout = reportFrameTimeout ?? DefaultReportFrameTimeout;
        this.pipeFactory = pipeFactory;
        this.onBeforeStartStage = onBeforeStartStage;
    }

    internal string ReportPipeName => DsReportFrame.PipeName(pid, creation);
    internal string PlatformPipeName => DsPlatformWire.PipeName(pid, creation);
    internal string TmsPipeName => CoopTmsConstants.PipeName(pid, creation);
    internal string StatePipeName => DsStateEventFrame.PipeName(pid, creation);

    private NamedPipeServerStream CreatePipe(string name, int maxInstances, PipeDirection direction = PipeDirection.InOut) =>
        pipeFactory?.Invoke(name, maxInstances, uwpAcl) ??
        (externalWin32LowIntegrity
            ? DsExternalWin32Integrity.CreatePipe(name, maxInstances, direction)
            : AppContainerSecurity.CreateLocalDsPipe(name, maxInstances, uwpAcl, direction));

    internal void Start(bool useLowIntegrity = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        externalWin32LowIntegrity = useLowIntegrity;
        var token = cts.Token;
        tmsStore.CleanupStaging("ds-");

        NamedPipeServerStream? pendingTms = null;
        try
        {
            // Create each endpoint in the kernel namespace before DS resumes.
            onBeforeStartStage?.Invoke("report-pipe", 0);
            reportPipe = CreatePipe(ReportPipeName, 1);
            onBeforeStartStage?.Invoke("platform-pipe", 0);
            platformPipe = CreatePipe(PlatformPipeName, 1);
            onBeforeStartStage?.Invoke("state-pipe", 0);
            var state = CreatePipe(StatePipeName, 1, PipeDirection.In);
            statePipe = state;
            onBeforeStartStage?.Invoke("state-task", 0);
            stateLoopTask = Task.Run(() => RunStateReaderAsync(state, token));

            onBeforeStartStage?.Invoke("report-task", 0);
            var reportPipeLocal = reportPipe;
            reportLoopTask = Task.Run(() => RunReportReaderAsync(reportPipeLocal, token));

            // Pre-create all 4 Pipe 3 server instances synchronously before launching their accept loops.
            for (var i = 0; i < TmsWorkerConcurrency; i++)
            {
                onBeforeStartStage?.Invoke("tms-pipe", i);
                pendingTms = CreatePipe(TmsPipeName, TmsWorkerConcurrency);
                onBeforeStartStage?.Invoke("tms-task", i);
                var initialInstance = pendingTms;
                pendingTms = null;
                tmsWorkers.Add(Task.Run(() => RunTmsAcceptLoopAsync(initialInstance, token)));
            }
        }
        catch
        {
            pendingTms?.Dispose();
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            throw;
        }
    }

    internal async Task SendProtocolCommandAsync(DsProtocolCommandV2 command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var encoded = command.Encode();
        await controlWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pipe = reportPipe;
            if (pipe is null || !pipe.IsConnected)
            {
                throw new IOException("DS_REPORT_PIPE_NOT_CONNECTED");
            }

            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
            writeCts.CancelAfter(DefaultControlWriteTimeout);
            await pipe.WriteAsync(encoded, writeCts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }
        finally
        {
            controlWriteGate.Release();
        }
    }

    internal async Task<DsPlatformAckV4> PublishPlatformV4Async(
        DsPlatformHeaderV4 header,
        ReadOnlyMemory<byte> expectationBytes,
        ReadOnlyMemory<byte> heartbeatBytes,
        ReadOnlyMemory<byte> matchSettingsBytes,
        CancellationToken cancellationToken)
    {
        var packet = DsPlatformWire.EncodeV4Packet(header, expectationBytes.Span, heartbeatBytes.Span, matchSettingsBytes.Span);
        await platformGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
            exchangeCts.CancelAfter(DefaultPlatformExchangeTimeout);
            var token = exchangeCts.Token;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var pipe = platformPipe ?? throw new ObjectDisposedException(nameof(DsPipeBridge));
                try
                {
                    if (!pipe.IsConnected)
                    {
                        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    }

                    await pipe.WriteAsync(packet, token).ConfigureAwait(false);
                    await pipe.FlushAsync(token).ConfigureAwait(false);

                    var ackBytes = new byte[DsPlatformAckV4.Size];
                    await pipe.ReadExactlyAsync(ackBytes, token).ConfigureAwait(false);
                    var ack = DsPlatformAckV4.Decode(ackBytes);
                    if (ack.Base.Pid != (uint)pid || ack.Base.Creation != creation || ack.Base.Revision != header.Base.Revision ||
                        ack.Base.Gsg != header.Base.Gsg || !string.Equals(ack.Base.GameId16, header.Base.GameId16, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"DPA1_IDENTITY_MISMATCH: ack(pid={ack.Base.Pid},cre={ack.Base.Creation},rev={ack.Base.Revision})");
                    }

                    return ack;
                }
                catch (IOException) when (attempt == 0 && !token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
                {
                    // The native worker reconnects after a broken pipe or an incomplete frame.
                    if (pipe.IsConnected)
                    {
                        try { pipe.Disconnect(); } catch (IOException) { }
                    }
                    else
                    {
                        try { await pipe.DisposeAsync().ConfigureAwait(false); } catch { }
                        if (Volatile.Read(ref disposed) != 0)
                        {
                            platformPipe = null;
                            throw new ObjectDisposedException(nameof(DsPipeBridge));
                        }

                        platformPipe = CreatePipe(PlatformPipeName, 1);
                    }
                }
            }

            throw new IOException("DS_PLATFORM_PIPE_DISCONNECTED");
        }
        finally
        {
            platformGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try { await cts.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }

        if (Interlocked.Exchange(ref reportPipe, null) is { } rp)
        {
            try { await rp.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (Interlocked.Exchange(ref platformPipe, null) is { } pp)
        {
            try { await pp.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (Interlocked.Exchange(ref statePipe, null) is { } sp)
            await sp.DisposeAsync().ConfigureAwait(false);

        await platformGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref platformPipe, null) is { } latePp)
            {
                try { await latePp.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            platformGate.Release();
        }

        var allTasks = new List<Task>(2 + tmsWorkers.Count) { reportLoopTask, stateLoopTask };
        allTasks.AddRange(tmsWorkers);
        try { await Task.WhenAll(allTasks).ConfigureAwait(false); }
        catch { }

        cts.Dispose();
    }

    private async Task RunStateReaderAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var bytes = new byte[DsStateEventFrame.HeaderBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await pipe.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                        if (!DsStateEventFrame.TryDecodeHeader(bytes, out var header) ||
                            header.Pid != (uint)pid || header.Creation != creation)
                            throw new InvalidDataException("DSU1_INVALID_HEADER");
                        var body = new byte[header.BodyBytes];
                        await pipe.ReadExactlyAsync(body, ct).ConfigureAwait(false);
                        if (onStateAsync is not null)
                            await onStateAsync(new DsStateEventFrame(header, body), ct).ConfigureAwait(false);
                    }
                }
                catch (EndOfStreamException)
                {
                    // The next native connection starts at a fresh frame boundary.
                }
                if (!ct.IsCancellationRequested)
                    pipe.Disconnect();
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is (OperationCanceledException or ObjectDisposedException or IOException))
        {
        }
        catch (Exception ex)
        {
            onReportFault(new InvalidDataException("DS_STATE_PIPE_FAULT", ex));
        }
    }

    private async Task RunReportReaderAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            var buffer = new byte[DsReportFrame.Size];
            while (!ct.IsCancellationRequested)
            {
                using var frameCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                frameCts.CancelAfter(reportFrameTimeout);
                try
                {
                    await pipe.ReadExactlyAsync(buffer, frameCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("DS_REPORT_FRAME_TIMEOUT");
                }

                var frame = DsReportFrame.Decode(buffer);
                await onReportAsync(frame, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ChannelClosedException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                onReportFault(ex);
            }
        }
    }

    private async Task RunTmsAcceptLoopAsync(NamedPipeServerStream? precreated, CancellationToken ct)
    {
        var pending = precreated;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var stream = pending ?? CreatePipe(TmsPipeName, TmsWorkerConcurrency);
                pending = null;
                try
                {
                    await stream.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    await HandleDtmsConnectionAsync(stream, tmsStore, onHostTmsCommitted, ct, StartupCheckpoint).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // An expired exchange releases this instance. Host shutdown also ends the accept loop.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    // A broken connection affects only this instance.
                }
                finally
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (pending is not null)
            {
                await pending.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static async Task HandleDtmsConnectionAsync(
        Stream stream,
        TmsStore store,
        Action<CoopTmsBlobMetadata>? onCommitted,
        CancellationToken ct,
        DsStartupCheckpoint? startupCheckpoint = null)
    {
        var headerBuf = new byte[DtmsRequestHeader.Size];
        while (!ct.IsCancellationRequested)
        {
            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
            exchange.CancelAfter(DefaultReportFrameTimeout);
            var token = exchange.Token;
            var got = await ReadExactOrEofAsync(stream, headerBuf, token).ConfigureAwait(false);
            if (got == 0 || got < DtmsRequestHeader.Size)
            {
                return;
            }

            DtmsRequestHeader header;
            try
            {
                header = DtmsRequestHeader.Decode(headerBuf);
            }
            catch (InvalidDataException)
            {
                await WriteDtmsResponseAsync(stream, 400, finalized: false, saveRevision: 0, [], token).ConfigureAwait(false);
                return;
            }

            var pathBuf = header.PathBytes == 0 ? [] : new byte[header.PathBytes];
            var queryBuf = header.QueryBytes == 0 ? [] : new byte[header.QueryBytes];
            var tokenBuf = header.TokenBytes == 0 ? [] : new byte[header.TokenBytes];
            var payloadBuf = header.PayloadBytes == 0 ? [] : new byte[header.PayloadBytes];

            if (!await ReadExactBoolAsync(stream, pathBuf, token).ConfigureAwait(false) ||
                !await ReadExactBoolAsync(stream, queryBuf, token).ConfigureAwait(false) ||
                !await ReadExactBoolAsync(stream, tokenBuf, token).ConfigureAwait(false) ||
                !await ReadExactBoolAsync(stream, payloadBuf, token).ConfigureAwait(false))
            {
                return;
            }

            var (status, finalized, revision, body) = ProcessDtmsRequest(
                store,
                header,
                Encoding.UTF8.GetString(pathBuf),
                Encoding.UTF8.GetString(queryBuf),
                Encoding.UTF8.GetString(tokenBuf),
                payloadBuf,
                onCommitted,
                startupCheckpoint);

            await WriteDtmsResponseAsync(stream, status, finalized, revision, body, token).ConfigureAwait(false);
        }
    }

    internal static (ushort HttpStatus, bool Finalized, ulong SaveRevision, byte[] Body) ProcessDtmsRequest(
        TmsStore store,
        DtmsRequestHeader header,
        string rawPath,
        string rawQuery,
        string rawToken,
        byte[] payload,
        Action<CoopTmsBlobMetadata>? onCommitted = null,
        DsStartupCheckpoint? startupCheckpoint = null)
    {
        try
        {
            if (!TryParseLocalTmsUriPath(rawPath, out var xuid, out var scid, out var slotPath))
            {
                if (header.Op == DtmsRequestHeader.OpAbortTx && header.Xuid != 0 && !string.IsNullOrWhiteSpace(rawToken))
                {
                    var aborted = store.AbortTx(header.Xuid.ToString(CultureInfo.InvariantCulture), rawToken);
                    return (aborted ? (ushort)200 : (ushort)404, false, 0, []);
                }

                return (400, false, 0, []);
            }

            if (header.Xuid != 0 && !string.Equals(header.Xuid.ToString(CultureInfo.InvariantCulture), xuid, StringComparison.Ordinal))
            {
                return (400, false, 0, []);
            }

            switch (header.Op)
            {
                case DtmsRequestHeader.OpPutChunk:
                {
                    ParsePutQuery(rawQuery, out var queryToken, out _, out var displayNameJson, out var clientTime);
                    var finalBlock = (header.Flags & 1u) != 0;
                    var effectiveToken = string.IsNullOrWhiteSpace(rawToken) ? queryToken : rawToken;
                    if (header.ChunkOffset == 0 && string.IsNullOrWhiteSpace(effectiveToken))
                    {
                        effectiveToken = $"ds-{Guid.NewGuid():N}";
                    }
                    var result = store.PutChunk(new CoopTmsPutChunkRequest(
                        Xuid: xuid,
                        Scid: scid,
                        SlotPath: slotPath,
                        TransactionId: effectiveToken,
                        ChunkOffset: header.ChunkOffset,
                        ChunkBytes: payload,
                        FinalBlock: finalBlock,
                        DisplayNameJson: displayNameJson,
                        ClientTimestampUtc: clientTime));

                    if (result.Finalized)
                    {
                        if (result.Metadata is { } committed)
                        {
                            startupCheckpoint?.OnCommitted(committed);
                            onCommitted?.Invoke(committed);
                        }

                        var commitBody = JsonSerializer.SerializeToUtf8Bytes(
                            new DtmsCommitPayload(result.SaveRevision, result.TotalBytes, result.Sha256Hex),
                            DtmsPayloadJsonContext.Default.DtmsCommitPayload);
                        return (200, true, (ulong)result.SaveRevision, commitBody);
                    }

                    var tokenBody = JsonSerializer.SerializeToUtf8Bytes(
                        new DtmsTokenPayload(result.ContinuationToken ?? string.Empty),
                        DtmsPayloadJsonContext.Default.DtmsTokenPayload);
                    return (200, false, 0, tokenBody);
                }

                case DtmsRequestHeader.OpGetFile:
                {
                    var read = startupCheckpoint?.Read(xuid, slotPath) ?? store.GetFile(xuid, scid, slotPath);
                    if (!read.Found || read.Metadata is null)
                    {
                        return (404, false, 0, []);
                    }

                    return (200, true, (ulong)read.Metadata.SaveRevision, read.Payload);
                }

                case DtmsRequestHeader.OpAbortTx:
                {
                    if (string.IsNullOrWhiteSpace(rawToken))
                    {
                        return (400, false, 0, []);
                    }

                    return (store.AbortTx(xuid, rawToken) ? (ushort)200 : (ushort)404, false, 0, []);
                }

                default:
                    return (400, false, 0, []);
            }
        }
        catch (KeyNotFoundException)
        {
            return (404, false, 0, []);
        }
        catch (UriFormatException ex)
        {
            return (400, false, 0, Encoding.UTF8.GetBytes(ex.Message));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            return (409, false, 0, Encoding.UTF8.GetBytes(ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (500, false, 0, []);
        }
    }

    internal static bool TryParseLocalTmsUriPath(string? rawPath, out string xuid, out string scid, out string slotPath)
    {
        xuid = string.Empty;
        scid = string.Empty;
        slotPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        var path = rawPath.Trim();
        var queryIdx = path.IndexOf('?');
        if (queryIdx >= 0)
        {
            path = path[..queryIdx];
        }

        const string prefix = "/h5localds/tms/users/xuid(";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var closeParen = path.IndexOf(')', prefix.Length);
        if (closeParen <= prefix.Length)
        {
            return false;
        }

        if (!CoopTmsConstants.TryValidateXuid(path[prefix.Length..closeParen], out _, out xuid))
        {
            return false;
        }

        const string scidsSegment = ")/scids/";
        if (!path.AsSpan(closeParen).StartsWith(scidsSegment, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var scidStart = closeParen + scidsSegment.Length;
        const string dataSegment = "/data/";
        var dataIdx = path.IndexOf(dataSegment, scidStart, StringComparison.OrdinalIgnoreCase);
        if (dataIdx <= scidStart)
        {
            return false;
        }

        if (!CoopTmsConstants.TryNormalizeScid(path[scidStart..dataIdx], out scid))
        {
            return false;
        }

        var rawSlot = path[(dataIdx + dataSegment.Length)..];
        var comma = rawSlot.IndexOf(',');
        if (comma >= 0)
        {
            rawSlot = rawSlot[..comma];
        }

        return CoopTmsConstants.TryNormalizeSlotPath(rawSlot, out _, out slotPath);
    }

    internal static void ParsePutQuery(
        string? rawQuery,
        out string? continuationToken,
        out bool finalBlock,
        out string? displayNameJson,
        out DateTimeOffset? clientFileTime)
    {
        continuationToken = null;
        finalBlock = false;
        displayNameJson = null;
        clientFileTime = null;
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return;
        }

        var query = rawQuery.TrimStart('?');
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = eq < 0 ? part : part[..eq];
            var val = eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            if (key.Equals("continuationToken", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(val))
            {
                continuationToken = val;
            }
            else if (key.Equals("finalBlock", StringComparison.OrdinalIgnoreCase))
            {
                finalBlock = val.Equals("true", StringComparison.OrdinalIgnoreCase) || val == "1";
            }
            else if (key.Equals("displayName", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(val))
            {
                displayNameJson = val;
            }
            else if (key.Equals("clientFileTime", StringComparison.OrdinalIgnoreCase) &&
                     DateTimeOffset.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                clientFileTime = dt;
            }
        }
    }

    private static async Task WriteDtmsResponseAsync(
        Stream stream,
        ushort httpStatus,
        bool finalized,
        ulong saveRevision,
        byte[] body,
        CancellationToken ct)
    {
        var respHeader = new DtmsResponseHeader(
            HttpStatus: httpStatus,
            Finalized: finalized ? 1u : 0u,
            BodyBytes: checked((uint)body.Length),
            SaveRevision: saveRevision).Encode();
        await stream.WriteAsync(respHeader, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return offset;
            }

            offset += read;
        }

        return offset;
    }

    private static async Task<bool> ReadExactBoolAsync(Stream stream, byte[] buffer, CancellationToken ct) =>
        buffer.Length == 0 || await ReadExactOrEofAsync(stream, buffer, ct).ConfigureAwait(false) == buffer.Length;
}

internal sealed record DtmsTokenPayload(string ContinuationToken);
internal sealed record DtmsCommitPayload(long SaveRevision, long TotalBytes, string? Sha256Hex);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DtmsTokenPayload))]
[JsonSerializable(typeof(DtmsCommitPayload))]
internal sealed partial class DtmsPayloadJsonContext : JsonSerializerContext;
