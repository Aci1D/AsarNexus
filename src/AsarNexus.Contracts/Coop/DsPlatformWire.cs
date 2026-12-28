using System.Buffers.Binary;
using System.Text;

namespace AsarNexus.Contracts.Coop;

/// <summary>Native <c>dsprobe::platform_wire::Header</c> (<c>DPC1</c>, v3 64B base).</summary>
public sealed record DsPlatformHeader(
    ushort Version,
    ushort Bytes,
    uint Pid,
    uint ExpectationBytes,
    ulong Creation,
    ulong Gsg,
    ulong Revision,
    string GameId16,
    uint HeartbeatBytes,
    uint SettingsBytes)
{
    public const uint Magic = 0x31435044u; // DPC1
    public const ushort V3Version = 3;
    public const ushort V4Version = 4;
    public const int Size = 64;

    public byte[] Encode()
    {
        var bytes = new byte[Size];
        WriteTo(bytes);
        return bytes;
    }

    public void WriteTo(Span<byte> dest)
    {
        if (dest.Length < Size)
        {
            throw new ArgumentException("Destination too small for DsPlatformHeader.", nameof(dest));
        }

        if (GameId16 is not { Length: 32 } || !GameId16.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("DPC1_GAME_ID_INVALID");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(6, 2), Bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(8, 4), Pid);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(12, 4), ExpectationBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(16, 8), Creation);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(24, 8), Gsg);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(32, 8), Revision);
        Convert.FromHexString(GameId16).CopyTo(dest.Slice(40, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(56, 4), HeartbeatBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(60, 4), SettingsBytes);
    }

    public static DsPlatformHeader Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic)
        {
            throw new InvalidDataException("DPC1_HEADER_INVALID");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2));
        var headerBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
        if ((version == V3Version && headerBytes != Size) ||
            (version == V4Version && headerBytes != DsPlatformHeaderV4.Size) ||
            version is not (V3Version or V4Version))
        {
            throw new InvalidDataException("DPC1_VERSION_OR_SIZE_INVALID");
        }

        return new DsPlatformHeader(
            version,
            headerBytes,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)),
            Convert.ToHexStringLower(bytes.Slice(40, 16)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(56, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(60, 4)));
    }
}

/// <summary>Native <c>dsprobe::platform_wire::HeaderV4</c> (<c>DPC1</c> v4, 96 bytes, reserved fields strictly 0).</summary>
public sealed record DsPlatformHeaderV4(
    DsPlatformHeader Base,
    ulong ExpectedProtocolSequence,
    bool ExpectedProtocolEnabled,
    IReadOnlyList<string> ExpectedPeerIpv4s)
{
    public const int Size = 96;

    public byte[] Encode()
    {
        var bytes = new byte[Size];
        WriteTo(bytes);
        return bytes;
    }

    public void WriteTo(Span<byte> dest)
    {
        if (dest.Length < Size)
        {
            throw new ArgumentException("Destination too small for DsPlatformHeaderV4.", nameof(dest));
        }

        var peers = ExpectedProtocolEnabled
            ? DsProtocolCommandV2.NormalizePeerIpv4s(ExpectedPeerIpv4s)
            : ExpectedPeerIpv4s is { Count: > 0 }
                ? throw new InvalidDataException("DS_PROTOCOL_DISABLED_PEERS_FORBIDDEN")
                : Array.Empty<string>();

        var normalizedBase = Base with { Version = DsPlatformHeader.V4Version, Bytes = Size };
        normalizedBase.WriteTo(dest[..DsPlatformHeader.Size]);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(64, 8), ExpectedProtocolSequence);
        dest[72] = ExpectedProtocolEnabled ? (byte)1 : (byte)0;
        dest[73] = (byte)peers.Count;
        // Offsets 74..80 (reserved4 + reserved5) strictly remain 0.
        dest.Slice(74, 6).Clear();
        dest.Slice(80, 16).Clear();
        for (var i = 0; i < peers.Count; i++)
        {
            DsProtocolCommandV2.TryParseIpv4Octets(peers[i], dest.Slice(80 + i * 4, 4));
        }
    }

    public static DsPlatformHeaderV4 Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Size)
        {
            throw new InvalidDataException("DPC1_V4_SIZE_INVALID");
        }

        var baseHeader = DsPlatformHeader.Decode(bytes[..DsPlatformHeader.Size]);
        if (baseHeader.Version != DsPlatformHeader.V4Version || baseHeader.Bytes != Size)
        {
            throw new InvalidDataException("DPC1_V4_VERSION_INVALID");
        }

        if (bytes[72] > 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(74, 2)) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(76, 4)) != 0)
        {
            throw new InvalidDataException("DPC1_V4_TAIL_RESERVED_INVALID");
        }

        var enabled = bytes[72] != 0;
        var count = bytes[73];
        if (count > DsProtocolCommandV2.MaxPeerCount || (enabled && count == 0) || (!enabled && count != 0))
        {
            throw new InvalidDataException("DPC1_V4_PEER_COUNT_INVALID");
        }

        var peers = new string[count];
        for (var i = 0; i < count; i++)
        {
            var octets = bytes.Slice(80 + i * 4, 4);
            peers[i] = $"{octets[0]}.{octets[1]}.{octets[2]}.{octets[3]}";
        }

        return new DsPlatformHeaderV4(
            baseHeader,
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(64, 8)),
            enabled,
            Array.AsReadOnly(peers));
    }
}

