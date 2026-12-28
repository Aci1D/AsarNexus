using System.Globalization;
using System.Net;
using System.Text;

namespace AsarNexus.Launcher.VirtualLan;

/// <summary>
/// Pure deterministic TOML generator and peer-URI validator for EasyTier No-TUN sessions.
/// </summary>
public static class EasyTierConfigBuilder
{
    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "tcp", "udp", "ws", "wss", "wg", "quic", "http", "https", "txt", "srv",
    };

    public static bool TryNormalizePeerUri(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > 256)
            return false;

        foreach (var c in trimmed)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\'' or '\\')
                return false;
        }

        var candidate = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : "tcp://" + trimmed;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return false;

        if (!AllowedSchemes.Contains(uri.Scheme) || string.IsNullOrWhiteSpace(uri.Host))
            return false;

        if (uri.Scheme is "tcp" or "udp" or "wg" or "quic" && uri.Port is <= 0 or > 65535)
            return false;

        normalized = candidate;
        return true;
    }

    public static (IReadOnlyList<string> Valid, IReadOnlyList<string> Invalid) ParsePeerList(string? rawText)
    {
        var valid = new List<string>();
        var invalid = new List<string>();
        if (string.IsNullOrWhiteSpace(rawText))
            return (valid, invalid);

        var tokens = rawText.Split(['\r', '\n', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            var trimmed = token.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            if (TryNormalizePeerUri(trimmed, out var uri))
            {
                if (!valid.Contains(uri, StringComparer.OrdinalIgnoreCase))
                    valid.Add(uri);
            }
            else
            {
                invalid.Add(trimmed);
            }
        }

        return (valid, invalid);
    }

    public static string SanitizeHostname(string? raw, string fallback)
    {
        var sb = new StringBuilder(32);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var c in raw.Trim())
            {
                if (sb.Length >= 32)
                    break;
                if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                    sb.Append(c);
            }
        }

        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    public static string BuildHostToml(
        string instanceName,
        string hostname,
        string networkName,
        string networkSecret,
        string hostVirtualIp,
        int hostTcpPort,
        int hostUdpPort,
        IReadOnlyList<string> relayPeers)
    {
        var hasLoopbackPeer = HasLoopbackPeer(relayPeers);
        var sb = new StringBuilder(1024);
        sb.Append("instance_name = ").AppendLine(QuoteToml(instanceName));
        sb.Append("hostname = ").AppendLine(QuoteToml(SanitizeHostname(hostname, "asar-host")));
        sb.Append("ipv4 = ").AppendLine(QuoteToml(string.Create(
            CultureInfo.InvariantCulture, $"{hostVirtualIp}/{VirtualLanDefaults.HostVirtualPrefixLength}")));
        AppendStringArray(sb, "listeners", ["tcp://0.0.0.0:0", "udp://0.0.0.0:0"]);
        AppendStringArray(sb, "tcp_whitelist", [hostTcpPort.ToString(CultureInfo.InvariantCulture)]);
        AppendStringArray(sb, "udp_whitelist", [hostUdpPort.ToString(CultureInfo.InvariantCulture)]);
        sb.AppendLine();

        AppendIdentityAndPeers(sb, networkName, networkSecret, relayPeers);
        AppendCommonFlags(sb, hasLoopbackPeer);
        return sb.ToString();
    }

    public static string BuildGuestToml(
        string instanceName,
        string hostname,
        string networkName,
        string networkSecret,
        string hostVirtualIp,
        int hostTcpPort,
        int hostUdpPort,
        int localTcpPort,
        int localUdpPort,
        IReadOnlyList<string> relayPeers)
    {
        var hasLoopbackPeer = HasLoopbackPeer(relayPeers);
        var sb = new StringBuilder(1024);
        sb.Append("instance_name = ").AppendLine(QuoteToml(instanceName));
        sb.Append("hostname = ").AppendLine(QuoteToml(SanitizeHostname(hostname, "asar-guest")));
        sb.AppendLine("dhcp = true");
        AppendStringArray(sb, "listeners", hasLoopbackPeer ? [] : ["tcp://0.0.0.0:0", "udp://0.0.0.0:0"]);
        sb.AppendLine();

        AppendIdentityAndPeers(sb, networkName, networkSecret, relayPeers);
        AppendPortForward(sb, "tcp", localTcpPort, hostVirtualIp, hostTcpPort);
        AppendPortForward(sb, "udp", localUdpPort, hostVirtualIp, hostUdpPort);
        AppendCommonFlags(sb, hasLoopbackPeer);
        return sb.ToString();
    }

    private static bool HasLoopbackPeer(IReadOnlyList<string> relayPeers)
    {
        for (var i = 0; i < relayPeers.Count; i++)
        {
            if (Uri.TryCreate(relayPeers[i], UriKind.Absolute, out var uri) &&
                (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                 (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip))))
            {
                return true;
            }
        }
        return false;
    }

    private static void AppendIdentityAndPeers(StringBuilder sb, string networkName, string networkSecret, IReadOnlyList<string> relayPeers)
    {
        sb.AppendLine("[network_identity]");
        sb.Append("network_name = ").AppendLine(QuoteToml(networkName));
        sb.Append("network_secret = ").AppendLine(QuoteToml(networkSecret));
        sb.AppendLine();

        foreach (var peer in relayPeers)
        {
            if (string.IsNullOrWhiteSpace(peer))
                continue;
            sb.AppendLine("[[peer]]");
            sb.Append("uri = ").AppendLine(QuoteToml(peer));
            sb.AppendLine();
        }
    }

    private static void AppendCommonFlags(StringBuilder sb, bool disableBindDevice)
    {
        sb.AppendLine("[flags]");
        sb.AppendLine("no_tun = true");
        sb.AppendLine("latency_first = true");
        sb.AppendLine("enable_kcp_proxy = true");
        sb.AppendLine("relay_network_whitelist = \"\"");
        if (disableBindDevice)
            sb.AppendLine("bind_device = false");
    }

    private static void AppendPortForward(StringBuilder sb, string proto, int localPort, string hostVirtualIp, int remotePort)
    {
        sb.AppendLine("[[port_forward]]");
        sb.Append("proto = ").AppendLine(QuoteToml(proto));
        sb.Append("bind_addr = ").AppendLine(QuoteToml(string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{localPort}")));
        sb.Append("dst_addr = ").AppendLine(QuoteToml(string.Create(CultureInfo.InvariantCulture, $"{hostVirtualIp}:{remotePort}")));
        sb.AppendLine();
    }

    private static void AppendStringArray(StringBuilder sb, string key, IReadOnlyList<string> items)
    {
        sb.Append(key).Append(" = [");
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");
            sb.Append(QuoteToml(items[i]));
        }
        sb.AppendLine("]");
    }

    private static string QuoteToml(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
