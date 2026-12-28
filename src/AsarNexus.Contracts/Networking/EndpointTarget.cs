using System.Globalization;

namespace AsarNexus.Contracts.Networking;

public readonly record struct EndpointTarget(string Host, int Port)
{
    public override string ToString() => FormattableString.Invariant($"{Host}:{Port}");

    public static bool TryParse(string? raw, out EndpointTarget target, out string errorCode)
    {
        target = default;
        errorCode = "ENDPOINT_FORMAT_INVALID";
        if (string.IsNullOrEmpty(raw) || raw.Length > 259)
            return false;

        var colon = raw.IndexOf(':');
        if (colon <= 0 || colon == raw.Length - 1)
            return false;

        var portText = raw.AsSpan(colon + 1);
        if (portText.IndexOfAnyExceptInRange('0', '9') >= 0 ||
            !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            errorCode = "ENDPOINT_PORT_INVALID";
            return false;
        }

        var host = raw[..colon];
        if (TryReadIpv4(host, out var address)
                ? !IsUnicastIpv4(address, advertise: true)
                : !IsDomain(host))
        {
            errorCode = "ENDPOINT_HOST_INVALID";
            return false;
        }

        target = new EndpointTarget(host.ToLowerInvariant(), port);
        errorCode = "";
        return true;
    }

    internal static bool TryReadIpv4(string? host, out uint address)
    {
        address = 0;
        if (host is null || host.Length is < 7 or > 15)
            return false;
        var octets = host.Split('.');
        if (octets.Length != 4)
            return false;
        foreach (var octet in octets)
        {
            if (octet.Length is < 1 or > 3 || (octet.Length > 1 && octet[0] == '0') ||
                octet.AsSpan().IndexOfAnyExceptInRange('0', '9') >= 0 ||
                !byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return false;
            address = (address << 8) | value;
        }
        return true;
    }

    internal static bool IsUnicastIpv4(uint address, bool advertise) =>
        (address >> 24) is > 0 and < 224 &&
        (address >> 16) != 0xa9fe &&
        (!advertise || (address >> 17) != (0xc6120000u >> 17));

    private static bool IsDomain(string host)
    {
        if (host.Length is < 1 or > 253 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return false;
        }
        return labels[^1].Any(char.IsAsciiLetter) && !System.Net.IPAddress.TryParse(host, out _);
    }
}
