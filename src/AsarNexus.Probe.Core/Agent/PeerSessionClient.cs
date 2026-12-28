using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Agent;

/// <summary>
/// TLS 1.3 peer control client with 256-bit (32-byte / 64-hex-char) SHA-256 certificate fingerprint
/// pinning via <see cref="CryptographicOperations.FixedTimeEquals"/>, system DNS resolution with SNI,
/// backpressure-safe outbound <see cref="Channel{T}"/>, 10s background <c>PeerPing</c>/<c>PeerPong</c>
/// keepalive, request/response correlation, and connection-scoped inbound push dispatch.
/// </summary>
public sealed class PeerSessionClient : IAsyncDisposable
{
    public const int OutboundChannelCapacity = 64;
    private const int BulkOutboundChannelCapacity = 16;
    private const int MaxConsecutiveControlFrames = 8;
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan DefaultInactivityTimeout = TimeSpan.FromSeconds(35);
    public static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;

    private readonly string clientConnectionId;
    private readonly ulong roomGeneration;
    private readonly TcpClient tcp;
    private readonly Stream stream;
    private readonly Func<string, CoopPeerFrame, ValueTask> onPushFrame;
    private readonly Action<string, string> onDisconnected;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan writeTimeout;
    private readonly TimeSpan inactivityTimeout;
    private readonly TimeSpan pingInterval;
    private readonly TimeSpan requestTimeout;

