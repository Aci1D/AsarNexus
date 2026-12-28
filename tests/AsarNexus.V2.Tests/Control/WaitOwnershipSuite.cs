using System.IO.Pipes;
using AsarNexus.Contracts.Control;
using AsarNexus.Launcher.Client;
using AsarNexus.Probe.Core.Control;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.V2.Tests.Control;

internal static class WaitOwnershipSuite
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    internal static void Register(TestRegistry registry)
    {
        registry.Add("WaitOwnership", nameof(SharedCancelEnqueue), SharedCancelEnqueue);
        registry.Add("WaitOwnership", nameof(FaultedReaderSettlesRequests), FaultedReaderSettlesRequests);
        registry.Add("WaitOwnership", nameof(ShutdownWithBlockedWrite), ShutdownWithBlockedWrite);
        registry.Add("WaitOwnership", nameof(ObserverFailureDuringDispatch), ObserverFailureDuringDispatch);
        registry.Add("WaitOwnership", nameof(SeatIoLeavesMailboxFree), SeatIoLeavesMailboxFree);
        registry.Add("WaitOwnership", nameof(TaskSlotDrainsCallback), TaskSlotDrainsCallback);
        registry.Add("WaitOwnership", nameof(PhysicalCloseCancelsRead), PhysicalCloseCancelsRead);
        registry.Add("WaitOwnership", nameof(SuspendedInstallBoundaries), SuspendedInstallBoundaries);
    }

    private static async Task SharedCancelEnqueue()
    {
        using var pipe = new NamedPipeClientStream(".", Guid.NewGuid().ToString("N"), PipeDirection.InOut);
        var connection = new DuplexControlConnection(pipe);
        using var fill = new CancellationTokenSource();
        var queued = Enumerable.Range(0, 64).Select(i =>
            connection.SendAsync(new($"fill-{i}", ControlCommands.Ping), fill.Token)).ToArray();
        try
        {
            for (var attempt = 0; attempt < 2; ++attempt)
            {
                using var owner = new CancellationTokenSource();
                var first = connection.CancelAsync("same", owner.Token);
                var follower = connection.CancelAsync("same", CancellationToken.None);
                TestAssert.True(!first.IsCompleted && !follower.IsCompleted, "Both wait while the writer is full.");
                owner.Cancel();
                await TestAssert.ThrowsAsync<OperationCanceledException>(() => first, "Producer cancellation");
                await TestAssert.ThrowsAsync<OperationCanceledException>(() => follower.WaitAsync(Budget),
                    "Joined caller receives the failed enqueue, including after retry.");
            }
        }
        finally
        {
            fill.Cancel();
            await TestAssert.ThrowsAsync<OperationCanceledException>(() => Task.WhenAll(queued), "Release fixture waiters");
        }
    }

    private static async Task FaultedReaderSettlesRequests()
    {
        using var timeout = new CancellationTokenSource(Budget);
        var ct = timeout.Token;
        var name = Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(ct);
        await client.ConnectAsync(ct);
        await accept;
        var connection = new DuplexControlConnection(client);
        var pending = connection.SendAsync(new("pending", ControlCommands.Ping), CancellationToken.None);
        var pumps = connection.RunAsync(_ => throw new InvalidOperationException("fixture observer"), _ => { });
        var push = new ControlPush("Snapshot", "fixture", 1);
        await server.WriteAsync(DuplexControlProtocol.Encode(ControlFrameKind.Push, push, ControlJsonContext.Default.ControlPush), ct);
        await TestAssert.ThrowsAsync<InvalidOperationException>(() => pumps.WaitAsync(ct), "Observer fault propagates");
        await TestAssert.ThrowsAsync<IOException>(() => pending.WaitAsync(ct), "Outstanding command must settle");
    }

    private static async Task ShutdownWithBlockedWrite()
    {
        await using var actor = new WorkActor();
        using var stopping = new CancellationTokenSource();
        var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request,
            new ControlRequest("stop", ControlCommands.Shutdown), ControlJsonContext.Default.ControlRequest);
        using var stream = new StalledStream(frame, blockWrites: true);
        var connection = new ControlPipeServer("fixture", actor).ServeConnectionAsync(stream, stopping);
        try
        {
            await connection.WaitAsync(Budget);
            TestAssert.True(stopping.IsCancellationRequested && actor.Snapshot.Agent?.Phase == "Stopped",
                "A stalled final write must not hold an already stopped daemon.");
        }
        finally { await stopping.CancelAsync(); }
    }

    private static async Task ObserverFailureDuringDispatch()
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actor = new WorkActor();
        actor.SnapshotChanged += push =>
        {
            if (push.EventKind == "OperationAccepted") throw new InvalidOperationException("fixture observer");
        };
        actor.SnapshotChanged += push => { if (push.EventKind == "OperationApplied") settled.TrySetResult(); };
        try
        {
            var reply = await actor.RequestAsync(Guid.NewGuid(), new("op", "work")).WaitAsync(Budget);
            TestAssert.Equal(CommandOutcomeKind.AcceptedPending, reply.Outcome, "Observer must not prevent dispatch.");
            await settled.Task.WaitAsync(Budget);
        }
        finally { await actor.DisposeAsync().AsTask().WaitAsync(Budget); }
    }

    private sealed class WorkActor() : ControlActor(DaemonRole.Agent)
    {
        protected override ControlReply HandleCommand(Guid owner, ControlRequest request) =>
            StartOperation(owner, request.RequestId, "Working", _ => Task.CompletedTask, () => Task.CompletedTask);
    }

    private static async Task SeatIoLeavesMailboxFree()
    {
        using var budget = new CancellationTokenSource(Budget);
        using var releaseIo = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new SeatTmsScheduler(1);
        var enqueue = Task.Run(() => scheduler.Enqueue(1, async ct =>
        {
            using var registration = ct.Register(() =>
            {
                callback.TrySetResult();
                releaseCallback.Wait(budget.Token);
            });
            entered.TrySetResult();
            releaseIo.Wait(budget.Token);
            await Task.Delay(Timeout.Infinite, ct);
        }));
        try
        {
            await entered.Task.WaitAsync(budget.Token);
            await enqueue.WaitAsync(budget.Token);
            var drain = scheduler.BeginTeardown();
            await callback.Task.WaitAsync(budget.Token);
            TestAssert.True(!drain.IsCompleted, "Teardown must track the running work.");
        }
        finally
        {
            releaseCallback.Set();
            releaseIo.Set();
            await enqueue;
            await scheduler.BeginTeardown().WaitAsync(Budget);
        }
    }

    private static async Task TaskSlotDrainsCallback()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = new CancellableTaskSlot();
        slot.Start(token =>
        {
            token.Register(() => { entered.TrySetResult(); gate.Wait(Budget); });
            return Task.CompletedTask;
        });
        var drain = slot.Cancel();
        try
        {
            await entered.Task.WaitAsync(Budget);
            TestAssert.True(!drain.IsCompleted, "Cancel must return while a callback is still running.");
        }
        finally { gate.Set(); }
        await drain.WaitAsync(Budget);
    }

    private static async Task PhysicalCloseCancelsRead()
    {
        using var stream = new StalledStream([], blockWrites: false);
        var releaseCount = 0;
        var probe = new ForgeProbeTransport(stream, _ => (nint)123, _ => releaseCount++,
            _ => Task.FromResult(false), () => false);
        using var fixture = new SafeFileHandle(0, ownsHandle: false);
        var request = probe.ExchangeAsync(new(7), Budget, CancellationToken.None, fixture);
        await stream.ReadStalled.Task.WaitAsync(Budget);
        var firstClose = probe.DisposeAsync().AsTask();
        var secondClose = probe.DisposeAsync().AsTask();
        await Task.WhenAll(firstClose, secondClose).WaitAsync(Budget);
        await TestAssert.ThrowsAsync<ObjectDisposedException>(() => request, "Physical close wakes the transaction");
        TestAssert.True(releaseCount == 0 && probe.PendingHandleCount == 1,
            "An unacknowledged handle stays with the live peer.");
    }

    private sealed class StalledStream(byte[] input, bool blockWrites) : MemoryStream(input)
    {
        internal TaskCompletionSource ReadStalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, ct);
            ReadStalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            blockWrites ? new(Task.Delay(Timeout.Infinite, ct)) : ValueTask.CompletedTask;
    }

    private static void SuspendedInstallBoundaries()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AsarNexus.slnx"))) root = root.Parent;
        var native = Path.Combine(root!.FullName, "native", "forge_probe");
        var install = File.ReadAllText(Path.Combine(native, "campaign", "CampaignPatchTransaction.cpp"));
        var suspend = install.IndexOf("= suspendSiblingThreads(", StringComparison.Ordinal);
        var resume = install.IndexOf("ResumeThread(thread)", suspend, StringComparison.Ordinal);
        TestAssert.True(suspend >= 0 && resume > suspend, "Locate physical installation interval.");
        foreach (var call in new[] { "asar::CommitAiDialogue(", "asar::MarkFreeTypeRasterGuardCommitted(" })
            TestAssert.True(install.IndexOf(call, StringComparison.Ordinal) > resume,
                $"{call} takes a process lock and must run after resumption.");
        TestAssert.True(!install[suspend..resume].Contains("rollbackPreparedAdapters("),
            "Failure restores physical writes before resumption and disposes adapters after it.");
    }
}
