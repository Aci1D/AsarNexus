using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AsarNexus.Contracts.Networking;

public sealed class CoopInviteWireException(string code) : FormatException(code)
{
    public string Code { get; } = code;
}

public sealed record CoopInvite(
    Guid RoomId,
    ulong Generation,
    string AdvertisedTcpEndpoint,
    string InviteToken,
    string Fingerprint,
    long ExpiresUnixSeconds);

public static partial class CoopInviteWire
{
    public const string Prefix = "asarnexus://join/";
    public const int MaxUriBytes = 1024;

    public static string CreateInviteUri(
        CoopNetworkOptions network, Guid roomId, ulong generation, string inviteToken,
        ReadOnlySpan<byte> fingerprint, DateTimeOffset expires, DateTimeOffset now)
    {
        if (fingerprint.Length != 32)
            throw new CoopInviteWireException("INVITE_FINGERPRINT_INVALID");
        if (!CoopNetworkValidator.Validate(network, out _, out var error))
            throw new CoopInviteWireException(error);
        var payload = new InvitePayload(1, roomId, generation, [network.AdvertisedTcpEndpoint],
            inviteToken, Convert.ToHexStringLower(fingerprint), expires.ToUnixTimeSeconds());
        var invite = Validate(payload, now);
        var json = JsonSerializer.SerializeToUtf8Bytes(
            payload with { Eps = [invite.AdvertisedTcpEndpoint] }, InviteJson.Default.InvitePayload);
        var uri = Prefix + Base64Url.EncodeToString(json);
        if (uri.Length > MaxUriBytes)
            throw new CoopInviteWireException("INVITE_URI_TOO_LONG");
        return uri;
    }

    public static CoopInvite ParseInviteUri(string? uri, DateTimeOffset now)
    {
        if (uri is null || !uri.StartsWith(Prefix, StringComparison.Ordinal) || uri.Length == Prefix.Length)
            throw new CoopInviteWireException("INVITE_URI_INVALID");
        if (uri.Length > MaxUriBytes || Encoding.UTF8.GetByteCount(uri) > MaxUriBytes)
            throw new CoopInviteWireException("INVITE_URI_TOO_LONG");

        var encoded = uri.AsSpan(Prefix.Length);
        foreach (var c in encoded)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                throw new CoopInviteWireException("INVITE_URI_INVALID");

        byte[] json;
        try { json = Base64Url.DecodeFromChars(encoded); }
        catch (FormatException) { throw new CoopInviteWireException("INVITE_URI_INVALID"); }
        if (!encoded.SequenceEqual(Base64Url.EncodeToString(json)))
            throw new CoopInviteWireException("INVITE_URI_INVALID");

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new CoopInviteWireException("INVITE_PAYLOAD_INVALID");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name is not ("v" or "room" or "gen" or "eps" or "tk" or "fp" or "exp") ||
                    !seen.Add(property.Name))
                    throw new CoopInviteWireException("INVITE_PAYLOAD_INVALID");
            if (seen.Count != 7)
                throw new CoopInviteWireException("INVITE_PAYLOAD_INVALID");

            if (document.RootElement.GetProperty("fp").ValueKind != JsonValueKind.String)
                throw new CoopInviteWireException("INVITE_FINGERPRINT_INVALID");
            var payload = document.RootElement.Deserialize(InviteJson.Default.InvitePayload)
                ?? throw new CoopInviteWireException("INVITE_PAYLOAD_INVALID");
            return Validate(payload, now);
        }
        catch (JsonException) { throw new CoopInviteWireException("INVITE_PAYLOAD_INVALID"); }
    }

    private static CoopInvite Validate(InvitePayload payload, DateTimeOffset now)
    {
        if (payload.V != 1 || payload.Room == Guid.Empty || payload.Gen < 1)
            throw new CoopInviteWireException("INVITE_PAYLOAD_INVALID");
        if (payload.Fp is not { Length: 64 } || !IsLowerHex(payload.Fp))
            throw new CoopInviteWireException("INVITE_FINGERPRINT_INVALID");
        if (payload.Tk is not { Length: >= 32 } || (payload.Tk.Length & 1) != 0 || !IsLowerHex(payload.Tk))
            throw new CoopInviteWireException("INVITE_TOKEN_INVALID");
        if (payload.Exp <= now.ToUnixTimeSeconds() || payload.Exp <= 0 || payload.Exp > 253402300799L)
            throw new CoopInviteWireException("INVITE_EXPIRY_INVALID");
        if (payload.Eps is not [var tcp] || !EndpointTarget.TryParse(tcp, out var endpoint, out _))
            throw new CoopInviteWireException("INVITE_ENDPOINT_INVALID");

        return new CoopInvite(payload.Room, payload.Gen, endpoint.ToString(), payload.Tk, payload.Fp, payload.Exp);
    }

    internal static bool IsLowerHex(string text) =>
        text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal sealed record InvitePayload(int V, Guid Room, ulong Gen, string[] Eps, string Tk, string Fp, long Exp);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(InvitePayload))]
    internal sealed partial class InviteJson : JsonSerializerContext;
}
