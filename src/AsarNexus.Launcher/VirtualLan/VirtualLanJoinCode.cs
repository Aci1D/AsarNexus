using System.Buffers;
using System.Buffers.Text;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.Launcher.VirtualLan;

public sealed record VirtualLanJoinPayload(
    string NetworkName,
    string NetworkSecret,
    string HostVirtualIp,
    int HostTcpPort,
    int HostUdpPort,
    int LocalTcpPort,
    int LocalUdpPort,
    IReadOnlyList<string> RelayPeers,
    string CoopInviteUri,
    CoopInvite ParsedInvite);

/// <summary>
/// Virtual LAN join codes store the co-op invite JSON in a Brotli-compressed v2 payload.
/// Parsing restores the <see cref="CoopInviteWire"/> URI and also accepts legacy v1 links.
/// </summary>
public static partial class VirtualLanJoinCode
{
    private const string SchemePrefix = "asarnexus-lan://";
    private const string LegacyPrefix = SchemePrefix + "v1/";
    public const string Prefix = SchemePrefix + "v2/";
    public const int CurrentVersion = 2;
    public const int MaxCodeBytes = 2048;
    public const int MaxRelayPeers = 8;
    internal const int MaxJsonBytes = 16 * 1024;

    public static string Encode(
        string networkName,
        string networkSecret,
        string hostVirtualIp,
        int hostTcpPort,
        int hostUdpPort,
        int localTcpPort,
        int localUdpPort,
        IReadOnlyList<string> relayPeers,
        string coopInviteUri,
        DateTimeOffset now)
    {
        var validated = ValidateCore(
            networkName,
            networkSecret,
            hostVirtualIp,
            hostTcpPort,
            hostUdpPort,
            localTcpPort,
            localUdpPort,
            relayPeers,
            coopInviteUri,
            now);

        using var invite = JsonDocument.Parse(Base64Url.DecodeFromChars(validated.CoopInviteUri.AsSpan(CoopInviteWire.Prefix.Length)));
        var wire = new JoinCodeWire(
            V: CurrentVersion,
            Net: validated.NetworkName,
            Sec: validated.NetworkSecret,
            Hip: validated.HostVirtualIp,
            Htp: validated.HostTcpPort,
            Hup: validated.HostUdpPort,
            Ltp: validated.LocalTcpPort,
            Lup: validated.LocalUdpPort,
            Peers: [.. validated.RelayPeers],
            Inv: invite.RootElement);

        var json = JsonSerializer.SerializeToUtf8Bytes(wire, JoinCodeJsonContext.Default.JoinCodeWire);
        Span<byte> compressed = stackalloc byte[(MaxCodeBytes - Prefix.Length) * 3 / 4];
        if (json.Length > MaxJsonBytes ||
            !BrotliEncoder.TryCompress(json, compressed, out var written, quality: 11, window: 22))
            throw new VirtualLanException("VLAN_CODE_TOO_LONG", "Virtual LAN join code exceeds the maximum length.");
        return Prefix + Base64Url.EncodeToString(compressed[..written]);
    }

    public static VirtualLanJoinPayload Parse(string? rawCode, DateTimeOffset now)
    {
        var trimmed = rawCode?.Trim();
        var prefix = trimmed?.StartsWith(Prefix, StringComparison.Ordinal) == true ? Prefix : LegacyPrefix;
        if (string.IsNullOrEmpty(trimmed) ||
            !trimmed.StartsWith(prefix, StringComparison.Ordinal) ||
            trimmed.Length == prefix.Length)
        {
            throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid Virtual LAN join code format.");
        }

        if (Encoding.UTF8.GetByteCount(trimmed) > MaxCodeBytes)
            throw new VirtualLanException("VLAN_CODE_TOO_LONG", "Virtual LAN join code exceeds the maximum length.");

        var encoded = trimmed.AsSpan(prefix.Length);
        foreach (var c in encoded)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid characters in Virtual LAN join code.");
        }

