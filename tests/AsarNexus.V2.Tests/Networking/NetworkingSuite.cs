using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.V2.Tests.Networking;

public static class NetworkingSuite
{
    private static readonly CoopNetworkOptions Network = new("127.0.0.1", 1343, "FRP.example.com:13431", "frp.example.com:13432");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1795200000);
    private static readonly Guid RoomId = new("83161dee-777e-4d65-b1ef-b7a6a552b217");

    public static void Register(TestRegistry registry)
    {
        registry.Add("Networking", "ExplicitEndpoints", ExplicitEndpoints);
        registry.Add("Networking", "RejectsInvalidEndpoints", RejectsInvalidEndpoints);
        registry.Add("Networking", "InviteCarriesOnlyTcpAndSha256", InviteCarriesOnlyTcpAndSha256);
        registry.Add("Networking", "RejectsMalformedInvite", RejectsMalformedInvite);
        registry.Add("Networking", "BootstrapAndInviteCredentialsAreSeparate", BootstrapAndInviteCredentialsAreSeparate);
    }

    internal static string Invite(DateTimeOffset now) => CoopInviteWire.CreateInviteUri(
        Network, RoomId, 2, new string('a', 32), Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
        now.AddMinutes(5), now);

    private static void ExplicitEndpoints()
    {
        foreach (var host in new[] { "frp.example.com", "xn--bcher-kva.example", "8.8.8.8", "192.168.0.1", "100.90.1.2", "127.0.0.1" })
        {
            var network = Network with { AdvertisedTcpEndpoint = $"{host}:1", AdvertisedUdpEndpoint = $"{host}:65535" };
            TestAssert.True(CoopNetworkValidator.Validate(network, out _, out _), $"Rejected {host}");
        }
        TestAssert.True(CoopNetworkValidator.Validate(Network with { ListenAddress = "0.0.0.0" }, out _, out _), "Wildcard bind");
    }

    private static void RejectsInvalidEndpoints()
    {
        foreach (var value in new[] { "", "frp.example.com", "localhost:5", "0.0.0.0:1", "224.0.0.9:2",
            "198.18.0.5:3", "198.19.255.255:3", "255.255.255.255:5", "169.254.1.1:12", " 8.8.8.8:12",
            "frp.example.com:65536", "10.0.0.1:0", "example.123:12", "example-.com:12", "127.1:5",
            "127.00.0.1:5", "example.com:1\0" })
        {
            TestAssert.True(!CoopNetworkValidator.Validate(Network with { AdvertisedTcpEndpoint = value }, out var field, out _), $"Invalid TCP {value}");
            TestAssert.Equal("AdvertisedTcpEndpoint", field, "Report TCP field");
            TestAssert.True(!CoopNetworkValidator.Validate(Network with { AdvertisedUdpEndpoint = value }, out field, out _), $"Invalid UDP {value}");
            TestAssert.Equal("AdvertisedUdpEndpoint", field, "Report UDP field");
        }
        TestAssert.True(!CoopNetworkValidator.Validate(Network with { ListenAddress = "169.254.1.1" }, out _, out _), "Link local bind");
        TestAssert.True(!CoopNetworkValidator.Validate(Network with { ListenPort = 65536 }, out _, out _), "Invalid bind port");
    }

    private static void InviteCarriesOnlyTcpAndSha256()
    {
        var uri = Invite(Now);
        var invite = CoopInviteWire.ParseInviteUri(uri, Now);
        TestAssert.Equal(RoomId, invite.RoomId, "Room ID roundtrip");
        TestAssert.Equal("frp.example.com:13431", invite.AdvertisedTcpEndpoint, "Canonical TCP endpoint");
        TestAssert.Equal(32, Convert.FromHexString(invite.Fingerprint).Length, "SHA-256 bytes");
        using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(uri.AsSpan(CoopInviteWire.Prefix.Length)));
        var endpoints = document.RootElement.GetProperty("eps");
        TestAssert.Equal(1, endpoints.GetArrayLength(), "Exactly one advertised endpoint");
        TestAssert.Equal(invite.AdvertisedTcpEndpoint, endpoints[0].GetString(), "TCP used in eps");
        TestAssert.True(!document.RootElement.GetRawText().Contains("13432"), "UDP is omitted");
    }

    private static void RejectsMalformedInvite()
    {
        var uri = Invite(Now);
        var json = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(uri.AsSpan(CoopInviteWire.Prefix.Length)));
        var fingerprint = CoopInviteWire.ParseInviteUri(uri, Now).Fingerprint;
        foreach (var malformed in new[] { fingerprint[1..], fingerprint + "0", new string('G', 64), fingerprint.ToUpperInvariant() })
            Reject(CoopInviteWire.Prefix + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json.Replace(fingerprint, malformed))), "INVITE_FINGERPRINT_INVALID");

        Reject(CoopInviteWire.Prefix + Base64Url.EncodeToString(Encoding.UTF8.GetBytes("{\"v\":1," + json[1..])), "INVITE_PAYLOAD_INVALID");
        Reject(CoopInviteWire.Prefix + new string('a', 1024), "INVITE_URI_TOO_LONG");
        Reject(uri.Replace("://join/", "://bootstrap/"), "INVITE_URI_INVALID");
        Reject(uri + "#fragment", "INVITE_URI_INVALID");
        Reject(uri, "INVITE_EXPIRY_INVALID", Now.AddMinutes(5));
    }

    private static void Reject(string uri, string code, DateTimeOffset? now = null)
    {
        try { CoopInviteWire.ParseInviteUri(uri, now ?? Now); }
        catch (CoopInviteWireException ex)
        {
            TestAssert.Equal(code, ex.Code, "Invite validation code");
            return;
        }
        throw new InvalidOperationException("Malformed invite accepted.");
    }

    private static void BootstrapAndInviteCredentialsAreSeparate()
    {
        var secret = LocalBootstrapSecret.FromBytes(new byte[32]);
        var wire = secret.ExportForLocalControl();
        TestAssert.True(secret.Matches(LocalBootstrapSecret.Parse(wire)!), "Protected local credential roundtrip");
        TestAssert.True(!secret.ToString()!.Contains(wire), "Local secret must not be formatted into diagnostics");
        TestAssert.True(LocalBootstrapSecret.Parse(CoopInviteWire.ParseInviteUri(Invite(Now), Now).InviteToken) is null,
            "Invite token is not a local control credential");
        var route = CoopPeerRoute.ForAuthenticatedInvite(new EndpointTarget("frp.example.com", 13432));
        TestAssert.Equal(PeerOriginKind.AuthenticatedRemotePeer, route.Origin, "Invite origin");
        TestAssert.Equal("frp.example.com:13432", route.GameEndpoint.ToString(), "UDP handoff");
        var stagedRejected = false;
        try { _ = new CoopPeerRoute(PeerOriginKind.LocalControlStaged, new EndpointTarget("127.0.0.1", 1343)); }
        catch (ArgumentException) { stagedRejected = true; }
        TestAssert.True(stagedRejected, "LocalControlStaged cannot construct CoopPeerRoute");
        var roomOptions = new CoopRoomOptions(Network);
        TestAssert.Equal(Network, roomOptions.Network, "CoopRoomOptions preserves explicit network options");
    }
}
