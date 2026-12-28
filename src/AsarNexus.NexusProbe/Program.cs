using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Host;

namespace AsarNexus.NexusProbe;

internal static class Program
{
    [SupportedOSPlatform("windows")]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--self-check-aot"])
                return SelfCheckAsync().GetAwaiter().GetResult();

            if (args.Length is < 2 or > 3 || args[0] != "--role" ||
                args[1] is not ("agent" or "host") || (args.Length == 3 && args[2] != "--test-control"))
            {
                Console.Error.WriteLine("Usage: NexusProbe --self-check-aot | --role agent|host [--test-control]");
                return 2;
            }

            var role = args[1] == "agent" ? DaemonRole.Agent : DaemonRole.Host;
            using var identity = WindowsIdentity.GetCurrent();
            var names = PipeNames.ForDaemon(role, identity.User!.Value);
            using var mutex = new Mutex(initiallyOwned: false, names.MutexName);
            try
            {
                if (!mutex.WaitOne(0))
                    return PipeNames.ExitCodeAlreadyRunning;
            }
            catch (AbandonedMutexException)
            {
                if (args.Length == 3)
                    Console.WriteLine("MUTEX_ABANDONED_ACQUIRED");
            }

            // The acquiring thread owns the Mutex until async serving has stopped.
            try { return ServeAsync(role, names.Pipe, testControl: args.Length == 3).GetAwaiter().GetResult(); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> ServeAsync(DaemonRole role, string pipeName, bool testControl)
    {
        await using var trace = testControl ? null : new ProbeTraceLog(role);
        using var capture = trace?.CaptureConsole();
        trace?.WriteRawLine(FormattableString.Invariant(
            $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"daemon.started\",\"role\":\"{PipeNames.RoleArgument(role)}\",\"pid\":{Environment.ProcessId}}}"));
        using var stopping = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stopping.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            await using ControlActor actor = role switch
            {
                DaemonRole.Agent when testControl => new TestControlAgentActor(),
                DaemonRole.Agent => new ForgeAgentActor { NativeLobbyTrace = trace is null ? null : trace.WriteRawLine },
                _ => new RoomAuthorityActor()
            };
            if (trace is not null)
            {
                actor.SnapshotChanged += push => WriteSnapshot(trace, push);
                if (actor is RoomAuthorityActor hostActor)
                {
                    hostActor.MailboxTrace += trace.WriteRawLine;
                    hostActor.MatchTrace += trace.WriteRawLine;
                }
            }
            var serving = new ControlPipeServer(pipeName, actor).ServeAsync(stopping.Token);
            if (testControl && !serving.IsCompleted)
                Console.WriteLine("CONTROL_READY");
            await serving.ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally { Console.CancelKeyPress -= onCancel; }
    }

    private sealed class TestControlAgentActor() : ControlActor(DaemonRole.Agent)
    {
        protected override ControlReply HandleCommand(Guid connection, ControlRequest request) =>
            request.Command == "test-cancellable-op"
                ? StartOperation(connection, request.RequestId, "Operating",
                    ct => Task.Delay(TimeSpan.FromMinutes(1), ct),
                    () => Task.Delay(TimeSpan.FromMilliseconds(600)))
                : base.HandleCommand(connection, request);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> SelfCheckAsync()
    {
        var original = new ControlRequest("aot-probe", ControlCommands.QueryStatus);
        var json = ControlJsonContext.Default;
        var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, original, json.ControlRequest);
        var header = DuplexFrameHeader.Parse(frame.AsSpan(0, DuplexFrameHeader.Size));
        var request = DuplexControlProtocol.Decode(frame.AsSpan(DuplexFrameHeader.Size), json.ControlRequest);
        await using var actor = new ForgeAgentActor();
        var reply = await actor.RequestAsync(Guid.Empty, request).ConfigureAwait(false);
        if (header.Kind != ControlFrameKind.Request || request != original ||
            reply is not { Outcome: CommandOutcomeKind.Applied, Agent: { Phase: "Detached", AttachedForgePid: 0 } })
            throw new InvalidDataException("Probe duplex control self-check failed.");
        var environment = await actor.RequestAsync(Guid.Empty, new("aot-environment", ControlCommands.QueryEnvironment))
            .ConfigureAwait(false);
        var wire = DuplexControlProtocol.Encode(ControlFrameKind.Reply, environment, json.ControlReply);
        var roundtrip = DuplexControlProtocol.Decode(wire.AsSpan(DuplexFrameHeader.Size), json.ControlReply);
        if (roundtrip is not { Ok: true, Agent.Environment.Forge.Family: "Microsoft.Halo5Forge_8wekyb3d8bbwe",
            Agent.Environment.Campaign.Error: "CACHE_PATH_MISSING" } || roundtrip.Agent.Environment.Forge.Availability is
            < PackageAvailability.Missing or > PackageAvailability.Unsupported)
            throw new InvalidDataException("Probe NativeAOT environment query failed.");
        Console.WriteLine("AOT_SELF_CHECK_PASS (NexusProbe duplex frames, Actor and package status; LIVE: NOT_RUN)");
        return 0;
    }

    private static void WriteSnapshot(ProbeTraceLog trace, ControlPush push)
    {
        var error = push.Agent?.LastError ?? push.Host?.LastError;
        var errCode = JsonEncodedText.Encode(error?.Code ?? string.Empty);
        var errMsg = JsonEncodedText.Encode(error?.Message ?? string.Empty);
        var errDetail = error?.Detail is { } detail ? $",\"errDetail\":\"{JsonEncodedText.Encode(detail)}\"" : string.Empty;
        var ev = JsonEncodedText.Encode(push.EventKind);
        if (push.Agent is { } a)
        {
            var ph = JsonEncodedText.Encode(a.Phase);
            trace.WriteRawLine(FormattableString.Invariant(
                $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"agent.snapshot\",\"kind\":\"{ev}\",\"rev\":{a.Revision},\"phase\":\"{ph}\",\"pid\":{a.AttachedForgePid},\"xuid\":{a.SignedInXuid},\"party\":\"{a.ActivePartyGuid?.ToString("D") ?? string.Empty}\",\"localReady\":{(a.LocalServiceReady ? "true" : "false")},\"opActive\":{(a.OperationActive ? "true" : "false")},\"cleanup\":{(a.CleanupInProgress ? "true" : "false")},\"errCode\":\"{errCode}\",\"errMsg\":\"{errMsg}\"{errDetail}}}"));
        }
        else if (push.Host is { } h)
        {
            var ph = JsonEncodedText.Encode(h.Phase);
            var block = JsonEncodedText.Encode(h.Room?.LeaderLobbyBlockReason ?? string.Empty);
            trace.WriteRawLine(FormattableString.Invariant(
                $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"host.snapshot\",\"kind\":\"{ev}\",\"rev\":{h.Revision},\"phase\":\"{ph}\",\"roomPhase\":\"{h.Room?.Phase.ToString() ?? "None"}\",\"roomRev\":{h.Room?.RoomRevision ?? 0},\"leaderReady\":{(h.Room?.LeaderLobbyReady == true ? "true" : "false")},\"block\":\"{block}\",\"seats\":{h.Room?.Seats.Count ?? 0},\"errCode\":\"{errCode}\",\"errMsg\":\"{errMsg}\"{errDetail}}}"));
        }
    }
}
