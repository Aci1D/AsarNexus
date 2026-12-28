using System.Net;
using System.Net.Sockets;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Networking;

/// <summary>
/// Session-scoped client UDP relay sending to a fixed remote IPv4 endpoint and accepting
/// replies from any port on that IPv4 address. The local socket listens on loopback.
/// Disables Windows <c>SIO_UDP_CONNRESET</c> on both sockets so transient remote ICMP Port Unreachable
/// errors cannot destroy the relay.
/// </summary>
public sealed class ClientUdpRelay : IAsyncDisposable
{
    public const int DefaultLocalPort = 1343;
    private const int MaxDatagramBytes = 65535;
    private const int ReceiveBufferBytes = 4 * 1024 * 1024;
    private const int SendBufferBytes = 1024 * 1024;

    private readonly IPEndPoint remoteEndPoint;
    private readonly SocketAddress expectedRemoteAddress;
    private readonly int requestedLocalPort;
    private readonly object lifecycleGate = new();

    private Socket? localSocket;
    private Socket? remoteSocket;
    private CancellationTokenSource? pumpCts;
    private Task? localToRemoteTask;
    private Task? remoteToLocalTask;
    private Task? stopTask;
    private SocketAddress? lastClientAddress;
    private int activePumps;
    private long forwardedToRemote;
    private long forwardedToLocal;
    private long droppedSourceMismatch;
    private long sendErrors;
    private long receiveErrors;

    public ClientUdpRelay(IPEndPoint remoteEndPoint, int localPort = DefaultLocalPort)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        if (remoteEndPoint.AddressFamily != AddressFamily.InterNetwork || remoteEndPoint.Port is < 1 or > 65535)
        {
            throw new ArgumentException("Remote endpoint must be a valid IPv4 endpoint.", nameof(remoteEndPoint));
        }