/// <summary>Native <c>dsprobe::platform_wire::Ack</c> (<c>DPA1</c> v3, 64 bytes).</summary>
public sealed record DsPlatformAck(
    ushort Version,
    ushort Bytes,
    uint Pid,
    uint Flags,
    uint Error,
    ulong Creation,
    ulong Gsg,
    ulong Revision,
    string GameId16)
{
    public const uint Magic = 0x31415044u; // DPA1
    public const int Size = 64;

    public bool ConfigurationReceived => (Flags & 1u) != 0;
    public bool HeartbeatParsed => (Flags & 2u) != 0;
    public bool MatchSettingsParsed => (Flags & 4u) != 0;
    public bool RosterAppliedToNative => (Flags & 8u) != 0;
    public bool NativeSettingsConsumed => (Flags & 16u) != 0;
    public bool AllFlagsGreen => (Flags & 31u) == 31u;

    public byte[] Encode()
    {
        var bytes = new byte[Size];
        WriteTo(bytes);
        return bytes;
    }

    public void WriteTo(Span<byte> dest)
    {
        if (dest.Length < Size)
        {
            throw new ArgumentException("Destination too small for DsPlatformAck.", nameof(dest));
        }

        if (GameId16 is not { Length: 32 } || !GameId16.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("DPA1_GAME_ID_INVALID");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(6, 2), Bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(8, 4), Pid);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(12, 4), Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(16, 4), Error);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(20, 4), 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(24, 8), Creation);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(32, 8), Gsg);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(40, 8), Revision);
        Convert.FromHexString(GameId16).CopyTo(dest.Slice(48, 16));
    }

    public static DsPlatformAck Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4)) != 0)
        {
            throw new InvalidDataException("DPA1_HEADER_INVALID");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2));
        var ackBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
        if ((version == DsPlatformHeader.V3Version && ackBytes != Size) ||
            (version == DsPlatformHeader.V4Version && ackBytes != DsPlatformAckV4.Size) ||
            version is not (DsPlatformHeader.V3Version or DsPlatformHeader.V4Version))
        {
            throw new InvalidDataException("DPA1_VERSION_OR_SIZE_INVALID");
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        if ((flags & ~31u) != 0)
        {
            throw new InvalidDataException("DPA1_FLAGS_INVALID");
        }

        return new DsPlatformAck(
            version,
            ackBytes,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
            flags,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(40, 8)),
            Convert.ToHexStringLower(bytes.Slice(48, 16)));
    }
}

