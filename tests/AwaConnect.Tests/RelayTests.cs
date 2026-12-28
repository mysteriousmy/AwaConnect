using System.IO.Pipelines;
using AwaConnect.Server;
using Xunit;

namespace AwaConnect.Tests;

public sealed class RelayTests
{
    private static readonly Instance Config = new("https://127.0.0.1:7443","127.0.0.1",7443,true,120);

    [Fact]
    public async Task AnAbandonedGuestReleasesTheRequestWithoutWaitingForAnInitiator()
    {
        using var closed = new CancellationTokenSource();
        using var budget = new RelayBudget(Config);
        var pair = new RelayPair(budget);
        var guest = pair.AttachAsync(false,new RelayTransport(Stream.Null),closed.Token);
        closed.Cancel();
        await guest.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(pair.Stopped);
        Assert.False(pair.Connected);
        Assert.False(pair.Reserve(true));
    }

    [Fact]
    public async Task ForwardSegmentedPipesInBothDirectionsWithExactAccounting()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var budget = new RelayBudget(Config with { RelayMbps = 80 });
        var meter = new RelayMeter();
        var pair = new RelayPair(budget,meter);
        var a = new Pipe();
        var b = new Pipe();
        var toA = new Pipe();
        var toB = new Pipe();
        var guest = pair.AttachAsync(false,new RelayTransport(b.Reader,toB.Writer),deadline.Token);
        var host = pair.AttachAsync(true,new RelayTransport(a.Reader,toA.Writer),deadline.Token);
        async Task Transfer(Pipe input, Pipe output, int size)
        {
            byte[] sent = new byte[size], received = new byte[size];
            Random.Shared.NextBytes(sent);
            for (int i=0;i<size;i+=4091)
            {
                int count = Math.Min(size-i,4091);
                sent.AsSpan(i,count).CopyTo(input.Writer.GetSpan(count));
                input.Writer.Advance(count);
            }
            var read = output.Reader.AsStream(leaveOpen:true).ReadExactlyAsync(received,deadline.Token);
            await input.Writer.FlushAsync(deadline.Token);
            await input.Writer.CompleteAsync();
            await read;
            Assert.Equal(sent,received);
        }
        await Task.WhenAll(Transfer(a,toB,158_991),Transfer(b,toA,85_041),guest,host);
        Assert.Equal(244_032,pair.Delivered);
        Assert.Equal(pair.Delivered,meter.Total);
        foreach (var pipe in new[] {a,b,toA,toB})
        {
            await pipe.Reader.CompleteAsync();
            if (pipe == toA || pipe == toB) await pipe.Writer.CompleteAsync();
        }
    }

    [Fact]
    public async Task ByteLimitIsSharedAndCannotBeBypassedByASegmentedBody()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var budget = new RelayBudget(Config with { RelayBytes = 65_536 });
        var pair = new RelayPair(budget);
        var a = new Pipe();
        var b = new Pipe();
        var toA = new Pipe();
        var toB = new Pipe();
        var guest = pair.AttachAsync(false,new RelayTransport(b.Reader,toB.Writer),deadline.Token);
        var host = pair.AttachAsync(true,new RelayTransport(a.Reader,toA.Writer),deadline.Token);
        await a.Writer.WriteAsync(new byte[40_000],deadline.Token);
        var first = await toB.Reader.ReadAsync(deadline.Token);
        Assert.Equal(40_000,first.Buffer.Length);
        toB.Reader.AdvanceTo(first.Buffer.End);
        await b.Writer.WriteAsync(new byte[32_000],deadline.Token);
        try { await Task.WhenAll(host,guest); }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) {}
        Assert.True(pair.Stopped);
        Assert.Equal(40_000,pair.Delivered);
        Assert.False(toA.Reader.TryRead(out _));
        foreach (var pipe in new[] {a,b,toA,toB})
        {
            await pipe.Reader.CompleteAsync();
            await pipe.Writer.CompleteAsync();
        }
    }
}
