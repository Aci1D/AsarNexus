using System.IO.Pipes;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

public static class Wave60LifecycleP0Suite
{
    private const ulong LeaderXuid = 2535430000007011UL;
    private const ulong GuestXuid = 2535430000007012UL;

    public static void Register(TestRegistry registry)
    {
        if (!OperatingSystem.IsWindows()) return;
        registry.Add("Wave60.P0", "TmsClientSyncPreservesDirtyBitsOnPushFailureAndDisposesSafely",
            TmsClientSyncPreservesDirtyBitsOnPushFailureAndDisposesSafely);
        registry.Add("Wave60.P0", "ControlPipeServerCancelsCleanlyDuringPendingCompletionOp",
            ControlPipeServerCancelsCleanlyDuringPendingCompletionOp);
        registry.Add("Wave60.P0", "MatchRunnerUpdateActiveRosterDoesNotHangWhenRacingStopMatch",
            MatchRunnerUpdateActiveRosterDoesNotHangWhenRacingStopMatch);
    }

    [SupportedOSPlatform("windows")]
    private static async Task TmsClientSyncPreservesDirtyBitsOnPushFailureAndDisposesSafely()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var tempDir = CreateTempDir("tms-client-dirty");
        try
        {
            var clientRoot = Path.Combine(tempDir, "client-tms");
            await using var pipe = await FakeForgeProbePipe.CreateAsync(LeaderXuid, 1, Guid.NewGuid(), isLeader: true, ct: ct);
            await using var sync = new TmsClientSync(clientRoot, applyForgeAcl: false);
            _ = await sync.InitializeAsync(pipe.Transport, LeaderXuid, ct);

            // Seed local slot 5 save + display companion and mark native dirty bit 0.
            TestAssert.True(CoopTmsConstants.TryGetSlotPath(5, out var slot5), "Slot 5 path");
            var localStore = new TmsStore(clientRoot);
            var blob = RandomNumberGenerator.GetBytes(40 * 1024);
            var display = CoopTmsMetadataJson.SynthesizeDisplayNameJson(1, 0, 2, 0);
            var dataPath = localStore.GetCommittedDataPath(LeaderXuid.ToString(), CoopTmsConstants.ServerScid, slot5);
            Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
            await File.WriteAllBytesAsync(dataPath, blob, ct);
            await File.WriteAllTextAsync(dataPath + ".display.txt", display, new UTF8Encoding(false), ct);
            pipe.TmsDirtySlotMask = 1u;

            // TLS server that rejects the first TmsPushChunk attempt and accepts all subsequent chunks.
            var rejectFirst = 1;
            var acceptedChunks = 0;
            TlsPeerServer? serverRef = null;
            await using var server = new TlsPeerServer(
                IPAddress.Loopback, 0, roomGeneration: 1, advertisedHost: "127.0.0.1",
                onFrame: (env, _) =>
                {
                    if (env.Frame.Type == CoopPeerMessageTypes.TmsPushChunk)
                    {
                        var chunk = CoopPeerFraming.DeserializePayload(env.Frame.Payload, CoopPeerJsonContext.Default.CoopTmsPeerChunkFrame);
                        if (Interlocked.Exchange(ref rejectFirst, 0) == 1)
                        {
                            serverRef!.TrySendPayload(env.ConnectionId, env.Frame.RequestId, CoopPeerMessageTypes.TmsPushChunkAck,
                                new TmsPushChunkAck(false, false, 0, null, "TEMP_REJECTED"),
                                CoopPeerJsonContext.Default.TmsPushChunkAck, 1);
                        }
                        else
                        {
                            Interlocked.Increment(ref acceptedChunks);
                            serverRef!.TrySendPayload(env.ConnectionId, env.Frame.RequestId, CoopPeerMessageTypes.TmsPushChunkAck,
                                new TmsPushChunkAck(true, chunk.IsLast, 1, chunk.ExpectedSha256Hex, null),
                                CoopPeerJsonContext.Default.TmsPushChunkAck, 1);
                        }
                    }
                    return ValueTask.CompletedTask;
                },
                onDisconnected: static _ => { },
                onRttSample: static _ => { });
            serverRef = server;
            server.Start();

            await using var peer = await PeerSessionClient.ConnectAsync(
                $"127.0.0.1:{server.BoundPort}", server.FingerprintHex, roomGeneration: 1,
                onPushFrame: static (_, _) => ValueTask.CompletedTask,
                onDisconnected: static (_, _) => { },
                cancellationToken: ct);

            // A failed upload must leave the native slot available for another observation.
            var failedEx = await AssertThrowsAsync<ForgeOperationException>(
                () => sync.PollDirtyAndPushAsync(peer, pipe.Transport, ct),
                "First push attempt must surface TEMP_REJECTED");
            TestAssert.Equal("TEMP_REJECTED", failedEx.Code, "Rejected chunk error code");
            TestAssert.Equal(1u, pipe.TmsDirtySlotMask, "A failed upload leaves the native slot dirty");
            TestAssert.Equal(1u, sync.PendingDirtySlotMask, "TmsClientSync retained bit 0 after push failure");

            _ = await sync.InitializeAsync(pipe.Transport, LeaderXuid, ct);
            TestAssert.Equal(1u, pipe.TmsDirtySlotMask, "Reconfiguring the same identity and root preserves pending saves");

            pipe.FailNextTmsAck = true;
            var ackFailure = await AssertThrowsAsync<ForgeOperationException>(
                () => sync.PollDirtyAndPushAsync(peer, pipe.Transport, ct),
                "Failure acknowledging a committed save is observable");
            TestAssert.Equal("TMS_ACK_EVENTS_FAILED", ackFailure.Code, "Acknowledgement failure");
            TestAssert.Equal(1u, pipe.TmsDirtySlotMask, "Failed acknowledgement leaves the native slot dirty");
            var firstUploadChunks = Volatile.Read(ref acceptedChunks);
            TestAssert.True(firstUploadChunks >= 2, "The slot was committed as multiple chunks");

            var pushed = await sync.PollDirtyAndPushAsync(peer, pipe.Transport, ct);
            TestAssert.Equal(0, pushed, "Acknowledgement retry skips the already committed SHA");
            TestAssert.Equal(firstUploadChunks, Volatile.Read(ref acceptedChunks), "Acknowledgement retry sends no more chunks");
            TestAssert.Equal(0u, sync.PendingDirtySlotMask, "Successful acknowledgement clears the observed slot");

            // Post-dispose poll returns cleanly without throwing ObjectDisposedException from syncGate.
            await sync.DisposeAsync();
            var postDispose = await sync.PollDirtyAndPushAsync(peer, pipe.Transport, ct);
            TestAssert.Equal(0, postDispose, "Post-dispose poll returns 0 cleanly without ObjectDisposedException");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ControlPipeServerCancelsCleanlyDuringPendingCompletionOp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var opStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new BlockingReplyActor(opStarted, opRelease);

        var pipeName = "asarnexus-w60-ctrl-" + Guid.NewGuid().ToString("N");
        var server = new ControlPipeServer(pipeName, actor);
        using var serverCts = new CancellationTokenSource();
        var serveTask = server.ServeAsync(serverCts.Token);

        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(ct);

        var reqFrame = DuplexControlProtocol.Encode(
            ControlFrameKind.Request,
            new ControlRequest("hold-1", "hold-op"),
            ControlJsonContext.Default.ControlRequest);
        await client.WriteAsync(reqFrame, ct);
        await client.FlushAsync(ct);

        await opStarted.Task.WaitAsync(ct);

        // Simulate Ctrl+C while replyOnCompletion:true op is still blocked -> ServeAsync MUST exit promptly!
        await serverCts.CancelAsync();
        await serveTask.WaitAsync(TimeSpan.FromSeconds(3), ct);

        opRelease.TrySetResult();
    }

