using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.Probe.Core.Networking;

public sealed class EndpointResolutionException(string code, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string Code { get; } = code;
}

public readonly record struct ResolvedEndpoint(
    EndpointTarget Target,
    IPAddress Address,
    int Port,
    bool IsDomain)
{
    public IPEndPoint ToIPEndPoint() => new(Address, Port);

    public string TlsTargetHost => IsDomain ? Target.Host : "asarnexus-coop-host";
}

/// <summary>
/// Standard system DNS resolver for <see cref="EndpointTarget"/> (<c>&lt;ipv4|domain&gt;:&lt;port&gt;</c>).
/// Filters for unicast IPv4 addresses and rejects Fake-IP (<c>198.18.0.0/15</c>), loopback,
/// link-local, or multicast domain resolutions without building any custom UDP DNS client.
/// </summary>
public sealed class EndpointResolver(Func<string, CancellationToken, Task<IPAddress[]>>? dnsLookup = null)
{
    public static EndpointResolver Shared { get; } = new();

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> lookup =
        dnsLookup ?? DefaultLookupAsync;

    private static Task<IPAddress[]> DefaultLookupAsync(string host, CancellationToken ct) =>
        Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);

    public async Task<ResolvedEndpoint> ResolveAsync(string rawEndpoint, CancellationToken cancellationToken = default)
    {
        if (!EndpointTarget.TryParse(rawEndpoint, out var target, out var errorCode))
        {
            throw new EndpointResolutionException(errorCode, $"Invalid endpoint target '{rawEndpoint}'.");
        }

        return await ResolveAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResolvedEndpoint> ResolveAsync(EndpointTarget target, CancellationToken cancellationToken = default)
    {
        if (!EndpointTarget.TryParse(target.ToString(), out var canonical, out var errorCode))
        {
            throw new EndpointResolutionException(errorCode, $"Invalid endpoint target '{target}'.");
        }

        if (IPAddress.TryParse(canonical.Host, out var literal) && literal.AddressFamily == AddressFamily.InterNetwork)
        {
            if (!IsAllowedIpv4(literal, allowLoopback: true))
            {
                throw new EndpointResolutionException(
                    "ENDPOINT_HOST_INVALID",
                    $"IPv4 literal '{canonical.Host}' is not a valid unicast target.");
            }

            return new ResolvedEndpoint(canonical, literal, canonical.Port, IsDomain: false);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await lookup(canonical.Host, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SocketException ex)
        {
            throw new EndpointResolutionException(
                "ENDPOINT_DNS_RESOLUTION_FAILED",
                $"System DNS could not resolve '{canonical.Host}': {ex.Message}",
                ex);
        }

        if (addresses is null || addresses.Length == 0)
        {
            throw new EndpointResolutionException(
                "ENDPOINT_DNS_RESOLUTION_FAILED",
                $"System DNS returned no IPv4 addresses for '{canonical.Host}'.");
        }

        var sawIpv4 = false;
        foreach (var address in addresses)
        {
            var candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (candidate.AddressFamily != AddressFamily.InterNetwork)
            {
                continue;
            }

            sawIpv4 = true;
            if (IsAllowedIpv4(candidate, allowLoopback: false))
            {
                return new ResolvedEndpoint(canonical, candidate, canonical.Port, IsDomain: true);
            }
        }

        throw sawIpv4
            ? new EndpointResolutionException(
                "ENDPOINT_RESOLVED_FAKE_OR_INVALID_IP",
                $"Domain '{canonical.Host}' resolved only to a proxy Fake-IP, loopback, link-local, or non-unicast IPv4 address. Add the domain to direct proxy rules.")
            : new EndpointResolutionException(
                "ENDPOINT_DNS_RESOLUTION_FAILED",
                $"System DNS returned no IPv4 addresses for '{canonical.Host}'.");
    }

    public async Task<(bool Ok, ResolvedEndpoint Endpoint, string? ErrorCode, string? ErrorMessage)> TryResolveAsync(
        string rawEndpoint,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var resolved = await ResolveAsync(rawEndpoint, cancellationToken).ConfigureAwait(false);
            return (true, resolved, null, null);
        }
        catch (EndpointResolutionException ex)
        {
            return (false, default, ex.Code, ex.Message);
        }
    }

    internal static bool IsAllowedIpv4(IPAddress address, bool allowLoopback)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        Span<byte> octets = stackalloc byte[4];
        if (!address.TryWriteBytes(octets, out var written) || written != 4)
        {
            return false;
        }

        var value = BinaryPrimitives.ReadUInt32BigEndian(octets);
        var first = octets[0];
        if (first == 0 || first >= 224)
        {
            return false;
        }

        if (!allowLoopback && first == 127)
        {
            return false;
        }

        // Link-local 169.254.0.0/16
        if ((value >> 16) == 0xA9FEu)
        {
            return false;
        }

        // Proxy Fake-IP / benchmark range 198.18.0.0/15
        if ((value >> 17) == (0xC6120000u >> 17))
        {
            return false;
        }

        return true;
    }
}
