using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json.Serialization.Metadata;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Host;

namespace AsarNexus.V2.Tests.Control;

public static class DuplexSuite
{
    private const string TestOperationCommand = "test-op";
    private static readonly ControlJsonContext Json = ControlJsonContext.Default;

    public static void Register(TestRegistry registry)
    {
        registry.Add("Control", "HeaderWireAndBounds", HeaderWireAndBounds);
        registry.Add("Control", "CommandValidationAndHostOptions", CommandValidationAndHostOptions);
        registry.Add("Control", "OperationCompletesAndAdvancesEpoch", OperationCompletesAndAdvancesEpoch);
        registry.Add("Control", "DuplexRequestsCancellationAndCleanup", DuplexRequestsCancellationAndCleanup);
        registry.Add("Control", "MalformedClientCannotStopDaemon", MalformedClientCannotStopDaemon);
        registry.Add("Control", "CleanupFailureKeepsOwnershipAndCanRetry", CleanupFailureKeepsOwnershipAndCanRetry);
        registry.Add("Control", "VerifiedProcessExitRefreshesInFlightShutdownCleanup", VerifiedProcessExitRefreshesInFlightShutdownCleanup);
        registry.Add("Control", "LateCancelSharesInProgressCleanup", LateCancelSharesInProgressCleanup);
        registry.Add("Control", "DropsStaleJobEvents", DropsStaleJobEvents);
        registry.Add("Control", "BootstrapGrantRequiresVerifiedIdentityAndIsSingleUse", BootstrapGrantRequiresVerifiedIdentityAndIsSingleUse);
        registry.Add("Control", "ShutdownClientDisconnectStillStopsServer", ShutdownClientDisconnectStillStopsServer);
        registry.Add("Control", "PushBurstDoesNotAbortPipeOrDropReplies", PushBurstDoesNotAbortPipeOrDropReplies);
        registry.Add("Control", "UnhandledCommandExceptionIsolatesActorLoop", UnhandledCommandExceptionIsolatesActorLoop);
    }

    private static async Task CommandValidationAndHostOptions()
    {
        var network = new CoopNetworkOptions("127.0.0.1", 1343, "frp.example.com:13431", "frp.example.com:13432");
        var request = new ControlRequest("validate", ControlCommands.ValidateRoomOptions, RoomOptions: new(network));
        var requestFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, Json.ControlRequest);
        TestAssert.Equal(request,
            DuplexControlProtocol.Decode(requestFrame.AsSpan(DuplexFrameHeader.Size), Json.ControlRequest),
            "Request JSON roundtrip");

        await using var host = new RoomAuthorityActor();
        var hostStatus = await host.RequestAsync(Guid.NewGuid(), new("status", ControlCommands.QueryStatus));
        TestAssert.True(hostStatus is { Ok: true, Outcome: CommandOutcomeKind.Applied, Host.Phase: "LocalStandby", Agent: null },
            "Fresh host status");
        var replyFrame = DuplexControlProtocol.Encode(ControlFrameKind.Reply, hostStatus, Json.ControlReply);
        TestAssert.Equal(hostStatus,
            DuplexControlProtocol.Decode(replyFrame.AsSpan(DuplexFrameHeader.Size), Json.ControlReply),
            "Reply JSON roundtrip");

        var seat = new CoopSeatView(0, true, "Leader", null, PeerOriginKind.LocalControlStaged,
            CoopSeatLifecycle.Staged, true, 1, true, 2, true, false, false, false);
        var roomView = new CoopRoomView(Guid.NewGuid(), 1, 3, CoopRoomPhase.OpenLobby,
            "frp.example.com:13431", "frp.example.com:13432", null, false, "LEADER_NOT_IN_LOBBY", [seat], 1);
        var roomPush = new ControlPush("RoomUpdated", "inst", 2,
            Agent: new AgentSnapshot("inst", 1, 2, 10, "Detached", false, 0, 0, 0, null, null, null, DateTimeOffset.UnixEpoch, roomView),
            Host: hostStatus.Host! with { Revision = 2, Room = roomView });
        var pushFrame = DuplexControlProtocol.Encode(ControlFrameKind.Push, roomPush, Json.ControlPush);
        var decodedPush = DuplexControlProtocol.Decode(pushFrame.AsSpan(DuplexFrameHeader.Size), Json.ControlPush);
        TestAssert.Equal(CoopRoomPhase.OpenLobby, decodedPush.Host?.Room?.Phase, "Host room view JSON roundtrip");
        TestAssert.Equal(CoopSeatLifecycle.Staged, decodedPush.Agent?.JoinedRoom?.Seats[0].Lifecycle, "Agent joined room seat JSON roundtrip");

