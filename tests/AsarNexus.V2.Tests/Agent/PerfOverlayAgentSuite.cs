using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.V2.Tests.Agent;

internal static class PerfOverlayAgentSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("Agent", "PerfOverlayAotJsonRoundTrip", AotJsonRoundTrip);
        registry.Add("Agent", "PerfOverlayFrameEncodingAndValidation", FrameEncodingAndValidation);
        registry.Add("Agent", "PerfOverlayLiveOptionsAndActorValidation", LiveOptionsAndActorValidation);
        registry.Add("Agent", "ApplyLiveOptionsWaitsForCompletionWithTruthfulOutcome", ApplyLiveOptionsWaitsForCompletionWithTruthfulOutcome);
    }

    private static Task AotJsonRoundTrip()
    {
        var req = new ControlRequest("perf-1", ControlCommands.LaunchCampaign,
            LaunchCampaign: new("C:\\Cache", LaunchIntentMode.MainMenu,
                PerfOverlay: new(ForgePerfOverlayMode.FullTelemetry, "F4")));
        var json = JsonSerializer.Serialize(req, ControlJsonContext.Default.ControlRequest);
        var roundTripped = JsonSerializer.Deserialize(json, ControlJsonContext.Default.ControlRequest);
        TestAssert.Equal(ForgePerfOverlayMode.FullTelemetry, roundTripped?.LaunchCampaign?.PerfOverlay?.Mode,
            "LaunchCampaign PerfOverlay mode round-trips via ControlJsonContext.");
        TestAssert.Equal("F4", roundTripped?.LaunchCampaign?.PerfOverlay?.ToggleKey,
            "LaunchCampaign PerfOverlay toggleKey round-trips via ControlJsonContext.");

        var live = new ControlRequest("perf-2", ControlCommands.ApplyLiveOptions,
            LiveOptions: new(PerfOverlay: new(ForgePerfOverlayMode.FpsOnly, "None")));
        var liveJson = JsonSerializer.Serialize(live, ControlJsonContext.Default.ControlRequest);
        var liveBack = JsonSerializer.Deserialize(liveJson, ControlJsonContext.Default.ControlRequest);
        TestAssert.Equal(ForgePerfOverlayMode.FpsOnly, liveBack?.LiveOptions?.PerfOverlay?.Mode,
            "ApplyLiveOptions PerfOverlay mode round-trips via ControlJsonContext.");
        TestAssert.Equal("None", liveBack?.LiveOptions?.PerfOverlay?.ToggleKey,
            "ApplyLiveOptions PerfOverlay toggleKey round-trips via ControlJsonContext.");
        return Task.CompletedTask;
    }

    private static Task FrameEncodingAndValidation()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;

        var def = CampaignBootstrap.PerfOverlayFrame(new());
        TestAssert.Equal(50u, def.Opcode, "PerfOverlayFrame uses op 50.");
        TestAssert.Equal(16u, def.Requested, "PerfOverlayFrame payload is 16 bytes.");
        TestAssert.Equal(0x504F5341u, BinaryPrimitives.ReadUInt32LittleEndian(def.Data), "Magic ASOP.");
        TestAssert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(def.Data[4..]), "Version 1.");
        TestAssert.Equal((byte)0, def.Data[8], "Default mode Off (0).");
        TestAssert.Equal((byte)0, def.Data[9], "reserved0 == 0.");
        TestAssert.Equal((ushort)0x73, BinaryPrimitives.ReadUInt16LittleEndian(def.Data[10..]), "Default F4 -> 0x73.");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(def.Data[12..]), "reserved1 == 0.");

        for (var i = 1; i <= 12; i++)
        {
            var frame = CampaignBootstrap.PerfOverlayFrame(new(ForgePerfOverlayMode.FullTelemetry, $"f{i}"));
            TestAssert.Equal((byte)2, frame.Data[8], $"Mode encoded for F{i}.");
            TestAssert.Equal((ushort)(0x70 + i - 1), BinaryPrimitives.ReadUInt16LittleEndian(frame.Data[10..]),
                $"F{i} maps to VK_F{i}.");
        }

        foreach (var disabled in new[] { null, "", "   ", "None", "none" })
        {
            var frame = CampaignBootstrap.PerfOverlayFrame(new(ForgePerfOverlayMode.FpsOnly, disabled));
            TestAssert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(frame.Data[10..]),
                $"'{disabled ?? "<null>"}' encodes toggleKey=0.");
        }

        foreach (var bad in new[]
        {
            new ForgePerfOverlayOptions(ForgePerfOverlayMode.Off, "F0"),
            new ForgePerfOverlayOptions(ForgePerfOverlayMode.Off, "F13"),
            new ForgePerfOverlayOptions(ForgePerfOverlayMode.Off, "F01"),
            new ForgePerfOverlayOptions(ForgePerfOverlayMode.Off, "A"),
            new ForgePerfOverlayOptions((ForgePerfOverlayMode)9, "F4"),
        })
        {
            var threw = false;
            try { _ = CampaignBootstrap.PerfOverlayFrame(bad); }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CAMPAIGN_PERF_OVERLAY_OPTIONS", error.Code, "Invalid PerfOverlay option throws expected code.");
                threw = true;
            }
            TestAssert.True(threw, $"Invalid PerfOverlay option {bad} must throw.");
        }

        static ProbeFrame Receipt(ReadOnlySpan<byte> payload)
        {
            var frame = new ProbeFrame(51);
            payload.CopyTo(frame.Data);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Bytes.AsSpan(36), (uint)payload.Length);
            return frame;
        }

        CampaignBootstrap.VerifyPerfOverlayReceipt(
            Receipt("""{"version":1,"configured":true,"committed":true,"mode":2,"toggleKey":115}"""u8),
            new(ForgePerfOverlayMode.FullTelemetry, "F4"));

        foreach (var badReceipt in new[]
        {
            new ProbeFrame(51),
            Receipt("""{"version":1,"configured":false,"mode":2,"toggleKey":115}"""u8),
            Receipt("""{"version":1,"configured":true,"mode":1,"toggleKey":115}"""u8),
            Receipt("""{"version":1,"configured":true,"mode":2,"toggleKey":0}"""u8),
        })
        {
            var threw = false;
            try { CampaignBootstrap.VerifyPerfOverlayReceipt(badReceipt, new(ForgePerfOverlayMode.FullTelemetry, "F4")); }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CAMPAIGN_PERF_OVERLAY_OPTIONS", error.Code, "Mismatched receipt rejected.");
                threw = true;
            }
            TestAssert.True(threw, "Invalid perf overlay receipt must throw.");
        }
        return Task.CompletedTask;
    }

    private static async Task LiveOptionsAndActorValidation()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Actor pre-validates LaunchCampaign.PerfOverlay before spawning Forge.
        await using var actor = new ForgeAgentActor();
        var badLaunch = await actor.RequestAsync(Guid.NewGuid(), new("bad-perf", ControlCommands.LaunchCampaign,
            LaunchCampaign: new("C:\\Cache", PerfOverlay: new(ForgePerfOverlayMode.Off, "F99"))));
        TestAssert.Equal("CAMPAIGN_PERF_OVERLAY_OPTIONS", badLaunch.Error?.Code,
            "ForgeAgentActor rejects invalid LaunchCampaign.PerfOverlay upfront.");

        // ApplyLiveOptionsAsync with PerfOverlay alone exchanges op 50 followed by op 51 receipt check.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var name = "asarnexus-perf-live-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var native = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listening = server.WaitForConnectionAsync(ct);
        await native.ConnectAsync(ct);
        await listening;
        await using var probe = new ForgeProbeTransport(server, _ => 0, _ => { }, _ => Task.FromResult(false), () => false);
        var bootstrap = new CampaignBootstrap(probe);

        var liveTask = bootstrap.ApplyLiveOptionsAsync(
            new(PerfOverlay: new(ForgePerfOverlayMode.FullTelemetry, "F8")), ct);
        var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];

        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(50u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "Live PerfOverlay sends op 50.");
        TestAssert.Equal((byte)2, packet[16 + ProbeFrame.DataOffset + 8], "op 50 mode == FullTelemetry (2).");
        TestAssert.Equal((ushort)0x77, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset + 10)),
            "op 50 toggleKey == VK_F8 (0x77).");
        await ReplyJson("""{"version":1,"configured":true,"mode":2,"toggleKey":119}"""u8.ToArray());

        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(51u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "Live PerfOverlay verifies via op 51.");
        TestAssert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(48)), "op 51 Requested == 0.");
        await ReplyJson("""{"version":1,"configured":true,"committed":true,"mode":2,"toggleKey":119}"""u8.ToArray());

        await liveTask.WaitAsync(ct);

        async Task ReplyJson(byte[] json)
        {
            Array.Clear(packet, 16 + ProbeFrame.DataOffset, ProbeFrame.DataCapacity);
            json.CopyTo(packet.AsSpan(16 + ProbeFrame.DataOffset));
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + 12), 0);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), json.Length);
            await native.WriteAsync(packet, ct);
        }
    }

    private static async Task ApplyLiveOptionsWaitsForCompletionWithTruthfulOutcome()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var name = "asarnexus-agent-live-opts-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var native = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listening = server.WaitForConnectionAsync(ct);
        await native.ConnectAsync(ct);
        await listening;

        var probe = new ForgeProbeTransport(server, _ => 0, _ => { }, _ => Task.FromResult(false), () => false);
        var procHandle = OpenProcess(0x00101000, false, Environment.ProcessId);
        var process = new WindowsPackages.ForgeProcess(
            Environment.ProcessId, DateTime.UtcNow.ToFileTimeUtc() - 10_000_000L,
            WindowsPackages.ForgeFullName, WasAlreadyRunning: true, procHandle);
        var boot = new CampaignBootstrap.Result(
            ReusedRunningForge: false, StorageReady: true, Xuid: 0, IdentityRevision: 0,
            MailboxCursor: 0, MailboxTruncated: false, BridgeSequence: 0, CommandGeneration: 0, ScreenShared: 0);

        await using var actor = new ForgeAgentActor(new ForgeAgentOptions(
            ForgeSessionLauncher: (_, _) => Task.FromResult(new CoopLaunchResult(process, probe, @"C:\fake-cache", "fake-snap-1", boot))));
        var client = Guid.NewGuid();
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.SnapshotChanged += push =>
        {
            if (push.OperationRequestId == "launch" && push.EventKind == "OperationApplied")
                attached.TrySetResult();
        };
        var launch = await actor.RequestAsync(client, new ControlRequest("launch", ControlCommands.LaunchCampaign,
            LaunchCampaign: new ForgeLaunchRequest(@"C:\fake-cache", LaunchIntentMode.MainMenu))).WaitAsync(ct);
        TestAssert.True(launch.Ok, "Fixture Forge is accepted through the real launch entry.");
        await attached.Task.WaitAsync(ct);
        var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];

        // 1) Truthful Applied: ApplyLiveOptions must not complete until op 50 and op 51 receipt both finish.
        var okTask = actor.RequestAsync(client, new ControlRequest(
            "live-ok", ControlCommands.ApplyLiveOptions,
            LiveOptions: new(PerfOverlay: new(ForgePerfOverlayMode.FullTelemetry, "F8"))));

        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(50u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "Actor ApplyLiveOptions sends op 50.");
        TestAssert.True(!okTask.IsCompleted, "ApplyLiveOptions must wait for op 50 completion rather than replying AcceptedPending.");
        await ReplyJson("""{"version":1,"configured":true,"mode":2,"toggleKey":119}"""u8.ToArray());

        await native.ReadExactlyAsync(packet, ct);
        TestAssert.Equal(51u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "Actor ApplyLiveOptions verifies via op 51.");
        TestAssert.True(!okTask.IsCompleted, "ApplyLiveOptions must wait for op 51 receipt before replying.");
        await ReplyJson("""{"version":1,"configured":true,"committed":true,"mode":2,"toggleKey":119}"""u8.ToArray());

        var okReply = await okTask.WaitAsync(ct);
        TestAssert.True(okReply is { Ok: true, Outcome: CommandOutcomeKind.Applied },
            $"ApplyLiveOptions must return truthful Applied outcome (got ok={okReply.Ok}, outcome={okReply.Outcome}).");

        // 2) Truthful Failed: mismatched op 51 receipt surfaces exact error on the command reply.
        var failTask = actor.RequestAsync(client, new ControlRequest(
            "live-fail", ControlCommands.ApplyLiveOptions,
            LiveOptions: new(PerfOverlay: new(ForgePerfOverlayMode.FullTelemetry, "F8"))));

        await native.ReadExactlyAsync(packet, ct);
        await ReplyJson("""{"version":1,"configured":true,"mode":2,"toggleKey":119}"""u8.ToArray());
        await native.ReadExactlyAsync(packet, ct);
        await ReplyJson("""{"version":1,"configured":true,"committed":true,"mode":1,"toggleKey":119}"""u8.ToArray());

        var failReply = await failTask.WaitAsync(ct);
        TestAssert.True(failReply is { Ok: false, Outcome: CommandOutcomeKind.Failed, Error.Code: "CAMPAIGN_PERF_OVERLAY_OPTIONS" },
            $"Failed ApplyLiveOptions must surface CAMPAIGN_PERF_OVERLAY_OPTIONS (got ok={failReply.Ok}, outcome={failReply.Outcome}, err={failReply.Error?.Code}).");

        async Task ReplyJson(byte[] json)
        {
            Array.Clear(packet, 16 + ProbeFrame.DataOffset, ProbeFrame.DataCapacity);
            json.CopyTo(packet.AsSpan(16 + ProbeFrame.DataOffset));
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16 + 12), 0);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16 + 36), json.Length);
            await native.WriteAsync(packet, ct);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);
}
