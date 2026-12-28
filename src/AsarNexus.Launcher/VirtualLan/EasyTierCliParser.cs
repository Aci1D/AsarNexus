using System.Globalization;
using System.Text.Json;

namespace AsarNexus.Launcher.VirtualLan;

/// <summary>
/// AOT-safe parser for <c>easytier-cli -o json peer</c> output.
/// </summary>
public static class EasyTierCliParser
{
    public static IReadOnlyList<VirtualLanPeerInfo> ParsePeerList(string? json) =>
        TryParsePeerList(json, out var peers) ? peers : [];

    public static bool TryParsePeerList(string? json, out IReadOnlyList<VirtualLanPeerInfo> peers)
    {
        peers = [];
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            var list = new List<VirtualLanPeerInfo>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var hostname = ReadString(item, "hostname");
                var ipv4 = ReadString(item, "ipv4");
                if (string.IsNullOrWhiteSpace(ipv4))
                {
                    var cidr = ReadString(item, "cidr");
                    var slash = cidr.IndexOf('/');
                    ipv4 = slash > 0 ? cidr[..slash] : cidr;
                }

                var cost = ReadString(item, "cost");
                var isLocal = cost.Equals("Local", StringComparison.OrdinalIgnoreCase);
                var isDirect = isLocal || cost.Equals("p2p", StringComparison.OrdinalIgnoreCase);
                var latencyMs = ParseOptionalDouble(ReadString(item, "lat_ms"));
                var tunnelProto = ReadString(item, "tunnel_proto");
                var natType = ReadString(item, "nat_type");

                list.Add(new VirtualLanPeerInfo(
                    Hostname: hostname,
                    Ipv4: ipv4,
                    IsLocal: isLocal,
                    IsDirect: isDirect,
                    LatencyMs: latencyMs,
                    TunnelProto: tunnelProto,
                    NatType: natType));
            }

            peers = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return string.Empty;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            _ => string.Empty,
        };
    }

    private static double? ParseOptionalDouble(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "-")
            return null;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && double.IsFinite(val)
            ? val
            : null;
    }
}
