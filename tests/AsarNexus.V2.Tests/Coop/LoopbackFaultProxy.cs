using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace AsarNexus.V2.Tests.Coop;

internal sealed class LoopbackFaultProxy : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<TcpLeg> legs = new();
    private readonly IPEndPoint target;
    private readonly TcpListener? listener;
    private readonly UdpClient? udp;
    private readonly Task pump;
    private volatile bool blackhole;

    private LoopbackFaultProxy(IPEndPoint target, bool tcp, Func<bool, int, bool>? drop)
    {
        this.target = target;
        if (tcp)
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Endpoint = (IPEndPoint)listener.LocalEndpoint;
            pump = AcceptAsync(listener, stop.Token);
        }
        else
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Endpoint = (IPEndPoint)udp.Client.LocalEndPoint!;
            pump = ForwardUdpAsync(udp, drop, stop.Token);
        }
    }

    internal static LoopbackFaultProxy Tcp(int targetPort) => new(new(IPAddress.Loopback, targetPort), true, null);

    // The predicate sees independent 1-based sequence numbers for outgoing and returning packets.
    internal static LoopbackFaultProxy Udp(int targetPort, Func<bool, int, bool>? drop = null) =>
        new(new(IPAddress.Loopback, targetPort), false, drop);

    internal IPEndPoint Endpoint { get; }
    internal int BlackholedTcpConnections => legs.Count(leg => leg.AcceptedInBlackhole);

    internal void SetBlackhole(bool enabled)
    {
        blackhole = enabled;
        if (!enabled)
        {
            // Retire dials whose TLS records were dropped. A fresh stream must negotiate from byte zero.
            foreach (var leg in legs.Where(leg => leg.AcceptedInBlackhole))
                leg.Close();
        }
    }

    internal Task DisconnectClientKeepingHostHalfOpen(bool reset = false)
    {
        var original = legs.First();
        original.DetachClient(reset);
        return original.HostClosed.Task;
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                var leg = new TcpLeg(client, blackhole);
                legs.Enqueue(leg);
                leg.Forwarding = ForwardTcpAsync(leg, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task ForwardTcpAsync(TcpLeg leg, CancellationToken ct)
    {
        try
        {
            await leg.Upstream.ConnectAsync(target.Address, target.Port, ct);
            var client = leg.Client.GetStream();
            var host = leg.Upstream.GetStream();
            // Termination of the downstream pump deliberately does not close the upstream socket.
            await Task.WhenAll(CopyAsync(client, host, downlink: false), CopyAsync(host, client, downlink: true));

            async Task CopyAsync(NetworkStream source, NetworkStream destination, bool downlink)
            {
                var buffer = new byte[16 * 1024];
                try
                {
                    int length;
                    while ((length = await source.ReadAsync(buffer, ct)) != 0)
                    {
                        if (!blackhole && !leg.Detached && !leg.AcceptedInBlackhole)
                            await destination.WriteAsync(buffer.AsMemory(0, length), ct);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
                finally
                {
                    if (downlink)
                        leg.HostClosed.TrySetResult();
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
        finally
        {
            leg.Close();
        }
    }

    private async Task ForwardUdpAsync(UdpClient socket, Func<bool, int, bool>? drop, CancellationToken ct)
    {
        IPEndPoint? client = null;
        var uploads = 0;
        var downloads = 0;
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(ct);
                var down = received.RemoteEndPoint.Equals(target);
                if (!down)
                    client = received.RemoteEndPoint;
                var sequence = down ? ++downloads : ++uploads;
                var destination = down ? client : target;
                if (destination is not null && !blackhole && drop?.Invoke(down, sequence) != true)
                    await socket.SendAsync(received.Buffer, destination, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await pump;
        listener?.Stop();
        udp?.Dispose();
        foreach (var leg in legs)
            leg.Close();
        await Task.WhenAll(legs.Select(leg => leg.Forwarding));
        stop.Dispose();
    }

    private sealed class TcpLeg(TcpClient client, bool acceptedInBlackhole)
    {
        internal TcpClient Client { get; } = client;
        internal TcpClient Upstream { get; } = new() { NoDelay = true };
        internal bool AcceptedInBlackhole { get; } = acceptedInBlackhole;
        internal volatile bool Detached;
        internal Task Forwarding = Task.CompletedTask;
        internal TaskCompletionSource HostClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void DetachClient(bool reset)
        {
            Detached = true;
            if (reset)
                Client.Client.Close(0);
            Client.Dispose();
        }

        internal void Close()
        {
            Client.Dispose();
            Upstream.Dispose();
        }
    }
}