        byte[] payload;
        try { payload = Base64Url.DecodeFromChars(encoded); }
        catch (FormatException ex) { throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid Base64Url payload in Virtual LAN join code.", inner: ex); }

        if (!encoded.SequenceEqual(Base64Url.EncodeToString(payload)))
            throw new VirtualLanException("VLAN_CODE_INVALID", "Non-canonical Base64Url encoding in Virtual LAN join code.");

        var version = prefix == Prefix ? CurrentVersion : 1;
        ReadOnlyMemory<byte> json = payload;
        if (version == CurrentVersion)
        {
            var expanded = new byte[MaxJsonBytes + 1];
            using var decoder = new BrotliDecoder();
            var status = decoder.Decompress(payload, expanded, out var consumed, out var written);
            if (status == OperationStatus.DestinationTooSmall || written > MaxJsonBytes)
                throw new VirtualLanException("VLAN_CODE_TOO_LONG", "Decompressed Virtual LAN join code exceeds the maximum size.");
            if (status != OperationStatus.Done || consumed != payload.Length)
                throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid Brotli payload in Virtual LAN join code.");
            json = expanded.AsMemory(0, written);
        }

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new VirtualLanException("VLAN_CODE_INVALID", "Virtual LAN join code payload is not a JSON object.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is not ("v" or "net" or "sec" or "hip" or "htp" or "hup" or "ltp" or "lup" or "peers" or "inv") ||
                    !seen.Add(prop.Name))
                {
                    throw new VirtualLanException("VLAN_CODE_INVALID", "Unexpected or duplicate field in Virtual LAN join code.");
                }
            }

            if (seen.Count != 10)
                throw new VirtualLanException("VLAN_CODE_INVALID", "Incomplete Virtual LAN join code payload.");

            var wire = doc.RootElement.Deserialize(JoinCodeJsonContext.Default.JoinCodeWire)
                ?? throw new VirtualLanException("VLAN_CODE_INVALID", "Could not decode Virtual LAN join code.");
            if (wire.V != version)
                throw new VirtualLanException("VLAN_CODE_VERSION_UNSUPPORTED", $"Unsupported Virtual LAN join code version {wire.V}.");

            var inviteUri = (version, wire.Inv.ValueKind) switch
            {
                (1, JsonValueKind.String) => wire.Inv.GetString(),
                (CurrentVersion, JsonValueKind.Object) => CoopInviteWire.Prefix +
                    Base64Url.EncodeToString(Encoding.UTF8.GetBytes(wire.Inv.GetRawText())),
                _ => throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid embedded co-op invite field."),
            };

