using System.Net;
using System.Net.Sockets;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.Probe.Core.Networking;

public readonly record struct UdpProbeBurstResult(
    bool Succeeded,
    int? RttMs,
    uint? MatchedSequence,
    string? ErrorCode = null);

public readonly record struct UdpKeepaliveUpdate(
    bool Verified,
    int? RttMs,
    int ConsecutiveFailures);

/// <summary>
/// Client-side 48-byte <c>"UPRB"</c> probe driver supporting initial burst probing (<c>150ms x 4</c>
/// within a <c>1.5s</c> window) and periodic NAT keepalive (<c>5s</c> between rounds, <c>3</c> consecutive
/// timeouts trigger degradation).
/// </summary>
public sealed class UdpProbeClient : IAsyncDisposable
{
    public static readonly TimeSpan DefaultBurstInterval = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan DefaultBurstWindow = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan DefaultKeepaliveInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultKeepaliveRetryInterval = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan DefaultKeepaliveWindow = TimeSpan.FromMilliseconds(1200);
    public const int DefaultBurstCount = 4;
    public const int DefaultKeepaliveAttempts = 2;
    public const int DefaultMaxConsecutiveFailures = 3;

    private readonly UdpProbeTicket ticket;
    private readonly byte seatSlot;
    private readonly EndpointResolver resolver;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan burstInterval;
    private readonly TimeSpan burstWindow;
    private readonly TimeSpan keepaliveInterval;
    private readonly TimeSpan keepaliveRetryInterval;
    private readonly TimeSpan keepaliveWindow;
    private readonly int burstCount;
    private readonly int maxConsecutiveFailures;

    private Socket? socket;
    private IPEndPoint? resolvedTarget;
    private uint nextSequence;
    private int disposed;

    public UdpProbeClient(
        UdpProbeTicket ticket,
        byte seatSlot,
        EndpointResolver? resolver = null,
        TimeProvider? timeProvider = null,
        TimeSpan? burstInterval = null,
        TimeSpan? burstWindow = null,
        TimeSpan? keepaliveInterval = null,
        int burstCount = DefaultBurstCount,
        int maxConsecutiveFailures = DefaultMaxConsecutiveFailures)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (seatSlot > UdpProbeWire.MaxSeatSlot)
        {
            throw new ArgumentOutOfRangeException(nameof(seatSlot), seatSlot, "Seat slot must be 0..3.");
        }

        if (ticket.ProbeSessionId == Guid.Empty || ticket.ProbeSecret is not { Length: UdpProbeWire.ProbeSecretBytes })
        {
            throw new ArgumentException("Valid UdpProbeTicket with 32-byte secret is required.", nameof(ticket));
        }

