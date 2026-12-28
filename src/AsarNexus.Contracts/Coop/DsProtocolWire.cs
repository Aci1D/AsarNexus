using System.Buffers.Binary;

namespace AsarNexus.Contracts.Coop;

/// <summary>
/// Native <c>dsprobe::ProtocolCommand</c> (<c>DSC1</c> v1, 64 bytes, <c>reserved == 0</c>).
/// </summary>
public sealed record DsProtocolCommand(
    int Pid,
    ulong Creation,
    ulong HostObject,
    string GameId16,
    ulong Sequence,
    bool Enabled,
    string? PeerIpv4 = null)
{
    public const uint Magic = 0x31435344u; // DSC1
    public const ushort Version = 1;
    public const int Size = 64;

    public byte[] Encode()
    {
        var gameId = DsProtocolCommandV2.ValidateSessionIdentity(Pid, Creation, HostObject, GameId16, Sequence, Enabled);
        var bytes = new byte[Size];
        DsProtocolCommandV2.WriteCommon(bytes, Version, Size, Pid, Creation, HostObject, gameId, Sequence, Enabled);
        if (Enabled)
        {
            if (PeerIpv4 is not null)
            {
                var peers = DsProtocolCommandV2.NormalizePeerIpv4s([PeerIpv4]);
                if (peers.Count != 1 || peers[0] != "127.0.0.1")
                {
                    throw new InvalidDataException("DS_PROTOCOL_V1_LOOPBACK_ONLY");
                }
            }

            bytes[56] = 127;
            bytes[59] = 1;
        }
        else if (!string.IsNullOrEmpty(PeerIpv4))
        {
            throw new ArgumentException("DS_PROTOCOL_DISABLED_PEERS_FORBIDDEN", nameof(PeerIpv4));
        }

        // Offset 60..64: reserved strictly remains 0.
        return bytes;
    }

    public static DsProtocolCommand Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2)) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2)) != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(60, 4)) != 0)
        {
            throw new InvalidDataException("DSC1_V1_HEADER_OR_RESERVED_INVALID");
        }

        var enabledRaw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        if (enabledRaw > 1)
        {
            throw new InvalidDataException("DSC1_V1_ENABLED_INVALID");
        }

        var enabled = enabledRaw == 1;
        string? peer = null;
        var octets = bytes.Slice(56, 4);
        if (enabled)
        {
            peer = $"{octets[0]}.{octets[1]}.{octets[2]}.{octets[3]}";
        }
        else if (BinaryPrimitives.ReadUInt32LittleEndian(octets) != 0)
        {
            throw new InvalidDataException("DSC1_V1_DISABLED_PEER_NONZERO");
        }

        return new DsProtocolCommand(
            checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4))),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8)),
            Convert.ToHexStringLower(bytes.Slice(40, 16)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)),
            enabled,
            peer);
    }
}