            return ValidateCore(
                wire.Net,
                wire.Sec,
                wire.Hip,
                wire.Htp,
                wire.Hup,
                wire.Ltp,
                wire.Lup,
                wire.Peers,
                inviteUri,
                now);
        }
        catch (JsonException ex)
        {
            throw new VirtualLanException("VLAN_CODE_INVALID", "Malformed JSON inside Virtual LAN join code.", inner: ex);
        }
    }

    public static bool TryValidateCredentialToken(string? value, int minLength, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length < minLength || value.Length > maxLength)
            return false;

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                return false;
        }
        return true;
    }

    public static bool TryValidateVirtualIpv4(string? value, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (!IPAddress.TryParse(trimmed, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        Span<byte> b = stackalloc byte[4];
        if (!ip.TryWriteBytes(b, out var written) || written != 4)
            return false;

        // Require RFC 1918 private or CGNAT unicast virtual IP (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10)
        // and non-zero/non-broadcast last octet.
        var isPrivate =
            b[0] == 10 ||
            (b[0] == 172 && b[1] is >= 16 and <= 31) ||
            (b[0] == 192 && b[1] == 168) ||
            (b[0] == 100 && b[1] is >= 64 and <= 127);
        if (!isPrivate || b[3] is 0 or 255)
            return false;

        canonical = ip.ToString();
        return true;
    }

    public static string RedactSecrets(string? text, string? networkSecret = null, string? networkName = null)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var prefixIndex = text.IndexOf(SchemePrefix, StringComparison.Ordinal);
        var sanitized = prefixIndex >= 0 ? text[..prefixIndex] : text;
        if (!string.IsNullOrEmpty(networkSecret))
            sanitized = sanitized.Replace(networkSecret, "[REDACTED]", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(networkName))
            sanitized = sanitized.Replace(networkName, "[REDACTED_NET]", StringComparison.Ordinal);

        if (prefixIndex < 0)
            return sanitized;

        var code = text.AsSpan(prefixIndex);
        var prefix = code.StartsWith(Prefix, StringComparison.Ordinal) ? Prefix
            : code.StartsWith(LegacyPrefix, StringComparison.Ordinal) ? LegacyPrefix : SchemePrefix;
        return sanitized + prefix + "[REDACTED]";
    }

    private static VirtualLanJoinPayload ValidateCore(
        string? networkName,
        string? networkSecret,
        string? hostVirtualIp,
        int hostTcpPort,
        int hostUdpPort,
        int localTcpPort,
        int localUdpPort,
        IReadOnlyList<string>? relayPeers,
        string? coopInviteUri,
        DateTimeOffset now)
    {
        if (!TryValidateCredentialToken(networkName, 8, 64))
            throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid Virtual LAN network identifier.");

        if (!TryValidateCredentialToken(networkSecret, 16, 128))
            throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid Virtual LAN network secret.");

        if (!TryValidateVirtualIpv4(hostVirtualIp, out var canonicalHip))
            throw new VirtualLanException("VLAN_CODE_INVALID", "Invalid Virtual LAN host virtual IP.");

        if (hostTcpPort is < 1 or > 65535 || hostUdpPort is < 1 or > 65535)
            throw new VirtualLanException("VLAN_CODE_PORT_INVALID", "Invalid Virtual LAN host port.");

        if (localTcpPort is < 1024 or > 65535 || localUdpPort is < 1024 or > 65535 ||
            localTcpPort == VirtualLanDefaults.DefaultCoopPort || localUdpPort == VirtualLanDefaults.DefaultCoopPort)
        {
            throw new VirtualLanException("VLAN_CODE_PORT_INVALID", "Invalid Virtual LAN local tunnel port.");
        }

        if (relayPeers is null || relayPeers.Count is 0 or > MaxRelayPeers)
            throw new VirtualLanException("VLAN_CODE_PEER_INVALID", "Virtual LAN join code must include 1 to 8 relay peer URIs.");

        var normalizedPeers = new List<string>(relayPeers.Count);
        foreach (var rawPeer in relayPeers)
        {
            if (!EasyTierConfigBuilder.TryNormalizePeerUri(rawPeer, out var peerUri))
                throw new VirtualLanException("VLAN_CODE_PEER_INVALID", "Virtual LAN join code contains an invalid relay peer URI.");
            if (!normalizedPeers.Contains(peerUri, StringComparer.OrdinalIgnoreCase))
                normalizedPeers.Add(peerUri);
        }

        if (string.IsNullOrWhiteSpace(coopInviteUri))
            throw new VirtualLanException("VLAN_CODE_INVALID", "Missing embedded co-op invite link.");

        CoopInvite parsedInvite;
        try
        {
            parsedInvite = CoopInviteWire.ParseInviteUri(coopInviteUri.Trim(), now);
        }
        catch (CoopInviteWireException ex)
        {
            throw new VirtualLanException(ex.Code, $"Embedded co-op invite link is invalid ({ex.Code}).", inner: ex);
        }

        return new VirtualLanJoinPayload(
            NetworkName: networkName!,
            NetworkSecret: networkSecret!,
            HostVirtualIp: canonicalHip,
            HostTcpPort: hostTcpPort,
            HostUdpPort: hostUdpPort,
            LocalTcpPort: localTcpPort,
            LocalUdpPort: localUdpPort,
            RelayPeers: normalizedPeers,
            CoopInviteUri: coopInviteUri.Trim(),
            ParsedInvite: parsedInvite);
    }

    internal sealed record JoinCodeWire(
        int V,
        string Net,
        string Sec,
        string Hip,
        int Htp,
        int Hup,
        int Ltp,
        int Lup,
        string[] Peers,
        JsonElement Inv);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(JoinCodeWire))]
    internal sealed partial class JoinCodeJsonContext : JsonSerializerContext;
}
