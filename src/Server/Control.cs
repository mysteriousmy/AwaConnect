using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace AwaConnect.Server;

internal sealed class Control(string id, WebSocket socket, long certificateExpires, string? run = null)
{
    public string Id { get; } = id;
    public bool Extended { get; init; }
    public bool Traversal { get; init; }
    public bool WideTraversal { get; init; }
    public bool ReciprocalV2 { get; init; }
    public bool AdaptiveChecks { get; init; }
    public bool RotatingChecks { get; init; }
    public bool SingleObserverChecks { get; init; }
    public bool SharedObserver { get; init; }
    public bool ExpandedChecks { get; init; }
    // Accessed only under the broker gate. A peer cannot refresh its
    // partner's allowance by opening a new application or signaling flow.
    private Queue<long>? expandedAt;
    public bool CanExpand(long now)
    {
        if (!ExpandedChecks) return false;
        while (expandedAt?.TryPeek(out var at) == true && now - at >= 30_000)
            expandedAt.Dequeue();
        return expandedAt is null || expandedAt.Count < 6;
    }
    public void RecordExpansion(long now) => (expandedAt ??= new(6)).Enqueue(now);
    public long NextCheck { get; set; }
    public string? AltObserved { get; set; }
    public long AltAt { get; set; }
    public int Authorizations { get; set; }
    public long AuthorizationPeriod { get; set; }
    public long LastPermitRequest { get; set; }
    public string? Run { get; } = run;
    public long CertificateExpires { get; } = certificateExpires;
    public bool Expired => CertificateExpires <= Wire.Now;
    public string Probe { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
    private long lastSeen = Environment.TickCount64;
    public long LastSeen => Volatile.Read(ref lastSeen);
    public long[] LastProbe { get; } = new long[2];
    public string?[] Observed { get; } = new string?[2];
    private readonly record struct Outbound(Signal? Message, byte[]? Roster);
    private readonly Channel<Outbound> outgoing = Channel.CreateBounded<Outbound>(new BoundedChannelOptions(512)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly TaskCompletionSource revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long period = Environment.TickCount64;
    private int burst;

    public void Send(Signal message)
    {
        if (!outgoing.Writer.TryWrite(new(message, null))) Abort();
    }

    // All recipients see the same immutable roster. Use the same bounded
    // queue as individual messages to preserve ordering and backpressure.
    public void SendRoster(byte[] roster)
    {
        if (!outgoing.Writer.TryWrite(new(null, roster))) Abort();
    }

    public void Abort()
    {
        outgoing.Writer.TryComplete();
        socket.Abort();
    }

    // The broker has already removed the member and its grants. Interrupt
    // the single writer without waiting on any network I/O under its lock.
    public void Revoke()
    {
        revoked.TrySetResult();
        outgoing.Writer.TryComplete();
    }

    public async Task RunAsync(Action<Control, Signal> receive, CancellationToken stopped)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopped);
        var writer = WriteAsync(cancel.Token);
        var reader = ReadAsync(receive, cancel.Token);
        await Task.WhenAny(writer, reader, revoked.Task);
        if (revoked.Task.IsCompleted && !reader.IsCompleted)
        {
            // Bound the final write and give the client a short opportunity
            // to acknowledge the close. Neither affects authorization.
            var deadline = Task.Delay(TimeSpan.FromMilliseconds(350), stopped);
            await Task.WhenAny(writer, reader, deadline);
            if (writer.IsCompletedSuccessfully) await Task.WhenAny(reader, deadline);
        }
        await cancel.CancelAsync();
        Abort();
        try { await Task.WhenAll(writer, reader); }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or JsonException or ObjectDisposedException) { }
    }

    private async Task WriteAsync(CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using var json = new Utf8JsonWriter(buffer, new() { MaxDepth = Wire.Json.MaxDepth });
        await foreach (var frame in outgoing.Reader.ReadAllAsync(token))
        {
            if (revoked.Task.IsCompleted) break;
            if (frame.Roster is { } roster)
            {
                await socket.SendAsync(roster.AsMemory(), WebSocketMessageType.Text, true, token);
                continue;
            }
            // This control has one writer. Only recycle its memory once the
            // WebSocket has finished consuming the complete frame.
            JsonSerializer.Serialize(json, frame.Message!, Wire.Context.Signal);
            json.Flush();
            await socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, token);
            buffer.Clear();
            json.Reset();
        }
        if (revoked.Task.IsCompleted)
            await socket.CloseOutputAsync((WebSocketCloseStatus)4001, "revoked", token);
    }

    private async Task ReadAsync(Action<Control, Signal> receive, CancellationToken token)
    {
        var buffer = new byte[8192];
        while (!token.IsCancellationRequested)
        {
            int used = 0, fragments = 0;
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(used), token);
                if (part.MessageType != WebSocketMessageType.Text || ++fragments > 32) return;
                used += part.Count;
                if (part.EndOfMessage) break;
                if (used == buffer.Length) return;
            }
            long time = Environment.TickCount64;
            Volatile.Write(ref lastSeen, time);
            if (time - period >= 1000) { period = time; burst = 0; }
            if (++burst > 1024) return;
            var packet = JsonSerializer.Deserialize(buffer.AsSpan(0, used), Wire.Context.Signal);
            if (packet?.Op is not { Length: >= 1 and <= 24 }) return;
            receive(this, packet);
        }
    }
}