        if (burstCount < 1 || maxConsecutiveFailures < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(burstCount), "Burst and failure counts must be >= 1.");
        }

        this.ticket = ticket;
        this.seatSlot = seatSlot;
        this.resolver = resolver ?? EndpointResolver.Shared;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.burstInterval = burstInterval ?? DefaultBurstInterval;
        this.burstWindow = burstWindow ?? DefaultBurstWindow;
        this.keepaliveInterval = keepaliveInterval ?? DefaultKeepaliveInterval;
        keepaliveRetryInterval = this.burstInterval < DefaultKeepaliveRetryInterval ? this.burstInterval : DefaultKeepaliveRetryInterval;
        keepaliveWindow = this.burstWindow < DefaultKeepaliveWindow ? this.burstWindow : DefaultKeepaliveWindow;
        this.burstCount = burstCount;
        this.maxConsecutiveFailures = maxConsecutiveFailures;
    }

    public async Task<UdpProbeBurstResult> BurstProbeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var (ok, target, errorCode) = await EnsureSocketAndTargetAsync(cancellationToken).ConfigureAwait(false);
        if (!ok || target is null)
        {
            return new UdpProbeBurstResult(false, null, null, errorCode ?? "UDP_ENDPOINT_INVALID");
        }

        return await SendAndAwaitPongAsync(socket!, target, burstCount, burstInterval, burstWindow, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RunKeepaliveAsync(Action<UdpKeepaliveUpdate> onUpdate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onUpdate);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        bool ok;
        IPEndPoint? target;
        try
        {
            (ok, target, _) = await EnsureSocketAndTargetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (!ok || target is null)
        {
            onUpdate(new UdpKeepaliveUpdate(false, null, maxConsecutiveFailures));
            return;
        }

        var consecutiveFailures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(keepaliveInterval, timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            UdpProbeBurstResult probe;
            try
            {
                probe = await SendAndAwaitPongAsync(
                        socket!, target, DefaultKeepaliveAttempts, keepaliveRetryInterval, keepaliveWindow, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (probe.Succeeded)
            {
                consecutiveFailures = 0;
                onUpdate(new UdpKeepaliveUpdate(true, probe.RttMs, 0));
            }
            else
            {
                consecutiveFailures++;
                if (consecutiveFailures >= maxConsecutiveFailures)
                {
                    onUpdate(new UdpKeepaliveUpdate(false, null, consecutiveFailures));
                }
            }
        }
    }

    private async Task<(bool Ok, IPEndPoint? Target, string? ErrorCode)> EnsureSocketAndTargetAsync(CancellationToken ct)
    {
        if (socket is not null && resolvedTarget is not null)
        {
            return (true, resolvedTarget, null);
        }

        var resolution = await resolver.TryResolveAsync(ticket.TargetEndpoint, ct).ConfigureAwait(false);
        if (!resolution.Ok)
        {
            return (false, null, resolution.ErrorCode);
        }

        if (Volatile.Read(ref disposed) != 0)
        {
            return (false, null, "UDP_PROBE_CLOSED");
        }

        if (socket is null)
        {
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            UdpConnectivityProbe.DisableUdpConnReset(udp);
            udp.Bind(new IPEndPoint(IPAddress.Any, 0));
            if (Volatile.Read(ref disposed) != 0 || Interlocked.CompareExchange(ref socket, udp, null) is not null)
            {
                try { udp.Dispose(); } catch { }
                if (Volatile.Read(ref disposed) != 0)
                {
                    return (false, null, "UDP_PROBE_CLOSED");
                }
            }
        }

        if (Volatile.Read(ref disposed) != 0)
        {
            var leaked = Interlocked.Exchange(ref socket, null);
            try { leaked?.Dispose(); } catch { }
            return (false, null, "UDP_PROBE_CLOSED");
        }

        resolvedTarget = resolution.Endpoint.ToIPEndPoint();
        return (true, resolvedTarget, null);
    }

    private async Task<UdpProbeBurstResult> SendAndAwaitPongAsync(
        Socket udp,
        IPEndPoint target,
        int attempts,
        TimeSpan interval,
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        using var windowTimeoutCts = new CancellationTokenSource(window, timeProvider);
        using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, windowTimeoutCts.Token);
        var windowToken = windowCts.Token;

        var sentTimes = new Dictionary<uint, long>(attempts);
        var sendBuffer = new byte[UdpProbeWire.PacketSize];
        var receiveBuffer = new byte[256];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        var receiveTask = ReceiveMatchingPongAsync();
        try
        {
            for (var i = 0; i < attempts && !receiveTask.IsCompleted && !windowToken.IsCancellationRequested; i++)
            {
                var seq = Interlocked.Increment(ref nextSequence);
                var sendTicks = timeProvider.GetTimestamp();
                lock (sentTimes)
                {
                    sentTimes[seq] = sendTicks;
                }

                var ping = new UdpProbePacket(UdpProbeKind.Ping, seatSlot, seq, sendTicks, ticket.ProbeSessionId);
                UdpProbeWire.Encode(ping, ticket.ProbeSecret, sendBuffer);
                try
                {
                    await udp.SendToAsync(sendBuffer, SocketFlags.None, target, windowToken).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // Allow remaining attempts in the burst window.
                }

                if (i + 1 < attempts && interval > TimeSpan.Zero)
                {
                    var delayTask = Task.Delay(interval, timeProvider, windowToken);
                    var completed = await Task.WhenAny(receiveTask, delayTask).ConfigureAwait(false);
                    if (completed == receiveTask)
                    {
                        break;
                    }
                }
            }

            return await receiveTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UdpProbeBurstResult(false, null, null, "UDP_PROBE_TIMEOUT");
        }
        finally
        {
            try { await windowCts.CancelAsync().ConfigureAwait(false); } catch { }
            try { _ = await receiveTask.ConfigureAwait(false); } catch { }
        }

        async Task<UdpProbeBurstResult> ReceiveMatchingPongAsync()
        {
            while (!windowToken.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await udp.ReceiveFromAsync(receiveBuffer, SocketFlags.None, remote, windowToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (windowToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return new UdpProbeBurstResult(false, null, null, "UDP_PROBE_TIMEOUT");
                }
                catch (ObjectDisposedException)
                {
                    return new UdpProbeBurstResult(false, null, null, "UDP_PROBE_CLOSED");
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.NotSocket or SocketError.Interrupted or SocketError.Shutdown or SocketError.NetworkDown)
                    {
                        return new UdpProbeBurstResult(false, null, null, "UDP_PROBE_CLOSED");
                    }

                    continue;
                }

                if (received.ReceivedBytes != UdpProbeWire.PacketSize)
                {
                    continue;
                }

                var span = receiveBuffer.AsSpan(0, UdpProbeWire.PacketSize);
                if (!UdpProbeWire.TryDecodeVerified(span, ticket.ProbeSecret, out var pong) ||
                    pong.Kind != UdpProbeKind.Pong ||
                    pong.ProbeSessionId != ticket.ProbeSessionId ||
                    pong.SeatSlot != seatSlot)
                {
                    continue;
                }

                long sentStamp;
                lock (sentTimes)
                {
                    if (!sentTimes.TryGetValue(pong.Sequence, out sentStamp))
                    {
                        continue;
                    }
                }

                var elapsed = timeProvider.GetElapsedTime(sentStamp);
                var rttMs = (int)Math.Clamp(Math.Round(elapsed.TotalMilliseconds), 0, 60_000);
                return new UdpProbeBurstResult(true, rttMs, pong.Sequence);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new UdpProbeBurstResult(false, null, null, "UDP_PROBE_TIMEOUT");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        var udp = Interlocked.Exchange(ref socket, null);
        if (udp is not null)
        {
            try { udp.Close(); }
            catch (ObjectDisposedException) { }
            udp.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
