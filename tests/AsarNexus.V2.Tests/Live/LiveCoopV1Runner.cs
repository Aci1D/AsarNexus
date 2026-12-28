using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Live;

[SupportedOSPlatform("windows")]
internal static class LiveCoopV1Runner
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (!LiveCoopV1Options.TryParse(args, out var options, out var parseError) || options is null)
        {
            Console.Error.WriteLine(parseError);
            return 2;
        }

        // Pre-flight process safety check: strictly 0 residual Forge/LocalDS processes before launch.
        var preCheck = LiveProcessGuard.CheckResidualProcesses();
        if (preCheck.ForgeCount > 0 || preCheck.DsCount > 0)
        {
            Console.Error.WriteLine($"[ABORT] Residual processes detected before start: {preCheck.Description}. Clean them before running.");
            return 3;
        }

        if (!Directory.Exists(options.CacheRoot))
        {
            Console.Error.WriteLine($"[ABORT] Campaign cache root not found: {options.CacheRoot}");
            return 3;
        }

        if (!File.Exists(options.DsManifestPath))
        {
            Console.Error.WriteLine($"[ABORT] DS runtime manifest not found: {options.DsManifestPath}");
            return 3;
        }

        var runId = $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{options.Mode.ToString().ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}";
        var runDir = Path.Combine(options.OutputRoot, runId);
        using var observers = new LiveCoopV1Observers(runDir);
        using var userCts = new CancellationTokenSource();
        using var timeoutCts = options.TaskTimeoutSeconds > 0
            ? new CancellationTokenSource(TimeSpan.FromSeconds(options.TaskTimeoutSeconds))
            : new CancellationTokenSource();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, timeoutCts.Token);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            observers.LogLine("CTRL+C", "Shutdown requested by user.");
            try { userCts.Cancel(); } catch { }
        };
        Console.CancelKeyPress += cancelHandler;
        if (options.TaskTimeoutSeconds > 0)
            observers.LogLine("TIMEOUT", $"Hard task timeout armed: {options.TaskTimeoutSeconds}s (mode={options.Mode}).");

        var (agentNativeDir, dsNativeDir) = ResolveNativeDirectories(options.NativeDirectory);
        var runtimeDir = Path.Combine(runDir, "runtime");
        var hostTmsDir = Path.Combine(runtimeDir, "host-tms");
        var clientTmsDir = Path.Combine(runtimeDir, "client-tms");
        var dsRunsDir = Path.Combine(runtimeDir, "ds-runs");
        Directory.CreateDirectory(hostTmsDir);
        Directory.CreateDirectory(clientTmsDir);
        Directory.CreateDirectory(dsRunsDir);

        var forgePkg = WindowsPackages.InspectForge();
        var tcpPort = options.TcpPort > 0 ? options.TcpPort : AllocateFreeTcpPort();
        var advTcp = options.AdvertisedTcpEndpoint ?? $"127.0.0.1:{tcpPort}";
        var advUdp = options.AdvertisedUdpEndpoint ?? "127.0.0.1:1343";
        var agentPipeName = $"asarnexus-v2-livev1-agent-{Guid.NewGuid():N}";

        observers.LogLine("INIT", $"RunId={runId} Mode={options.Mode} OutputDir={runDir}");
        observers.LogLine("INIT", $"CacheRoot={options.CacheRoot}");
        observers.LogLine("INIT", $"DsManifest={options.DsManifestPath}");
        observers.LogLine("INIT", $"Network: Listen=127.0.0.1:{tcpPort}, AdvTcp={advTcp}, AdvUdp={advUdp}, AgentPipe={agentPipeName}");

        var ownedForgePid = 0;
        var ownedForgeCreation = 0L;
        var ownedForgeGate = new object();

        void CaptureOwnedForge(AgentSnapshot? snap)
        {
            if (snap is { AttachedForgePid: > 0, AttachedForgeCreation: > 0 })
            {
                lock (ownedForgeGate)
                {
                    if (ownedForgePid == 0)
                    {
                        ownedForgePid = snap.AttachedForgePid;
                        ownedForgeCreation = snap.AttachedForgeCreation;
                        observers.LogLine("FORGE", $"Owned Forge attached: PID={ownedForgePid} Creation={ownedForgeCreation} XUID={snap.SignedInXuid}");
                    }
                }
            }
        }

        (int Pid, long Creation) GetOwnedForge()
        {
            lock (ownedForgeGate) return (ownedForgePid, ownedForgeCreation);
        }

        var exitCode = 1;
        var cleanupForcedKill = false;
        using var observerCts = new CancellationTokenSource();
        Task? agentPipeTask = null;
        Task? op12Task = null;
        Task? telemetryTask = null;
        Task? dsLogTask = null;
        using var agentPipeCts = new CancellationTokenSource();

        var agent = new ForgeAgentActor(new ForgeAgentOptions(
            NativeDirectory: agentNativeDir,
            TmsLocalRoot: clientTmsDir,
            ApplyTmsForgeAcl: true,
            RelayLocalPort: 0));
        var host = new RoomAuthorityActor(new RoomAuthorityOptions(
            TmsStore: new TmsStore(hostTmsDir),
            NativeDirectory: dsNativeDir,
            DsRunsRootDirectory: dsRunsDir,
            LocalIdentityVerifier: new WindowsLocalForgeIdentityVerifier(agentPipeName),
            OnMailboxObserved: observers.OnMailboxObserved,
            OnDsReportFrame: observers.OnDsReportFrame));

        agent.SnapshotChanged += push =>
        {
            CaptureOwnedForge(push.Agent);
            if (push.Agent is { } a)
            {
                var err = a.LastError is { } e ? $" err={e.Code}:{e.Message}" : string.Empty;
                observers.LogLine("AGENT",
                    $"ev={push.EventKind} phase={a.Phase} pid={a.AttachedForgePid} xuid={a.SignedInXuid} party={a.ActivePartyGuid?.ToString("D") ?? "null"}{err}");
            }
        };
        host.SnapshotChanged += push =>
        {
            if (push.Host is { } h)
            {
                var err = h.LastError is { } e ? $" err={e.Code}:{e.Message}" : string.Empty;
                observers.LogLine("HOST",
                    $"ev={push.EventKind} phase={h.Phase} rev={h.RoomRevision} seats={h.OccupiedSeats} " +
                    $"leaderLobbyReady={h.Room?.LeaderLobbyReady} block={h.Room?.LeaderLobbyBlockReason ?? "none"}{err}");
            }
        };

        try
        {
            var agentPipeServer = new ControlPipeServer(agentPipeName, agent);
            agentPipeTask = agentPipeServer.ServeAsync(agentPipeCts.Token);

            // 1. StartHost with real MatchRunner + real 1343/udp probe + real DS manifest validation
            var startReply = await host.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "start-host",
                ControlCommands.StartHost,
                RoomOptions: new CoopRoomOptions(
                    Network: new CoopNetworkOptions("127.0.0.1", tcpPort, advTcp, advUdp),
                    DsRuntimeRoot: options.DsManifestPath,
                    LocalLeaderHosted: true,
                    ReusableInvite: true))).WaitAsync(TimeSpan.FromSeconds(30), runCts.Token).ConfigureAwait(false);
            if (!startReply.Ok || startReply.Host?.Room is null || string.IsNullOrEmpty(startReply.LocalBootstrapSecret))
            {
                throw new InvalidOperationException($"StartHost failed: {startReply.Error?.Code} {startReply.Error?.Message}");
            }

            var room = startReply.Host.Room;
            var fingerprint = host.ActiveTlsFingerprintHex
                ?? throw new InvalidOperationException("Host TLS fingerprint missing after StartHost.");
            observers.LogLine("HOST", $"Started RoomId={room.RoomId:D} Gen={room.RoomGeneration} Party={host.ActiveSharedPartyGuid:D} DsManifestReady={host.ActiveDsManifestReady}");

            // 2. JoinCoopRoom as local leader via LocalBootstrapSecret (Staging -> zero Forge launch yet)
            var joinReply = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-leader",
                ControlCommands.JoinCoopRoom,
                LocalBootstrapSecret: startReply.LocalBootstrapSecret,
                CoopJoin: new CoopJoinRequest(
                    DisplayName: options.DisplayName,
                    LocalHostEndpoint: $"127.0.0.1:{host.ActiveTcpPort}",
                    LocalHostFingerprint: fingerprint,
                    RoomId: room.RoomId,
                    RoomGeneration: room.RoomGeneration,
                    CacheRoot: options.CacheRoot))).WaitAsync(TimeSpan.FromSeconds(30), runCts.Token).ConfigureAwait(false);
            if (!joinReply.Ok)
            {
                throw new InvalidOperationException($"JoinCoopRoom failed: {joinReply.Error?.Code} {joinReply.Error?.Message}");
            }

            // 3. Start 4-stream observers BEFORE launching Forge so cold-start events are never missed!
            op12Task = observers.RunOp12AndOp41PollerAsync(agent, observerCts.Token);
            telemetryTask = observers.RunForgeTelemetryTailerAsync(GetOwnedForge, forgePkg.LocalState, observerCts.Token);
            dsLogTask = observers.RunDsProbeLogTailerAsync(host, observerCts.Token);

            // 4. JoinLeaderSquad -> launches/reuses real Halo5Forge.exe (BindForgeIdentity -> SwitchNativeParty -> InRoomLobby)
            observers.LogLine("FLOW", "Sending JoinLeaderSquad (launching real Halo5Forge.exe)...");
            var asmReply = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest(
                "join-squad",
                ControlCommands.JoinLeaderSquad)).WaitAsync(TimeSpan.FromSeconds(30), runCts.Token).ConfigureAwait(false);
            if (!asmReply.Ok)
            {
                throw new InvalidOperationException($"JoinLeaderSquad failed: {asmReply.Error?.Code} {asmReply.Error?.Message}");
            }

            // Wait up to 240s for real Forge cold-start + ConnectedStorage + menu patch + BindForgeIdentity + SwitchNativeParty -> InRoomLobby
            var assembleDeadline = Stopwatch.GetTimestamp();
            while (agent.CurrentCoopPhase != CoopClientPhase.InRoomLobby)
            {
                runCts.Token.ThrowIfCancellationRequested();
                CaptureOwnedForge(agent.Snapshot.Agent);
                if (agent.CurrentCoopPhase == CoopClientPhase.LocalStandby)
                {
                    var err = agent.Snapshot.Agent?.LastError;
                    throw new InvalidOperationException($"Agent fell back to LocalStandby before InRoomLobby: {err?.Code} {err?.Message}");
                }

                if (Stopwatch.GetElapsedTime(assembleDeadline) > TimeSpan.FromSeconds(240))
                {
                    throw new TimeoutException($"Timed out waiting for InRoomLobby (phase={agent.CurrentCoopPhase}, host={host.CurrentRoomPhase}).");
                }

                await Task.Delay(250, runCts.Token).ConfigureAwait(false);
            }

            CaptureOwnedForge(agent.Snapshot.Agent);
            observers.LogLine("READY",
                $"Converged to InRoomLobby! HostPhase={host.CurrentRoomPhase} Party={host.ActiveSharedPartyGuid:D} " +
                $"ForgePid={GetOwnedForge().Pid} Xuid={agent.Snapshot.Agent?.SignedInXuid}");

            if (options.Mode == LiveCoopV1Mode.Preflight)
            {
                observers.LogLine("PREFLIGHT", $"Holding steady in InRoomLobby for {options.PreflightSeconds}s to capture cold-start telemetry (ZERO synthetic StartCampaign)...");
                var holdStart = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(holdStart) < TimeSpan.FromSeconds(options.PreflightSeconds))
                {
                    runCts.Token.ThrowIfCancellationRequested();
                    if (!agent.HasLiveForgeSession)
                    {
                        throw new InvalidOperationException("Forge exited unexpectedly during preflight observation window.");
                    }
                    await Task.Delay(250, runCts.Token).ConfigureAwait(false);
                }

                var (passed, report) = EvaluatePreflight(host, agent, observers, GetOwnedForge());
                observers.WriteSummaryFile(report);
                observers.LogLine("PREFLIGHT", "\n" + report);
                exitCode = passed ? 0 : 1;
            }
            else
            {
                observers.LogLine("INTERACTIVE", "================================================================");
                observers.LogLine("INTERACTIVE", "Forge is LIVE in InRoomLobby (main_menu).");
                observers.LogLine("INTERACTIVE", $"Logs directory: {runDir}");
                observers.LogLine("INTERACTIVE", "Click Co-op Campaign in Forge window to exercise native UI / DS.");
                observers.LogLine("INTERACTIVE", "Press ENTER in this console or Ctrl+C to cleanly leave & exit.");
                observers.LogLine("INTERACTIVE", "================================================================");

                await WaitForEnterOrCancelOrForgeExitAsync(agent, runCts.Token).ConfigureAwait(false);
                var (_, report) = EvaluatePreflight(host, agent, observers, GetOwnedForge());
                observers.WriteSummaryFile(report);
                observers.LogLine("INTERACTIVE", "Session summary written to summary.txt.");
                exitCode = 0;
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !userCts.IsCancellationRequested)
        {
            observers.LogLine("TIMEOUT", $"Live coop task exceeded hard timeout ({options.TaskTimeoutSeconds}s); tearing down cleanly.");
            exitCode = 124;
        }
        catch (OperationCanceledException) when (userCts.IsCancellationRequested)
        {
            observers.LogLine("CANCEL", "Run cancelled by user.");
            exitCode = options.Mode == LiveCoopV1Mode.Interactive ? 0 : 130;
        }
        catch (Exception ex)
        {
            observers.LogLine("ERROR", $"{ex.GetType().Name}: {ex.Message}");
            exitCode = 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            observers.LogLine("TEARDOWN", "Beginning bounded clean teardown (LeaveCoopRoom -> StopHost -> WM_CLOSE Forge)...");

            try
            {
                using var leaveCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                _ = await agent.RequestAsync(Guid.NewGuid(), new ControlRequest("leave", ControlCommands.LeaveCoopRoom)).WaitAsync(leaveCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { observers.LogLine("TEARDOWN", $"LeaveCoopRoom note: {ex.Message}"); }

            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                _ = await host.RequestAsync(Guid.NewGuid(), new ControlRequest("stop-host", ControlCommands.StopHost)).WaitAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { observers.LogLine("TEARDOWN", $"StopHost note: {ex.Message}"); }

            await observerCts.CancelAsync().ConfigureAwait(false);
            foreach (var t in new[] { op12Task, telemetryTask, dsLogTask })
            {
                if (t is not null) { try { await t.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { } }
            }

            await agentPipeCts.CancelAsync().ConfigureAwait(false);
            if (agentPipeTask is not null) { try { await agentPipeTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { } }

            // Dispose actors with bounded timeout so teardown cannot deadlock before Forge cleanup.
            try { await agent.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (TimeoutException) { observers.LogLine("TEARDOWN", "ForgeAgentActor.DisposeAsync timed out after 15s."); }
            try { await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (TimeoutException) { observers.LogLine("TEARDOWN", "RoomAuthorityActor.DisposeAsync timed out after 15s."); }

            var (pid, creation) = GetOwnedForge();
            if (pid == 0 && WindowsPackages.FindRunning(wasAlreadyRunning: false) is { } orphan)
            {
                using (orphan) { (pid, creation) = (orphan.Pid, orphan.CreationFileTime); }
                observers.LogLine("TEARDOWN", $"Captured mid-bootstrap Forge PID={pid} Creation={creation} for cleanup.");
            }
            if (pid > 0 && creation > 0)
            {
                var stopRes = await LiveProcessGuard.GracefulStopOwnedForgeAsync(pid, creation, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                observers.LogLine("TEARDOWN", $"Owned Forge PID={pid} stop: {stopRes.Detail}");
                if (stopRes.ForcedKill || stopRes.StillAlive)
                {
                    cleanupForcedKill = true;
                }
            }

            var postCheck = LiveProcessGuard.CheckResidualProcesses();
            observers.LogLine("TEARDOWN", $"Post-exit residual check: Forge={postCheck.ForgeCount}, LocalDS={postCheck.DsCount} ({postCheck.Description})");
            if (postCheck.ForgeCount > 0 || postCheck.DsCount > 0 || cleanupForcedKill)
            {
                observers.LogLine("TEARDOWN", "CLEANUP_FAILED: Forced kill or residual processes detected.");
                if (exitCode == 0) exitCode = 1;
            }
        }

        return exitCode;
    }

    private static (bool Passed, string Report) EvaluatePreflight(
        RoomAuthorityActor host,
        ForgeAgentActor agent,
        LiveCoopV1Observers observers,
        (int Pid, long Creation) forgeId)
    {
        var sb = new StringBuilder();
        var mailbox = observers.SnapshotMailbox();
        var op12Raw = observers.MainMenuReadyOp12Raw ?? observers.LatestOp12Raw;
        var latestOp12Raw = observers.LatestOp12Raw;
        var op41Raw = observers.LatestOp41Raw;

        var mainMenuOk = false;
        var menuPhase4 = false;
        var reportPhase3 = false;
        var postgameUiZero = false;
        var selectionAssetsOk = false;
        var localEntryCoopOk = false;
        var localEntryCoopRaw = "missing";
        var coopSelectionUiOk = false;
        var op41FaultZero = false;
        var op41Configured = false;
        var latestNode = "missing";
        var coopDispatches = 0u;

        if (!string.IsNullOrEmpty(op12Raw))
        {
            using var doc = JsonDocument.Parse(op12Raw);
            var r = doc.RootElement;
            mainMenuOk = r.TryGetProperty("mainMenu", out var mm) && mm.ValueKind == JsonValueKind.True;
            menuPhase4 = r.TryGetProperty("menuPhase", out var mp) && mp.TryGetUInt32(out var mpv) && mpv == 4;
            reportPhase3 = r.TryGetProperty("reportPhase", out var rp) && rp.TryGetUInt32(out var rpv) && rpv == 3;
            postgameUiZero = r.TryGetProperty("postgameUi", out var pg) && pg.TryGetUInt32(out var pgv) && pgv == 0;
            selectionAssetsOk = r.TryGetProperty("selectionAssets", out var sa) && sa.ValueKind == JsonValueKind.True;
            if (r.TryGetProperty("localEntry", out var le) && le.ValueKind == JsonValueKind.Object &&
                le.TryGetProperty("coop", out var coop))
            {
                localEntryCoopRaw = coop.GetRawText();
                localEntryCoopOk = coop.TryGetProperty("error", out var ce) && ce.TryGetUInt32(out var cev) && cev == 0 &&
                                   coop.TryGetProperty("solo", out var sp) && sp.TryGetUInt32(out var spv) && spv == 1 &&
                                   coop.TryGetProperty("subscribed", out var sbProp) && sbProp.TryGetUInt32(out var sbv) && sbv == 1 &&
                                   coop.TryGetProperty("carrier", out var cr) && cr.TryGetUInt32(out var crv) && crv == 6;
            }
        }

        if (!string.IsNullOrEmpty(latestOp12Raw))
        {
            using var doc = JsonDocument.Parse(latestOp12Raw);
            var r = doc.RootElement;
            if (r.TryGetProperty("node", out var nd)) latestNode = nd.GetRawText();
            if (r.TryGetProperty("coopCarrierDispatches", out var cd) && cd.TryGetUInt32(out var cdv)) coopDispatches = cdv;
        }

        if (!string.IsNullOrEmpty(op41Raw))
        {
            using var doc = JsonDocument.Parse(op41Raw);
            var r = doc.RootElement;
            op41Configured = r.TryGetProperty("configured", out var cf) && cf.ValueKind == JsonValueKind.True;
            coopSelectionUiOk = r.TryGetProperty("coopSelectionUi", out var cu) && cu.ValueKind == JsonValueKind.True;
            op41FaultZero = r.TryGetProperty("fault", out var of) && of.TryGetUInt32(out var ofv) && ofv == 0;
        }

        var inRoomLobby = agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby;
        var hostInForgeLobby = host.CurrentRoomPhase == CoopRoomPhase.OpenLobby && host.Snapshot.Host?.Room?.LeaderLobbyReady == true;
        var lobbyInit = host.ActiveLobbyInitialized;
        var partyJoin = host.ActivePartyJoinObserved;
        var dsReady = host.ActiveDsManifestReady;
        var rejectedCount = mailbox.Count(m => m.Disposition == "Rejected");

        var passed = inRoomLobby && hostInForgeLobby && lobbyInit && partyJoin && dsReady &&
                     mainMenuOk && menuPhase4 && reportPhase3 && postgameUiZero &&
                     selectionAssetsOk && localEntryCoopOk &&
                     op41Configured && coopSelectionUiOk && op41FaultZero &&
                     !observers.ObservedOfflineFallbackInRoom &&
                     rejectedCount == 0;

        sb.AppendLine("=== V1-A CO-OP LOBBY PREFLIGHT SUMMARY ===");
        sb.AppendLine($"Verdict            : {(passed ? "PASS" : "FAIL")}");
        sb.AppendLine($"RunDirectory       : {observers.RunDirectory}");
        sb.AppendLine($"Forge Identity     : PID={forgeId.Pid} Creation={forgeId.Creation} XUID={agent.Snapshot.Agent?.SignedInXuid}");
        sb.AppendLine($"SharedPartyGuid    : {host.ActiveSharedPartyGuid:D}");
        sb.AppendLine($"Agent / Host Phase : {agent.CurrentCoopPhase} / {host.CurrentRoomPhase} (OfflineFallbackInRoom={observers.ObservedOfflineFallbackInRoom})");
        sb.AppendLine($"Host Projector     : LobbyInitialized={lobbyInit} PartyJoinObserved={partyJoin} DsManifestReady={dsReady} Activity={host.ActiveCurrentActivity} Focus={host.ActiveFocusActivity?.ToString(CultureInfo.InvariantCulture) ?? "null"} SelectionBytes={host.ActiveCampaignSelectionBytes}");
        sb.AppendLine($"op 12 Checks       : mainMenu={mainMenuOk} menuPhase4={menuPhase4} reportPhase3={reportPhase3} postgameUiZero={postgameUiZero} selectionAssets={selectionAssetsOk} localEntryCoopOk={localEntryCoopOk} latestNode={latestNode} coopDispatches={coopDispatches} enteredTheaterLobby={observers.EnteredTheaterLobby}");
        sb.AppendLine($"op 12 localEntry   : {localEntryCoopRaw}");
        sb.AppendLine($"op 41 Checks       : configured={op41Configured} coopSelectionUi={coopSelectionUiOk} faultZero={op41FaultZero}");
        sb.AppendLine($"op 41 Raw          : {op41Raw ?? "missing"}");
        sb.AppendLine($"Stream Counts      : Action28={mailbox.Count} (Rejected={rejectedCount}) RenderTransitions={observers.ForgeTransitionCount} GameJsonl={observers.GameJsonlCount} DsProbeLines={observers.DsProbeMatchedLineCount}");
        sb.AppendLine("--- Cold-Start Action 28 Mailbox Commands ---");
        foreach (var m in mailbox)
        {
            sb.AppendLine($"  seq={m.Sequence} method={m.Method} path={m.Path} type={m.TypeName} cmd={m.ResolvedCommand} => {m.Disposition}({m.Code}) rev={m.RoomRevision} init={m.LobbyInitialized} act={m.CurrentActivity} focus={m.FocusActivity?.ToString(CultureInfo.InvariantCulture) ?? "null"} selBytes={m.CampaignSelectionBytes}");
        }
        return (passed, sb.ToString());
    }

    private static async Task WaitForEnterOrCancelOrForgeExitAsync(ForgeAgentActor agent, CancellationToken ct)
    {
        var readLineTask = Task.Run(() =>
        {
            try { _ = Console.ReadLine(); } catch { }
        });

        while (!ct.IsCancellationRequested && !readLineTask.IsCompleted && agent.HasLiveForgeSession)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static (string? AgentNativeDir, string? DsNativeDir) ResolveNativeDirectories(string? explicitDir)
    {
        if (string.IsNullOrWhiteSpace(explicitDir))
        {
            return (null, null);
        }

        var full = Path.GetFullPath(explicitDir);
        var injectorRelease = Path.Combine(full, "injector", "Release");
        if (Directory.Exists(injectorRelease))
        {
            return (injectorRelease, full);
        }

        return (full, full);
    }

    private static int AllocateFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
