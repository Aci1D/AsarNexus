using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.SingleInstance;
using AsarNexus.Launcher.Theming;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.V2.Tests.Networking;

namespace AsarNexus.V2.Tests.Supervisor;

public static class SupervisorSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Supervisor", "LateReplyCannotOverwritePush", LateReplyCannotOverwritePush);
        registry.Add("Supervisor", "RebasesOnlyWhenConnectionChangesInstance", RebasesOnlyWhenConnectionChangesInstance);
        registry.Add("Supervisor", "ClosePolicyCombinations", ClosePolicyCombinations);
        registry.Add("Supervisor", "UriPreflightAndThreeSecondDedup", UriPreflightAndThreeSecondDedup);
        registry.Add("Supervisor", "HasInFlightCommandTracksOperationActiveAcrossPhases", HasInFlightCommandTracksOperationActiveAcrossPhases);
        registry.Add("Supervisor", "EnsureLaunchCancelsReconnectBackoffAndIsolatesSubscribers", EnsureLaunchCancelsReconnectBackoffAndIsolatesSubscribers);
        registry.Add("Supervisor", "SettingsStoreStaleDebounceCannotOverwriteImmediateWrite", SettingsStoreStaleDebounceCannotOverwriteImmediateWrite);
        if (OperatingSystem.IsWindows())
        {
            registry.Add("Supervisor", "RefusedPipeAndAlreadyRunningExitIdentifyOccupiedRole", RefusedPipeAndAlreadyRunningExitIdentifyOccupiedRole);
            registry.Add("Supervisor", "SettingsStoreRetriesPendingWritesOnDispose", SettingsStoreRetriesPendingWritesOnDispose);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task RefusedPipeAndAlreadyRunningExitIdentifyOccupiedRole()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var sid = $"unit-{Guid.NewGuid():N}";
        var pipeName = PipeNames.ForDaemon(DaemonRole.Agent, sid).Pipe;
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl,
            additionalAccessRights: PipeAccessRights.ChangePermissions);
        acl.AddAccessRule(new(identity.User!, PipeAccessRights.ReadWrite, AccessControlType.Deny));
        pipe.SetAccessControl(acl);

        var launches = 0;
        await using var supervisor = new BackendSupervisor(sid, "unused-fixture-path", onDaemonStarted: null,
            startDaemon: start =>
            {
                TestAssert.Equal(PipeNames.RoleArgument(DaemonRole.Agent), start.ArgumentList[1], "The retry launches the requested role");
                Interlocked.Increment(ref launches);
                var cmd = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    Arguments = $"/d /c exit {PipeNames.ExitCodeAlreadyRunning}",
                };
                return Process.Start(cmd);
            });

        var probeOnly = await supervisor.RequestAsync(DaemonRole.Agent, new("attach", ControlCommands.QueryStatus),
            launchIfMissing: false, timeout.Token);
        TestAssert.Equal("DAEMON_CONNECTION_FAILED", probeOnly.Error?.Code, "Access denial alone is a connection error");
        var launch = await supervisor.RequestAsync(DaemonRole.Agent, new("launch", ControlCommands.QueryStatus),
            launchIfMissing: true, timeout.Token);
        TestAssert.Equal(1, launches, "Access denial still permits the role launch attempt");
        TestAssert.Equal("DAEMON_ALREADY_RUNNING", launch.Error?.Code, "Exit code 3 identifies an occupied role");
        TestAssert.True(launch.Error?.Message.Contains("agent", StringComparison.OrdinalIgnoreCase) == true &&
            launch.Error.Message.Contains("AsarNexus.NexusProbe", StringComparison.Ordinal),
            "Diagnosis identifies the role and the original process to close");
    }

    private static async Task LateReplyCannotOverwritePush()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var sid = $"unit-{Guid.NewGuid():N}";
        var names = PipeNames.ForDaemon(DaemonRole.Agent, sid);
        await using var pipe = new NamedPipeServerStream(names.Pipe, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var supervisor = new BackendSupervisor(sid, "unused-fixture-path");
        var json = ControlJsonContext.Default;
        var server = ServeOnce();
        await supervisor.AttachExistingAsync(ct);
        var received = await supervisor.RequestAsync(DaemonRole.Agent, new("query", ControlCommands.QueryStatus), false, ct);
        TestAssert.Equal(4ul, received.Agent?.Revision, "Caller got the original reply");
        TestAssert.Equal(5ul, supervisor.Snapshot.Agent?.Revision, "Shared workspace retained the latest push");
        TestAssert.Equal(2L, supervisor.DroppedStaleSnapshots, "Late reply and wrong-instance push recorded");
        await server;

        async Task ServeOnce()
        {
            await pipe.WaitForConnectionAsync(ct);
            await Push(1);
            var bytes = new byte[DuplexFrameHeader.Size];
            await pipe.ReadExactlyAsync(bytes, ct);
            var header = DuplexFrameHeader.Parse(bytes);
            TestAssert.Equal(ControlFrameKind.Request, header.Kind, "Sent live query through the supervisor");
            var payload = new byte[header.PayloadLength];
            await pipe.ReadExactlyAsync(payload, ct);
            var query = DuplexControlProtocol.Decode(payload, json.ControlRequest);
            await Push(5);
            await Push(80, "different-instance");
            await pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Reply,
                new ControlReply(query.RequestId, true, Agent: Agent(4)), json.ControlReply), ct);
        }

        ValueTask Push(ulong revision, string instance = "agent-fixture") =>
            pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Push,
                new ControlPush("Snapshot", instance, revision, Agent: Agent(revision, instance)), json.ControlPush), ct);
    }

    private static void RebasesOnlyWhenConnectionChangesInstance()
    {
        var guard = new SnapshotRevisionGuard();
        guard.Bind("A");
        TestAssert.True(guard.TryApply("A", 5), "Push accepted");
        TestAssert.True(!guard.TryApply("A", 4), "Late reply rejected");
        guard.Bind("A");
        TestAssert.True(!guard.TryApply("A", 5), "Reconnect to same process preserves baseline");
        guard.Bind("B");
        TestAssert.True(guard.TryApply("B", 1), "New physical instance starts at revision 1");
        TestAssert.True(!guard.TryApply("A", 8), "Retired instance cannot overwrite current scope");
        TestAssert.Equal(3L, guard.DroppedStaleSnapshots, "Rejected snapshots counted");
    }

    private static void ClosePolicyCombinations()
    {
        var idle = new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null);
        var stagingRoom = new CoopRoomView(Guid.NewGuid(), 1, 1, CoopRoomPhase.OpenLobby,
            "frp.example.com:13431", "frp.example.com:13432", null, false, null,
            [new CoopSeatView(0, true, "Leader", null, PeerOriginKind.LocalControlStaged, CoopSeatLifecycle.Staged, true, 1, false, null, true, false, false, false)], 1);
        var stoppedRoom = stagingRoom with { Phase = CoopRoomPhase.Stopped };
        var room = new HostSnapshot("host", 1, 8, 2, 15, "RoomOpen", false, null, null, 1, 0, null, DateTimeOffset.UnixEpoch);
        TestAssert.Equal(CloseAction.ExitDetached, ClosePolicyEvaluator.Evaluate(idle), "Idle close detaches");
        TestAssert.Equal(CloseAction.ExitDetached,
            ClosePolicyEvaluator.Evaluate(idle with
            {
                Host = room with { Phase = "LocalStandby", Room = stoppedRoom },
                Agent = Agent(1) with { JoinedRoom = stoppedRoom }
            }),
            "Stopped room views detach without prompt");
        TestAssert.Equal(CloseAction.KeepOpen, ClosePolicyEvaluator.Evaluate(idle, CloseChoice.Cancel), "Cancel survives state changes");
        foreach (var active in new[]
        {
            idle with { Host = room },
            idle with { Host = room with { Phase = "LocalStandby", Room = stagingRoom } },
            idle with { Agent = Agent(1) with { JoinedRoom = stagingRoom } },
            idle with { Agent = Agent(1) with { Phase = "InGame" } },
            idle with { Host = room with { Phase = "Cancelling", CleanupInProgress = true }, Agent = Agent(1) },
        })
        {
            TestAssert.Equal(CloseAction.Ask, ClosePolicyEvaluator.Evaluate(active), "Active close opens choices");
            TestAssert.Equal(CloseAction.ExitDetached, ClosePolicyEvaluator.Evaluate(active, CloseChoice.Detach), "Detach choice");
            TestAssert.Equal(CloseAction.StopAndExitAfterCleanup, ClosePolicyEvaluator.Evaluate(active, CloseChoice.StopServices), "Orderly stop choice");
            TestAssert.Equal(CloseAction.KeepOpen, ClosePolicyEvaluator.Evaluate(active, CloseChoice.Cancel), "Cancel choice");
        }
    }

    private static async Task UriPreflightAndThreeSecondDedup()
    {
        var clock = new FixtureClock();
        var uri = NetworkingSuite.Invite(clock.GetUtcNow());
        var router = new SingletonUriRouter(PipeNames.ForUi("unit-fixture"), clock);
        TestAssert.Equal(uri, SingletonUriRouter.Preflight(["--invite", uri], clock.GetUtcNow()), "Flag preflight");
        TestAssert.Equal(uri, SingletonUriRouter.Preflight([uri], clock.GetUtcNow()), "Direct URI preflight");
        TestAssert.True(SingletonUriRouter.Preflight([], clock.GetUtcNow()) is null, "Normal activation");
        await TestAssert.ThrowsAsync<CoopInviteWireException>(() =>
        {
            SingletonUriRouter.Preflight(["--invite", uri + "#"], clock.GetUtcNow());
            return Task.CompletedTask;
        }, "Malformed secondary activation rejected");

        TestAssert.True(router.ShouldDeliver(uri), "Initial invite delivered");
        clock.Elapsed = TimeSpan.FromMilliseconds(2999);
        TestAssert.True(!router.ShouldDeliver(uri), "Duplicate within three seconds ignored");
        clock.Elapsed = TimeSpan.FromSeconds(3);
        TestAssert.True(router.ShouldDeliver(uri), "Same invite accepted after the window");
    }

    private static async Task HasInFlightCommandTracksOperationActiveAcrossPhases()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var sid = $"unit-{Guid.NewGuid():N}";
        var agentPipeName = PipeNames.ForDaemon(DaemonRole.Agent, sid).Pipe;
        await using var pipe = new NamedPipeServerStream(agentPipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var supervisor = new BackendSupervisor(sid, "unused-fixture-path");
        var json = ControlJsonContext.Default;
        var sawActivating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawBootstrapping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawSoloReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyToQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.Changed += () =>
        {
            var snap = supervisor.Snapshot;
            if (snap.Agent is { Phase: "ActivatingForge", OperationActive: true } && snap.HasInFlightCommand)
                sawActivating.TrySetResult();
            if (snap.Agent is { Phase: "Bootstrapping", OperationActive: true } && snap.HasInFlightCommand)
                sawBootstrapping.TrySetResult();
            if (snap.Agent is { Phase: "SoloReady", OperationActive: false } && !snap.HasInFlightCommand)
                sawSoloReady.TrySetResult();
        };

        var server = ServeAsync();
        await supervisor.AttachExistingAsync(ct);
        TestAssert.True(!supervisor.Snapshot.HasInFlightCommand, "Idle Detached snapshot is not in-flight.");
        var query = supervisor.RequestAsync(DaemonRole.Agent, new("environment", ControlCommands.QueryEnvironment),
            launchIfMissing: false, ct);
        await queryReceived.Task.WaitAsync(ct);
        TestAssert.True(!supervisor.Snapshot.HasInFlightCommand, "Read-only environment queries do not mark the workspace busy.");
        replyToQuery.TrySetResult();
        TestAssert.True((await query).Ok, "The read-only query still gets its reply.");
        await sawActivating.Task.WaitAsync(ct);
        await sawBootstrapping.Task.WaitAsync(ct);
        await sawSoloReady.Task.WaitAsync(ct);
        await server;

        async Task ServeAsync()
        {
            await pipe.WaitForConnectionAsync(ct);
            await Push(1, "Detached", operationActive: false);
            var headerBytes = new byte[DuplexFrameHeader.Size];
            await pipe.ReadExactlyAsync(headerBytes, ct);
            var header = DuplexFrameHeader.Parse(headerBytes);
            var payload = new byte[header.PayloadLength];
            await pipe.ReadExactlyAsync(payload, ct);
            var request = DuplexControlProtocol.Decode(payload, json.ControlRequest);
            TestAssert.Equal(ControlCommands.QueryEnvironment, request.Command, "A read-only request reached the Agent.");
            queryReceived.TrySetResult();
            await replyToQuery.Task.WaitAsync(ct);
            await pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Reply,
                new ControlReply(request.RequestId, Ok: true), json.ControlReply), ct);
            await Push(2, "ActivatingForge", operationActive: true);
            await sawActivating.Task.WaitAsync(ct);
            await Push(3, "Bootstrapping", operationActive: true);
            await sawBootstrapping.Task.WaitAsync(ct);
            await Push(4, "SoloReady", operationActive: false);
            await sawSoloReady.Task.WaitAsync(ct);
        }

        ValueTask Push(ulong revision, string phase, bool operationActive) =>
            pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Push,
                new ControlPush("OperationProgress", "agent-fixture", revision,
                    Agent: Agent(revision) with { Phase = phase, OperationActive = operationActive }),
                json.ControlPush), ct);
    }

    private static async Task EnsureLaunchCancelsReconnectBackoffAndIsolatesSubscribers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var sid = $"unit-{Guid.NewGuid():N}";
        var agentPipeName = PipeNames.ForDaemon(DaemonRole.Agent, sid).Pipe;
        var missingProbePath = Path.Combine(Path.GetTempPath(), $"missing-probe-{Guid.NewGuid():N}.exe");
        await using var supervisor = new BackendSupervisor(sid, missingProbePath);
        var json = ControlJsonContext.Default;

        var sawPush2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawReconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.Changed += () => throw new InvalidOperationException("Injected Changed subscriber fault");
        supervisor.Changed += () =>
        {
            if (supervisor.Snapshot.AgentLink == ChannelLinkState.Reconnecting)
                sawReconnecting.TrySetResult();
        };
        supervisor.PushReceived += _ => throw new InvalidOperationException("Injected PushReceived subscriber fault");
        supervisor.PushReceived += push =>
        {
            if (push.Revision == 2)
                sawPush2.TrySetResult();
        };

        await using (var pipe = new NamedPipeServerStream(agentPipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            var server = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync(ct);
                await pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Push,
                    new ControlPush("Snapshot", "agent-fixture", 1, Agent: Agent(1)), json.ControlPush), ct);
                await pipe.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Push,
                    new ControlPush("OperationProgress", "agent-fixture", 2, Agent: Agent(2)), json.ControlPush), ct);
                await sawPush2.Task.WaitAsync(ct);
            }, ct);

            await supervisor.AttachExistingAsync(ct);
            await sawPush2.Task.WaitAsync(ct);
            await server;
        }

        await sawReconnecting.Task.WaitAsync(ct);

        var sw = Stopwatch.StartNew();
        var reply = await supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest("relaunch-now", ControlCommands.QueryStatus),
            launchIfMissing: true,
            ct);
        sw.Stop();

        TestAssert.True(sw.Elapsed < TimeSpan.FromMilliseconds(2500),
            $"EnsureAsync(launch: true) must cancel reconnect backoff immediately (elapsed={sw.ElapsedMilliseconds}ms).");
        TestAssert.True(!reply.Ok && reply.Error?.Code == "DAEMON_CONNECTION_FAILED",
            $"Expected immediate launch attempt failure (got Ok={reply.Ok}, Code={reply.Error?.Code}).");
    }

    private static async Task SettingsStoreStaleDebounceCannotOverwriteImmediateWrite()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"asarnexus-settings-test-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempRoot, "launcher-settings.json");
        try
        {
            using var store = new SettingsStore(settingsPath, TimeSpan.FromMilliseconds(40));
            store.Update(s => s with { Language = "en-US" });
            store.SaveImmediate(store.Current with { Language = "zh-CN" });

            // Simulate a preempted DebouncedSaveAsync thread attempting to write stale version 1.
            store.WriteAtomic(settingsPath, store.Current with { Language = "en-US" }, version: 1);

            await Task.Delay(100);

            using var verifier = new SettingsStore(settingsPath);
            var reloaded = verifier.Load();
            TestAssert.Equal("zh-CN", reloaded.Language, "Stale debounced write must not overwrite newer immediate write on disk");
            TestAssert.Equal("zh-CN", store.Load().Language, "Synchronized Load() must read the newer immediate write");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task SettingsStoreRetriesPendingWritesOnDispose()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"asarnexus-settings-test-{Guid.NewGuid():N}");
        try
        {
            foreach (var attempt in new[] { "flush", "immediate", "debounce", "cancelled-flush" })
            {
                var path = Path.Combine(tempRoot, $"{attempt}.json");
                using var store = new SettingsStore(path, TimeSpan.Zero);
                store.SaveImmediate(store.Current with { Language = "en-US" });
                var original = File.ReadAllText(path);

                // Deny replacement while allowing the committed file to be read.
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    store.Update(s => s with { Language = "zh-CN" });
                    if (attempt == "flush")
                    {
                        await AssertReplacementBlockedAsync(() => store.FlushAsync());
                        using var shell = new ShellViewModel(settingsStore: store, localization: new Loc());
                        TestAssert.True(await shell.HandleWindowCloseRequestAsync(), "A settings write failure must not prevent idle close");
                    }
                    if (attempt == "immediate")
                        await AssertReplacementBlockedAsync(() =>
                        {
                            store.SaveImmediate(store.Current with { ThemeMode = ThemeModePreference.Light });
                            return Task.CompletedTask;
                        });
                    if (attempt == "cancelled-flush")
                        await TestAssert.ThrowsAsync<OperationCanceledException>(() => store.FlushAsync(new CancellationToken(true)),
                            "A cancelled flush must report cancellation");
                    TestAssert.Equal(original, File.ReadAllText(path), $"{attempt}: failed replacement must preserve the old settings file");
                    TestAssert.Equal(0, Directory.GetFiles(tempRoot, "*.tmp.*").Length, $"{attempt}: failed replacement must clean up its temp file");
                }

                store.Dispose();
                using var verifier = new SettingsStore(path);
                TestAssert.Equal(store.Current, verifier.Load(), $"{attempt}: disposal must persist the latest pending settings after the file unlocks");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }

        static async Task AssertReplacementBlockedAsync(Func<Task> save)
        {
            try { await save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("Saving must report the blocked replacement.");
        }
    }

    private static AgentSnapshot Agent(ulong revision, string instance = "agent-fixture") =>
        new(instance, 1, revision, 10, "Detached", false, 0, 0, 0, null, null, null, DateTimeOffset.UnixEpoch);

    private sealed class FixtureClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(20000) + Elapsed;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}
