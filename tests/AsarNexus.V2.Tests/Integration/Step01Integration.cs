using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.SingleInstance;

namespace AsarNexus.V2.Tests.Integration;

internal static class Step01Integration
{
    private static readonly CoopNetworkOptions Network =
        new("127.0.0.1", 1343, "frp.example.com:13431", "frp.example.com:13432");

    [SupportedOSPlatform("windows")]
    public static int Run(string probePath, string runDirectory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        var names = PipeNames.ForUi(sid);
        using var mutex = new Mutex(initiallyOwned: false, names.MutexName);
        if (!SingletonUriRouter.TryAcquire(mutex))
            return PipeNames.ExitCodeAlreadyRunning;

        try
        {
            RunAsync(sid, probePath, runDirectory, new SingletonUriRouter(names)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(runDirectory, "integration-error.txt"), ex.ToString());
            return 1;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static async Task RunAsync(string sid, string probePath, string directory, SingletonUriRouter router)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        string PathFor(string name) => Path.Combine(directory, name);
        void Signal(string name, string value = "PASS") => File.WriteAllText(PathFor(name), value);
        void Report(string message) => File.AppendAllText(PathFor("integration-results.txt"), message + Environment.NewLine);

        var ownedHostPid = 0;
        await using var supervisor = new BackendSupervisor(sid, probePath, (role, process) =>
        {
            Require(role == DaemonRole.Host, "Only Host should launch on demand.");
            ownedHostPid = process.Id;
            Signal("owned-host", FormattableString.Invariant($"{process.Id},{process.StartTime.ToUniversalTime().Ticks}"));
        });
        using var routing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listener = router.ListenAsync(null, uri =>
        {
            if (uri is null)
                return;
            supervisor.RouteInvite(uri);
            File.AppendAllText(PathFor("ui-deliveries.txt"), "invite" + Environment.NewLine);
        }, routing.Token);
        try
        {
            var expectedAgentPid = int.Parse(await File.ReadAllTextAsync(PathFor("expected-agent"), ct), CultureInfo.InvariantCulture);
            await supervisor.AttachExistingAsync(ct);
            var first = supervisor.Snapshot;
            Require(first is { AgentLink: ChannelLinkState.Connected, HostLink: ChannelLinkState.Detached } &&
                first.Agent?.DaemonPid == expectedAgentPid && ownedHostPid == 0, "Attach must not launch an idle role.");
            var initialAgent = first.Agent!;

            var valid = await supervisor.RequestAsync(DaemonRole.Host,
                new("valid-room", ControlCommands.ValidateRoomOptions, RoomOptions: new(Network)), ct: ct);
            Require(valid is { Ok: true, Outcome: CommandOutcomeKind.Applied } &&
                valid.Host?.DaemonPid == ownedHostPid && ownedHostPid != 0, "On-demand Host launch and explicit endpoints.");
            var invalid = await supervisor.RequestAsync(DaemonRole.Host, new("missing-udp", ControlCommands.ValidateRoomOptions,
                RoomOptions: new(Network with { AdvertisedUdpEndpoint = "" })), ct: ct);
            Require(invalid is { Ok: false, Error: { Code: "ENDPOINT_FORMAT_INVALID", Detail: "AdvertisedUdpEndpoint" } },
                "Host must reject implicit UDP inheritance.");
            Report("[PASS] Supervisor attached Agent and launched Host on demand. Host validated both advertised endpoints.");

            await using var secondClient = new BackendSupervisor(sid, probePath);
            await secondClient.AttachExistingAsync(ct);
            Require(secondClient.Snapshot.Agent?.InstanceId == initialAgent.InstanceId &&
                secondClient.Snapshot.Host?.InstanceId == valid.Host!.InstanceId, "Independent client attached to both live pipes.");
            var accepted = await supervisor.RequestAsync(DaemonRole.Agent, new("op", "test-cancellable-op"), ct: ct);
            Require(accepted.Outcome == CommandOutcomeKind.AcceptedPending, "The worker is pending.");
            var pings = Enumerable.Range(0, 20).Select(i =>
                (i % 2 == 0 ? supervisor : secondClient).RequestAsync(DaemonRole.Agent, new($"ping-{i}", ControlCommands.Ping), ct: ct)).ToArray();
            var wrongConnection = await secondClient.CancelAsync(DaemonRole.Agent, "op", ct);
            Require(wrongConnection.Error?.Code == "CANCEL_TARGET_NOT_ACTIVE", "Cross-connection cancel rejected.");
            var cancelled = await supervisor.CancelAsync(DaemonRole.Agent, "op", ct);
            Require(cancelled is { Outcome: CommandOutcomeKind.CancelAccepted, Agent.CleanupInProgress: true }, "Cancel accepted before cleanup.");
            var replies = await Task.WhenAll(pings);
            Require(replies.Select((reply, i) => reply.Ok && reply.RequestId == $"ping-{i}").All(ok => ok), "Twenty concurrent replies correlated.");
            await WaitForAsync(() => supervisor.Snapshot.Agent is { CleanupInProgress: false, Phase: "Detached" } a &&
                a.SessionEpoch > initialAgent.SessionEpoch, ct);
            Report("[PASS] Independent clients shared one daemon, correlated 20 replies and observed remote cancellation and cleanup.");

            Signal("ready-for-restart");
            await WaitForAsync(() => supervisor.Snapshot.AgentLink == ChannelLinkState.Reconnecting, ct);
            Signal("reconnecting");
            await WaitForAsync(() => supervisor.Snapshot is { AgentLink: ChannelLinkState.Connected, Agent: { Revision: 1 } a } &&
                a.InstanceId != initialAgent.InstanceId, ct);
            var replacement = supervisor.Snapshot.Agent!;
            await WaitForAsync(() => File.Exists(PathFor("replacement-agent")), ct);
            var expectedReplacement = int.Parse(await File.ReadAllTextAsync(PathFor("replacement-agent"), ct), CultureInfo.InvariantCulture);
            Require(replacement.DaemonPid == expectedReplacement &&
                supervisor.Snapshot.Host?.InstanceId == valid.Host!.InstanceId, "Restart affected only the Agent generation.");
            var reconnected = await supervisor.RequestAsync(DaemonRole.Agent, new("reconnected", ControlCommands.QueryStatus),
                launchIfMissing: false, ct);
            Require(reconnected.Agent?.InstanceId == replacement.InstanceId, "Query over the reconnected channel.");
            Report("[PASS] Supervisor reconnected after a forced Agent exit and applied the new instance at revision 1.");
            Signal("reconnected");

            await WaitForAsync(() => File.Exists(PathFor("uri-check-done")), ct);
            Require(supervisor.Snapshot.PendingIncomingInviteUri is not null, "Forwarded invitation reached workspace state.");
            var error = await supervisor.StopServicesAsync(ct);
            Require(error is null && supervisor.Snapshot is { Agent.Phase: "Stopped", Host.Phase: "Stopped" },
                "Both services confirmed orderly stop.");
            Report("[PASS] Forwarded invite reached the workspace and both daemons confirmed orderly stop.");
        }
        finally
        {
            await routing.CancelAsync();
            await listener;
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
            await Task.Delay(15, ct);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
