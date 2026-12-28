using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Serialization;

namespace AsarNexus.Contracts.Coop;

/// <summary>Native <c>dsprobe::ReportFrame</c> (<c>DSR1</c>, v1, little-endian, pack 1, 508 bytes).</summary>
public sealed record DsReportFrame
{
    public const uint Magic = 0x31525344u; // DSR1
    public const ushort Version = 1;
    public const int Size = 508;
    public const uint FullValidMask = 0x3FFFFu;
    public const uint FlagCampaignWon = 0x0800u;

    public uint Pid { get; init; }
    public uint Flags { get; init; }
    public bool ProtocolInstalled => (Flags & 0x100u) != 0;
    public bool ProtocolActive => (Flags & 0x200u) != 0;
    public bool SimulationPaused => (Flags & 0x400u) != 0;
    public bool CampaignWon => (Flags & FlagCampaignWon) != 0;

    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public ulong Creation { get; init; }

    public ulong Sequence { get; init; }
    public ulong Qpc { get; init; }
    public ulong Frequency { get; init; }
    public ulong MapState { get; init; }
    public ulong Scnr { get; init; }
    public ulong World { get; init; }
    public ulong TickEntries { get; init; }
    public ulong HostObject { get; init; }
    public ulong Match { get; init; }
    public ulong Pregame { get; init; }
    public ulong UpdateCount { get; init; }
    public uint Zones { get; init; }
    public uint WorldState { get; init; }
    public uint Lifecycle { get; init; }
    public uint Next { get; init; }
    public uint HostState { get; init; }
    public uint SessionMode { get; init; }
    public uint Error { get; init; }
    public uint Members { get; init; }
    public uint ValidMask { get; init; }
    public ushort FrameRequested { get; init; }
    public ushort FrameExecuted { get; init; }
    public ushort[] UdpPorts { get; init; } = new ushort[16];
    public byte Transition { get; init; }
    public byte Processing { get; init; }
    public byte Processed { get; init; }
    public byte Retry { get; init; }
    public byte Starting { get; init; }
    public byte Precache { get; init; }
    public byte Configured { get; init; }
    public bool Udp1343 { get; init; }
    public string GameId16 { get; init; } = new('0', 32);
    public string LoadedMap { get; init; } = string.Empty;
    public ulong LobbyAnswered { get; init; }
    public ulong LobbyRefused { get; init; }
    public ulong LobbyPassed { get; init; }
    public ulong StateResults { get; init; }
    public ulong StateFailed { get; init; }

    public bool Valid => ValidMask == FullValidMask;

    public static string PipeName(int pid, ulong creation) => $"asarnexus-ds-{pid}-{creation}";

    public byte[] Encode()
    {
        if (Frequency == 0)
        {
            throw new InvalidDataException("DSR1_FREQUENCY_ZERO");
        }

        if (GameId16 is not { Length: 32 } || !GameId16.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("DSR1_GAME_ID_INVALID");
        }

        var mapBytes = Encoding.UTF8.GetBytes(LoadedMap ?? string.Empty);
        if (mapBytes.Length >= 260)
        {
            throw new InvalidDataException("DSR1_LOADED_MAP_TOO_LONG");
        }

        var bytes = new byte[Size];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), Size);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), Pid);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), Creation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24, 8), Sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), Qpc);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), Frequency);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48, 8), MapState);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(56, 8), Scnr);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64, 8), World);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(72, 8), TickEntries);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(80, 8), HostObject);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(88, 8), Match);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(96, 8), Pregame);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(104, 8), UpdateCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(112, 4), Zones);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(116, 4), WorldState);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(120, 4), Lifecycle);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(124, 4), Next);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(128, 4), HostState);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(132, 4), SessionMode);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(136, 4), Error);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(140, 4), Members);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(144, 4), ValidMask);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(148, 2), FrameRequested);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(150, 2), FrameExecuted);
        var ports = UdpPorts ?? [];
        var portCount = Math.Min(ports.Length, 16);
        for (var i = 0; i < portCount; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(152 + i * 2, 2), ports[i]);
        }

        bytes[184] = Transition;
        bytes[185] = Processing;
        bytes[186] = Processed;
        bytes[187] = Retry;
        bytes[188] = Starting;
        bytes[189] = Precache;
        bytes[190] = Configured;
        bytes[191] = Udp1343 ? (byte)1 : (byte)0;
        Convert.FromHexString(GameId16).CopyTo(bytes.AsSpan(192, 16));
        mapBytes.CopyTo(bytes.AsSpan(208, mapBytes.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(468, 8), LobbyAnswered);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(476, 8), LobbyRefused);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(484, 8), LobbyPassed);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(492, 8), StateResults);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(500, 8), StateFailed);
        return bytes;
    }

    public static DsReportFrame Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2)) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2)) != Size)
        {
            throw new InvalidDataException("DSR1_HEADER_OR_SIZE_MISMATCH");
        }

        var frequency = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(40, 8));
        if (frequency == 0)
        {
            throw new InvalidDataException("DSR1_FREQUENCY_ZERO");
        }

        var udpPorts = new ushort[16];
        for (var i = 0; i < 16; i++)
        {
            udpPorts[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(152 + i * 2, 2));
        }

        var mapSpan = bytes.Slice(208, 260);
        var nul = mapSpan.IndexOf((byte)0);
        var loadedMap = Encoding.UTF8.GetString(nul >= 0 ? mapSpan[..nul] : mapSpan);

        return new DsReportFrame
        {
            Pid = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4)),
            Creation = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8)),
            Sequence = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8)),
            Qpc = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)),
            Frequency = frequency,
            MapState = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(48, 8)),
            Scnr = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(56, 8)),
            World = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(64, 8)),
            TickEntries = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(72, 8)),
            HostObject = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(80, 8)),
            Match = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(88, 8)),
            Pregame = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(96, 8)),
            UpdateCount = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(104, 8)),
            Zones = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(112, 4)),
            WorldState = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(116, 4)),
            Lifecycle = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(120, 4)),
            Next = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(124, 4)),
            HostState = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(128, 4)),
            SessionMode = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(132, 4)),
            Error = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(136, 4)),
            Members = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(140, 4)),
            ValidMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(144, 4)),
            FrameRequested = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(148, 2)),
            FrameExecuted = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(150, 2)),
            UdpPorts = udpPorts,
            Transition = bytes[184],
            Processing = bytes[185],
            Processed = bytes[186],
            Retry = bytes[187],
            Starting = bytes[188],
            Precache = bytes[189],
            Configured = bytes[190],
            Udp1343 = bytes[191] != 0,
            GameId16 = Convert.ToHexStringLower(bytes.Slice(192, 16)),
            LoadedMap = loadedMap,
            LobbyAnswered = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(468, 8)),
            LobbyRefused = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(476, 8)),
            LobbyPassed = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(484, 8)),
            StateResults = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(492, 8)),
            StateFailed = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(500, 8)),
        };
    }
}
