using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace AsarNexus.Launcher.VirtualLan;

/// <summary>
/// Standalone Virtual LAN runtime manager powered by official unmodified EasyTier Core (No-TUN + port-forward).
/// Completely decoupled from AsarNexus co-op backend, protocols, and UI frameworks.
/// </summary>
public sealed class VirtualLanService : IVirtualLanService
{
    private static readonly TimeSpan HostReadyTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan GuestHostReachableTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan HandshakePollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CliCommandTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GuestRelayPollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SteadyPollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan[] WarmupPollDelays = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8)];
    private static readonly TimeSpan StopWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly EasyTierRuntimeManager runtimeManager;
    private readonly string configRunDirectory;
    private readonly Func<DateTimeOffset> clock;
    private readonly Action<string>? diagnosticSink;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    private VirtualLanSnapshot snapshot;
    private ActiveSession? activeSession;
    private bool disposed;

    public VirtualLanService(
        EasyTierRuntimeManager? runtimeManager = null,
        string? configRunDirectory = null,
        Func<DateTimeOffset>? clock = null,
        Action<string>? diagnosticSink = null)
    {
        this.runtimeManager = runtimeManager ?? new EasyTierRuntimeManager();
        this.configRunDirectory = string.IsNullOrWhiteSpace(configRunDirectory)
            ? Path.Combine(EasyTierRuntimeManager.DefaultRootDirectory, "run")
            : Path.GetFullPath(configRunDirectory);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.diagnosticSink = diagnosticSink;

        SweepStaleConfigsQuietly();
        var initialStatus = this.runtimeManager.Inspect(verifyHashes: false);
        snapshot = VirtualLanSnapshot.CreateInitial(initialStatus.IsReady);
    }

    public VirtualLanSnapshot Snapshot => Volatile.Read(ref snapshot);

    public event Action? Changed;

    public async Task<VirtualLanHostEndpoint> StartHostAsync(VirtualLanHostStartRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.HostTcpPort is < 1 or > 65535 || request.HostUdpPort is < 1 or > 65535)
            throw new VirtualLanException("VLAN_PORT_INVALID", "Host TCP/UDP port must be within 1..65535.");

        var guestTcpPort = request.GuestLocalTcpPort ?? VirtualLanDefaults.DefaultGuestTunnelTcpPort;
        var guestUdpPort = request.GuestLocalUdpPort ??
            (request.HostTcpPort == request.HostUdpPort ? guestTcpPort : VirtualLanDefaults.DefaultGuestTunnelUdpPort);

        if (guestTcpPort is < 1024 or > 65535 || guestUdpPort is < 1024 or > 65535 ||
            guestTcpPort == VirtualLanDefaults.DefaultCoopPort || guestUdpPort == VirtualLanDefaults.DefaultCoopPort)
        {
            throw new VirtualLanException("VLAN_PORT_INVALID", "Guest local tunnel port is invalid or conflicts with 1343.");
        }

        var relayPeers = ResolveRelayPeers(request.RelayPeers);
        if (relayPeers.Count == 0)
            throw new VirtualLanException("VLAN_RELAY_REQUIRED", "Configure at least one reachable relay peer URI before starting the network.");

        await lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await StopUnderGateAsync().ConfigureAwait(false);

            var binaries = RequireVerifiedRuntimeUnderGate(VirtualLanRole.Host);
            var networkName = "asar-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var networkSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var instanceName = "asarnexus-host-" + Guid.NewGuid().ToString("N")[..8];
            var hostname = EasyTierConfigBuilder.SanitizeHostname(request.Hostname ?? Environment.MachineName, "asar-host");
            var rpcPort = AllocateLoopbackPort();

            var toml = EasyTierConfigBuilder.BuildHostToml(
                instanceName: instanceName,
                hostname: hostname,
                networkName: networkName,
                networkSecret: networkSecret,
                hostVirtualIp: VirtualLanDefaults.HostVirtualIp,
                hostTcpPort: request.HostTcpPort,
                hostUdpPort: request.HostUdpPort,
                relayPeers: relayPeers);

            var advTcp = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{guestTcpPort}");
            var advUdp = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{guestUdpPort}");

            UpdateSnapshot(s => s with
            {
                State = VirtualLanState.Starting,
                Role = VirtualLanRole.Host,
                RuntimeInstalled = true,
                HostTcpPort = request.HostTcpPort,
                HostUdpPort = request.HostUdpPort,
                ForwardedTcpEndpoint = advTcp,
                ForwardedUdpEndpoint = advUdp,
                Peers = [],
                HostReachable = false,
                IsDirectP2p = false,
                HostLatencyMs = null,
                ErrorCode = null,
                ErrorMessage = null,
                DiagnosticDetail = null,
            });

            var session = StartCoreProcess(
                binaries: binaries,
                role: VirtualLanRole.Host,
                networkName: networkName,
                networkSecret: networkSecret,
                hostVirtualIp: VirtualLanDefaults.HostVirtualIp,
                hostTcpPort: request.HostTcpPort,
                hostUdpPort: request.HostUdpPort,
                guestTcpPort: guestTcpPort,
                guestUdpPort: guestUdpPort,
                relayPeers: relayPeers,
                rpcPort: rpcPort,
                tomlContent: toml);

            try
            {
                var peers = await WaitForHostReadyAsync(session, VirtualLanDefaults.HostVirtualIp, HostReadyTimeout, ct).ConfigureAwait(false);
                activeSession = session;
                StartMonitoring(session);

                UpdateSnapshot(s => s with
                {
                    State = VirtualLanState.Connected,
                    Role = VirtualLanRole.Host,
                    Peers = peers,
                    HostReachable = true,
                    ErrorCode = null,
                    ErrorMessage = null,
                    DiagnosticDetail = null,
                });

                return new VirtualLanHostEndpoint(
                    AdvertisedTcpEndpoint: advTcp,
                    AdvertisedUdpEndpoint: advUdp,
                    UdpMatchesTcp: guestTcpPort == guestUdpPort,
                    HostTcpPort: request.HostTcpPort,
                    HostUdpPort: request.HostUdpPort,
                    GuestLocalTcpPort: guestTcpPort,
                    GuestLocalUdpPort: guestUdpPort);
            }
            catch (Exception ex)
            {
                await DisposeSessionAsync(session).ConfigureAwait(false);
                PublishFailure(ex, VirtualLanRole.Host);
                throw;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public string BuildHostJoinCode(string coopInviteUri)
    {
        var session = Volatile.Read(ref activeSession);
        if (session is null || session.Role != VirtualLanRole.Host)
            throw new VirtualLanException("VLAN_NOT_HOSTING", "Virtual LAN host session is not running.");

        return VirtualLanJoinCode.Encode(
            networkName: session.NetworkName,
            networkSecret: session.NetworkSecret,
            hostVirtualIp: session.HostVirtualIp,
            hostTcpPort: session.HostTcpPort,
            hostUdpPort: session.HostUdpPort,
            localTcpPort: session.GuestTcpPort,
            localUdpPort: session.GuestUdpPort,
            relayPeers: session.RelayPeers,
            coopInviteUri: coopInviteUri,
            now: clock());
    }

    public async Task<VirtualLanJoinResult> JoinAsync(string joinCode, CancellationToken ct = default)
    {
        var parsed = VirtualLanJoinCode.Parse(joinCode, clock());

        await lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await StopUnderGateAsync().ConfigureAwait(false);

            EnsureLocalForwardPortsAvailable(parsed.LocalTcpPort, parsed.LocalUdpPort);
            var binaries = RequireVerifiedRuntimeUnderGate(VirtualLanRole.Guest);

            var instanceName = "asarnexus-guest-" + Guid.NewGuid().ToString("N")[..8];
            var safeHost = EasyTierConfigBuilder.SanitizeHostname(Environment.MachineName, "asar-guest");
            var rpcPort = AllocateLoopbackPort();

            var toml = EasyTierConfigBuilder.BuildGuestToml(
                instanceName: instanceName,
                hostname: safeHost,
                networkName: parsed.NetworkName,
                networkSecret: parsed.NetworkSecret,
                hostVirtualIp: parsed.HostVirtualIp,
                hostTcpPort: parsed.HostTcpPort,
                hostUdpPort: parsed.HostUdpPort,
                localTcpPort: parsed.LocalTcpPort,
                localUdpPort: parsed.LocalUdpPort,
                relayPeers: parsed.RelayPeers);

            var fwdTcp = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{parsed.LocalTcpPort}");
            var fwdUdp = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{parsed.LocalUdpPort}");

            UpdateSnapshot(s => s with
            {
                State = VirtualLanState.WaitingForHost,
                Role = VirtualLanRole.Guest,
                RuntimeInstalled = true,
                HostTcpPort = parsed.HostTcpPort,
                HostUdpPort = parsed.HostUdpPort,
                ForwardedTcpEndpoint = fwdTcp,
                ForwardedUdpEndpoint = fwdUdp,
                Peers = [],
                HostReachable = false,
                IsDirectP2p = false,
                HostLatencyMs = null,
                ErrorCode = null,
                ErrorMessage = null,
                DiagnosticDetail = null,
            });

            var session = StartCoreProcess(
                binaries: binaries,
                role: VirtualLanRole.Guest,
                networkName: parsed.NetworkName,
                networkSecret: parsed.NetworkSecret,
                hostVirtualIp: parsed.HostVirtualIp,
                hostTcpPort: parsed.HostTcpPort,
                hostUdpPort: parsed.HostUdpPort,
                guestTcpPort: parsed.LocalTcpPort,
                guestUdpPort: parsed.LocalUdpPort,
                relayPeers: parsed.RelayPeers,
                rpcPort: rpcPort,
                tomlContent: toml);

            try
            {
                var (peers, hostPeer) = await WaitForHostPeerAsync(
                    session,
                    parsed.HostVirtualIp,
                    GuestHostReachableTimeout,
                    ct).ConfigureAwait(false);

                activeSession = session;
                StartMonitoring(session);

                var directLatencyMs = hostPeer.IsDirect ? hostPeer.LatencyMs : null;
                UpdateSnapshot(s => s with
                {
                    State = VirtualLanState.Connected,
                    Role = VirtualLanRole.Guest,
                    Peers = peers,
                    HostReachable = true,
                    IsDirectP2p = hostPeer.IsDirect,
                    HostLatencyMs = directLatencyMs,
                    ErrorCode = null,
                    ErrorMessage = null,
                    DiagnosticDetail = null,
                });

                return new VirtualLanJoinResult(
                    CoopInviteUri: parsed.CoopInviteUri,
                    ForwardedTcpEndpoint: fwdTcp,
                    ForwardedUdpEndpoint: fwdUdp,
                    IsDirectP2p: hostPeer.IsDirect,
                    LatencyMs: directLatencyMs);
            }
            catch (Exception ex)
            {
                await DisposeSessionAsync(session).ConfigureAwait(false);
                PublishFailure(ex, VirtualLanRole.Guest);
                throw;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopUnderGateAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;

        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopUnderGateAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
            lifecycleGate.Dispose();
        }
    }

    private VirtualLanBinaryStatus RequireVerifiedRuntimeUnderGate(VirtualLanRole role)
    {
        var current = runtimeManager.Inspect(verifyHashes: true);
        if (current.IsReady)
        {
            UpdateSnapshot(s => s with { RuntimeInstalled = true });
            return current;
        }

        var ex = new VirtualLanException(
            current.DiagnosticCode ?? "VLAN_RUNTIME_MISSING",
            current.DiagnosticMessage ?? $"Bundled EasyTier {VirtualLanRuntimeDescriptor.Version} binaries are missing.");
        PublishFailure(ex, role);
        throw ex;
    }

    private async Task StopUnderGateAsync()
    {
        var session = Interlocked.Exchange(ref activeSession, null);
        if (session is not null)
        {
            UpdateSnapshot(s => s with { State = VirtualLanState.Stopping });
            await DisposeSessionAsync(session).ConfigureAwait(false);
        }

        var installed = runtimeManager.Inspect(verifyHashes: false).IsReady;
        UpdateSnapshot(_ => VirtualLanSnapshot.CreateInitial(installed));
    }

    private ActiveSession StartCoreProcess(
        VirtualLanBinaryStatus binaries,
        VirtualLanRole role,
        string networkName,
        string networkSecret,
        string hostVirtualIp,
        int hostTcpPort,
        int hostUdpPort,
        int guestTcpPort,
        int guestUdpPort,
        IReadOnlyList<string> relayPeers,
        int rpcPort,
        string tomlContent)
    {
        Directory.CreateDirectory(configRunDirectory);
        var configPath = Path.Combine(configRunDirectory, $"et-{Guid.NewGuid():N}.toml");
        WriteProtectedConfigFile(configPath, tomlContent);

        var job = WindowsChildProcessJob.TryCreate();
        var psi = new ProcessStartInfo
        {
            FileName = binaries.CorePath!,
            WorkingDirectory = Path.GetDirectoryName(binaries.CorePath!)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{rpcPort}"));
        psi.ArgumentList.Add("--console-log-level");
        psi.ArgumentList.Add("warn");
        psi.ArgumentList.Add("--multi-thread");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(configPath);

        Process? process = null;
        try
        {
            process = Process.Start(psi)
                ?? throw new VirtualLanException("VLAN_CORE_START_FAILED", "Failed to start EasyTier core process.");
            process.EnableRaisingEvents = true;
            job?.TryAssign(process);
        }
        catch
        {
            process?.Dispose();
            job?.Dispose();
            SecureDeleteFileQuietly(configPath);
            throw;
        }

        var session = new ActiveSession(
            role: role,
            process: process,
            job: job,
            cliPath: binaries.CliPath!,
            rpcPort: rpcPort,
            configPath: configPath,
            networkName: networkName,
            networkSecret: networkSecret,
            hostVirtualIp: hostVirtualIp,
            hostTcpPort: hostTcpPort,
            hostUdpPort: hostUdpPort,
            guestTcpPort: guestTcpPort,
            guestUdpPort: guestUdpPort,
            relayPeers: relayPeers);

        session.AttachOutputDrain(line =>
        {
            var redacted = VirtualLanJoinCode.RedactSecrets(line, networkSecret, networkName);
            session.RecordDiagnosticLine(redacted);
            diagnosticSink?.Invoke($"[VirtualLan] {redacted}");
        });

        return session;
    }

    private async Task<IReadOnlyList<VirtualLanPeerInfo>> WaitForHostReadyAsync(
        ActiveSession session,
        string expectedHostIp,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var localUp = false;
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (session.Process.HasExited)
            {
                throw new VirtualLanException(
                    "VLAN_CORE_EXITED",
                    $"EasyTier core exited unexpectedly (code {session.Process.ExitCode}).",
                    detail: session.LastDiagnosticSummary);
            }

            var peers = await QueryPeersAsync(session, ct).ConfigureAwait(false);
            if (peers is { Count: > 0 } &&
                peers.Any(p => p.IsLocal && string.Equals(p.Ipv4, expectedHostIp, StringComparison.Ordinal)))
            {
                localUp = true;
                if (peers.Any(static p => !p.IsLocal && p.HasActiveTunnel))
                    return peers;
            }

            await Task.Delay(HandshakePollInterval, ct).ConfigureAwait(false);
        }

        if (localUp)
        {
            throw new VirtualLanException(
                "VLAN_RELAY_UNREACHABLE",
                "EasyTier started locally, but no configured relay node could be reached.",
                detail: session.LastDiagnosticSummary);
        }

        throw new VirtualLanException(
            "VLAN_CORE_START_TIMEOUT",
            "EasyTier core did not become ready within the timeout.",
            detail: session.LastDiagnosticSummary);
    }

    private async Task<(IReadOnlyList<VirtualLanPeerInfo> Peers, VirtualLanPeerInfo HostPeer)> WaitForHostPeerAsync(
        ActiveSession session,
        string hostVirtualIp,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (session.Process.HasExited)
            {
                throw new VirtualLanException(
                    "VLAN_CORE_EXITED",
                    $"EasyTier core exited unexpectedly (code {session.Process.ExitCode}).",
                    detail: session.LastDiagnosticSummary);
            }

            var peers = await QueryPeersAsync(session, ct).ConfigureAwait(false);
            if (peers is { Count: > 0 })
            {
                UpdateSnapshot(s => s with { Peers = peers });
                var localHasIp = peers.Any(static p => p.IsLocal && !string.IsNullOrWhiteSpace(p.Ipv4));
                var hostPeer = peers.FirstOrDefault(p =>
                    !p.IsLocal && string.Equals(p.Ipv4, hostVirtualIp, StringComparison.Ordinal));
                if (localHasIp && hostPeer is not null)
                    return (peers, hostPeer);
            }

            await Task.Delay(HandshakePollInterval, ct).ConfigureAwait(false);
        }

        throw new VirtualLanException(
            "VLAN_HOST_UNREACHABLE",
            "Timed out waiting to reach the Virtual LAN host peer.",
            detail: session.LastDiagnosticSummary);
    }

    private void StartMonitoring(ActiveSession session)
    {
        session.Process.Exited += (_, _) =>
        {
            if (!ReferenceEquals(Volatile.Read(ref activeSession), session))
                return;

            int? exitCode = null;
            try { exitCode = session.Process.ExitCode; } catch { }
            try { session.MonitorCts.Cancel(); } catch { }

            UpdateSnapshot(s => s with
            {
                State = VirtualLanState.Faulted,
                HostReachable = false,
                ErrorCode = "VLAN_CORE_EXITED",
                ErrorMessage = $"EasyTier core exited unexpectedly (code {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).",
                DiagnosticDetail = session.LastDiagnosticSummary,
            });
        };

        session.MonitorTask = Task.Run(async () =>
        {
            var ct = session.MonitorCts.Token;
            var pollIndex = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var delay = pollIndex == 0
                        ? WarmupPollDelays[0]
                        : session.Role == VirtualLanRole.Guest && !Snapshot.IsDirectP2p
                            ? GuestRelayPollInterval
                            : pollIndex < WarmupPollDelays.Length
                                ? WarmupPollDelays[pollIndex]
                                : SteadyPollInterval;
                    if (pollIndex < WarmupPollDelays.Length)
                        pollIndex++;
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    if (!ReferenceEquals(Volatile.Read(ref activeSession), session) || session.Process.HasExited)
                        return;

                    var peers = await QueryPeersAsync(session, ct).ConfigureAwait(false);
                    if (!ReferenceEquals(Volatile.Read(ref activeSession), session) || session.Process.HasExited)
                        return;
                    if (peers is null)
                        continue;

                    if (session.Role == VirtualLanRole.Host)
                    {
                        var relayConnected = peers.Any(static p => !p.IsLocal && p.HasActiveTunnel);
                        var anyDirect = peers.Any(static p => !p.IsLocal && !string.IsNullOrWhiteSpace(p.Ipv4) && p.IsDirect);
                        UpdateSnapshot(s => s with
                        {
                            State = relayConnected ? VirtualLanState.Connected : VirtualLanState.WaitingForHost,
                            Peers = peers,
                            HostReachable = relayConnected,
                            IsDirectP2p = anyDirect,
                        });
                    }
                    else
                    {
                        var hostPeer = peers.FirstOrDefault(p =>
                            !p.IsLocal && string.Equals(p.Ipv4, session.HostVirtualIp, StringComparison.Ordinal));
                        UpdateSnapshot(s => s with
                        {
                            State = hostPeer is not null ? VirtualLanState.Connected : VirtualLanState.WaitingForHost,
                            Peers = peers,
                            HostReachable = hostPeer is not null,
                            IsDirectP2p = hostPeer?.IsDirect == true,
                            HostLatencyMs = hostPeer is { IsDirect: true } ? hostPeer.LatencyMs : null,
                        });
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                diagnosticSink?.Invoke($"[VirtualLan] Monitor error: {ex.Message}");
            }
        });
    }

    private async Task<IReadOnlyList<VirtualLanPeerInfo>?> QueryPeersAsync(ActiveSession session, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CliCommandTimeout);

        var psi = new ProcessStartInfo
        {
            FileName = session.CliPath,
            WorkingDirectory = Path.GetDirectoryName(session.CliPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{session.RpcPort}"));
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("peer");

        Process? cli = null;
        try
        {
            cli = Process.Start(psi);
            if (cli is null)
                return null;

            var stdoutTask = cli.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = cli.StandardError.ReadToEndAsync(timeoutCts.Token);
            await cli.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            if (cli.ExitCode != 0)
                return null;

            if (EasyTierCliParser.TryParsePeerList(stdout, out var peers))
                return peers;

            diagnosticSink?.Invoke("[VirtualLan] Failed to parse easytier-cli JSON peer output.");
            return null;
        }
        catch
        {
            try { cli?.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        finally
        {
            cli?.Dispose();
        }
    }

    private static async Task DisposeSessionAsync(ActiveSession session)
    {
        try { await session.MonitorCts.CancelAsync().ConfigureAwait(false); } catch { }

        try
        {
            if (!session.Process.HasExited)
            {
                session.Process.Kill(entireProcessTree: true);
                using var waitCts = new CancellationTokenSource(StopWaitTimeout);
                try { await session.Process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        catch { }

        if (session.MonitorTask is { } monitor)
        {
            try { await monitor.ConfigureAwait(false); } catch { }
        }

        session.Dispose();
        SecureDeleteFileQuietly(session.ConfigPath);
    }

    private static IReadOnlyList<string> ResolveRelayPeers(IReadOnlyList<string>? requestedPeers)
    {
        var source = requestedPeers is { Count: > 0 } ? requestedPeers : VirtualLanDefaults.DefaultRelayPeers;
        var result = new List<string>(source.Count);
        foreach (var raw in source)
        {
            if (!EasyTierConfigBuilder.TryNormalizePeerUri(raw, out var normalized))
                throw new VirtualLanException("VLAN_RELAY_INVALID", $"Invalid relay peer URI: '{raw}'.");
            if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(normalized);
                if (result.Count >= VirtualLanJoinCode.MaxRelayPeers)
                    break;
            }
        }
        return result;
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void EnsureLocalForwardPortsAvailable(int localTcpPort, int localUdpPort)
    {
        try
        {
            using var tcp = new TcpListener(IPAddress.Loopback, localTcpPort);
            tcp.Server.ExclusiveAddressUse = true;
            tcp.Start();
            tcp.Stop();
        }
        catch (SocketException ex)
        {
            throw new VirtualLanException(
                "VLAN_LOCAL_PORT_IN_USE",
                $"Local TCP port 127.0.0.1:{localTcpPort} is already in use.",
                detail: ex.Message,
                inner: ex);
        }

        try
        {
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.ExclusiveAddressUse = true;
            udp.Bind(new IPEndPoint(IPAddress.Loopback, localUdpPort));
        }
        catch (SocketException ex)
        {
            throw new VirtualLanException(
                "VLAN_LOCAL_PORT_IN_USE",
                $"Local UDP port 127.0.0.1:{localUdpPort} is already in use.",
                detail: ex.Message,
                inner: ex);
        }
    }

    private static void WriteProtectedConfigFile(string path, string content)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(path, content, utf8NoBom);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var info = new FileInfo(path);
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                using var identity = WindowsIdentity.GetCurrent();
                if (identity.User is { } userSid)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        userSid,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
                    info.SetAccessControl(security);
                }
            }
            catch { }
        }
    }

    private static void SecureDeleteFileQuietly(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            var len = new FileInfo(path).Length;
            if (len is > 0 and <= 65536)
                File.WriteAllBytes(path, new byte[len]);
            File.Delete(path);
        }
        catch { }
    }

    private void SweepStaleConfigsQuietly()
    {
        try
        {
            if (!Directory.Exists(configRunDirectory))
                return;
            foreach (var file in Directory.EnumerateFiles(configRunDirectory, "et-*.toml"))
                SecureDeleteFileQuietly(file);
        }
        catch { }
    }

    private void PublishFailure(Exception ex, VirtualLanRole role)
    {
        if (ex is OperationCanceledException)
        {
            var installed = runtimeManager.Inspect(verifyHashes: false).IsReady;
            UpdateSnapshot(_ => VirtualLanSnapshot.CreateInitial(installed));
            return;
        }

        var (code, message, detail) = ex switch
        {
            VirtualLanException ve => (ve.Code, ve.Message, ve.Detail),
            _ => ("VLAN_START_FAILED", ex.Message, ex.GetType().Name),
        };

        UpdateSnapshot(s => s with
        {
            State = VirtualLanState.Faulted,
            Role = role,
            HostReachable = false,
            ErrorCode = code,
            ErrorMessage = message,
            DiagnosticDetail = detail,
        });
    }

    private void UpdateSnapshot(Func<VirtualLanSnapshot, VirtualLanSnapshot> updater)
    {
        VirtualLanSnapshot current, updated;
        do
        {
            current = Volatile.Read(ref snapshot);
            updated = updater(current);
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref snapshot, updated, current), current));

        Changed?.Invoke();
    }

    private sealed class ActiveSession(
        VirtualLanRole role,
        Process process,
        WindowsChildProcessJob? job,
        string cliPath,
        int rpcPort,
        string configPath,
        string networkName,
        string networkSecret,
        string hostVirtualIp,
        int hostTcpPort,
        int hostUdpPort,
        int guestTcpPort,
        int guestUdpPort,
        IReadOnlyList<string> relayPeers) : IDisposable
    {
        private readonly object logGate = new();
        private readonly Queue<string> recentLines = new(16);

        public VirtualLanRole Role { get; } = role;
        public Process Process { get; } = process;
        public WindowsChildProcessJob? Job { get; } = job;
        public string CliPath { get; } = cliPath;
        public int RpcPort { get; } = rpcPort;
        public string ConfigPath { get; } = configPath;
        public string NetworkName { get; } = networkName;
        public string NetworkSecret { get; } = networkSecret;
        public string HostVirtualIp { get; } = hostVirtualIp;
        public int HostTcpPort { get; } = hostTcpPort;
        public int HostUdpPort { get; } = hostUdpPort;
        public int GuestTcpPort { get; } = guestTcpPort;
        public int GuestUdpPort { get; } = guestUdpPort;
        public IReadOnlyList<string> RelayPeers { get; } = relayPeers;
        public CancellationTokenSource MonitorCts { get; } = new();
        public Task? MonitorTask { get; set; }

        public string? LastDiagnosticSummary
        {
            get
            {
                lock (logGate)
                    return recentLines.Count == 0 ? null : string.Join(" | ", recentLines);
            }
        }

        public void RecordDiagnosticLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            lock (logGate)
            {
                if (recentLines.Count >= 12)
                    recentLines.Dequeue();
                recentLines.Enqueue(line.Trim());
            }
        }

        public void AttachOutputDrain(Action<string> onLine)
        {
            Process.OutputDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
            Process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();
        }

        public void Dispose()
        {
            MonitorCts.Dispose();
            Job?.Dispose();
            Process.Dispose();
        }
    }
}
