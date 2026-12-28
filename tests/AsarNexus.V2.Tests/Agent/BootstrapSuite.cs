using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using AsarNexus.V2.Tests.Coop;

namespace AsarNexus.V2.Tests.Agent;

internal static class BootstrapSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("Agent", "CancelDrainsRegistrationAndConfirmsRollback", CancelAndConfirmRollback);
        registry.Add("Agent", "EnvironmentCommandPublishesActualStatus", EnvironmentCommand);
        registry.Add("Agent", "MediaRetryAndDisposedProcessSafety", MediaRetryAndDisposedProcessSafety);
        registry.Add("Agent", "SpartanAndControlOptionsAndHotReuseSync", SpartanAndControlOptionsAndHotReuseSync);
        registry.Add("Agent", "RuntimeStateAndReadOnlyQueryDuringLaunch", RuntimeStateAndReadOnlyQueryDuringLaunch);
        registry.Add("Agent", "MenuBootstrapResumesSuspendedForge", MenuBootstrapResumesSuspendedForge);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "retainedBridge")]
    private static extern ref bool RetainedBridge(ForgeAgentActor actor);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "campaign")]
    private static extern ref CampaignBootstrap.Result? Campaign(ForgeAgentActor actor);

    private static async Task RuntimeStateAndReadOnlyQueryDuringLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var current = Process.GetCurrentProcess();
        var creation = current.StartTime.ToUniversalTime().ToFileTimeUtc();
        TestAssert.True(WindowsPackages.IsForgeProcessAlive(current.Id, creation) &&
            !WindowsPackages.IsForgeProcessAlive(current.Id, creation - 1), "Kernel recheck identifies the exact live process.");

        await using var pipe = await FakeForgeProbePipe.CreateAsync(2535430000430099, 1, Guid.Empty, true, ct: ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<AgentSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<AgentSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var external = ForgeRuntimeState.RunningExternal;
        var alive = true;
        await using var actor = new ForgeAgentActor(new ForgeAgentOptions(
            ForgeSessionLauncher: async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return OperatingSystem.IsWindows() ? pipe.CreateLaunchResult() : throw new PlatformNotSupportedException();
            },
            ProbeRunningForge: () => external == ForgeRuntimeState.RunningExternal ? (external, current.Id, creation) : (external, 0, 0),
            IsForgeProcessAlive: (pid, time) => alive && OperatingSystem.IsWindows() && WindowsPackages.IsForgeProcessAlive(pid, time)));
        actor.SnapshotChanged += push =>
        {
            if (push is { EventKind: "ForgeProcessObserved", Agent: { } agent }) observed.TrySetResult(agent);
            if (push.Agent is { ForgeState: ForgeRuntimeState.Ready } active) ready.TrySetResult(active);
        };
        var owner = Guid.NewGuid();
        var epoch = actor.Snapshot.Agent!.SessionEpoch;
        var running = await Inspect("external");
        TestAssert.True(running.Agent?.ForgeState == ForgeRuntimeState.RunningExternal &&
            running.Agent.AttachedForgePid == current.Id && running.Agent.AttachedForgeCreation == creation,
            "The read-only query projects the external identity.");
        external = ForgeRuntimeState.AmbiguousMultiple;
        TestAssert.True((await Inspect("multiple")).Agent is { ForgeState: ForgeRuntimeState.AmbiguousMultiple, AttachedForgePid: 0 },
            "Ambiguous processes are visible without a fake PID or an environment error.");
        external = ForgeRuntimeState.RunningExternal;
        alive = false;
        TestAssert.Equal(ForgeRuntimeState.NotRunning, (await Inspect("expired")).Agent!.ForgeState,
            "An expired identity is removed from the projection.");

        var launch = await actor.RequestAsync(owner, new("launch", ControlCommands.LaunchCampaign,
            LaunchCampaign: new(@"C:\fixture"))).WaitAsync(ct);
        TestAssert.Equal(CommandOutcomeKind.AcceptedPending, launch.Outcome, "The launch holds the operation slot.");
        await entered.Task.WaitAsync(ct);
        var parallel = await Inspect("during-launch");
        TestAssert.True(parallel is { Outcome: CommandOutcomeKind.Applied, Agent.OperationActive: true } &&
            parallel.Agent.SessionEpoch == epoch, "Environment inspection completes while the launch is held and preserves its epoch.");
        release.TrySetResult();
        var attaching = await observed.Task.WaitAsync(ct);
        TestAssert.True(attaching is { ForgeState: ForgeRuntimeState.AttachingOrBootstrapping, OperationActive: true } &&
            attaching.AttachedForgePid == pipe.SimulatedPid && attaching.AttachedForgeCreation == pipe.SimulatedCreation,
            "The process observation publishes the identity before the launch result is adopted.");
        _ = await ready.Task.WaitAsync(ct);
        RetainedBridge(actor) = true;
        Campaign(actor) = null;
        TestAssert.Equal(ForgeRuntimeState.BridgeRetained, (await Inspect("retained")).Agent!.ForgeState,
            "A retained bridge projects a live process that cannot accept hot options.");

        Task<ControlReply> Inspect(string id) =>
            actor.RequestAsync(Guid.NewGuid(), new(id, ControlCommands.QueryEnvironment, Environment: new())).WaitAsync(ct);
    }

    private static async Task MenuBootstrapResumesSuspendedForge()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var ct = deadline.Token;
        var resumes = 0;
        var reads = 0;
        var reportPhase = 0;
        var report = "<Page />\0"u8.ToArray();
        var root = Directory.CreateTempSubdirectory("asarnexus-resume-bootstrap-").FullName;
        try
        {
            await using var pipe = await FakeForgeProbePipe.CreateAsync(2535430000430099, 1, Guid.Empty, true, ct: ct,
                inspectSuspended: _ => Task.FromResult(true),
                resumeSuspended: _ =>
                {
                    Interlocked.Increment(ref resumes);
                    return Task.CompletedTask;
                });
            pipe.BootstrapReply = (opcode, bytes) => opcode switch
            {
                9 => Json("""{"active":true}"""u8),
                12 => Interlocked.Increment(ref reads) switch
                {
                    <= 3 => Json("""{"registryPhase":3,"mainMenu":false,"titlePhase":3,"menuPhase":2}"""u8),
                    4 => (1293u, []),
                    _ => (0u, Encoding.UTF8.GetBytes($$"""
                        {"registryPhase":3,"mainMenu":false,"node":{{CoopNativeFrames.TheaterLobbyNodeHash}},"screen":true,
                         "titlePhase":3,"menuPhase":4,"retained":1,"controlsReady":1,
                         "reportPhase":{{Volatile.Read(ref reportPhase)}},"display":{"phase":3}
                        }
                        """)),
                },
                13 or 14 or 15 or 19 or 23 => (21u, []),
                24 => Json("""{"phase":2,"result":1,"fault":0,"languageResult":1,"language":"English(US)","dialogueRequired":4,"dialogueLoaded":4}"""u8),
                26 => Json("""{"phase":2,"fault":0,"opens":0}"""u8),
                27 => Json("""
                    {"fresh":{"phase":2,"fault":0,"users":[{"authentication":1,"status":0,"providerPresent":true}]},
                     "wrapperUser":{"hasSignedInUser":true,"currentXuidPresent":true,"xboxLiveConnected":true,"connectedStorageReady":true,
                     "fault":0,"engineFault":0,"storageMap":{"versionMatched":true,"stable":true,"storageObjectPresent":true,"fault":0}}}
                    """u8),
                30 => (0u, report),
                31 => ConfirmReport(bytes),
                39 => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) switch
                {
                    31 => Receipt(40, 1, 16, 1),
                    30 => Receipt(4576, 3, 24, 7),
                    37 => Receipt(3600, 1, 20, 7),
                    _ => null,
                },
                _ => null,
            };

            var bootstrap = new CampaignBootstrap(pipe.Transport);
            var result = await bootstrap.RunAsync(root, new(2, "fixture", "Forge fixture", [], [], []),
                new(root, LaunchIntentMode.MainMenu), pipe.SimulatedPid, pipe.SimulatedCreation, (_, _) => ValueTask.CompletedTask, ct);
            TestAssert.True(result.StorageReady && !result.ReusedRunningForge && Volatile.Read(ref resumes) == 1,
                "Suspension in the MENU evidence wait resumes the same bootstrap and completes.");
            TestAssert.Equal(3, Volatile.Read(ref reportPhase),
                "Bootstrap confirms the unchanged report while Forge stays on the theater lobby.");
        }
        finally { Directory.Delete(root, recursive: true); }

        (uint, byte[]) ConfirmReport(ReadOnlySpan<byte> bytes)
        {
            if (!bytes.SequenceEqual(report)) return (87u, []);
            Volatile.Write(ref reportPhase, 3);
            return (0u, []);
        }

        static (uint, byte[]) Json(ReadOnlySpan<byte> value) => (0, value.ToArray());
        static (uint, byte[]) Receipt(int size, uint version, int offset, uint value)
        {
            var payload = new byte[size];
            BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)size);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), version);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset), value);
            return (0, payload);
        }
    }

    private static async Task EnvironmentCommand()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var actor = new ForgeAgentActor();
        var reply = await actor.RequestAsync(Guid.NewGuid(), new("environment", ControlCommands.QueryEnvironment,
            Environment: new())).WaitAsync(TimeSpan.FromSeconds(10));
        TestAssert.True(reply is { Outcome: CommandOutcomeKind.Applied, Agent.Phase: "Detached",
            Agent.Environment.Forge.Family: "Microsoft.Halo5Forge_8wekyb3d8bbwe",
            Agent.Environment.LocalDs.Family: "Microsoft.Halo5LocalDS_8wekyb3d8bbwe",
            Agent.Environment.Campaign.Error: "CACHE_PATH_MISSING" }, "Query completes with the real package and cache status.");
        var launch = await actor.RequestAsync(Guid.NewGuid(), new("missing-cache", ControlCommands.LaunchCampaign,
            LaunchCampaign: new("relative")));
        TestAssert.Equal("CAMPAIGN_REQUEST_INVALID", launch.Error?.Code, "Relative cache roots are refused before any launch.");
    }

    private static async Task MediaRetryAndDisposedProcessSafety()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var name = "asarnexus-media-retry-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var native = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listening = server.WaitForConnectionAsync(ct);
        await native.ConnectAsync(ct);
        await listening;
        await using var probe = new ForgeProbeTransport(server, _ => 0, _ => { }, _ => Task.FromResult(false), () => false);
        var bootstrap = new CampaignBootstrap(probe);
        var mediaTask = bootstrap.RegisterMediaAsync(ct);

        var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];
        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(24u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "Queries audio before activating.");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(48)), "Audio query uses Requested=0.");
        await ReplyJson("""{"phase":2,"result":1,"fault":0,"languageResult":1,"language":"English(US)","dialogueRequired":4,"dialogueLoaded":4}"""u8.ToArray());

        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(26u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "Queries movie before activating.");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(48)), "Movie retry query uses Requested=0.");
        await ReplyJson("""{"phase":2,"fault":0,"opens":0}"""u8.ToArray());

        await mediaTask.WaitAsync(ct);

        var process = new WindowsPackages.ForgeProcess(1234, 5678, WindowsPackages.ForgeFullName, false,
            new Microsoft.Win32.SafeHandles.SafeProcessHandle(0, ownsHandle: true));
        process.Dispose();
        TestAssert.True(process.HasExited, "Disposed ForgeProcess reports HasExited without ObjectDisposedException.");

        async Task ReplyJson(byte[] json)
        {
            json.CopyTo(packet.AsSpan(16 + ProbeFrame.DataOffset));
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), json.Length);
            await native.WriteAsync(packet, ct);
        }
    }

    private static async Task SpartanAndControlOptionsAndHotReuseSync()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 1. SpartanFrame reserved encoding (InGameSelection=true -> 1, false -> 2) & receipt verification.
        var inGame = CampaignBootstrap.SpartanFrame(new(Enabled: false, Osiris: null, BlueTeam: null, InGameSelection: true));
        TestAssert.Equal(40u, inGame.Opcode, "SpartanFrame uses op 40.");
        TestAssert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(inGame.Data[4..]), "SpartanFrame version=2.");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(inGame.Data[20..]), "InGameSelection=true encodes reserved=1.");

        var coopMount = CampaignBootstrap.SpartanFrame(new(Enabled: true, Osiris: 2, BlueTeam: 1, InGameSelection: false));
        TestAssert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(coopMount.Data[20..]), "InGameSelection=false encodes reserved=2.");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(coopMount.Data[8..]), "Enabled flag preserved.");
        TestAssert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(coopMount.Data[12..]), "Osiris slot preserved.");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(coopMount.Data[16..]), "BlueTeam slot preserved.");

        static ProbeFrame ReplyFrame(ReadOnlySpan<byte> payload)
        {
            var frame = new ProbeFrame(40);
            payload.CopyTo(frame.Data);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Bytes.AsSpan(36), (uint)payload.Length);
            return frame;
        }

        var okTrue = ReplyFrame("""{"version":1,"configured":true,"inGameSelection":true,"coopSelectionUi":false}"""u8);
        CampaignBootstrap.VerifySpartanReceipt(okTrue, new(InGameSelection: true));

        var okFalse = ReplyFrame("""{"version":1,"configured":true,"inGameSelection":false,"coopSelectionUi":true}"""u8);
        CampaignBootstrap.VerifySpartanReceipt(okFalse, new(InGameSelection: false));

        foreach (var bad in new[]
        {
            (okFalse, new ForgeSpartanOptions(InGameSelection: true)),
            (okTrue, new ForgeSpartanOptions(InGameSelection: false)),
            (new ProbeFrame(40), new ForgeSpartanOptions(InGameSelection: true)),
        })
        {
            var threw = false;
            try { CampaignBootstrap.VerifySpartanReceipt(bad.Item1, bad.Item2); }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CAMPAIGN_SPARTAN_OPTIONS", error.Code, "Receipt mismatch rejects with CAMPAIGN_SPARTAN_OPTIONS.");
                threw = true;
            }
            TestAssert.True(threw, "Invalid Spartan receipt must throw.");
        }

        // Hot reuse applies the Spartan selection without a keyboard override.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        var name = "asarnexus-hot-reuse-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var native = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listening = server.WaitForConnectionAsync(ct);
        await native.ConnectAsync(ct);
        await listening;
        await using var probe = new ForgeProbeTransport(server, _ => 0, _ => { }, _ => Task.FromResult(false), () => false);
        var bootstrap = new CampaignBootstrap(probe);
        var bundle = new PreparedCampaignBundle(1, "fixture", "Forge fixture", [], [], []);
        var launch = new ForgeLaunchRequest("C:\\unused",
            Spartans: new(Enabled: false, InGameSelection: true));
        var runTask = bootstrap.RunAsync("C:\\unused", bundle, launch, 77, 888, (_, _) => ValueTask.CompletedTask, ct);

        var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];
        var sawOp40 = false;
        var op12Count = 0;
        var sawMailbox = false;
        while (!sawMailbox)
        {
            await native.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
            var opcode = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24));
            switch (opcode)
            {
                case 12:
                    ++op12Count;
                    await ReplyJson("""{"registryPhase":3,"menuPhase":4,"reportPhase":3,"mainMenu":false,"inCampaignWorld":true,"display":{"screenShared":0}}"""u8.ToArray());
                    break;
                case 40:
                    TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 20)),
                        "Hot-reuse op 40 sends reserved=1 for InGameSelection=true.");
                    sawOp40 = true;
                    await ReplyJson("""{"version":1,"configured":true,"inGameSelection":true,"coopSelectionUi":false}"""u8.ToArray());
                    break;
                case 39:
                    var action = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 8));
                    if (action == 1) await ReplyPlayer(77, 888, xuid: 123456);
                    else if (action == 31) await ReplyReceipt(40, 1, 16, 1);
                    else if (action == 30) await ReplyReceipt(4576, 3, 24, 7);
                    else if (action == 37) await ReplyReceipt(3600, 1, 20, 7);
                    else if (action == 27) await ReplyReceipt(72, 2, 16, 10);
                    else if (action == 34) await ReplyReceipt(64, 1, 16, 20);
                    else if (action == 28) { sawMailbox = true; await ReplyReceipt(32, 1, 24, 0); }
                    else throw new InvalidDataException($"Unexpected op 39 action {action}.");
                    break;
                default:
                    throw new InvalidDataException($"Unexpected hot-reuse opcode {opcode}.");
            }
        }
        var result = await runTask.WaitAsync(ct);
        TestAssert.True(result.ReusedRunningForge && op12Count == 1,
            "An active campaign reuses initialized resources after a single observation.");
        TestAssert.True(sawOp40, "Hot-reuse synced op 40.");

        // 3b. The same launch contract reuses initialized resources from the main menu.
        var mainMenuTask = bootstrap.RunAsync(
            "C:\\unused", bundle, new ForgeLaunchRequest("C:\\unused", LaunchIntentMode.MainMenu),
            77, 888, (_, _) => ValueTask.CompletedTask, ct);
        var mainMenuOp12 = 0;
        var sawMainMenuMailbox = false;
        while (!sawMainMenuMailbox)
        {
            await native.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
            var opcode = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24));
            switch (opcode)
            {
                case 12:
                    ++mainMenuOp12;
                    await ReplyJson("""{"registryPhase":3,"menuPhase":4,"reportPhase":3,"mainMenu":true,"display":{"screenShared":0}}"""u8.ToArray());
                    break;
                case 39:
                    var action = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 8));
                    if (action == 1) await ReplyPlayer(77, 888, xuid: 123456);
                    else if (action == 31) await ReplyReceipt(40, 1, 16, 1);
                    else if (action == 30) await ReplyReceipt(4576, 3, 24, 7);
                    else if (action == 37) await ReplyReceipt(3600, 1, 20, 7);
                    else if (action == 27) await ReplyReceipt(72, 2, 16, 10);
                    else if (action == 34) await ReplyReceipt(64, 1, 16, 20);
                    else if (action == 28) { sawMainMenuMailbox = true; await ReplyReceipt(32, 1, 24, 0); }
                    else throw new InvalidDataException($"Unexpected MainMenu op 39 action {action}.");
                    break;
                default:
                    throw new InvalidDataException($"Unexpected MainMenu opcode {opcode}.");
            }
        }
        var mainMenuResult = await mainMenuTask.WaitAsync(ct);
        TestAssert.True(mainMenuResult.ReusedRunningForge && mainMenuOp12 == 1,
            "MainMenu reused initialized resources after a single observation.");

        // 4. ApplyLiveOptionsAsync rejects mismatched op 40 receipt.
        var badLive = bootstrap.ApplyLiveOptionsAsync(new(Spartans: new(InGameSelection: true)), ct);
        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "ApplyLiveOptions sends op 40.");
        await ReplyJson("""{"version":1,"configured":true,"inGameSelection":false,"coopSelectionUi":true}"""u8.ToArray());
        var liveRejected = false;
        try { await badLive.WaitAsync(ct); }
        catch (ForgeOperationException error)
        {
            TestAssert.Equal("CAMPAIGN_SPARTAN_OPTIONS", error.Code, "ApplyLiveOptions rejects mismatched inGameSelection receipt.");
            liveRejected = true;
        }
        TestAssert.True(liveRejected, "Mismatched live Spartan receipt must fail.");

        async Task ReplyJson(byte[] json)
        {
            Array.Clear(packet, 16 + ProbeFrame.DataOffset, ProbeFrame.DataCapacity);
            json.CopyTo(packet.AsSpan(16 + ProbeFrame.DataOffset));
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), json.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + 12), 0);
            await native.WriteAsync(packet, ct);
        }
        async Task ReplyReceipt(int size, uint version, int at, uint value)
        {
            Array.Clear(packet, 16 + ProbeFrame.DataOffset, size);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + 12), 0);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), size);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset), (uint)size);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 4), version);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + at), value);
            await native.WriteAsync(packet, ct);
        }
        async Task ReplyPlayer(uint pid, ulong creation, ulong xuid)
        {
            Array.Clear(packet, 16 + ProbeFrame.DataOffset, 4944);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + 12), 0);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), 4944);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset), 4944u);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 8), pid);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 16), creation);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 40), xuid);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 48), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 52), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 56), 0u);
            await native.WriteAsync(packet, ct);
        }
    }

    private static async Task CancelAndConfirmRollback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        var root = Directory.CreateTempSubdirectory("asarnexus-bootstrap-fixture-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "campaign"));
            File.WriteAllBytes(Path.Combine(root, "campaign", "test.module"), [1, 2, 3]);
            var bundle = new PreparedCampaignBundle(1, "fixture", "Forge fixture",
                [new("deploy/pc/levels/test.module", "campaign/test.module", 3, new('0', 64))], [], []);
            var name = "asarnexus-bootstrap-" + Guid.NewGuid().ToString("N");
            await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await using var native = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var listening = server.WaitForConnectionAsync(ct);
            await native.ConnectAsync(ct);
            await listening;
            var released = false;
            await using var probe = new ForgeProbeTransport(server, _ => (nint)91, _ => Volatile.Write(ref released, true),
                _ => Task.FromResult(false), () => false);
            var bootstrap = new CampaignBootstrap(probe);
            await using var actor = new LaunchFixtureActor(bootstrap, root, bundle);
            var cleanup = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
            actor.SnapshotChanged += push =>
            {
                if (push.EventKind == "CleanupCompleted") cleanup.TrySetResult(push);
            };
            var connection = Guid.NewGuid();
            var accepted = await actor.RequestAsync(connection, new("start", ControlCommands.LaunchCampaign));
            TestAssert.Equal(CommandOutcomeKind.AcceptedPending, accepted.Outcome, "Launch accepted by the real control mailbox.");

            var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];
            var originalTitle = "<Page><EventTrigger RoutedEvent=\"FrameworkElement.Loaded\"><DoOther /></EventTrigger><game:DoLuaAction LuaLine=\"CheckIsOnline()\" /></Page>\0"u8.ToArray();
            var titleReads = 0;
            var titlePhase = 0;
            var storagePolls = 0;
            for (;;)
            {
                var opcode = await Read();
                if (opcode == 7) break;
                switch (opcode)
                {
                    case 12:
                        await Json(titlePhase switch
                        {
                            0 => """{"titleScreen":true}"""u8.ToArray(),
                            3 => """{"mainMenu":true,"titlePhase":3}"""u8.ToArray(),
                            _ => throw new InvalidDataException("Use op 15 while the title patch is pending."),
                        });
                        break;
                    case 9: await Json("""{"active":false}"""u8.ToArray()); break;
                    case 13:
                        ++titleReads;
                        await Json(originalTitle);
                        break;
                    case 14:
                        var length = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(16 + 32));
                        TestAssert.True(titlePhase == 0 && titleReads == 1 &&
                            packet.AsSpan(16 + ProbeFrame.DataOffset, length).SequenceEqual(CampaignInputs.PatchTitleContinueXaml(originalTitle)),
                            "The single-player launch submits the original Continue action exactly once.");
                        titlePhase = 1;
                        await Json([]);
                        break;
                    case 15:
                        TestAssert.True(titlePhase is 1 or 2, "Only an in-flight title patch needs op 15.");
                        await Json(++titlePhase == 2
                            ? """{"titleScreen":true,"titlePhase":2}"""u8.ToArray()
                            : """{"mainMenu":true,"titlePhase":3}"""u8.ToArray());
                        break;
                    case 23:
                        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(16 + 24), 1);
                        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + 36), 2);
                        await native.WriteAsync(packet, ct);
                        break;
                    case 27:
                        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16 + 32)),
                            "Cold bootstrap polls the native sample without starting WinRT diagnostics.");
                        await Json(++storagePolls == 1
                            ? """{"fresh":{"phase":0,"users":[]},"wrapperUser":{}}"""u8.ToArray()
                            : """
                                {"fresh":{"phase":0,"users":[]},
                                 "wrapperUser":{"hasSignedInUser":true,"currentXuidPresent":true,"xboxLiveConnected":true,"connectedStorageReady":true,
                                 "fault":0,"engineFault":0,"storageMap":{"versionMatched":true,"stable":true,"storageObjectPresent":true,"fault":0}}}
                                """u8.ToArray());
                        break;
                    case 39:
                        var action = Get(8);
                        if (action == 31) await Receipt(40, 1, 16, 1);
                        else if (action == 30) await Receipt(4576, 3, 24, 7);
                        else if (action == 37) await Receipt(3600, 1, 20, 7);
                        else throw new InvalidDataException($"Unexpected action {action}.");
                        break;
                    default: throw new InvalidDataException($"Cold single-player startup sent unexpected opcode {opcode}.");
                }
            }
            TestAssert.Equal(3, titlePhase, "Campaign registration starts after the automatic Continue reaches the main menu and the patch is restored.");
            TestAssert.Equal(2, storagePolls, "Registration waits for the native storage sample and does not wait for WinRT diagnostics.");

            var cancelled = await actor.CancelAsync(connection, new("start")).WaitAsync(ct);
            TestAssert.True(cancelled is { Outcome: CommandOutcomeKind.CancelAccepted, Agent.CleanupInProgress: true },
                "Cancellation is accepted while op 7 is still in progress.");
            TestAssert.True(probe.PendingHandleCount == 1 && !Volatile.Read(ref released), "The registered file cannot be closed yet.");
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(16 + 24), 3);
            await native.WriteAsync(packet, ct);
            TestAssert.Equal(11u, await Read(), "Cancellation drains the pending registration and sends op 11.");
            TestAssert.True(Volatile.Read(ref released) && !cleanup.Task.IsCompleted, "No cleanup confirmation before op 11 acknowledges.");
            await native.WriteAsync(packet, ct);
            TestAssert.Equal(9u, await Read(), "Rollback checks whether the bridge was committed.");
            await Json("""{"active":false}"""u8.ToArray());
            TestAssert.True(await Read() == 39 && Get(8) == 31 && Get(16) == 2, "The standalone update lease is released.");
            await Receipt(40, 1, 16, 0);
            var complete = await cleanup.Task.WaitAsync(ct);
            TestAssert.True(complete is { OperationRequestId: "start", Agent.CleanupInProgress: false, Agent.Phase: "Detached" },
                "CleanupCompleted follows the verified rollback and releases the actor operation.");

            async Task<uint> Read()
            {
                await native.ReadExactlyAsync(packet, ct);
                return BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24));
            }
            uint Get(int at) => BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + at));
            void Put(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + at), value);
            async Task Json(byte[] value)
            {
                value.CopyTo(packet.AsSpan(16 + ProbeFrame.DataOffset));
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), value.Length);
                await native.WriteAsync(packet, ct);
            }
            async Task Receipt(int size, uint version, int at, uint value)
            {
                Array.Clear(packet, 16 + ProbeFrame.DataOffset, size);
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), size);
                Put(0, (uint)size);
                Put(4, version);
                Put(at, value);
                await native.WriteAsync(packet, ct);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [SupportedOSPlatform("windows")]
    private sealed class LaunchFixtureActor(CampaignBootstrap bootstrap, string root, PreparedCampaignBundle bundle)
        : ControlActor(DaemonRole.Agent)
    {
        protected override ControlReply HandleCommand(Guid connection, ControlRequest request) =>
            StartOperation(connection, request.RequestId, "Bootstrapping", async ct =>
                _ = await bootstrap.RunAsync(root, bundle, new(root), 91, 13, (_, _) => ValueTask.CompletedTask, ct),
                bootstrap.RollbackAsync);
    }
}