    [SupportedOSPlatform("windows")]
    private static async Task MatchRunnerUpdateActiveRosterDoesNotHangWhenRacingStopMatch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var tempDir = CreateTempDir("mr-stop-race");
        try
        {
            var manifestPath = CreateMinimalStandaloneFixture(Path.Combine(tempDir, "ds"));
            var tmsStore = new TmsStore(Path.Combine(tempDir, "tms"));
            var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
            var campaignBytes = ForgeCampaignCodec.EncodeCampaignClientState(new CampaignClientState
            {
                MissionId = (int)level.Mission,
                GameVariantDefinition = "campaignnormal",
                GameVariantOptions = CampaignCatalog.BuildVariantOptions(1, 0u),
                ActiveZoneSet = string.Empty,
                LevelOffset = (int)level.Sublevel,
                CoreSaveLocalOverride = string.Empty,
            });

            var pid = Random.Shared.Next(41000, 58999);
            var creation = (ulong)DateTime.UtcNow.ToFileTimeUtc() + 333UL;
            StallableFakeDs? fakeDs = null;
            await using var runner = new MatchRunner(new MatchRunnerOptions(
                TmsStore: tmsStore,
                RunsRootDirectory: Path.Combine(tempDir, "runs"),
                PregameStabilityDuration: TimeSpan.FromMilliseconds(120),
                StartupTimeout: TimeSpan.FromSeconds(8),
                PlatformConfirmTimeout: TimeSpan.FromSeconds(8),
                ProcessLauncherOverride: (_, _, runDir, onPipesBindReady, _) =>
                {
                    onPipesBindReady(pid, creation, false);
                    fakeDs = new StallableFakeDs(pid, creation, runDir);
                    fakeDs.StartPipes();
                    return Task.FromResult<IDsProcessSession>(fakeDs);
                },
                LeaseAcquirerOverride: static req => DsRuntimeLease.AcquireLockOnlyForTest(req.DsSelection.RuntimeRoot!, req.TargetLevel)));

            LocalLobbyCampaignMember[] roster = [new(LeaderXuid, 0, true), new(GuestXuid, 1, false)];
            var req = new MatchLaunchRequest(
                Guid.NewGuid(), 1, 1, Guid.NewGuid(), new DsServerSelection(manifestPath), level, null, "campaignnormal",
                new CampaignVariantOptions(1, 0u, false), campaignBytes, LeaderXuid, roster, null);

            var startTask = runner.StartMatchAsync(req, ct);
            await WaitUntilAsync(() => fakeDs is not null && fakeDs.PipesConnected, ct, "Fake DS pipes connected");
            for (ulong i = 1; i <= 10 && !startTask.IsCompleted; i++)
            {
                await fakeDs!.SendPregameAsync(i, level.Scenario, ct);
                await Task.Delay(30, ct);
            }
            _ = await startTask.WaitAsync(ct);

            // Stall platform acks, then race UpdateActiveRosterAsync(CancellationToken.None) against StopMatchAsync!
            fakeDs!.StallPlatformAck = true;
            var updateTask = runner.UpdateActiveRosterAsync(1, [new(LeaderXuid, 0, true)], CancellationToken.None);
            var stopTask = runner.StopMatchAsync(1, ct);
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // UpdateActiveRosterAsync MUST settle promptly (never hang forever)!
            var updateEx = await AssertThrowsAsync<Exception>(() => updateTask.WaitAsync(TimeSpan.FromSeconds(3), ct),
                "UpdateActiveRosterAsync must complete with exception when racing StopMatchAsync");
            TestAssert.True(updateEx is ForgeOperationException or OperationCanceledException or ObjectDisposedException or IOException,
                $"Unexpected exception type: {updateEx.GetType().Name}");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static async Task<T> AssertThrowsAsync<T>(Func<Task> action, string label) where T : Exception
    {
        try { await action().ConfigureAwait(false); }
        catch (T ex) { return ex; }
        catch (Exception ex) { throw new InvalidOperationException($"{label}: expected {typeof(T).Name} but threw {ex.GetType().Name}: {ex.Message}", ex); }
        throw new InvalidOperationException($"{label}: expected {typeof(T).Name} but succeeded.");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {description}");
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    private static string CreateMinimalStandaloneFixture(string root)
    {
        var runtimeDir = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeDir);
        var dummyBytes = new byte[32];
        var dummySha = Convert.ToHexStringLower(SHA256.HashData(dummyBytes));
        File.WriteAllBytes(Path.Combine(runtimeDir, "halo5server.exe"), dummyBytes);
        var records = new List<DsManifestRecordDto> { new("halo5server.exe", dummySha, dummyBytes.Length, "base") };
        var scenes = new List<DsStandaloneSceneDto>();
        foreach (var level in CampaignCatalog.BuiltIn.PlayableLevels)
        {
            var modRel = $"deploy/any/levels/{level.SceneName}.module";
            var metaRel = $"campaign/metadata/{level.SceneName}.mapinfo";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, modRel))!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtimeDir, metaRel))!);
            File.WriteAllBytes(Path.Combine(runtimeDir, modRel), dummyBytes);
            File.WriteAllBytes(Path.Combine(runtimeDir, metaRel), dummyBytes);
            records.Add(new(modRel, dummySha, dummyBytes.Length, "campaign"));
            records.Add(new(metaRel, dummySha, dummyBytes.Length, "campaign"));
            scenes.Add(new(level.SceneName, level.Scenario, level.MapId, "standard", [modRel], metaRel, $"__cms__/rtx/variants/{level.SceneName}.mvar", "ok", dummySha));
        }
        var manifest = new DsStandaloneManifestDto(
            DsStandaloneManifestDto.ExpectedSchema, DateTimeOffset.UtcNow, "97230-1", "standard", dummySha,
            "runtime", "receipts", records.ToArray(), scenes.ToArray(), []);
        var manifestPath = Path.Combine(root, "runtime-manifest.json");
        File.WriteAllBytes(Path.Combine(root, DsRuntimeReader.RuntimeLockFileName), []);
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, DsWireJsonContext.Default.DsStandaloneManifestDto));
        return manifestPath;
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-w60-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class BlockingReplyActor(TaskCompletionSource started, TaskCompletionSource release) : ControlActor(DaemonRole.Agent)
    {
        protected override ControlReply HandleCommand(Guid connection, ControlRequest request)
        {
            if (request.Command == "hold-op")
            {
                return StartOperation(connection, request.RequestId, "Holding", async (_, ct) =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                    return null;
                }, static () => Task.CompletedTask, cleanUpOnFailure: false, replyOnCompletion: true);
            }
            return base.HandleCommand(connection, request);
        }

        protected override ControlPush BuildSnapshot(string eventKind, string phase, bool cleanupInProgress, bool operationActive) =>
            new(eventKind, InstanceId, Revision,
                Agent: new AgentSnapshot(InstanceId, 1, Revision, Environment.ProcessId, phase, cleanupInProgress,
                    0, 0, 0, null, null, LastError, TimeProvider.GetUtcNow(), OperationActive: operationActive));
    }

    private sealed class StallableFakeDs(int pid, ulong creation, string runDir) : IDsProcessSession
    {
        private readonly CancellationTokenSource cts = new();
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NamedPipeClientStream? reportPipe;
        private NamedPipeClientStream? platformPipe;
        private Task? platformLoop;
        private DsProtocolCommandV2? latestProtocol;
        private volatile bool pipesConnected;

        public int Pid => pid;
        public ulong CreationFileTime => creation;
        public bool UwpAcl => false;
        public string RunDirectory => runDir;
        public bool HasExited => exitTcs.Task.IsCompleted;
        public Task ExitTask => exitTcs.Task;
        internal bool PipesConnected => pipesConnected;
        internal volatile bool StallPlatformAck;

        internal void StartPipes()
        {
            platformLoop = Task.Run(async () =>
            {
                reportPipe = new NamedPipeClientStream(".", DsReportFrame.PipeName(pid, creation), PipeDirection.InOut, PipeOptions.Asynchronous);
                await reportPipe.ConnectAsync(cts.Token).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    var cmdBuf = new byte[DsProtocolCommandV2.Size];
                    while (!cts.IsCancellationRequested)
                    {
                        try
                        {
                            await reportPipe.ReadExactlyAsync(cmdBuf, cts.Token).ConfigureAwait(false);
                            Volatile.Write(ref latestProtocol, DsProtocolCommandV2.Decode(cmdBuf));
                        }
                        catch { break; }
                    }
                });
                platformPipe = new NamedPipeClientStream(".", DsPlatformWire.PipeName(pid, creation), PipeDirection.InOut, PipeOptions.Asynchronous);
                await platformPipe.ConnectAsync(cts.Token).ConfigureAwait(false);
                pipesConnected = true;

                var hdrBuf = new byte[DsPlatformHeaderV4.Size];
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        await platformPipe.ReadExactlyAsync(hdrBuf, cts.Token).ConfigureAwait(false);
                        var hdr = DsPlatformHeaderV4.Decode(hdrBuf);
                        var bodyLen = checked((int)(hdr.Base.ExpectationBytes + hdr.Base.HeartbeatBytes + hdr.Base.SettingsBytes));
                        if (bodyLen > 0) await platformPipe.ReadExactlyAsync(new byte[bodyLen], cts.Token).ConfigureAwait(false);
                        if (StallPlatformAck) await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);

                        var proto = Volatile.Read(ref latestProtocol);
                        var protoEnabled = proto?.Enabled ?? false;
                        var protoSeq = proto?.Sequence ?? 0UL;
                        var protoPeers = proto?.PeerIpv4s ?? Array.Empty<string>();
                        var matched = hdr.ExpectedProtocolEnabled
                            ? (protoEnabled && protoSeq >= hdr.ExpectedProtocolSequence && protoPeers.SequenceEqual(hdr.ExpectedPeerIpv4s))
                            : !protoEnabled;
                        var ack = new DsPlatformAckV4(
                            new DsPlatformAck(DsPlatformHeader.V4Version, DsPlatformAckV4.Size, (uint)pid, Flags: 31u, Error: 0u,
                                creation, hdr.Base.Gsg, hdr.Base.Revision, hdr.Base.GameId16),
                            ProtocolSequence: protoSeq, ProtocolEnabled: protoEnabled,
                            ProtocolMatchedFlags: matched ? 1u : 0u, ProtocolPeers: protoPeers);
                        await platformPipe.WriteAsync(ack.Encode(), cts.Token).ConfigureAwait(false);
                        await platformPipe.FlushAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch { break; }
                }
            });
        }

        internal async Task SendPregameAsync(ulong seq, string scenario, CancellationToken ct)
        {
            if (reportPipe is null || !reportPipe.IsConnected) return;
            var frame = new DsReportFrame
            {
                Pid = (uint)pid, Flags = 0x300u, Creation = creation, Sequence = seq,
                Qpc = seq * 100000UL, Frequency = 10_000_000UL, HostObject = 0x000001AA55BB1000UL,
                UpdateCount = seq * 10, TickEntries = 0UL, WorldState = 4u, Lifecycle = 13u,
                HostState = 4u, Processed = 1, Udp1343 = true, ValidMask = DsReportFrame.FullValidMask,
                GameId16 = "0123456789abcdef0123456789abcdef", LoadedMap = scenario,
            };
            await reportPipe.WriteAsync(frame.Encode(), ct).ConfigureAwait(false);
            await reportPipe.FlushAsync(ct).ConfigureAwait(false);
        }

        public Task<DsProcessStopResult> StopAsync(TimeSpan gracefulTimeout, TimeSpan forceKillTimeout, CancellationToken cancellationToken)
        {
            cts.Cancel();
            exitTcs.TrySetResult();
            return Task.FromResult(new DsProcessStopResult(false, 0));
        }

        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            exitTcs.TrySetResult();
            if (platformPipe is not null) await platformPipe.DisposeAsync().ConfigureAwait(false);
            if (reportPipe is not null) await reportPipe.DisposeAsync().ConfigureAwait(false);
            if (platformLoop is not null) { try { await platformLoop.ConfigureAwait(false); } catch { } }
            cts.Dispose();
        }
    }
}