/// <summary>Native <c>dsprobe::platform_wire::AckV4</c> (<c>DPA1</c> v4, 96 bytes).</summary>
public sealed record DsPlatformAckV4(
    DsPlatformAck Base,
    ulong ProtocolSequence,
    bool ProtocolEnabled,
    uint ProtocolMatchedFlags,
    IReadOnlyList<string> ProtocolPeers)
{
    public const int Size = 96;

    public bool ProtocolMatched => (ProtocolMatchedFlags & 1u) != 0;

    public byte[] Encode()
    {
        var bytes = new byte[Size];
        var peers = ProtocolPeers ?? Array.Empty<string>();
        if (peers.Count > DsProtocolCommandV2.MaxPeerCount)
        {
            throw new InvalidDataException("DPA1_V4_PEERS_TOO_MANY");
        }

        var normalizedBase = Base with { Version = DsPlatformHeader.V4Version, Bytes = Size };
        normalizedBase.WriteTo(bytes.AsSpan(0, DsPlatformAck.Size));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64, 8), ProtocolSequence);
        bytes[72] = ProtocolEnabled ? (byte)1 : (byte)0;
        bytes[73] = (byte)peers.Count;
        // Offset 74..76: protocolReserved strictly 0.
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76, 4), ProtocolMatchedFlags);
        for (var i = 0; i < peers.Count; i++)
        {
            if (!DsProtocolCommandV2.TryParseIpv4Octets(peers[i], bytes.AsSpan(80 + i * 4, 4)))
            {
                throw new InvalidDataException("DPA1_V4_PEER_INVALID");
            }
        }

        return bytes;
    }

    public static DsPlatformAckV4 Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new InvalidDataException("DPA1_V4_SIZE_INVALID");
        }

        var baseAck = DsPlatformAck.Decode(bytes[..DsPlatformAck.Size]);
        if (baseAck.Version != DsPlatformHeader.V4Version || baseAck.Bytes != Size)
        {
            throw new InvalidDataException("DPA1_V4_VERSION_INVALID");
        }

        if (bytes[72] > 1 || BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(74, 2)) != 0)
        {
            throw new InvalidDataException("DPA1_V4_RESERVED_INVALID");
        }

        var peerCount = bytes[73];
        if (peerCount > DsProtocolCommandV2.MaxPeerCount)
        {
            throw new InvalidDataException("DPA1_V4_PEER_COUNT_INVALID");
        }

        var peers = new string[peerCount];
        for (var i = 0; i < peerCount; i++)
        {
            var octets = bytes.Slice(80 + i * 4, 4);
            peers[i] = $"{octets[0]}.{octets[1]}.{octets[2]}.{octets[3]}";
        }

        return new DsPlatformAckV4(
            baseAck,
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(64, 8)),
            bytes[72] != 0,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(76, 4)),
            Array.AsReadOnly(peers));
    }
}

