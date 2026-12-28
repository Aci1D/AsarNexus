using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Host;

internal readonly record struct PeerFrameEnvelope(
    Guid ConnectionId,
    string ConnectionInstanceId,
    bool IsLoopback,
    CoopPeerFrame Frame);

internal readonly record struct PeerDisconnectNotice(
    Guid ConnectionId,
    string ConnectionInstanceId,
    string Reason);

internal readonly record struct PeerRttSample(
    Guid ConnectionId,
    string ConnectionInstanceId,
    int TcpRttMs);

/// <summary>
/// Ephemeral TLS 1.3 peer control server with 256-bit (32-byte / 64 lowercase hex) SHA-256 certificate
/// fingerprint pinning, Windows Schannel NativeAOT PKCS#12 roundtrip key materialization, strict priority
/// dual outbound <see cref="Channel{T}"/> queues (control=64 prioritized ahead of bulk=16 so 32 KiB TMS
/// transfers can never starve heartbeats or room-state pushes) with 25s write timeout, 30s inactivity
/// disconnect, and off-mailbox <c>PeerPing</c>/<c>PeerPong</c> RTT measurement with deduplication.
/// </summary>
internal sealed class TlsPeerServer : IAsyncDisposable
{
    public const int OutboundChannelCapacity = 64;
    public const int BulkOutboundChannelCapacity = 16;
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan DefaultInactivityTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultKickDrainGraceTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly CoopPeerJsonContext PeerJson = CoopPeerJsonContext.Default;

    private readonly IPAddress bindAddress;
    private readonly int requestedPort;
    private readonly ulong roomGeneration;
    private readonly string? advertisedDnsName;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan writeTimeout;
    private readonly TimeSpan inactivityTimeout;
    private readonly TimeSpan pingInterval;
    private readonly Func<PeerFrameEnvelope, CancellationToken, ValueTask> onFrame;
    private readonly Action<PeerDisconnectNotice> onDisconnected;
    private readonly Action<PeerRttSample> onRttSample;

    private readonly ConcurrentDictionary<Guid, PeerConnection> connections = new();
    private readonly object lifecycleGate = new();

    private X509Certificate2? certificate;
    private TcpListener? listener;
    private CancellationTokenSource? serverCts;
    private Task? acceptLoop;
    private byte[] fingerprintBytes = [];
    private string fingerprintHex = string.Empty;

    internal TlsPeerServer(
        IPAddress bindAddress,
        int port,
        ulong roomGeneration,
        string? advertisedHost,
        Func<PeerFrameEnvelope, CancellationToken, ValueTask> onFrame,
        Action<PeerDisconnectNotice> onDisconnected,
        Action<PeerRttSample> onRttSample,
        TimeProvider? timeProvider = null,
        TimeSpan? writeTimeout = null,
        TimeSpan? inactivityTimeout = null,
        TimeSpan? pingInterval = null)
    {
        if (bindAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("TLS peer server requires an IPv4 bind address.", nameof(bindAddress));
        }

        this.bindAddress = bindAddress;
        requestedPort = port;
        this.roomGeneration = roomGeneration;
        advertisedDnsName = !string.IsNullOrWhiteSpace(advertisedHost) && !IPAddress.TryParse(advertisedHost, out _)
            ? advertisedHost.Trim().ToLowerInvariant()
            : null;
        this.onFrame = onFrame ?? throw new ArgumentNullException(nameof(onFrame));
        this.onDisconnected = onDisconnected ?? throw new ArgumentNullException(nameof(onDisconnected));
        this.onRttSample = onRttSample ?? throw new ArgumentNullException(nameof(onRttSample));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.writeTimeout = writeTimeout ?? DefaultWriteTimeout;
        this.inactivityTimeout = inactivityTimeout ?? DefaultInactivityTimeout;
        this.pingInterval = pingInterval ?? DefaultPingInterval;
    }