    private readonly Channel<byte[]> controlOutbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(OutboundChannelCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly Channel<byte[]> bulkOutbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(BulkOutboundChannelCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly SemaphoreSlim outboundReady = new(0);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CoopPeerFrame>> pendingRequests = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource cts = new();
    private readonly object cancelGate = new();

    private Task readLoop = Task.CompletedTask;
    private Task writeLoop = Task.CompletedTask;
    private Task pingLoop = Task.CompletedTask;
    private long nextRequestSeq;
    private int disconnectedNotified;
    private int disposed;
    private bool ctsDisposed;

    internal PeerSessionClient(
        string clientConnectionId,
        ulong roomGeneration,
        ResolvedEndpoint resolvedEndpoint,
        TcpClient tcp,
        Stream ssl,
        Func<string, CoopPeerFrame, ValueTask> onPushFrame,
        Action<string, string> onDisconnected,
        TimeProvider timeProvider,
        TimeSpan writeTimeout,
        TimeSpan inactivityTimeout,
        TimeSpan pingInterval,
        TimeSpan requestTimeout)
    {
        this.clientConnectionId = clientConnectionId;
        this.roomGeneration = roomGeneration;
        ResolvedEndpoint = resolvedEndpoint;
        this.tcp = tcp;
        stream = ssl;
        this.onPushFrame = onPushFrame;
        this.onDisconnected = onDisconnected;
        this.timeProvider = timeProvider;
        this.writeTimeout = writeTimeout;
        this.inactivityTimeout = inactivityTimeout;
        this.pingInterval = pingInterval;
        this.requestTimeout = requestTimeout;

        var loopToken = cts.Token;
        readLoop = Task.Run(() => ReadLoopAsync(loopToken));
        writeLoop = Task.Run(() => WriteLoopAsync(loopToken));
        pingLoop = Task.Run(() => PingLoopAsync(loopToken));
    }

    public string ClientConnectionId => clientConnectionId;
    public ulong RoomGeneration => roomGeneration;
    public ResolvedEndpoint ResolvedEndpoint { get; }
    public bool IsClosed => Volatile.Read(ref disposed) != 0 || Volatile.Read(ref disconnectedNotified) != 0;

    public static async Task<PeerSessionClient> ConnectAsync(
        string rawEndpoint,
        string expectedFingerprintHex,
        ulong roomGeneration,
        Func<string, CoopPeerFrame, ValueTask> onPushFrame,
        Action<string, string> onDisconnected,
        EndpointResolver? resolver = null,
        TimeProvider? timeProvider = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? writeTimeout = null,
        TimeSpan? inactivityTimeout = null,
        TimeSpan? pingInterval = null,
        TimeSpan? requestTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onPushFrame);
        ArgumentNullException.ThrowIfNull(onDisconnected);

        var expectedHash = ParseFingerprint256(expectedFingerprintHex);
        var effectiveResolver = resolver ?? EndpointResolver.Shared;
        var effectiveTimeProvider = timeProvider ?? TimeProvider.System;
        var effectiveConnectTimeout = connectTimeout ?? DefaultConnectTimeout;

        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        SslStream? ssl = null;
        var transferred = false;
        try
        {
            ResolvedEndpoint resolved;
            using (var connectTimeoutCts = new CancellationTokenSource(effectiveConnectTimeout, effectiveTimeProvider))
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectTimeoutCts.Token))
            {
                try
                {
                    resolved = await effectiveResolver.ResolveAsync(rawEndpoint, connectCts.Token).ConfigureAwait(false);
                    await tcp.ConnectAsync(resolved.Address, resolved.Port, connectCts.Token).ConfigureAwait(false);
                }
                catch (EndpointResolutionException ex)
                {
                    throw new ForgeOperationException(ex.Code, ex.Message, ex);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ForgeOperationException("PEER_CONNECT_TIMEOUT",
                        $"Timed out resolving or connecting to host endpoint {rawEndpoint}.");
                }
                catch (SocketException ex)
                {
                    throw new ForgeOperationException("PEER_CONNECT_FAILED",
                        $"Could not connect to host endpoint {rawEndpoint}: {ex.Message}", ex);
                }
            }

            bool? fingerprintMatched = null;
            ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    var actual = cert.GetCertHash(HashAlgorithmName.SHA256);
                    fingerprintMatched = actual.Length == 32 &&
                        CryptographicOperations.FixedTimeEquals(actual, expectedHash);
                    return fingerprintMatched is true;
                });

            using (var hsTimeoutCts = new CancellationTokenSource(handshakeTimeout ?? DefaultHandshakeTimeout, effectiveTimeProvider))
            using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hsTimeoutCts.Token))
            {
                try
                {
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = resolved.TlsTargetHost,
                        // Use OS-default protocol negotiation (Schannel TLS 1.3 on Win11, TLS 1.2 on Win10)
                        // and enforce TLS 1.2+ immediately after handshake to avoid Win10 SEC_E_ALGORITHM_MISMATCH.
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, hsCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ForgeOperationException("TLS_HANDSHAKE_TIMEOUT",
                        $"TLS handshake with {resolved.Target} timed out.");
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException)
                {
                    throw new ForgeOperationException(
                        fingerprintMatched is false ? "TLS_FINGERPRINT_MISMATCH" : "TLS_HANDSHAKE_FAILED",
                        fingerprintMatched is false
                            ? "Host certificate 256-bit SHA-256 fingerprint does not match the invitation."
                            : $"TLS handshake failed: {ex.Message}",
                        ex);
                }
            }

            if (ssl.SslProtocol is not (SslProtocols.Tls13 or SslProtocols.Tls12))
            {
                throw new ForgeOperationException(
                    "TLS_HANDSHAKE_FAILED",
                    $"Negotiated TLS protocol '{ssl.SslProtocol}' is not supported; TLS 1.2 or 1.3 is required.");
            }

            if (fingerprintMatched is not true)
            {
                throw new ForgeOperationException(
                    fingerprintMatched is false ? "TLS_FINGERPRINT_MISMATCH" : "TLS_HANDSHAKE_FAILED",
                    "Host certificate 256-bit SHA-256 fingerprint was not verified.");
            }

            var client = new PeerSessionClient(
                clientConnectionId: Guid.NewGuid().ToString("N"),
                roomGeneration: roomGeneration,
                resolvedEndpoint: resolved,
                tcp: tcp,
                ssl: ssl,
                onPushFrame: onPushFrame,
                onDisconnected: onDisconnected,
                timeProvider: effectiveTimeProvider,
                writeTimeout: writeTimeout ?? DefaultWriteTimeout,
                inactivityTimeout: inactivityTimeout ?? DefaultInactivityTimeout,
                pingInterval: pingInterval ?? DefaultPingInterval,
                requestTimeout: requestTimeout ?? DefaultRequestTimeout);

            transferred = true;
            ssl = null;
            return client;
        }
        finally
        {
            if (!transferred)
            {
                if (ssl is not null)
                {
                    await ssl.DisposeAsync().ConfigureAwait(false);
                }

                tcp.Dispose();
            }
        }
    }

    public static byte[] ParseFingerprint256(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            throw new ForgeOperationException("TLS_FINGERPRINT_INVALID", "A 64-character SHA-256 fingerprint is required.");
        var trimmed = hex.Trim();
        if (trimmed.Length != 64 || !trimmed.All(char.IsAsciiHexDigit))
            throw new ForgeOperationException("TLS_FINGERPRINT_INVALID", "SHA-256 fingerprint must be exactly 64 hex characters (256 bits).");
        return Convert.FromHexString(trimmed);
    }

    // ------------------------------------------------------------------
    // Typed Peer RPCs
    // ------------------------------------------------------------------

    public Task<StageSeatResult> RedeemLocalBootstrapAsync(RedeemLocalBootstrapRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.RedeemLocalBootstrap, request, PeerJson.RedeemLocalBootstrapRequest,
            CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, ct);

    public Task<StageSeatResult> RedeemInviteAsync(RedeemInviteRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.RedeemInvite, request, PeerJson.RedeemInviteRequest,
            CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, ct);

    public Task<StageSeatResult> RebindSeatAsync(RebindSeatRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.RebindSeat, request, PeerJson.RebindSeatRequest,
            CoopPeerMessageTypes.StageSeatResult, PeerJson.StageSeatResult, ct);

    public Task<PeerAckPayload> ReportClientStageAsync(ReportClientStageRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.ReportClientStage, request, PeerJson.ReportClientStageRequest,
            CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, ct);

    public Task<PeerAckPayload> ReportNativeLobbyStateAsync(ReportNativeLobbyStateRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.ReportNativeLobbyState, request, PeerJson.ReportNativeLobbyStateRequest,
            CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, ct);

    public Task<PeerAckPayload> DetachForgeProcessAsync(DetachForgeProcessRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.DetachForgeProcess, request, PeerJson.DetachForgeProcessRequest,
            CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, ct);

    public Task<BindForgeIdentityResult> BindForgeIdentityAsync(BindForgeIdentityRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.BindForgeIdentity, request, PeerJson.BindForgeIdentityRequest,
            CoopPeerMessageTypes.BindForgeIdentityResult, PeerJson.BindForgeIdentityResult, ct);

    public Task<SubmitMailboxResult> SubmitMailboxAsync(SubmitMailboxRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.SubmitMailbox, request, PeerJson.SubmitMailboxRequest,
            CoopPeerMessageTypes.SubmitMailboxResult, PeerJson.SubmitMailboxResult, ct);

    public Task<RoomStatePush> RequestRoomStateAsync(RequestRoomStateRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.RequestRoomState, request, PeerJson.RequestRoomStateRequest,
            CoopPeerMessageTypes.RoomStatePush, PeerJson.RoomStatePush, ct);

    public Task<PeerAckPayload> SendHandoffAckAsync(HandoffAckRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.HandoffAck, request, PeerJson.HandoffAckRequest,
            CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, ct);

    public Task<PeerAckPayload> LeaveSessionAsync(LeaveSessionRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.LeaveSession, request, PeerJson.LeaveSessionRequest,
            CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, ct);

    public Task<PeerAckPayload> SendTmsManifestSyncAsync(CoopTmsPeerManifest manifest, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.TmsManifestSync, manifest, PeerJson.CoopTmsPeerManifest,
            CoopPeerMessageTypes.Ack, PeerJson.PeerAckPayload, ct);

    public Task<TmsPullSlotReply> PullTmsSlotAsync(TmsPullSlotRequest request, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.TmsPullSlot, request, PeerJson.TmsPullSlotRequest,
            CoopPeerMessageTypes.TmsPullSlotReply, PeerJson.TmsPullSlotReply, ct);

    public Task<TmsPushChunkAck> PushTmsChunkAsync(CoopTmsPeerChunkFrame chunk, CancellationToken ct = default) =>
        RequestAsync(CoopPeerMessageTypes.TmsPushChunk, chunk, PeerJson.CoopTmsPeerChunkFrame,
            CoopPeerMessageTypes.TmsPushChunkAck, PeerJson.TmsPushChunkAck, ct);

    public async Task<TResponse> RequestAsync<TRequest, TResponse>(
        string requestType,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        string expectedResponseType,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken = default)
    {
        if (IsClosed)
            throw new ForgeOperationException("PEER_DISCONNECTED", "Peer TLS session is closed.");

        var seq = Interlocked.Increment(ref nextRequestSeq);
        var requestId = $"c-{seq}";
        var tcs = new TaskCompletionSource<CoopPeerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pendingRequests.TryAdd(requestId, tcs))
            throw new InvalidOperationException("Duplicate peer request ID.");

        try
        {
            var frame = CoopPeerFraming.BuildFrame(requestId, requestType, roomGeneration, payload, requestTypeInfo);
            var encoded = CoopPeerFraming.EncodeFrame(frame);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(requestTimeout);
            try
            {
                var writer = requestType == CoopPeerMessageTypes.TmsPushChunk ? bulkOutbound.Writer : controlOutbound.Writer;
                await writer.WriteAsync(encoded, budget.Token).ConfigureAwait(false);
                NotifyWriter();
            }
            catch (ChannelClosedException)
            {
                throw new ForgeOperationException("PEER_DISCONNECTED", "Peer TLS session closed while sending request.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ForgeOperationException("PEER_REQUEST_TIMEOUT", $"Peer request '{requestType}' timed out while queueing.");
            }

            CoopPeerFrame reply;
            try
            {
                reply = await tcs.Task.WaitAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ForgeOperationException("PEER_REQUEST_TIMEOUT", $"Peer request '{requestType}' timed out awaiting reply.");
            }

            if (reply.Type == CoopPeerMessageTypes.Error)
            {
                var err = CoopPeerFraming.DeserializePayload(reply.Payload, PeerJson.PeerErrorPayload);
                throw new ForgeOperationException(err.Code, err.Message);
            }

            if (!string.Equals(reply.Type, expectedResponseType, StringComparison.Ordinal))
            {
                throw new ForgeOperationException("PEER_PROTOCOL_MISMATCH",
                    $"Expected '{expectedResponseType}' reply for '{requestType}', received '{reply.Type}'.");
            }

            return CoopPeerFraming.DeserializePayload(reply.Payload, responseTypeInfo);
        }
        finally
        {
            pendingRequests.TryRemove(requestId, out _);
        }
    }

    // ------------------------------------------------------------------
    // Background I/O Loops
    // ------------------------------------------------------------------

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var reason = "CLOSED";
        var header = new byte[CoopPeerFraming.LengthPrefixBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(inactivityTimeout);
                var readToken = readCts.Token;

                int first;
                byte[] body;
                try
                {
                    first = await stream.ReadAsync(header.AsMemory(0, 1), readToken).ConfigureAwait(false);
                    if (first == 0)
                    {
                        reason = "REMOTE_CLOSED";
                        break;
                    }

                    await stream.ReadExactlyAsync(header.AsMemory(1), readToken).ConfigureAwait(false);
                    if (!CoopPeerFraming.TryReadFrameLength(header, out var length))
                    {
                        reason = "PEER_FRAME_LENGTH_INVALID";
                        break;
                    }

                    body = new byte[length];
                    await stream.ReadExactlyAsync(body, readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    reason = "PEER_INACTIVITY_TIMEOUT";
                    break;
                }

                var frame = CoopPeerFraming.DecodeFramePayload(body);
                await DispatchInboundFrameAsync(frame).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            reason = "LOCAL_CLOSED";
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or SocketException)
        {
            reason = PeerDisconnectFormatting.FormatExceptionReason(ex);
        }
        finally
        {
            SignalDisconnected(reason);
        }
    }

    private async ValueTask DispatchInboundFrameAsync(CoopPeerFrame frame)
    {
        if (frame.Type == CoopPeerMessageTypes.PeerPing)
        {
            var ping = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerPingPayload);
            var pong = CoopPeerFraming.BuildFrame(frame.RequestId, CoopPeerMessageTypes.PeerPong,
                roomGeneration, new PeerPongPayload(ping.ClientSendTicks), PeerJson.PeerPongPayload);
            if (controlOutbound.Writer.TryWrite(CoopPeerFraming.EncodeFrame(pong)))
                NotifyWriter();
            else
                SignalDisconnected("PEER_CONTROL_QUEUE_FULL");
            return;
        }

        if (frame.Type == CoopPeerMessageTypes.PeerPong)
            return;

        if (pendingRequests.TryRemove(frame.RequestId, out var waiter))
        {
            waiter.TrySetResult(frame);
            return;
        }

        await onPushFrame(clientConnectionId, frame).ConfigureAwait(false);
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        string? exitReason = null;
        try
        {
            var controlBurst = 0;
            while (!ct.IsCancellationRequested)
            {
                await outboundReady.WaitAsync(ct).ConfigureAwait(false);
                byte[]? bytes;
                if (controlBurst >= MaxConsecutiveControlFrames && bulkOutbound.Reader.TryRead(out bytes))
                    controlBurst = 0;
                else if (controlOutbound.Reader.TryRead(out bytes))
                    controlBurst = Math.Min(controlBurst + 1, MaxConsecutiveControlFrames);
                else if (bulkOutbound.Reader.TryRead(out bytes))
                    controlBurst = 0;
                else
                    continue;

                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(writeTimeout);
                try
                {
                    await stream.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    exitReason = "PEER_WRITE_TIMEOUT";
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            exitReason = PeerDisconnectFormatting.FormatExceptionReason(ex);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                SignalDisconnected(exitReason ?? "WRITE_LOOP_EXITED");
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        if (pingInterval <= TimeSpan.Zero) return;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(pingInterval, timeProvider, ct).ConfigureAwait(false);
                var now = timeProvider.GetTimestamp();
                var ping = CoopPeerFraming.BuildFrame(
                    $"cping-{now}",
                    CoopPeerMessageTypes.PeerPing,
                    roomGeneration,
                    new PeerPingPayload(now),
                    PeerJson.PeerPingPayload);
                await controlOutbound.Writer.WriteAsync(CoopPeerFraming.EncodeFrame(ping), ct).ConfigureAwait(false);
                NotifyWriter();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
    }

    private void SignalDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref disconnectedNotified, 1) != 0)
            return;

        controlOutbound.Writer.TryComplete();
        bulkOutbound.Writer.TryComplete();
        CancelCtsSafely();
        try { tcp.Close(); }
        catch (ObjectDisposedException) { }
        FailPendingRequests(reason);
        if (Volatile.Read(ref disposed) == 0)
        {
            onDisconnected(clientConnectionId, reason);
        }
    }

    private void NotifyWriter()
    {
        lock (cancelGate)
        {
            if (!ctsDisposed)
                outboundReady.Release();
        }
    }

    private void FailPendingRequests(string reason)
    {
        foreach (var kv in pendingRequests)
        {
            if (pendingRequests.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(new ForgeOperationException("PEER_DISCONNECTED",
                    $"Peer TLS session disconnected ({reason})."));
            }
        }
    }

    private void CancelCtsSafely()
    {
        lock (cancelGate)
        {
            if (!ctsDisposed)
            {
                cts.Cancel();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        controlOutbound.Writer.TryComplete();
        bulkOutbound.Writer.TryComplete();
        CancelCtsSafely();
        try { tcp.Close(); }
        catch (ObjectDisposedException) { }

        foreach (var task in new[] { readLoop, writeLoop, pingLoop })
        {
            try { await task.ConfigureAwait(false); }
            catch { }
        }

        FailPendingRequests("LOCAL_CLOSED");
        try { await stream.DisposeAsync().ConfigureAwait(false); }
        catch { }
        try { tcp.Dispose(); }
        catch { }

        lock (cancelGate)
        {
            ctsDisposed = true;
            outboundReady.Dispose();
            cts.Dispose();
        }
    }
}
