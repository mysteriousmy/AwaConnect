using System.Buffers;
using System.Threading.RateLimiting;

namespace AwaConnect.Server;

// One shared bucket accounts for both relay directions and every session.
// A blocked writer holds at most one bounded read, independent of the sender.
// Control, enrollment and revocation never acquire data-plane tokens.
internal sealed class RelayBudget : IDisposable
{
    private readonly TokenBucketRateLimiter? bucket;
    public int BlockSize { get; } = 64 * 1024;
    public long SessionBytes { get; }

    public RelayBudget(Instance config)
    {
        SessionBytes = config.RelayBytes;
        if (config.RelayMbps == 0) return;
        const int intervalMs = 10;
        int quantum = checked(config.RelayMbps * (125_000 * intervalMs / 1_000));
        BlockSize = Math.Min(quantum, BlockSize);
        bucket = new(new TokenBucketRateLimiterOptions
        {
            TokensPerPeriod = quantum,
            TokenLimit = checked(2 * quantum),
            AutoReplenishment = true,
            ReplenishmentPeriod = TimeSpan.FromMilliseconds(intervalMs),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = checked(config.MaxRelays * 2 * BlockSize)
        });
    }

    public ValueTask WaitAsync(int count, CancellationToken token) =>
        bucket == null ? ValueTask.CompletedTask : AcquireAsync(count, token);

    private async ValueTask AcquireAsync(int count, CancellationToken token)
    {
        using var lease = await bucket!.AcquireAsync(count, token);
        if (!lease.IsAcquired) throw new IOException("Relay capacity reached");
    }

    public void Dispose() => bucket?.Dispose();
}

// The relay has no device private keys. It forwards the inner TLS records verbatim.
// One authenticated HTTP upgrade per side, no supplied target address, no unbounded queue.
internal sealed class RelayPair(RelayBudget budget, RelayMeter? meter = null)
{
    private readonly long attachDeadline = Environment.TickCount64 + 10_000;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<Stream> guest = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int participants;
    private int connected;
    private long bytes;
    private long delivered;
    public long Delivered => Interlocked.Read(ref delivered);
    // Separate from the protocol session ID. The latter never enters a browser.
    public string Reference { get; } = Guid.NewGuid().ToString("N");
    public bool Connected => Volatile.Read(ref connected) == 1;
    public bool TimedOut => Environment.TickCount64 >= attachDeadline && !Connected;
    public bool Stopped => lifetime.IsCancellationRequested;

    public bool Reserve(bool initiator)
    {
        var mask = initiator ? 1 : 2;
        return !Stopped && !TimedOut && (Interlocked.Or(ref participants, mask) & mask) == 0;
    }

    public void Stop() => lifetime.Cancel();

    public async Task AttachAsync(bool initiator, Stream transport, CancellationToken closed)
    {
        using var registration = closed.Register(Stop);
        var token = lifetime.Token;
        try
        {
            if (!initiator)
            {
                guest.TrySetResult(transport);
                await finished.Task.WaitAsync(token);
                return;
            }
            var other = await guest.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            Volatile.Write(ref connected, 1);
            var forward = CopyAsync(transport, other, token);
            var reverse = CopyAsync(other, transport, token);
            await Task.WhenAny(forward, reverse);
            // A TLS close_notify is part of the forwarded payload. An outer EOF
            // only occurs after a normal inner bidirectional shutdown or failure.
            lifetime.CancelAfter(TimeSpan.FromSeconds(2));
            await Task.WhenAll(forward, reverse);
        }
        finally
        {
            finished.TrySetResult();
            Stop();
        }
    }

    private async Task CopyAsync(Stream source, Stream destination, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(budget.BlockSize);
        try
        {
            while (true)
            {
                int count = await source.ReadAsync(buffer.AsMemory(0, budget.BlockSize), token);
                if (count == 0) return;
                if (Interlocked.Add(ref bytes, count) > budget.SessionBytes) { Stop(); return; }
                await budget.WaitAsync(count, token);
                await destination.WriteAsync(buffer.AsMemory(0, count), token);
                await destination.FlushAsync(token);
                Interlocked.Add(ref delivered, count);
                meter?.Add(count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
