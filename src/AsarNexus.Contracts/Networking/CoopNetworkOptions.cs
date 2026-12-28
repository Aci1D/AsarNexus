using AsarNexus.Contracts.Coop;

namespace AsarNexus.Contracts.Networking;

public sealed record CoopNetworkOptions(
    string ListenAddress,
    int ListenPort,
    string AdvertisedTcpEndpoint,
    string AdvertisedUdpEndpoint);

public sealed record CoopRoomOptions(
    CoopNetworkOptions Network,
    string? DsRuntimeRoot = null,
    OverlayProgramSource OverlayProgramSource = OverlayProgramSource.StorePackage,
    string? OverlayUnpackedProgramRoot = null,
    string? OverlayX1SourceRoot = null,
    bool LocalLeaderHosted = true,
    bool ReusableInvite = true);

public static class CoopNetworkValidator
{
    public static bool Validate(CoopNetworkOptions? options, out string field, out string errorCode)
    {
        field = nameof(CoopRoomOptions.Network);
        errorCode = "NETWORK_REQUIRED";
        if (options is null)
            return false;

        field = nameof(options.ListenAddress);
        errorCode = "LISTEN_ADDRESS_INVALID";
        if (!EndpointTarget.TryReadIpv4(options.ListenAddress, out var address) ||
            (address != 0 && !EndpointTarget.IsUnicastIpv4(address, advertise: false)))
            return false;

        field = nameof(options.ListenPort);
        errorCode = "LISTEN_PORT_INVALID";
        if (options.ListenPort is < 1 or > 65535)
            return false;

        field = nameof(options.AdvertisedTcpEndpoint);
        if (!EndpointTarget.TryParse(options.AdvertisedTcpEndpoint, out _, out errorCode))
            return false;

        field = nameof(options.AdvertisedUdpEndpoint);
        if (!EndpointTarget.TryParse(options.AdvertisedUdpEndpoint, out _, out errorCode))
            return false;

        field = "";
        return true;
    }
}