        var valid = await host.RequestAsync(Guid.NewGuid(), request);
        TestAssert.True(valid is { Ok: true, Outcome: CommandOutcomeKind.Applied }, "Host accepts explicit dual endpoints");
        var missingUdp = await host.RequestAsync(Guid.NewGuid(), new("bad-udp", ControlCommands.ValidateRoomOptions,
            RoomOptions: new(network with { AdvertisedUdpEndpoint = "" })));
        TestAssert.True(missingUdp is { Ok: false, Error: { Code: "ENDPOINT_FORMAT_INVALID", Detail: "AdvertisedUdpEndpoint" } },
            "Host rejects missing advertised UDP endpoint");

        if (!OperatingSystem.IsWindows()) return;
        await using var agent = new ForgeAgentActor();
        var client = Guid.NewGuid();
        TestAssert.Equal("COMMAND_UNSUPPORTED",
            (await agent.RequestAsync(client, request)).Error?.Code, "Agent does not host room validation");
        TestAssert.Equal("COMMAND_UNSUPPORTED",
            (await agent.RequestAsync(client, new("unknown", "unknown-command"))).Error?.Code, "Unknown command rejected");
        TestAssert.Equal("PROTOCOL_VERSION_UNSUPPORTED",
            (await agent.RequestAsync(client, new("wrong-version", ControlCommands.Ping, 0))).Error?.Code, "Wrong request version");
        TestAssert.Equal("REQUEST_ID_INVALID",
            (await agent.RequestAsync(client, new("   ", ControlCommands.Ping))).Error?.Code, "Blank request ID rejected");
    }

    private static async Task OperationCompletesAndAdvancesEpoch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new TestOperationActor(_ => gate.Task.WaitAsync(ct), () => Task.CompletedTask);
        var settled = new TaskCompletionSource<ControlPush>(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.SnapshotChanged += push =>
        {
            if (push.EventKind == "OperationApplied")
                settled.TrySetResult(push);
        };

        var client = Guid.NewGuid();
        var accepted = await actor.RequestAsync(client, new("op", TestOperationCommand)).WaitAsync(ct);
        TestAssert.True(accepted is { Ok: true, Outcome: CommandOutcomeKind.AcceptedPending, Agent: { Phase: "Operating", OperationActive: true } },
            "Operation transitions to active phase with OperationActive=true");
        var busy = await actor.RequestAsync(client, new("busy", TestOperationCommand)).WaitAsync(ct);
        TestAssert.Equal("OPERATION_IN_PROGRESS", busy.Error?.Code, "Exclusive operation rejects overlap");

        gate.TrySetResult();
        var done = await settled.Task.WaitAsync(ct);
        TestAssert.True(done.Agent is { Phase: "Detached", CleanupInProgress: false, OperationActive: false, SessionEpoch: 2 },
            "Completed operation returns to Detached with OperationActive=false and advances epoch");

        await actor.DisposeAsync();
        await actor.DisposeAsync();
    }

    private static async Task HeaderWireAndBounds()
    {
        var bytes = new byte[8];
        var header = new DuplexFrameHeader(ControlFrameKind.Push, DuplexControlProtocol.MaxPayloadBytes);
        header.Write(bytes);
        TestAssert.True(bytes.SequenceEqual(new byte[] { 0x4e, 0x58, 1, 3, 0, 0, 8, 0 }), "8-byte little-endian layout");
        TestAssert.Equal(header, DuplexFrameHeader.Parse(bytes), "Header roundtrip");
        async Task Reject(byte[] headerBytes) => await TestAssert.ThrowsAsync<InvalidDataException>(() =>
        {
            DuplexFrameHeader.Parse(headerBytes);
            return Task.CompletedTask;
        }, "Invalid frame header");

        await Reject(bytes[..7]);
        foreach (var index in new[] { 0, 2, 3 })
        {
            var bad = bytes.ToArray();
            bad[index] = 0xff;
            await Reject(bad);
        }
        foreach (var size in new[] { -1, 0, DuplexControlProtocol.MaxPayloadBytes + 1 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), size);
            await Reject(bytes);
        }
    }

    private static async Task DuplexRequestsCancellationAndCleanup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new TestOperationActor(token => Task.Delay(Timeout.Infinite, token), () => cleanup.Task.WaitAsync(ct));
        var pipeName = "asarnexus-v2-unit-" + Guid.NewGuid().ToString("N");
        var server = new ControlPipeServer(pipeName, actor).ServeAsync(ct);
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(ct);
            var first = await ReadFrame(client, ct);
            TestAssert.Equal(ControlFrameKind.Push, first.Kind, "Initial push precedes commands");
            await Send(ControlFrameKind.Request, new ControlRequest("op", TestOperationCommand), Json.ControlRequest);
            TestAssert.Equal(CommandOutcomeKind.AcceptedPending, (await ReadReply()).Outcome, "Operation only accepted");

            await using (var other = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await other.ConnectAsync(ct);
                await ReadFrame(other, ct);
                await other.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Cancel, new ControlCancel("op"), Json.ControlCancel), ct);
                var remoteCancel = await ReadFrame(other, ct);
                TestAssert.Equal("CANCEL_TARGET_NOT_ACTIVE", DuplexControlProtocol.Decode(remoteCancel.Payload, Json.ControlReply).Error?.Code,
                    "Cancellation belongs to its connection");
            }

            for (var i = 0; i < 20; ++i)
                await Send(ControlFrameKind.Request, new ControlRequest($"ping-{i}", ControlCommands.Ping), Json.ControlRequest);
            await Send(ControlFrameKind.Cancel, new ControlCancel("op"), Json.ControlCancel);
            await Send(ControlFrameKind.Request, new ControlRequest("blocked", TestOperationCommand), Json.ControlRequest);

            var replies = new Dictionary<string, ControlReply>();
            for (var i = 0; i < 22; ++i)
            {
                var reply = await ReadReply();
                replies.Add(reply.RequestId, reply);
            }
            for (var i = 0; i < 20; ++i)
                TestAssert.Equal(CommandOutcomeKind.Applied, replies[$"ping-{i}"].Outcome, "Concurrent reply");
            TestAssert.True(replies["op"] is { Outcome: CommandOutcomeKind.CancelAccepted, Agent.CleanupInProgress: true }, "Two-phase cancellation");
            TestAssert.Equal("CLEANUP_IN_PROGRESS", replies["blocked"].Error?.Code, "Exclusive operation is still reserved");

            await Send(ControlFrameKind.Request, new ControlRequest("shutdown", ControlCommands.Shutdown), Json.ControlRequest);
            cleanup.TrySetResult();
            ControlPush complete;
            while (true)
            {
                var next = await ReadFrame(client, ct);
                TestAssert.Equal(ControlFrameKind.Push, next.Kind, "Cleanup push precedes shutdown reply");
                complete = DuplexControlProtocol.Decode(next.Payload, Json.ControlPush);
                if (complete.EventKind == "CleanupCompleted")
                    break;
            }
            TestAssert.True(complete.Agent is { CleanupInProgress: false, Phase: "Detached", SessionEpoch: 2 }, "Cleanup confirmed in next epoch");
            TestAssert.True(await ReadReply() is { RequestId: "shutdown", Outcome: CommandOutcomeKind.Applied, Agent.Phase: "Stopped" }, "Shutdown reply flushed");
            await server.WaitAsync(ct);

            ValueTask Send<T>(ControlFrameKind kind, T dto, JsonTypeInfo<T> json) =>
                client.WriteAsync(DuplexControlProtocol.Encode(kind, dto, json), ct);

            async Task<ControlReply> ReadReply()
            {
                while (true)
                {
                    var current = await ReadFrame(client, ct);
                    if (current.Kind == ControlFrameKind.Reply)
                        return DuplexControlProtocol.Decode(current.Payload, Json.ControlReply);
                }
            }
        }
        finally
        {
            cleanup.TrySetResult();
            await timeout.CancelAsync();
            await server;
        }
    }

    private static async Task MalformedClientCannotStopDaemon()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        if (!OperatingSystem.IsWindows()) return;
        await using var actor = new ForgeAgentActor();
        var pipeName = $"asarnexus-v2-unit-{Guid.NewGuid():N}";
        var server = new ControlPipeServer(pipeName, actor).ServeAsync(ct);
        try
        {
            await using (var bad = await Connect())
            {
                await ReadFrame(bad, ct);
                await bad.WriteAsync(new byte[DuplexFrameHeader.Size], ct);
                try
                {
                    TestAssert.Equal(0, await bad.ReadAsync(new byte[1], ct), "Malformed peer disconnected");
                }
                catch (IOException) { /* Broken pipe is also a successful rejection. */ }
            }
            await using var healthy = await Connect();
            await ReadFrame(healthy, ct);
            await healthy.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Request,
                new ControlRequest("healthy", ControlCommands.Ping), Json.ControlRequest), ct);
            var answer = await ReadFrame(healthy, ct);
            TestAssert.Equal(ControlFrameKind.Reply, answer.Kind, "Second connection received its reply");
            TestAssert.True(DuplexControlProtocol.Decode(answer.Payload, Json.ControlReply).Ok, "Daemon remained healthy");
        }
        finally
        {
            await timeout.CancelAsync();
            await server;
        }

        async Task<NamedPipeClientStream> Connect()
        {
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await client.ConnectAsync(ct);
                return client;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }
    }

    private static async Task CleanupFailureKeepsOwnershipAndCanRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var attempts = 0;
        await using var actor = new TestOperationActor(token => Task.Delay(Timeout.Infinite, token), () =>
            ++attempts == 1 ? Task.FromException(new IOException("Fixture cleanup failure.")) : Task.CompletedTask);
        var client = Guid.NewGuid();
        var started = await actor.RequestAsync(client, new("operation", TestOperationCommand)).WaitAsync(ct);
        TestAssert.Equal(CommandOutcomeKind.AcceptedPending, started.Outcome, "Fixture operation accepted");
        var failed = await actor.RequestAsync(client, new("stop-first", ControlCommands.Shutdown)).WaitAsync(ct);
        TestAssert.True(failed is { Error.Code: "CLEANUP_FAILED", Agent.CleanupInProgress: true }, "Shutdown exposed cleanup failure");
        var blocked = await actor.RequestAsync(client, new("blocked", TestOperationCommand)).WaitAsync(ct);
        TestAssert.Equal("CLEANUP_IN_PROGRESS", blocked.Error?.Code, "Failed cleanup did not release exclusive operation");
        var retried = await actor.RequestAsync(client, new("stop-second", ControlCommands.Shutdown)).WaitAsync(ct);
        TestAssert.True(retried is { Outcome: CommandOutcomeKind.Applied, Agent: { Phase: "Stopped", SessionEpoch: 2 } },
            "Shutdown can retry and confirm cleanup");
    }

    private static async Task DropsStaleJobEvents()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new TestOperationActor(ct => completed.Task.WaitAsync(ct), () => Task.CompletedTask);
        var client = Guid.NewGuid();
        try
        {
            var reply = await actor.RequestAsync(client, new("op", TestOperationCommand));
            var current = reply.Agent!;
            var wrong = new[]
            {
                new ControlActor.JobStamp(current.InstanceId, current.SessionEpoch - 1, 1),
                new ControlActor.JobStamp(current.InstanceId, current.SessionEpoch, 999),
                new ControlActor.JobStamp("retired-instance", current.SessionEpoch, 1),
            };
            await Task.WhenAll(wrong.Select(stamp =>
                actor.ReportJobEventAsync(new(stamp, false, new("STALE", "Must be discarded."))).AsTask()));
            var barrier = await actor.RequestAsync(client, new("barrier", ControlCommands.QueryStatus)).WaitAsync(timeout.Token);
            TestAssert.Equal(3L, actor.DiscardedJobEvents, "Discarded all mismatched stamps");
            TestAssert.Equal(current, barrier.Agent, "Stale work did not mutate the published snapshot");
        }
        finally { completed.TrySetResult(); }
    }

    private static async Task LateCancelSharesInProgressCleanup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken workToken = default;
        await using var actor = new TestOperationActor(ct =>
        {
            workToken = ct;
            return Task.FromException(new IOException("Fixture operation fails before cancellation."));
        }, () =>
        {
            cleaning.SetResult();
            return release.Task.WaitAsync(timeout.Token);
        }, cleanUpOnFailure: true);
        var connection = Guid.NewGuid();
        try
        {
            _ = await actor.RequestAsync(connection, new("op", TestOperationCommand)).WaitAsync(timeout.Token);
            await cleaning.Task.WaitAsync(timeout.Token);
            var cancel = await actor.CancelAsync(connection, new("op")).WaitAsync(timeout.Token);
            TestAssert.Equal(CommandOutcomeKind.CancelAccepted, cancel.Outcome, "Late cancel joins cleanup already in progress.");
            TestAssert.True(!workToken.IsCancellationRequested, "Late cancel does not schedule callbacks after cleanup begins.");
        }
        finally { release.TrySetResult(); }
        var stopped = await actor.RequestAsync(connection, new("stop", ControlCommands.Shutdown)).WaitAsync(timeout.Token);
        TestAssert.Equal(CommandOutcomeKind.Applied, stopped.Outcome, "Shutdown observes the existing cleanup.");
    }

    private static void BootstrapGrantRequiresVerifiedIdentityAndIsSingleUse()
    {
        // These are fixture identities. The native liveness provider is staged with the Forge integration.
        var registered = new ForgeProcessIdentity(120, 1234, 456);
        var restarted = new ForgeProcessIdentity(240, 5678, 456);
        var swappedAccount = new ForgeProcessIdentity(241, 5679, 789);
        var grant = new LocalBootstrapGrant();
        var secret = LocalBootstrapSecret.Parse(grant.ExportForLocalControl())!;
        var conn1 = Guid.NewGuid();
        var conn2 = Guid.NewGuid();
        var udp = new EndpointTarget("frp.example.com", 13432);
        var localDs = new EndpointTarget("127.0.0.1", 1343);

        // An invitation redemption (even over 127.0.0.1) has no path into the local grant.
        TestAssert.Equal(new CoopPeerRoute(PeerOriginKind.AuthenticatedRemotePeer, udp),
            CoopPeerRoute.ForAuthenticatedInvite(udp), "A loopback tunnel still receives the advertised UDP endpoint");

        var stagedRejected = false;
        try { _ = new CoopPeerRoute(PeerOriginKind.LocalControlStaged, localDs); }
        catch (ArgumentException) { stagedRejected = true; }
        TestAssert.True(stagedRejected, "Staged local connections cannot issue a peer handoff route");

        TestAssert.True(grant.TryBindLiveProcess(conn1, registered, registered, true, localDs) is null, "Cannot bind live process before stage redemption");
        TestAssert.True(!grant.TryTransferLoopbackConnection(conn2, true), "Cannot transfer loopback connection before stage redemption");
        TestAssert.True(!grant.TryRedeemStage(secret, conn1, false), "Stage redemption requires loopback");
        TestAssert.True(!grant.TryRedeemStage(secret, Guid.Empty, true), "Stage redemption requires a non-empty connection");
        TestAssert.True(grant.TryRedeemStage(secret, conn1, true), "Stage redemption succeeds without Forge running");
        TestAssert.True(!grant.TryRedeemStage(secret, conn1, true), "Stage secret replay rejected on same connection");
        TestAssert.True(!grant.TryRedeemStage(secret, conn2, true), "Stage secret replay rejected on another connection");

        TestAssert.True(grant.TryBindLiveProcess(conn2, registered, registered, true, localDs) is null, "Different connection cannot elevate");
        TestAssert.True(grant.TryBindLiveProcess(conn1, new ForgeProcessIdentity(0, 1234, 456), new ForgeProcessIdentity(0, 1234, 456), true, localDs) is null, "Invalid Forge identity rejected");
        TestAssert.True(grant.TryBindLiveProcess(conn1, registered, null, true, localDs) is null, "Caller-reported identity is insufficient");
        TestAssert.True(grant.TryBindLiveProcess(conn1, registered, registered with { CreationFileTime = 1235 }, true, localDs) is null, "PID reuse rejected");
        TestAssert.True(grant.TryBindLiveProcess(conn1, registered, registered, false, localDs) is null, "Live binding requires loopback");
        TestAssert.Equal(new CoopPeerRoute(PeerOriginKind.VerifiedLocalProcess, localDs),
            grant.TryBindLiveProcess(conn1, registered, registered, true, localDs), "Verified bootstrap receives actual local endpoint");

        TestAssert.Equal(new CoopPeerRoute(PeerOriginKind.VerifiedLocalProcess, localDs),
            grant.TryBindLiveProcess(conn1, restarted, restarted, true, localDs), "Same-XUID Forge restart rebinds on anchored connection");
        TestAssert.True(grant.TryBindLiveProcess(conn1, swappedAccount, swappedAccount, true, localDs) is null,
            "Different XUID swap rejected on anchored connection");

        TestAssert.True(!grant.TryTransferLoopbackConnection(conn2, false), "Loopback transfer rejects non-loopback connection");
        TestAssert.True(!grant.TryTransferLoopbackConnection(Guid.Empty, true), "Loopback transfer rejects empty connection");
        TestAssert.True(grant.TryTransferLoopbackConnection(conn2, true), "Loopback transfer updates anchored connection on rebind");
        TestAssert.True(grant.TryBindLiveProcess(conn1, restarted, restarted, true, localDs) is null, "Previous connection loses elevation after transfer");
        TestAssert.Equal(new CoopPeerRoute(PeerOriginKind.VerifiedLocalProcess, localDs),
            grant.TryBindLiveProcess(conn2, restarted, restarted, true, localDs), "Transferred loopback connection elevates matching XUID");
        TestAssert.True(grant.TryBindLiveProcess(conn2, swappedAccount, swappedAccount, true, localDs) is null,
            "Transferred loopback connection preserves leader XUID lock");
    }

    private static async Task ShutdownClientDisconnectStillStopsServer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new TestOperationActor(
            token => Task.Delay(Timeout.Infinite, token),
            async () =>
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task.WaitAsync(ct).ConfigureAwait(false);
            });
        var pipeName = "asarnexus-v2-shutdown-disc-" + Guid.NewGuid().ToString("N");
        var server = new ControlPipeServer(pipeName, actor).ServeAsync(ct);
        try
        {
            await using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await client.ConnectAsync(ct);
                _ = await ReadFrame(client, ct);
                await client.WriteAsync(DuplexControlProtocol.Encode(
                    ControlFrameKind.Request, new ControlRequest("op", TestOperationCommand), Json.ControlRequest), ct);
                while (true)
                {
                    var frame = await ReadFrame(client, ct);
                    if (frame.Kind == ControlFrameKind.Reply)
                        break;
                }

                await client.WriteAsync(DuplexControlProtocol.Encode(
                    ControlFrameKind.Request, new ControlRequest("shutdown", ControlCommands.Shutdown), Json.ControlRequest), ct);
                await client.FlushAsync(ct);
                await cleanupStarted.Task.WaitAsync(ct);
            }

            // Client has disconnected while Shutdown cleanup is still running; releasing cleanup must still stop ServeAsync.
            releaseCleanup.TrySetResult();
            await server.WaitAsync(ct);
            TestAssert.Equal("Stopped", actor.Snapshot.Agent?.Phase, "Actor finished transitioning to Stopped");
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await timeout.CancelAsync();
            try { await server; } catch { }
        }
    }

    private static async Task PushBurstDoesNotAbortPipeOrDropReplies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await using var actor = new TestBurstActor();
        var pipeName = "asarnexus-v2-push-burst-" + Guid.NewGuid().ToString("N");
        var server = new ControlPipeServer(pipeName, actor).ServeAsync(ct);
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(ct);
            var first = await ReadFrame(client, ct);
            TestAssert.Equal(ControlFrameKind.Push, first.Kind, "Initial push precedes burst");

            // Emit 200 snapshots (well past the 64-slot push channel) before the client reads anything.
            var burstDone = await actor.RequestAsync(Guid.NewGuid(), new("burst", "burst-200")).WaitAsync(ct);
            TestAssert.True(burstDone.Ok, "Burst command applied on actor");

            for (var i = 0; i < 5; i++)
            {
                await client.WriteAsync(DuplexControlProtocol.Encode(
                    ControlFrameKind.Request, new ControlRequest($"ping-{i}", ControlCommands.Ping), Json.ControlRequest), ct);
            }
            await client.FlushAsync(ct);

            var received = new HashSet<string>(StringComparer.Ordinal);
            while (received.Count < 5)
            {
                var frame = await ReadFrame(client, ct);
                if (frame.Kind == ControlFrameKind.Reply)
                {
                    var reply = DuplexControlProtocol.Decode(frame.Payload, Json.ControlReply);
                    TestAssert.True(reply.Ok && reply.Outcome == CommandOutcomeKind.Applied, $"Reply '{reply.RequestId}' applied");
                    received.Add(reply.RequestId);
                }
            }

            TestAssert.Equal(5, received.Count, "All 5 replies delivered intact despite 200-push burst");
        }
        finally
        {
            await timeout.CancelAsync();
            await server;
        }
    }

    private static async Task UnhandledCommandExceptionIsolatesActorLoop()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await using var actor = new FaultingCommandActor();
        var conn = Guid.NewGuid();

        var failed = await actor.RequestAsync(conn, new("boom-1", "boom")).WaitAsync(ct);
        TestAssert.True(!failed.Ok && failed.Outcome == CommandOutcomeKind.Failed &&
            failed.Error is { Code: "ACTOR_INTERNAL_ERROR", Message: "simulated-boom" },
            $"Unhandled command exception must reply ACTOR_INTERNAL_ERROR (got ok={failed.Ok}, code={failed.Error?.Code}).");

        var ping = await actor.RequestAsync(conn, new("ping-after-boom", ControlCommands.Ping)).WaitAsync(ct);
        TestAssert.True(ping is { Ok: true, Outcome: CommandOutcomeKind.Applied },
            "Actor loop must stay alive and serve subsequent commands after an unhandled command exception.");

        await actor.DisposeAsync().AsTask().WaitAsync(ct);
    }

    private static async Task<(ControlFrameKind Kind, byte[] Payload)> ReadFrame(Stream stream, CancellationToken ct)
    {
        var bytes = new byte[DuplexFrameHeader.Size];
        await stream.ReadExactlyAsync(bytes, ct);
        var header = DuplexFrameHeader.Parse(bytes);
        var payload = new byte[header.PayloadLength];
        await stream.ReadExactlyAsync(payload, ct);
        return (header.Kind, payload);
    }

    private static async Task VerifiedProcessExitRefreshesInFlightShutdownCleanup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var staleCleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishStaleCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshedCleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRefreshedCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new ShutdownExitRaceActor(async () =>
        {
            staleCleanupStarted.SetResult();
            await finishStaleCleanup.Task.WaitAsync(timeout.Token);
            throw new InvalidOperationException("The old guarded cleanup could not run.");
        }, async () =>
        {
            refreshedCleanupStarted.SetResult();
            await finishRefreshedCleanup.Task.WaitAsync(timeout.Token);
        });
        try
        {
            var owner = Guid.NewGuid();
            var shutdown = actor.RequestAsync(owner, new ControlRequest("shutdown-in-flight", ControlCommands.Shutdown));
            await staleCleanupStarted.Task.WaitAsync(timeout.Token);
            var exited = await actor.RequestAsync(owner, new ControlRequest("exit-observed", "test-process-exit")).WaitAsync(timeout.Token);
            TestAssert.True(exited.Ok, "The actor observed exit before receiving the first cleanup result.");
            finishStaleCleanup.SetResult();
            await refreshedCleanupStarted.Task.WaitAsync(timeout.Token);
            TestAssert.True(!shutdown.IsCompleted && actor.Snapshot.Agent?.CleanupInProgress == true,
                "Exit alone cannot release the shutdown slot before the refreshed cleanup drains.");
            finishRefreshedCleanup.SetResult();
            var stopped = await shutdown.WaitAsync(timeout.Token);
            TestAssert.True(stopped is { Ok: true, Agent.Phase: "Stopped" },
                "The original shutdown request completes after the refreshed cleanup.");
        }
        finally
        {
            finishStaleCleanup.TrySetResult();
            finishRefreshedCleanup.TrySetResult();
        }
    }

    private sealed class ShutdownExitRaceActor(Func<Task> guardedCleanup, Func<Task> cleanupAfterExit)
        : ControlActor(DaemonRole.Agent)
    {
        private bool processExited;
        private bool cleanupNeeded = true;

        protected override Func<Task>? CreateShutdownCleanup() =>
            cleanupNeeded ? (processExited ? cleanupAfterExit : guardedCleanup) : null;

        protected override ControlReply HandleCommand(Guid connection, ControlRequest request)
        {
            if (request.Command != "test-process-exit")
                return base.HandleCommand(connection, request);

            processExited = true;
            RetryCleanupAfterProcessExit();
            return Reply(request.RequestId, CommandOutcomeKind.Applied);
        }

        protected override void OnCleanupCompleted(bool shutdownCleanup)
        {
            if (shutdownCleanup)
                cleanupNeeded = false;
        }
    }

    private sealed class TestOperationActor(Func<CancellationToken, Task> work, Func<Task> cleanup, bool cleanUpOnFailure = false)
        : ControlActor(DaemonRole.Agent)
    {
        protected override ControlReply HandleCommand(Guid connection, ControlRequest request) =>
            request.Command == TestOperationCommand
                ? StartOperation(connection, request.RequestId, "Operating", async (_, ct) =>
                {
                    await work(ct).ConfigureAwait(false);
                    return null;
                }, cleanup, cleanUpOnFailure)
                : base.HandleCommand(connection, request);
    }

    private sealed class TestBurstActor : ControlActor
    {
        public TestBurstActor() : base(DaemonRole.Agent) { }

        protected override ControlReply HandleCommand(Guid connection, ControlRequest request)
        {
            if (request.Command != "burst-200")
                return base.HandleCommand(connection, request);

            for (var i = 0; i < 200; i++)
                Publish("OperationProgress", "burst", (i + 1) / 200.0, request.RequestId);

            return Reply(request.RequestId, CommandOutcomeKind.Applied);
        }
    }

    private sealed class FaultingCommandActor : ControlActor
    {
        public FaultingCommandActor() : base(DaemonRole.Agent) { }

        protected override ControlReply HandleCommand(Guid connection, ControlRequest request) =>
            request.Command == "boom"
                ? throw new InvalidOperationException("simulated-boom")
                : base.HandleCommand(connection, request);
    }
}