        if (localPort is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(localPort), localPort, "Local relay port must be 0..65535.");
        }

        this.remoteEndPoint = remoteEndPoint;
        expectedRemoteAddress = remoteEndPoint.Serialize();
        requestedLocalPort = localPort;
    }

    public bool IsRunning => Volatile.Read(ref localSocket) is not null && Volatile.Read(ref activePumps) == 2;
    public int LocalPort { get; private set; }
    public IPEndPoint RemoteEndPoint => remoteEndPoint;
    public long ForwardedToRemote => Interlocked.Read(ref forwardedToRemote);
    public long ForwardedToLocal => Interlocked.Read(ref forwardedToLocal);
    public long DroppedSourceMismatch => Interlocked.Read(ref droppedSourceMismatch);
    public long SendErrors => Interlocked.Read(ref sendErrors);
    public long ReceiveErrors => Interlocked.Read(ref receiveErrors);

    public void Start()
    {
        string bufferDiagnostics;
        lock (lifecycleGate)
        {
            if (localSocket is not null || stopTask is { IsCompleted: false })
            {
                return;
            }

            Socket? local = null;
            Socket? remote = null;
            try
            {
                local = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                local.ExclusiveAddressUse = true;
                UdpConnectivityProbe.DisableUdpConnReset(local);
                local.Bind(new IPEndPoint(IPAddress.Loopback, requestedLocalPort));

                remote = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                UdpConnectivityProbe.DisableUdpConnReset(remote);
                remote.Bind(new IPEndPoint(IPAddress.Any, 0));

                var localPort = ((IPEndPoint)local.LocalEndPoint!).Port;
                var localReceive = ConfigureBuffer(local, SocketOptionName.ReceiveBuffer, ReceiveBufferBytes);
                var localSend = ConfigureBuffer(local, SocketOptionName.SendBuffer, SendBufferBytes);
                var remoteReceive = ConfigureBuffer(remote, SocketOptionName.ReceiveBuffer, ReceiveBufferBytes);
                var remoteSend = ConfigureBuffer(remote, SocketOptionName.SendBuffer, SendBufferBytes);
                bufferDiagnostics = $"[UdpRelay] SocketBuffers localPort={localPort} remote={remoteEndPoint} " +
                    $"localReceiveBytes={localReceive} localSendBytes={localSend} remoteReceiveBytes={remoteReceive} remoteSendBytes={remoteSend}";

                LocalPort = localPort;
                var cts = new CancellationTokenSource();
                Volatile.Write(ref localSocket, local);
                Volatile.Write(ref remoteSocket, remote);
                pumpCts = cts;
                Volatile.Write(ref activePumps, 2);
                localToRemoteTask = Task.Run(() => PumpAsync(local, remote, toRemote: true, localPort, cts.Token));
                remoteToLocalTask = Task.Run(() => PumpAsync(remote, local, toRemote: false, localPort, cts.Token));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                local?.Dispose();
                remote?.Dispose();
                throw new ForgeOperationException(
                    "CLIENT_UDP_RELAY_PORT_IN_USE",
                    $"Could not bind local UDP relay on 127.0.0.1:{requestedLocalPort} ({ex.SocketErrorCode}).",
                    ex);
            }
            catch
            {
                local?.Dispose();
                remote?.Dispose();
                throw;
            }
        }
        Console.Error.WriteLine(bufferDiagnostics);
    }

    public Task StopAsync()
    {
        lock (lifecycleGate)
        {
            if (localSocket is not { } local)
                return stopTask ?? Task.CompletedTask;

            var remote = remoteSocket!;
            var cts = pumpCts!;
            var outbound = localToRemoteTask!;
            var inbound = remoteToLocalTask!;
            Volatile.Write(ref localSocket, null);
            Volatile.Write(ref remoteSocket, null);
            pumpCts = null;
            localToRemoteTask = null;
            remoteToLocalTask = null;
            LocalPort = 0;
            stopTask = Task.Run(async () =>
            {
                using (cts)
                {
                    await cts.CancelAsync().ConfigureAwait(false);
                    local.Dispose();
                    remote.Dispose();
                    await Task.WhenAll(outbound, inbound).ConfigureAwait(false);
                }
                Volatile.Write(ref lastClientAddress, null);
            });
            return stopTask;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    internal void ForceCloseRemoteSocketForTesting() => Volatile.Read(ref remoteSocket)?.Dispose();

    private async Task PumpAsync(Socket source, Socket destination, bool toRemote, int localPort, CancellationToken ct)
    {
        var name = toRemote ? "local-to-remote" : "remote-to-local";
        var buffer = new byte[MaxDatagramBytes];
        var receivedAddress = new SocketAddress(AddressFamily.InterNetwork);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int length;
                try
                {
                    length = await source.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, receivedAddress, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (SocketException ex) when (ct.IsCancellationRequested ||
                    ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted or SocketError.NotSocket)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        var count = Interlocked.Increment(ref receiveErrors);
                        Console.Error.WriteLine($"[UdpRelay] Pump {name} exited unexpectedly localPort={localPort} remote={remoteEndPoint} reason=SocketError:{ex.SocketErrorCode} ReceiveErrors={count}");
                    }
                    break;
                }
                catch (SocketException ex)
                {
                    if (Interlocked.Increment(ref receiveErrors) == 1)
                        Console.Error.WriteLine($"[UdpRelay] ReceiveErrors=1 pump={name} localPort={localPort} remote={remoteEndPoint} reason=SocketError:{ex.SocketErrorCode}");
                    continue;
                }
                if (length <= 0)
                    continue;

                if (toRemote ? receivedAddress[4] != 127 : !SameIpv4Address(receivedAddress, expectedRemoteAddress))
                {
                    var count = Interlocked.Increment(ref droppedSourceMismatch);
                    if (count == 1 || count % 256 == 0)
                    {
                        var actual = new IPEndPoint(IPAddress.Any, 0).Create(receivedAddress);
                        var expected = toRemote ? "127.0.0.0/8" : remoteEndPoint.Address.ToString();
                        Console.Error.WriteLine($"[UdpRelay] DroppedSourceMismatch={count} pump={name} localPort={localPort} expected={expected} actual={actual}");
                    }
                    continue;
                }

                var clientAddress = Volatile.Read(ref lastClientAddress);
                if (toRemote && (clientAddress is null || !SameIpv4Endpoint(receivedAddress, clientAddress)))
                {
                    var copy = new SocketAddress(AddressFamily.InterNetwork);
                    receivedAddress.Buffer.Span.CopyTo(copy.Buffer.Span);
                    Volatile.Write(ref lastClientAddress, copy);
                }

                var target = toRemote ? expectedRemoteAddress : clientAddress;
                if (target is null)
                    continue;

                try
                {
                    await destination.SendToAsync(buffer.AsMemory(0, length), SocketFlags.None, target, ct)
                        .ConfigureAwait(false);
                    Interlocked.Increment(ref (toRemote ? ref forwardedToRemote : ref forwardedToLocal));
                }
                catch (SocketException ex) when (!ct.IsCancellationRequested)
                {
                    if (Interlocked.Increment(ref sendErrors) == 1)
                        Console.Error.WriteLine($"[UdpRelay] SendErrors=1 pump={name} localPort={localPort} remote={remoteEndPoint} reason=SocketError:{ex.SocketErrorCode}");
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                var count = Interlocked.Increment(ref receiveErrors);
                Console.Error.WriteLine($"[UdpRelay] Pump {name} exited unexpectedly localPort={localPort} remote={remoteEndPoint} reason={PeerDisconnectFormatting.FormatExceptionReason(ex)} ReceiveErrors={count}");
            }
        }
        finally
        {
            Interlocked.Decrement(ref activePumps);
        }
    }

    private static bool SameIpv4Endpoint(SocketAddress left, SocketAddress right) =>
        left.Buffer.Span.Slice(2, 6).SequenceEqual(right.Buffer.Span.Slice(2, 6));

    private static bool SameIpv4Address(SocketAddress left, SocketAddress right) =>
        left.Buffer.Span.Slice(4, 4).SequenceEqual(right.Buffer.Span.Slice(4, 4));

    private static string ConfigureBuffer(Socket socket, SocketOptionName option, int requestedBytes)
    {
        var setError = string.Empty;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, option, requestedBytes);
        }
        catch (SocketException ex)
        {
            setError = $"(requestedBytes={requestedBytes},setError=SocketError:{ex.SocketErrorCode})";
        }

        try
        {
            return $"{socket.GetSocketOption(SocketOptionLevel.Socket, option)}{setError}";
        }
        catch (SocketException ex)
        {
            return $"unknown(readError=SocketError:{ex.SocketErrorCode}){setError}";
        }
    }
}
