namespace AsarNexus.Probe.Core.Host;

/// <summary>
/// Per-seat serialized, cross-seat bounded-concurrency scheduler for Host co-op TMS I/O (4P-P0-1).
/// All <see cref="Enqueue"/> and <see cref="BeginTeardown"/> calls run on <see cref="RoomAuthorityActor"/>'s
/// single-writer mailbox, guaranteeing strict FIFO order per seat while preventing a slow peer's 16 MiB
/// transfer from head-of-line blocking other seats.
/// </summary>
internal sealed class SeatTmsScheduler
{
    public const int DefaultMaxConcurrentSeats = SeatLedger.MaxSeats;

    private readonly Dictionary<ulong, Task> seatChains = new();
    private readonly SemaphoreSlim concurrencyGate;
    private readonly int maxConcurrentSeats;
    private CancellationTokenSource? cts = new();
    private Task drainTask = Task.CompletedTask;
    private int tearingDown;
    private int activeCount;
    private int maxObservedConcurrency;

    internal SeatTmsScheduler(int maxConcurrentSeats = DefaultMaxConcurrentSeats)
    {
        if (maxConcurrentSeats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentSeats), maxConcurrentSeats, "Concurrency limit must be >= 1.");
        }

        this.maxConcurrentSeats = maxConcurrentSeats;
        concurrencyGate = new SemaphoreSlim(maxConcurrentSeats, maxConcurrentSeats);
    }

    internal int MaxConcurrentSeats => maxConcurrentSeats;
    internal int MaxObservedConcurrency => Volatile.Read(ref maxObservedConcurrency);

    internal void Enqueue(ulong seatXuid, Func<CancellationToken, Task> work)
    {
        var currentCts = cts;
        if (currentCts is null || Volatile.Read(ref tearingDown) != 0)
        {
            return;
        }

        var token = currentCts.Token;
        var prior = seatChains.TryGetValue(seatXuid, out var existing) ? existing : Task.CompletedTask;
        seatChains[seatXuid] = Task.Run(() => RunSeatWorkAsync(prior, work, token));
    }

    internal Task BeginTeardown()
    {
        if (Interlocked.Exchange(ref tearingDown, 1) != 0)
        {
            return drainTask;
        }

        var currentCts = cts;
        cts = null;
        var cancellation = currentCts?.CancelAsync() ?? Task.CompletedTask;
        var pending = Task.WhenAll(seatChains.Values.Append(cancellation));
        seatChains.Clear();
        drainTask = DisposeAfterDrainAsync(pending, currentCts, concurrencyGate);
        return drainTask;
    }

    private async Task RunSeatWorkAsync(Task prior, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        try { await prior.ConfigureAwait(false); }
        catch { }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        var acquired = false;
        try
        {
            await concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            var concurrent = Interlocked.Increment(ref activeCount);
            RecordPeakConcurrency(concurrent);
            try
            {
                await work(ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref activeCount);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
        }
        finally
        {
            if (acquired)
            {
                try { concurrencyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void RecordPeakConcurrency(int observed)
    {
        while (true)
        {
            var current = Volatile.Read(ref maxObservedConcurrency);
            if (observed <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref maxObservedConcurrency, observed, current) == current)
            {
                return;
            }
        }
    }

    private static async Task DisposeAfterDrainAsync(Task pending, CancellationTokenSource? cts, SemaphoreSlim gate)
    {
        try { await pending.ConfigureAwait(false); }
        catch { }
        finally
        {
            cts?.Dispose();
            gate.Dispose();
        }
    }
}