    internal bool IsRunning => Volatile.Read(ref listener) is not null;
    internal int BoundPort { get; private set; }
    internal ReadOnlySpan<byte> FingerprintBytes => fingerprintBytes;
    internal string FingerprintHex => fingerprintHex;

    internal void Start()
    {
        lock (lifecycleGate)
        {
            if (listener is not null)
            {
                return;
            }

            X509Certificate2? cert = null;
            TcpListener? tcp = null;
            try
            {
                cert = CreateSchannelCompatibleCertificate(advertisedDnsName);
                var hash = cert.GetCertHash(HashAlgorithmName.SHA256);
                if (hash.Length != 32)
                {
                    throw new CryptographicException("Expected 256-bit SHA-256 certificate fingerprint.");
                }

                tcp = new TcpListener(bindAddress, requestedPort);
                tcp.Server.ExclusiveAddressUse = true;
                tcp.Start(backlog: 16);

                var cts = new CancellationTokenSource();
                certificate = cert;
                fingerprintBytes = hash;
                fingerprintHex = Convert.ToHexStringLower(hash);
                BoundPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
                Volatile.Write(ref listener, tcp);
                serverCts = cts;
                acceptLoop = Task.Run(() => AcceptLoopAsync(tcp, cert, cts.Token));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                tcp?.Stop();
                cert?.Dispose();
                throw new ForgeOperationException(
                    "HOST_TCP_PORT_IN_USE",
                    $"Could not bind host TLS listener on {bindAddress}:{requestedPort} ({ex.SocketErrorCode}).",
                    ex);
            }
            catch
            {
                tcp?.Stop();
                cert?.Dispose();
                throw;
            }
        }
    }

    internal bool TrySendFrame(Guid connectionId, CoopPeerFrame frame) =>
        connections.TryGetValue(connectionId, out var conn) &&
        conn.TryEnqueue(CoopPeerFraming.EncodeFrame(frame));

    internal bool TrySendPayload<TPayload>(
        Guid connectionId,
        string requestId,
        string type,
        TPayload payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload> typeInfo,
        long? revision = null) =>
        TrySendFrame(connectionId, CoopPeerFraming.BuildFrame(requestId, type, roomGeneration, payload, typeInfo, revision));

    internal ValueTask<bool> SendPayloadAsync<TPayload>(
        Guid connectionId,
        string requestId,
        string type,
        TPayload payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload> typeInfo,
        long? revision = null,
        CancellationToken cancellationToken = default)
    {
        if (!connections.TryGetValue(connectionId, out var conn))
            return ValueTask.FromResult(false);

        var frame = CoopPeerFraming.BuildFrame(requestId, type, roomGeneration, payload, typeInfo, revision);
        return conn.SendAsync(CoopPeerFraming.EncodeFrame(frame), cancellationToken);
    }

    internal ValueTask<bool> SendBulkPayloadAsync<TPayload>(
        Guid connectionId,
        string requestId,
        string type,
        TPayload payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload> typeInfo,
        long? revision = null,
        CancellationToken cancellationToken = default)
    {
        if (!connections.TryGetValue(connectionId, out var conn))
            return ValueTask.FromResult(false);

        var frame = CoopPeerFraming.BuildFrame(requestId, type, roomGeneration, payload, typeInfo, revision);
        return conn.SendBulkAsync(CoopPeerFraming.EncodeFrame(frame), cancellationToken);
    }

    internal void Disconnect(Guid connectionId, PeerKickedPayload? kickPayload = null)
    {
        if (!connections.TryGetValue(connectionId, out var conn))
            return;

        if (kickPayload is not null)
        {
            var frame = CoopPeerFraming.BuildFrame(
                $"kick-{Guid.NewGuid():N}",
                CoopPeerMessageTypes.Kicked,
                roomGeneration,
                kickPayload,
                PeerJson.PeerKickedPayload);
            conn.EnqueueAndClose(CoopPeerFraming.EncodeFrame(frame));
            return;
        }

        // Drain any already-enqueued reply (such as LeaveSession Ack) before graceful TLS shutdown.
        conn.DrainAndClose();
    }

