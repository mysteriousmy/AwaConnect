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
    private readonly TaskCompletionSource<RelayTransport> guest = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private void CancelWaitingGuest()
    {
        // Either stop before the initiator borrows this request, or leave
        // release to the initiator after both copy loops have unwound.
        if (Interlocked.CompareExchange(ref connected, -1, 0) == 0)
            finished.TrySetResult();
    }

    public async Task AttachAsync(bool initiator, RelayTransport transport, CancellationToken closed)
    {
        using var registration = closed.Register(Stop);
        var token = lifetime.Token;
        try
        {
            if (!initiator)
            {
                using var waiting = token.Register(static state => ((RelayPair)state!).CancelWaitingGuest(), this);
                guest.TrySetResult(transport);
                await finished.Task;
                return;
            }
            var other = await guest.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            if (Interlocked.CompareExchange(ref connected, 1, 0) != 0) return;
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
            if (initiator) finished.TrySetResult();
            Stop();
        }
    }

    private async Task CopyAsync(RelayTransport source, RelayTransport destination, CancellationToken token)
    {
        var reader = source.Input;
        var writer = destination.Output;
        byte[]? buffer = null;
        try
        {
            while (true)
            {
                ReadOnlySequence<byte> block;
                if (reader != null)
                {
                    var read = await reader.ReadAsync(token);
                    block = read.Buffer;
                    if (read.IsCanceled || block.IsEmpty)
                    {
                        reader.AdvanceTo(block.Start);
                        if (read.IsCanceled || read.IsCompleted) return;
                        continue;
                    }
                    if (block.Length > budget.BlockSize) block = block.Slice(0, budget.BlockSize);
                }
                else
                {
                    buffer ??= ArrayPool<byte>.Shared.Rent(budget.BlockSize);
                    int n = await source.ReadAsync(buffer.AsMemory(0, budget.BlockSize), token);
                    if (n == 0) return;
                    block = new(buffer.AsMemory(0, n));
                }
                try
                {
                    int count = (int)block.Length;
                    if (Interlocked.Add(ref bytes, count) > budget.SessionBytes) { Stop(); return; }
                    await budget.WaitAsync(count, token);
                    if (writer != null)
                    {
                        // One flush per bounded block, even across multiple
                        // request segments. Keep backpressure on the sender.
                        foreach (var segment in block) writer.Write(segment.Span);
                        var result = await writer.FlushAsync(token);
                        if (result.IsCanceled || result.IsCompleted) return;
                    }
                    else
                    {
                        var payload = block.First;
                        if (!block.IsSingleSegment)
                        {
                            buffer ??= ArrayPool<byte>.Shared.Rent(budget.BlockSize);
                            block.CopyTo(buffer);
                            payload = buffer.AsMemory(0, count);
                        }
                        await destination.WriteAsync(payload, token);
                        await destination.FlushAsync(token);
                    }
                    Interlocked.Add(ref delivered, count);
                    meter?.Add(count);
                }
                finally { reader?.AdvanceTo(block.End); }
            }
        }
        finally { if (buffer != null) ArrayPool<byte>.Shared.Return(buffer); }
    }
}
