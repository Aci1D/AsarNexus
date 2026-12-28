namespace AsarNexus.Contracts.Wire;

public sealed class JoinVersion
{
    public int PartySystemVersion { get; set; }
}

public sealed class ClientBuild
{
    public string? BuildVersion { get; set; }

    public int Flavor { get; set; }

    public uint TitleId { get; set; }
}

public sealed class QosResult
{
    public int Result { get; set; } = -1;

    public string ServerTargetLocation { get; set; } = string.Empty;

    public ushort PingMs { get; set; }

    public byte PacketsReceived { get; set; }

    public byte RetryCount { get; set; }
}

public sealed class LocalMachineInfo
{
    public List<string> InstalledMaps { get; set; } = [];

    public List<string> InstallingMaps { get; set; } = [];

    public List<string> OwnedMaps { get; set; } = [];

    public ClientBuild ClientBuild { get; set; } = new();

    public List<QosResult> QosResults { get; set; } = [];

    public string PlayerCellTelemetrySessionId { get; set; } = GuidWire.Zero;
}

public sealed class JoinRequest
{
    public JoinVersion Version { get; set; } = new();

    public LocalMachineInfo Machine { get; set; } = new();

    public int? Nonce { get; set; }
}

/// <summary>Recovered Forge NetProtocol <c>JoinLobbyRequest</c> Bond Compact v2 codec.</summary>
public static class ForgeJoinCodec
{
    public static class PartySystemVersion
    {
        public const int Unknown = 0;
        public const int Multiplayer2014 = 1;
        public const int Multiplayer2015 = 2;
    }

    public static class QosResultStatus
    {
        public const int Unknown = -1;
        public const int Success = 0;
        public const int Timeout = 1;
        public const int Error = 2;
    }

    private static readonly byte[] MachineSubject = "LocalMachineInfo"u8.ToArray();

    public static byte[] EncodeJoinRequest(JoinRequest value)
    {
        var fields = new List<WireField>
        {
            BondCompact.Field(0, BondType.Struct, VersionFields(value.Version)),
            BondCompact.Field(1, BondType.Struct, MachineFields(value.Machine)),
        };
        if (value.Nonce is not null)
        {
            fields.Add(BondCompact.Field(2, BondType.List, BondCompact.Optional(BondType.Int32, value.Nonce.Value)));
        }

        return BondCompact.EncodeStruct([fields]);
    }

    public static JoinRequest DecodeJoinRequest(byte[] data)
    {
        var layers = BondCompact.DecodeStruct(data);
        var fields = GuidWire.Index(layers[0], [0, 1, 2], "unknown wire field");
        BondCompact.Require(fields.ContainsKey(0) && fields.ContainsKey(1), "missing version or machine");
        var nonce = GuidWire.Get(fields, 2, BondType.List, BondCompact.Optional(BondType.Int32, null));
        BondCompact.Require(nonce.ElementType == BondType.Int32 && nonce.Values.Count <= 1, "invalid nonce optional");
        return new JoinRequest
        {
            Version = ReadVersion(GuidWire.Get(fields, 0, BondType.Struct, EmptyStruct())),
            Machine = ReadMachine(GuidWire.Get(fields, 1, BondType.Struct, EmptyStruct())),
            Nonce = nonce.Values.Count == 0 ? null : (int?)nonce.Values[0],
        };
    }

    public static JoinRequest DecodeNativeFrames(byte[] versionFrame, byte[] machineFrame, int? nonce) => new()
    {
        Version = ReadVersion(new WireStructValue(BondCompact.DecodeStruct(versionFrame))),
        Machine = ReadMachine(new WireStructValue(BondCompact.DecodeStruct(machineFrame))),
        Nonce = nonce,
    };

    internal static WireStructValue MachineFields(LocalMachineInfo machine)
    {
        var fields = new List<WireField>();
        AddMapReport(fields, 0, machine.InstalledMaps);
        AddMapReport(fields, 1, machine.InstallingMaps);
        AddMapReport(fields, 2, machine.OwnedMaps);
        fields.Add(BondCompact.Field(5, BondType.Struct, BuildFields(machine.ClientBuild)));
        BondCompact.Require(machine.QosResults.Count <= BondCompact.MaxItems, "invalid QoS list");
        if (machine.QosResults.Count > 0)
        {
            fields.Add(BondCompact.Field(6, BondType.List, new WireList(BondType.Struct,
                machine.QosResults.Select(static result => (object?)QosFields(result)))));
        }

        fields.Add(BondCompact.Field(7, BondType.Struct, GuidWire.Fields(machine.PlayerCellTelemetrySessionId)));
        return new WireStructValue(
        [
            [BondCompact.Field(0, BondType.String, MachineSubject)],
            fields,
        ]);
    }