    internal bool AbortConnection(Guid connectionId, string? reason = null)
    {
        if (!connections.TryGetValue(connectionId, out var conn))
            return false;

        conn.Abort(reason);
        return true;
    }

    internal async Task StopAsync(string? kickReason = null)
    {
        TcpListener? currentListener;
        CancellationTokenSource? currentCts;
        Task? currentAccept;
        X509Certificate2? currentCert;

        lock (lifecycleGate)
        {
            currentListener = listener;
            currentCts = serverCts;
            currentAccept = acceptLoop;
            currentCert = certificate;
            listener = null;
            serverCts = null;
            acceptLoop = null;
            certificate = null;
            BoundPort = 0;
        }

        if (currentCts is not null)
        {
            try { await currentCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        if (currentListener is not null)
        {
            try { currentListener.Stop(); }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        if (currentAccept is not null)
        {
            try { await currentAccept.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        var activeConnections = connections.Values.ToArray();
        if (kickReason is not null && activeConnections.Length > 0)
        {
            var kick = new PeerKickedPayload(kickReason);
            foreach (var conn in activeConnections)
            {
                var frame = CoopPeerFraming.BuildFrame(
                    $"stop-{Guid.NewGuid():N}",
                    CoopPeerMessageTypes.Kicked,
                    roomGeneration,
                    kick,
                    PeerJson.PeerKickedPayload);
                conn.EnqueueAndClose(CoopPeerFraming.EncodeFrame(frame));
            }

            var allDrained = Task.WhenAll(activeConnections.Select(static c => c.Completion));
            using var graceCts = new CancellationTokenSource(DefaultKickDrainGraceTimeout);
            try
            {
                await allDrained.WaitAsync(graceCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (graceCts.IsCancellationRequested)
            {
                // Bounded grace window elapsed; force-abort remaining stragglers below.
            }
        }

        foreach (var conn in activeConnections)
        {
            if (!conn.Completion.IsCompleted)
            {
                conn.Abort();
            }
        }

        await Task.WhenAll(activeConnections.Select(static c => c.Completion)).ConfigureAwait(false);
        connections.Clear();
        currentCts?.Dispose();
        currentCert?.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task AcceptLoopAsync(TcpListener tcp, X509Certificate2 cert, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (connections.Count >= 32) { try { client.Dispose(); } catch { } continue; }

            client.NoDelay = true;
            var remoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
            var isLoopback = remoteEndPoint is not null && IPAddress.IsLoopback(remoteEndPoint.Address);
            var connectionId = Guid.NewGuid();
            var instanceId = Guid.NewGuid().ToString("N");
            var connection = new PeerConnection(this, connectionId, instanceId, isLoopback, client, cert);
            connections[connectionId] = connection;
            connection.Start();
        }
    }

    /// <summary>
    /// Creates an ephemeral self-signed RSA-2048 certificate and roundtrips it through PKCS#12 with
    /// <see cref="X509KeyStorageFlags.UserKeySet"/> so Windows Schannel under NativeAOT never fails
    /// with <c>SEC_E_NO_CREDENTIALS</c>.
    /// </summary>
    internal static X509Certificate2 CreateSchannelCompatibleCertificate(string? dnsName = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=asarnexus-coop-host",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], critical: true));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("asarnexus-coop-host");
        san.AddIpAddress(IPAddress.Loopback);
        if (!string.IsNullOrWhiteSpace(dnsName) &&
            !string.Equals(dnsName, "asarnexus-coop-host", StringComparison.OrdinalIgnoreCase))
        {
            san.AddDnsName(dnsName);
        }

        request.CertificateExtensions.Add(san.Build());

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore.AddDays(3);
        using var ephemeral = request.CreateSelfSigned(notBefore, notAfter);

        var pfxPassword = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var pfxBytes = ephemeral.Export(X509ContentType.Pkcs12, pfxPassword);
        try
        {
            var flags = OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
                : X509KeyStorageFlags.Exportable;
            return X509CertificateLoader.LoadPkcs12(pfxBytes, pfxPassword, flags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
        }
    }

    private sealed class PeerConnection
    {
        private readonly TlsPeerServer owner;
        private readonly Guid connectionId;
        private readonly string instanceId;
        private readonly bool isLoopback;
        private readonly TcpClient tcp;
        private readonly X509Certificate2 cert;
        private readonly CancellationTokenSource cts = new();
        private readonly SemaphoreSlim writeSignal = new(0, int.MaxValue);
        private readonly object cancelGate = new();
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

        private Task completion = Task.CompletedTask;
        private string? abortReason;
        private int lastReportedRtt = int.MinValue;
        private long lastRttReportTimestamp;
        private int closing;
        private int dropBulkOnClose;
        private int writeSignalPending;
        private bool ctsDisposed;

        internal PeerConnection(
            TlsPeerServer owner,
            Guid connectionId,
            string instanceId,
            bool isLoopback,
            TcpClient tcp,
            X509Certificate2 cert)
        {
            this.owner = owner;
            this.connectionId = connectionId;
            this.instanceId = instanceId;
            this.isLoopback = isLoopback;
            this.tcp = tcp;
            this.cert = cert;
        }

        internal Task Completion => completion;

        internal void Start() => completion = Task.Run(RunAsync);

        internal bool TryEnqueue(byte[] encodedFrame)
        {
            if (Volatile.Read(ref closing) != 0)
                return false;

            if (controlOutbound.Writer.TryWrite(encodedFrame))
            {
                NotifyWriter();
                return true;
            }

            // Slow client overflowed its 64-frame control outbound channel: disconnect immediately without blocking Actor.
            Abort("PEER_CONTROL_QUEUE_FULL");
            return false;
        }

        internal ValueTask<bool> SendAsync(byte[] encodedFrame, CancellationToken cancellationToken) =>
            WriteToChannelAsync(controlOutbound.Writer, encodedFrame, cancellationToken);

        internal ValueTask<bool> SendBulkAsync(byte[] encodedFrame, CancellationToken cancellationToken) =>
            WriteToChannelAsync(bulkOutbound.Writer, encodedFrame, cancellationToken);

        private async ValueTask<bool> WriteToChannelAsync(
            ChannelWriter<byte[]> writer, byte[] encodedFrame, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref closing) != 0)
                return false;

            try
            {
                await writer.WriteAsync(encodedFrame, cancellationToken).ConfigureAwait(false);
                NotifyWriter();
                return true;
            }
            catch (ChannelClosedException) { return false; }
            catch (OperationCanceledException) { return false; }
        }

        internal void EnqueueAndClose(byte[] encodedFrame)
        {
            if (Interlocked.Exchange(ref closing, 1) != 0)
                return;

            Volatile.Write(ref dropBulkOnClose, 1);
            _ = controlOutbound.Writer.TryWrite(encodedFrame);
            CompleteOutbound();
        }

        internal void DrainAndClose()
        {
            if (Interlocked.Exchange(ref closing, 1) != 0)
                return;

            Volatile.Write(ref dropBulkOnClose, 1);
            CompleteOutbound();
        }

        internal void Abort(string? reason = null)
        {
            Interlocked.CompareExchange(ref abortReason, reason, null);
            Interlocked.Exchange(ref closing, 1);
            Volatile.Write(ref dropBulkOnClose, 1);
            CompleteOutbound();
            CancelCtsSafely();
            try { tcp.Close(); }
            catch (ObjectDisposedException) { }
        }

        private void CompleteOutbound()
        {
            controlOutbound.Writer.TryComplete();
            bulkOutbound.Writer.TryComplete();
            NotifyWriter();
        }

        private void NotifyWriter()
        {
            if (Interlocked.Exchange(ref writeSignalPending, 1) != 0)
                return;

            lock (cancelGate)
            {
                if (!ctsDisposed)
                {
                    writeSignal.Release();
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

        private async Task RunAsync()
        {
            var disconnectReason = "CANCELLED";
            var authenticated = false;
            var token = cts.Token;
            try
            {
                await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    handshakeCts.CancelAfter(DefaultHandshakeTimeout);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        ClientCertificateRequired = false,
                        // Delegate protocol selection to OS Schannel (TLS 1.3 on Win11, TLS 1.2 on Win10)
                        // and reject anything below TLS 1.2 immediately below.
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, handshakeCts.Token).ConfigureAwait(false);
                }

                if (ssl.SslProtocol is not (SslProtocols.Tls13 or SslProtocols.Tls12))
                {
                    disconnectReason = "TLS_PROTOCOL_UNSUPPORTED";
                    return;
                }

                authenticated = true;
                var reader = ReadLoopAsync(ssl, token);
                var writer = WriteLoopAsync(ssl, token);
                var pinger = PingLoopAsync(token);

                var finished = await Task.WhenAny(reader, writer).ConfigureAwait(false);
                if (!token.IsCancellationRequested && finished == reader && reader.IsCompletedSuccessfully)
                    disconnectReason = "REMOTE_CLOSED";
                CancelCtsSafely();
                CompleteOutbound();

                try { await finished.ConfigureAwait(false); }
                finally
                {
                    foreach (var task in new[] { reader, writer, pinger })
                    {
                        try { await task.ConfigureAwait(false); }
                        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidDataException or SocketException) { }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                disconnectReason = "CANCELLED";
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or InvalidDataException or SocketException or ObjectDisposedException)
            {
                disconnectReason = PeerDisconnectFormatting.FormatExceptionReason(ex);
            }
            finally
            {
                owner.connections.TryRemove(connectionId, out _);
                try { tcp.Dispose(); }
                catch { }
                lock (cancelGate)
                {
                    ctsDisposed = true;
                    cts.Dispose();
                    writeSignal.Dispose();
                }
                if (authenticated)
                {
                    owner.onDisconnected(new PeerDisconnectNotice(connectionId, instanceId, Volatile.Read(ref abortReason) ?? disconnectReason));
                }
            }
        }

        private async Task ReadLoopAsync(SslStream ssl, CancellationToken ct)
        {
            var header = new byte[CoopPeerFraming.LengthPrefixBytes];
            while (!ct.IsCancellationRequested)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(owner.inactivityTimeout);
                var readToken = readCts.Token;

                int first;
                try
                {
                    first = await ssl.ReadAsync(header.AsMemory(0, 1), readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("PEER_INACTIVITY_TIMEOUT");
                }

                if (first == 0)
                {
                    return;
                }

                try
                {
                    await ssl.ReadExactlyAsync(header.AsMemory(1), readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("PEER_INACTIVITY_TIMEOUT");
                }

                if (!CoopPeerFraming.TryReadFrameLength(header, out var length))
                {
                    throw new IOException("PEER_FRAME_LENGTH_INVALID");
                }

                var payload = new byte[length];
                try
                {
                    await ssl.ReadExactlyAsync(payload, readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("PEER_INACTIVITY_TIMEOUT");
                }

                var frame = CoopPeerFraming.DecodeFramePayload(payload);
                await HandleInboundFrameAsync(frame, ct).ConfigureAwait(false);
            }
        }

        private ValueTask HandleInboundFrameAsync(CoopPeerFrame frame, CancellationToken ct)
        {
            // Keep high-frequency ping/pong traffic off the 256-slot RoomAuthorityActor mailbox.
            if (frame.Type == CoopPeerMessageTypes.PeerPing)
            {
                var ping = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerPingPayload);
                var pongFrame = CoopPeerFraming.BuildFrame(
                    frame.RequestId,
                    CoopPeerMessageTypes.PeerPong,
                    owner.roomGeneration,
                    new PeerPongPayload(ping.ClientSendTicks),
                    PeerJson.PeerPongPayload);
                _ = TryEnqueue(CoopPeerFraming.EncodeFrame(pongFrame));
                return ValueTask.CompletedTask;
            }

            if (frame.Type == CoopPeerMessageTypes.PeerPong)
            {
                var pong = CoopPeerFraming.DeserializePayload(frame.Payload, PeerJson.PeerPongPayload);
                if (pong.ClientSendTicks > 0)
                {
                    var elapsed = owner.timeProvider.GetElapsedTime(pong.ClientSendTicks);
                    if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1))
                    {
                        var rtt = (int)Math.Clamp(Math.Round(elapsed.TotalMilliseconds), 0, 60_000);
                        MaybePublishRtt(rtt);
                    }
                }

                return ValueTask.CompletedTask;
            }

            return owner.onFrame(new PeerFrameEnvelope(connectionId, instanceId, isLoopback, frame), ct);
        }

        private void MaybePublishRtt(int rttMs)
        {
            var now = owner.timeProvider.GetTimestamp();
            var prevRtt = Volatile.Read(ref lastReportedRtt);
            var prevStamp = Interlocked.Read(ref lastRttReportTimestamp);
            var deltaTooSmall = prevRtt != int.MinValue && Math.Abs(rttMs - prevRtt) < 2 &&
                                owner.timeProvider.GetElapsedTime(prevStamp) < TimeSpan.FromSeconds(5);
            if (deltaTooSmall)
            {
                return;
            }

            Volatile.Write(ref lastReportedRtt, rttMs);
            Interlocked.Exchange(ref lastRttReportTimestamp, now);
            owner.onRttSample(new PeerRttSample(connectionId, instanceId, rttMs));
        }

        private async Task WriteLoopAsync(SslStream ssl, CancellationToken ct)
        {
            while (true)
            {
                Interlocked.Exchange(ref writeSignalPending, 0);

                while (controlOutbound.Reader.TryRead(out var controlBytes))
                {
                    await WriteFrameAsync(ssl, controlBytes, ct).ConfigureAwait(false);
                }

                if (Volatile.Read(ref dropBulkOnClose) == 0 && bulkOutbound.Reader.TryRead(out var bulkBytes))
                {
                    await WriteFrameAsync(ssl, bulkBytes, ct).ConfigureAwait(false);
                    continue;
                }

                var bulkDone = Volatile.Read(ref dropBulkOnClose) != 0 || bulkOutbound.Reader.Completion.IsCompleted;
                if (controlOutbound.Reader.Completion.IsCompleted && bulkDone)
                {
                    break;
                }

                await writeSignal.WaitAsync(ct).ConfigureAwait(false);
            }

            if (Volatile.Read(ref closing) != 0 && !ct.IsCancellationRequested)
            {
                try { await ssl.ShutdownAsync().ConfigureAwait(false); }
                catch { }
            }
        }

        private async Task WriteFrameAsync(SslStream ssl, byte[] bytes, CancellationToken ct)
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(owner.writeTimeout);
            try
            {
                await ssl.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
                await ssl.FlushAsync(writeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("PEER_WRITE_TIMEOUT");
            }
        }

        private async Task PingLoopAsync(CancellationToken ct)
        {
            if (owner.pingInterval <= TimeSpan.Zero)
            {
                return;
            }

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(owner.pingInterval, owner.timeProvider, ct).ConfigureAwait(false);
                var now = owner.timeProvider.GetTimestamp();
                var pingFrame = CoopPeerFraming.BuildFrame(
                    $"ping-{now}",
                    CoopPeerMessageTypes.PeerPing,
                    owner.roomGeneration,
                    new PeerPingPayload(now),
                    PeerJson.PeerPingPayload);
                if (!TryEnqueue(CoopPeerFraming.EncodeFrame(pingFrame)))
                {
                    break;
                }
            }
        }
    }
}