/// <summary>
/// Native <c>dsprobe::ProtocolCommandV2</c> (<c>DSC1</c> v2, 80 bytes, <c>reserved == 0</c>, zero new modeFlags).
/// Session-level unicast translation uses canonical loopback placeholder <c>["127.0.0.1"]</c> when enabled.
/// </summary>
public sealed record DsProtocolCommandV2(
    int Pid,
    ulong Creation,
    ulong HostObject,
    string GameId16,
    ulong Sequence,
    bool Enabled,
    IReadOnlyList<string>? PeerIpv4s = null)
{
    public const uint Magic = 0x31435344u; // DSC1
    public const ushort Version = 2;
    public const int Size = 80;
    public const int MaxPeerCount = 4;

    public static IReadOnlyList<string> DefaultUnicastPeers { get; } = Array.AsReadOnly(["127.0.0.1"]);

    public static DsProtocolCommandV2 ForUnicastSession(
        int pid,
        ulong creation,
        ulong hostObject,
        string gameId16,
        ulong sequence,
        IReadOnlyList<string>? peerIpv4s = null) =>
        new(pid, creation, hostObject, gameId16, sequence, Enabled: true, PeerIpv4s: peerIpv4s ?? DefaultUnicastPeers);

    public static DsProtocolCommandV2 ForDisconnect(int pid, ulong creation, ulong sequence) =>
        new(pid, creation, 0, new string('0', 32), sequence, Enabled: false, PeerIpv4s: null);

    public byte[] Encode()
    {
        var gameId = ValidateSessionIdentity(Pid, Creation, HostObject, GameId16, Sequence, Enabled);
        var bytes = new byte[Size];
        WriteCommon(bytes, Version, Size, Pid, Creation, HostObject, gameId, Sequence, Enabled);
        if (Enabled)
        {
            var peers = NormalizePeerIpv4s(PeerIpv4s ?? DefaultUnicastPeers);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56, 4), (uint)peers.Count);
            for (var i = 0; i < peers.Count; i++)
            {
                TryParseIpv4Octets(peers[i], bytes.AsSpan(60 + i * 4, 4));
            }
        }
        else if (PeerIpv4s is { Count: > 0 })
        {
            throw new ArgumentException("DS_PROTOCOL_DISABLED_PEERS_FORBIDDEN", nameof(PeerIpv4s));
        }

        // Offset 76..80: reserved strictly remains 0 (no new modeFlags).
        return bytes;
    }

    public static DsProtocolCommandV2 Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2)) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2)) != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(76, 4)) != 0)
        {
            throw new InvalidDataException("DSC1_V2_HEADER_OR_RESERVED_INVALID");
        }

        var enabledRaw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        if (enabledRaw > 1)
        {
            throw new InvalidDataException("DSC1_V2_ENABLED_INVALID");
        }

        var enabled = enabledRaw == 1;
        var peerCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(56, 4));
        if (peerCount > MaxPeerCount || (enabled && peerCount == 0) || (!enabled && peerCount != 0))
        {
            throw new InvalidDataException("DSC1_V2_PEER_COUNT_INVALID");
        }

        var peers = new string[peerCount];
        for (var i = 0; i < peerCount; i++)
        {
            var octets = bytes.Slice(60 + i * 4, 4);
            peers[i] = $"{octets[0]}.{octets[1]}.{octets[2]}.{octets[3]}";
        }

        for (var i = (int)peerCount; i < MaxPeerCount; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(60 + i * 4, 4)) != 0)
            {
                throw new InvalidDataException("DSC1_V2_UNUSED_PEER_NONZERO");
            }
        }

        return new DsProtocolCommandV2(
            checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4))),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8)),
            Convert.ToHexStringLower(bytes.Slice(40, 16)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)),
            enabled,
            enabled ? Array.AsReadOnly(peers) : null);
    }

    public static IReadOnlyList<string> NormalizePeerIpv4s(IReadOnlyList<string>? allowedPeerIpv4s)
    {
        if (allowedPeerIpv4s is null || allowedPeerIpv4s.Count == 0)
        {
            throw new ArgumentException("At least one allowed peer IPv4 address is required.", nameof(allowedPeerIpv4s));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<string>(Math.Min(allowedPeerIpv4s.Count, MaxPeerCount));
        Span<byte> octets = stackalloc byte[4];
        foreach (var raw in allowedPeerIpv4s)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException("Allowed peer IPv4 entry cannot be empty.", nameof(allowedPeerIpv4s));
            }

            var candidate = raw.Trim();
            if (!TryParseIpv4Octets(candidate, octets))
            {
                throw new ArgumentException($"Invalid IPv4 address '{raw}'.", nameof(allowedPeerIpv4s));
            }

            var addrHostOrder = BinaryPrimitives.ReadUInt32BigEndian(octets);
            if (octets[0] == 0 || addrHostOrder == 0xFFFFFFFFu || octets[0] >= 224)
            {
                throw new ArgumentException($"Non-unicast IPv4 '{candidate}' is not allowed.", nameof(allowedPeerIpv4s));
            }

            var canonical = $"{octets[0]}.{octets[1]}.{octets[2]}.{octets[3]}";
            if (seen.Add(canonical))
            {
                if (normalized.Count >= MaxPeerCount)
                {
                    throw new ArgumentException($"At most {MaxPeerCount} unique peer IPv4 addresses are allowed.", nameof(allowedPeerIpv4s));
                }

                normalized.Add(canonical);
            }
        }

        return Array.AsReadOnly(normalized.ToArray());
    }

    public static bool TryParseIpv4Octets(string? text, Span<byte> destination)
    {
        if (destination.Length < 4 || string.IsNullOrEmpty(text))
        {
            return false;
        }

        var start = 0;
        for (var part = 0; part < 4; part++)
        {
            var dot = part < 3 ? text.IndexOf('.', start) : text.Length;
            if (dot < 0 || dot == start)
            {
                return false;
            }

            var len = dot - start;
            if (len > 3 || (len > 1 && text[start] == '0'))
            {
                return false;
            }

            var value = 0;
            for (var i = start; i < dot; i++)
            {
                var c = text[i];
                if (c is < '0' or > '9')
                {
                    return false;
                }

                value = value * 10 + (c - '0');
            }

            if (value > 255)
            {
                return false;
            }

            destination[part] = (byte)value;
            start = dot + 1;
        }

        return start == text.Length + 1;
    }

    internal static byte[] ValidateSessionIdentity(
        int pid,
        ulong creation,
        ulong hostObject,
        string gameId16,
        ulong sequence,
        bool enabled)
    {
        if (pid <= 0 || creation == 0 || sequence == 0)
        {
            throw new ArgumentException("DS_PROTOCOL_COMMAND_IDENTITY_INVALID");
        }

        if (string.IsNullOrEmpty(gameId16) || gameId16.Length != 32 || !gameId16.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException("DS_PROTOCOL_COMMAND_SESSION_INVALID");
        }

        var gameId = Convert.FromHexString(gameId16);
        if (enabled && (hostObject == 0 || gameId.All(static b => b == 0)))
        {
            throw new ArgumentException("DS_PROTOCOL_COMMAND_SESSION_INVALID");
        }

        return gameId;
    }

    internal static void WriteCommon(
        Span<byte> dest,
        ushort version,
        ushort size,
        int pid,
        ulong creation,
        ulong hostObject,
        ReadOnlySpan<byte> gameId,
        ulong sequence,
        bool enabled)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(4, 2), version);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(6, 2), size);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(8, 4), (uint)pid);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(12, 4), enabled ? 1u : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(16, 8), creation);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(24, 8), hostObject);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(32, 8), sequence);
        gameId.CopyTo(dest.Slice(40, 16));
    }
}
