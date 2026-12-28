using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Networking;

/// <summary>
/// Host-side <c>1343/udp</c> bidirectional connectivity probe operating during Staging and InForgeLobby.
/// Replies only to constant-time HMAC-verified 48-byte <c>"UPRB"</c> pings for active seats, records
/// monotonic server-side receipt timestamps to prevent spoofed client reports, and completely closes
/// its underlying socket on <see cref="StopAsync"/> before handing off <c>1343/udp</c> to LocalDS.
/// </summary>
public sealed class UdpConnectivityProbe : IAsyncDisposable
{
    public const int DefaultPort = 1343;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    private readonly IPAddress bindAddress;
    private readonly int requestedPort;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<Guid, SessionEntry> sessions = new();
    private readonly Action<Guid, byte, IPEndPoint>? onVerifiedPing;
    private readonly object lifecycleGate = new();

    private Socket? socket;
    private CancellationTokenSource? loopCts;
    private Task? receiveLoop;
    private long droppedPackets;
    private long verifiedPings;

    public UdpConnectivityProbe(
        IPAddress bindAddress,
        int port = DefaultPort,
        TimeProvider? timeProvider = null,
        Action<Guid, byte, IPEndPoint>? onVerifiedPing = null)
    {
        if (bindAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("UDP connectivity probe requires an IPv4 bind address.", nameof(bindAddress));
        }

        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "UDP probe port must be 0..65535.");
        }

        this.bindAddress = bindAddress;
        requestedPort = port;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.onVerifiedPing = onVerifiedPing;
    }

    public bool IsRunning => Volatile.Read(ref socket) is not null;
    public int BoundPort { get; private set; }
    public int ConfiguredPort => requestedPort;
    public int LastBoundPort { get; private set; }
    public int EffectivePort => BoundPort > 0 ? BoundPort : (LastBoundPort > 0 ? LastBoundPort : requestedPort);
    public long DroppedPackets => Interlocked.Read(ref droppedPackets);
    public long VerifiedPings => Interlocked.Read(ref verifiedPings);

    public void Start()
    {
        lock (lifecycleGate)
        {
            if (socket is not null)
            {
                return;
            }

            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                udp.ExclusiveAddressUse = true;
                DisableUdpConnReset(udp);
                if (requestedPort == 0 && LastBoundPort > 0)
                {
                    try { udp.Bind(new IPEndPoint(bindAddress, LastBoundPort)); }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                    {
                        udp.Bind(new IPEndPoint(bindAddress, 0));
                    }
                }
                else
                {
                    udp.Bind(new IPEndPoint(bindAddress, requestedPort));
                }

                BoundPort = ((IPEndPoint)udp.LocalEndPoint!).Port;
                LastBoundPort = BoundPort;
                var cts = new CancellationTokenSource();
                Volatile.Write(ref socket, udp);
                loopCts = cts;
                receiveLoop = Task.Run(() => ReceiveLoopAsync(udp, cts.Token));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                udp.Dispose();
                throw new ForgeOperationException(
                    "UDP_1343_PORT_IN_USE",
                    $"Could not bind UDP connectivity probe on {bindAddress}:{requestedPort} ({ex.SocketErrorCode}).",
                    ex);
            }
            catch
            {
                udp.Dispose();
                throw;
            }
        }
    }

    public void RegisterSession(Guid probeSessionId, byte seatSlot, ReadOnlySpan<byte> probeSecret)
    {
        if (probeSessionId == Guid.Empty)
        {
            throw new ArgumentException("ProbeSessionId must be non-empty.", nameof(probeSessionId));
        }

        if (seatSlot > UdpProbeWire.MaxSeatSlot)
        {
            throw new ArgumentOutOfRangeException(nameof(seatSlot), seatSlot, "Seat slot must be 0..3.");
        }

        if (probeSecret.Length != UdpProbeWire.ProbeSecretBytes)
        {
            throw new ArgumentException("Probe secret must be exactly 32 bytes.", nameof(probeSecret));
        }

        sessions[probeSessionId] = new SessionEntry(seatSlot, probeSecret.ToArray());
    }

    public void UnregisterSession(Guid probeSessionId) => sessions.TryRemove(probeSessionId, out _);

    public void ClearSessions() => sessions.Clear();

    public bool HasRecentServerReceipt(Guid probeSessionId, TimeSpan maxAge)
    {
        if (maxAge < TimeSpan.Zero || !sessions.TryGetValue(probeSessionId, out var entry))
        {
            return false;
        }

        if (Volatile.Read(ref entry.HasReceived) == 0)
        {
            return false;
        }

        var lastTimestamp = Interlocked.Read(ref entry.LastReceiptTimestamp);
        var elapsed = timeProvider.GetElapsedTime(lastTimestamp);
        return elapsed >= TimeSpan.Zero && elapsed <= maxAge;
    }

    public async Task StopAsync()
    {
        Socket? currentSocket;
        CancellationTokenSource? currentCts;
        Task? currentLoop;

        lock (lifecycleGate)
        {
            currentSocket = socket;
            currentCts = loopCts;
            currentLoop = receiveLoop;
            socket = null;
            loopCts = null;
            receiveLoop = null;
            BoundPort = 0;
        }

        if (currentCts is not null)
        {
            try { await currentCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        if (currentSocket is not null)
        {
            try { currentSocket.Close(); }
            catch (ObjectDisposedException) { }
            currentSocket.Dispose();
        }

        if (currentLoop is not null)
        {
            try { await currentLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        currentCts?.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task ReceiveLoopAsync(Socket udp, CancellationToken cancellationToken)
    {
        var receiveBuffer = new byte[256];
        var pongBuffer = new byte[UdpProbeWire.PacketSize];
        EndPoint anyRemote = new IPEndPoint(IPAddress.Any, 0);

        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await udp.ReceiveFromAsync(receiveBuffer, SocketFlags.None, anyRemote, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (cancellationToken.IsCancellationRequested ||
                                             ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted or SocketError.NotSocket)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (result.ReceivedBytes != UdpProbeWire.PacketSize)
            {
                Interlocked.Increment(ref droppedPackets);
                continue;
            }

            var datagram = receiveBuffer.AsSpan(0, UdpProbeWire.PacketSize);
            if (!UdpProbeWire.TryPeekSession(datagram, out var sessionId, out var seatSlot, out var kind) ||
                kind != UdpProbeKind.Ping ||
                !sessions.TryGetValue(sessionId, out var entry) ||
                entry.SeatSlot != seatSlot ||
                !UdpProbeWire.TryDecodeVerified(datagram, entry.ProbeSecret, out var packet))
            {
                Interlocked.Increment(ref droppedPackets);
                continue;
            }

            Interlocked.Exchange(ref entry.LastReceiptTimestamp, timeProvider.GetTimestamp());
            Volatile.Write(ref entry.HasReceived, 1);
            Interlocked.Increment(ref verifiedPings);

            UdpProbeWire.Encode(packet with { Kind = UdpProbeKind.Pong }, entry.ProbeSecret, pongBuffer);
            try
            {
                await udp.SendToAsync(pongBuffer, SocketFlags.None, result.RemoteEndPoint, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // Transient per-packet send failure must not tear down the probe socket.
            }

            if (onVerifiedPing is not null && result.RemoteEndPoint is IPEndPoint remoteIp)
            {
                try { onVerifiedPing(sessionId, seatSlot, remoteIp); }
                catch { /* Diagnostics callback must never abort the receive loop. */ }
            }
        }
    }

    internal static void DisableUdpConnReset(Socket udp)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            udp.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }
    }

    private sealed class SessionEntry(byte seatSlot, byte[] probeSecret)
    {
        internal byte SeatSlot { get; } = seatSlot;
        internal byte[] ProbeSecret { get; } = probeSecret;
        internal long LastReceiptTimestamp;
        internal int HasReceived;
    }
}