    internal static LocalMachineInfo ReadMachine(WireStructValue value)
    {
        BondCompact.Require(value.Layers.Count == 2, "wrong structure inheritance");
        var baseFields = GuidWire.Index(value.Layers[0], [0], "unknown wire field");
        var fields = GuidWire.Index(value.Layers[1], [0, 1, 2, 5, 6, 7], "unknown wire field");
        var subject = GuidWire.Get(baseFields, 0, BondType.String, MachineSubject);
        BondCompact.Require(WireText.Decode(subject) == "LocalMachineInfo", "wrong machine message type");
        var machine = new LocalMachineInfo();
        ReadMapReport(fields, 0, machine.InstalledMaps);
        ReadMapReport(fields, 1, machine.InstallingMaps);
        ReadMapReport(fields, 2, machine.OwnedMaps);
        machine.ClientBuild = ReadBuild(GuidWire.Get(fields, 5, BondType.Struct, EmptyStruct()));
        var qos = GuidWire.Get(fields, 6, BondType.List, new WireList(BondType.Struct, Array.Empty<object?>()));
        BondCompact.Require(qos.ElementType == BondType.Struct, "wrong QoS element type");
        machine.QosResults = qos.Values.Select(static element => ReadQos((WireStructValue)element!)).ToList();
        machine.PlayerCellTelemetrySessionId = GuidWire.Read(GuidWire.Get(fields, 7, BondType.Struct, EmptyStruct()));
        return machine;
    }

    private static void AddMapReport(List<WireField> fields, int id, List<string> values)
    {
        BondCompact.Require(values.Count <= BondCompact.MaxItems, "invalid map report");
        if (values.Count > 0)
        {
            fields.Add(BondCompact.Field(id, BondType.List, new WireList(BondType.UInt64,
                values.Select(static value => (object?)BondCompact.ParseU64(value)))));
        }
    }

    private static void ReadMapReport(Dictionary<int, WireField> fields, int id, List<string> target)
    {
        var list = GuidWire.Get(fields, id, BondType.List, new WireList(BondType.UInt64, Array.Empty<object?>()));
        BondCompact.Require(list.ElementType == BondType.UInt64, "wrong map element type");
        target.AddRange(list.Values.Select(static value => BondCompact.ToU64String((ulong)value!)));
    }

    private static WireStructValue VersionFields(JoinVersion version) =>
        new([version.PartySystemVersion != 0
            ? [BondCompact.Field(0, BondType.Int32, version.PartySystemVersion)]
            : []]);

    private static JoinVersion ReadVersion(WireStructValue value)
    {
        var fields = GuidWire.Index(value.Layers[0], [0], "unknown wire field");
        return new JoinVersion { PartySystemVersion = GuidWire.Get(fields, 0, BondType.Int32, 0) };
    }

    private static WireStructValue BuildFields(ClientBuild build)
    {
        var fields = new List<WireField>();
        if (build.BuildVersion is not null)
        {
            fields.Add(BondCompact.Field(0, BondType.String, WireText.Encode(build.BuildVersion)));
        }

        if (build.Flavor != 0)
        {
            fields.Add(BondCompact.Field(1, BondType.Int32, build.Flavor));
        }

        if (build.TitleId != 0)
        {
            fields.Add(BondCompact.Field(2, BondType.UInt32, build.TitleId));
        }

        return new WireStructValue([fields]);
    }

    private static ClientBuild ReadBuild(WireStructValue value)
    {
        var fields = GuidWire.Index(value.Layers[0], [0, 1, 2], "unknown wire field");
        var text = GuidWire.Get<byte[]?>(fields, 0, BondType.String, null);
        return new ClientBuild
        {
            BuildVersion = text is null ? null : WireText.Decode(text),
            Flavor = GuidWire.Get(fields, 1, BondType.Int32, 0),
            TitleId = GuidWire.Get(fields, 2, BondType.UInt32, 0u),
        };
    }

    private static WireStructValue QosFields(QosResult result)
    {
        var fields = new List<WireField>();
        if (result.Result != -1)
        {
            fields.Add(BondCompact.Field(0, BondType.Int32, result.Result));
        }

        if (result.ServerTargetLocation.Length > 0)
        {
            fields.Add(BondCompact.Field(1, BondType.String, WireText.Encode(result.ServerTargetLocation)));
        }

        if (result.PingMs != 0)
        {
            fields.Add(BondCompact.Field(2, BondType.UInt16, result.PingMs));
        }

        if (result.PacketsReceived != 0)
        {
            fields.Add(BondCompact.Field(3, BondType.UInt8, result.PacketsReceived));
        }

        if (result.RetryCount != 0)
        {
            fields.Add(BondCompact.Field(4, BondType.UInt8, result.RetryCount));
        }

        return new WireStructValue([fields]);
    }

    private static QosResult ReadQos(WireStructValue value)
    {
        var fields = GuidWire.Index(value.Layers[0], [0, 1, 2, 3, 4], "unknown wire field");
        return new QosResult
        {
            Result = GuidWire.Get(fields, 0, BondType.Int32, -1),
            ServerTargetLocation = WireText.Decode(GuidWire.Get(fields, 1, BondType.String, Array.Empty<byte>())),
            PingMs = GuidWire.Get(fields, 2, BondType.UInt16, (ushort)0),
            PacketsReceived = GuidWire.Get(fields, 3, BondType.UInt8, (byte)0),
            RetryCount = GuidWire.Get(fields, 4, BondType.UInt8, (byte)0),
        };
    }

    private static WireStructValue EmptyStruct() => new([new List<WireField>()]);
}