/// <summary>Native <c>dsprobe::platform_wire::Expectation</c> (356 bytes).</summary>
public sealed record DsPlatformExpectation(
    Guid MatchId,
    Guid PartyId,
    uint IntervalMs,
    uint Activity,
    IReadOnlyList<ulong> Xuids,
    uint MapId,
    ulong StarterXuid,
    string Scenario)
{
    public const int Size = 356;

    public byte[] Encode()
    {
        if (MatchId == Guid.Empty || PartyId == Guid.Empty)
        {
            throw new InvalidDataException("DPA1_EXPECTATION_GUID_INVALID");
        }

        if (Xuids is null || Xuids.Count is < 1 or > 4 || Xuids.Any(static x => x == 0))
        {
            throw new InvalidDataException("DPA1_EXPECTATION_XUIDS_INVALID");
        }

        if (StarterXuid == 0 || MapId is 0 or uint.MaxValue)
        {
            throw new InvalidDataException("DPA1_EXPECTATION_IDENTITY_INVALID");
        }

        if (string.IsNullOrEmpty(Scenario) || Scenario.Length > 259 || Scenario.Any(static ch => ch is < ' ' or > '~'))
        {
            throw new InvalidDataException("DPA1_EXPECTATION_SCENARIO_INVALID");
        }

        var orderedXuids = Xuids.OrderBy(static x => x).ToArray();
        for (var i = 1; i < orderedXuids.Length; i++)
        {
            if (orderedXuids[i] == orderedXuids[i - 1])
            {
                throw new InvalidDataException("DPA1_EXPECTATION_XUID_DUPLICATE");
            }
        }

        var bytes = new byte[Size];
        MatchId.TryWriteBytes(bytes.AsSpan(0, 16));
        PartyId.TryWriteBytes(bytes.AsSpan(16, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), (uint)orderedXuids.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), IntervalMs);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40, 4), Activity);
        // Offset 44..48: reserved = 0
        for (var i = 0; i < orderedXuids.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48 + i * 8, 8), orderedXuids[i]);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80, 4), MapId);
        // Offset 84..88: reserved2 = 0
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(88, 8), StarterXuid);
        Encoding.ASCII.GetBytes(Scenario, bytes.AsSpan(96, Scenario.Length));
        return bytes;
    }

    public static DsPlatformExpectation Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new InvalidDataException("DPA1_EXPECTATION_SIZE_INVALID");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(44, 4)) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(84, 4)) != 0)
        {
            throw new InvalidDataException("DPA1_EXPECTATION_RESERVED_INVALID");
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(32, 4));
        if (count is < 1 or > 4)
        {
            throw new InvalidDataException("DPA1_EXPECTATION_COUNT_INVALID");
        }

        var xuids = new ulong[count];
        for (var i = 0; i < count; i++)
        {
            xuids[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(48 + i * 8, 8));
        }

        var scenarioSpan = bytes.Slice(96, 260);
        var nul = scenarioSpan.IndexOf((byte)0);
        var scenario = Encoding.ASCII.GetString(nul >= 0 ? scenarioSpan[..nul] : scenarioSpan);

        return new DsPlatformExpectation(
            new Guid(bytes.Slice(0, 16)),
            new Guid(bytes.Slice(16, 16)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(36, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(40, 4)),
            Array.AsReadOnly(xuids),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(88, 8)),
            scenario);
    }
}

/// <summary>Constants and packet assembly helpers for the independent <c>DPC1/DPA1</c> channel.</summary>
public static class DsPlatformWire
{
    public const int MaximumBodyBytes = 32768;
    public const int ExpectationBytes = DsPlatformExpectation.Size;
    public const int V3HeaderBytes = DsPlatformHeader.Size;
    public const int V4HeaderBytes = DsPlatformHeaderV4.Size;
    public const int V3AckBytes = DsPlatformAck.Size;
    public const int V4AckBytes = DsPlatformAckV4.Size;

    public static string PipeName(int pid, ulong creation) => $"asarnexus-ds-platform-{pid}-{creation}";

    public static byte[] EncodeV4Packet(
        DsPlatformHeaderV4 header,
        ReadOnlySpan<byte> expectationBytes,
        ReadOnlySpan<byte> heartbeatBytes,
        ReadOnlySpan<byte> matchSettingsBytes)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (expectationBytes.Length != ExpectationBytes ||
            heartbeatBytes.Length is < 1 or > MaximumBodyBytes ||
            matchSettingsBytes.Length is < 1 or > MaximumBodyBytes)
        {
            throw new InvalidDataException("DPC1_V4_PAYLOAD_SIZE_INVALID");
        }

        var sizedHeader = header with
        {
            Base = header.Base with
            {
                Version = DsPlatformHeader.V4Version,
                Bytes = V4HeaderBytes,
                ExpectationBytes = ExpectationBytes,
                HeartbeatBytes = (uint)heartbeatBytes.Length,
                SettingsBytes = (uint)matchSettingsBytes.Length,
            },
        };
        var packet = new byte[V4HeaderBytes + ExpectationBytes + heartbeatBytes.Length + matchSettingsBytes.Length];
        sizedHeader.WriteTo(packet.AsSpan(0, V4HeaderBytes));
        expectationBytes.CopyTo(packet.AsSpan(V4HeaderBytes, ExpectationBytes));
        heartbeatBytes.CopyTo(packet.AsSpan(V4HeaderBytes + ExpectationBytes, heartbeatBytes.Length));
        matchSettingsBytes.CopyTo(packet.AsSpan(V4HeaderBytes + ExpectationBytes + heartbeatBytes.Length, matchSettingsBytes.Length));
        return packet;
    }
}
