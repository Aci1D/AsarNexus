namespace AsarNexus.Launcher.VirtualLan;

public enum VirtualLanRole
{
    None = 0,
    Host = 1,
    Guest = 2,
}

public enum VirtualLanState
{
    Stopped = 0,
    Starting = 1,
    WaitingForHost = 2,
    Connected = 3,
    Stopping = 4,
    Faulted = 5,
}

public sealed record VirtualLanPeerInfo(
    string Hostname,
    string Ipv4,
    bool IsLocal,
    bool IsDirect,
    double? LatencyMs,
    string TunnelProto,
    string NatType)
{
    public bool HasActiveTunnel => !string.IsNullOrWhiteSpace(TunnelProto) && TunnelProto != "-";
}

public sealed record VirtualLanBinaryStatus(
    bool IsReady,
    string Version,
    string? CorePath,
    string? CliPath,
    string? DiagnosticCode = null,
    string? DiagnosticMessage = null);

public sealed record VirtualLanHostStartRequest(
    int HostTcpPort = VirtualLanDefaults.DefaultCoopPort,
    int HostUdpPort = VirtualLanDefaults.DefaultCoopPort,
    int? GuestLocalTcpPort = null,
    int? GuestLocalUdpPort = null,
    IReadOnlyList<string>? RelayPeers = null,
    string? Hostname = null);

public sealed record VirtualLanHostEndpoint(
    string AdvertisedTcpEndpoint,
    string AdvertisedUdpEndpoint,
    bool UdpMatchesTcp,
    int HostTcpPort,
    int HostUdpPort,
    int GuestLocalTcpPort,
    int GuestLocalUdpPort);

public sealed record VirtualLanJoinResult(
    string CoopInviteUri,
    string ForwardedTcpEndpoint,
    string ForwardedUdpEndpoint,
    bool IsDirectP2p,
    double? LatencyMs);

/// <summary>
/// Read-only projection of Virtual LAN state. Network secrets are intentionally excluded.
/// </summary>
public sealed record VirtualLanSnapshot(
    VirtualLanState State,
    VirtualLanRole Role,
    bool RuntimeInstalled,
    int HostTcpPort,
    int HostUdpPort,
    string? ForwardedTcpEndpoint,
    string? ForwardedUdpEndpoint,
    IReadOnlyList<VirtualLanPeerInfo> Peers,
    bool HostReachable,
    bool IsDirectP2p,
    double? HostLatencyMs,
    string? ErrorCode,
    string? ErrorMessage,
    string? DiagnosticDetail)
{
    public int RemotePeerCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < Peers.Count; i++)
            {
                if (!Peers[i].IsLocal && !string.IsNullOrWhiteSpace(Peers[i].Ipv4))
                    count++;
            }
            return count;
        }
    }

    public bool IsActive =>
        State is VirtualLanState.Starting or VirtualLanState.WaitingForHost
            or VirtualLanState.Connected or VirtualLanState.Stopping;

    public static VirtualLanSnapshot CreateInitial(bool runtimeInstalled) => new(
        State: VirtualLanState.Stopped,
        Role: VirtualLanRole.None,
        RuntimeInstalled: runtimeInstalled,
        HostTcpPort: 0,
        HostUdpPort: 0,
        ForwardedTcpEndpoint: null,
        ForwardedUdpEndpoint: null,
        Peers: [],
        HostReachable: false,
        IsDirectP2p: false,
        HostLatencyMs: null,
        ErrorCode: null,
        ErrorMessage: null,
        DiagnosticDetail: null);
}

public sealed class VirtualLanException(string code, string message, string? detail = null, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string Code { get; } = code;
    public string? Detail { get; } = detail;
}

public static class VirtualLanDefaults
{
    public const string HostVirtualIp = "10.126.126.1";
    public const int HostVirtualPrefixLength = 24;
    public const int DefaultCoopPort = 1343;
    public const int DefaultGuestTunnelTcpPort = 23431;
    public const int DefaultGuestTunnelUdpPort = 23432;

    /// <summary>
    /// Built-in default relay peers. Kept intentionally empty because official free
    /// public.easytier.cn / public.easytier.top domains and legacy discovery URLs were verified
    /// unreachable (NXDOMAIN / invalid redirect). Populate only with vetted, live relay nodes.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultRelayPeers = [];
}

/// <summary>
/// Pinned official upstream EasyTier release metadata and SHA-256 integrity digests.
/// Source: https://github.com/EasyTier/EasyTier (LGPL-3.0).
/// </summary>
public static class VirtualLanRuntimeDescriptor
{
    public const string ProductName = "EasyTier";
    public const string Version = "2.6.4";
    public const string License = "LGPL-3.0";
    public const string UpstreamRepositoryUrl = "https://github.com/EasyTier/EasyTier";
    public const string CoreFileName = "easytier-core.exe";
    public const string CliFileName = "easytier-cli.exe";
    public const string PacketDllFileName = "Packet.dll";
    public const string BinaryDirectoryEnvVar = "ASARNEXUS_VIRTUAL_LAN_BIN_DIR";

    public const string ExpectedCoreExeSha256 = "da7eb2d24b5416f3d3407636949e964a0750e3f9dc53a828cb6799a57ead445d";
    public const string ExpectedCliExeSha256 = "d8783e851e944b44a9b71b39fd02f227ec0a2a82b3165c55ead5dd32dcde53a1";
    public const string ExpectedPacketDllSha256 = "c7c03a87eac7243ccbe331554624b18803010b740e311fc8cfddb573096eacac";
}

public interface IVirtualLanService : IAsyncDisposable
{
    VirtualLanSnapshot Snapshot { get; }
    event Action? Changed;

    Task<VirtualLanHostEndpoint> StartHostAsync(VirtualLanHostStartRequest request, CancellationToken ct = default);
    string BuildHostJoinCode(string coopInviteUri);
    Task<VirtualLanJoinResult> JoinAsync(string joinCode, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}
