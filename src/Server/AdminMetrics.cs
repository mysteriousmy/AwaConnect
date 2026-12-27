namespace AwaConnect.Server;

/// <summary>One grant observed by the coordinator. Peer-to-peer traffic is not observable here.</summary>
internal sealed record SessionView(string Source, string Target, string Protocol, string State,
    long Created, long Expires, string? RelayId, long Bytes);

/// <summary>Aggregate ciphertext bytes per second, sampled using monotonic time.</summary>
internal sealed record RateSample(long At, long Rate);

/// <summary>Coordinator activity without signaling secrets or candidate addresses.</summary>
internal sealed record NetworkView(bool Ready, long Uptime, string[] Online, SessionView[] Connections,
    long Bytes, RateSample[] Traffic);

internal sealed class RelayMeter
{
    private long total;
    private long previous;
    private long last = Environment.TickCount64;
    private readonly Queue<RateSample> samples = new(60);
    public void Add(int count) => Interlocked.Add(ref total, count);
    public long Total => Interlocked.Read(ref total);
    public RateSample[] Samples => samples.ToArray();

    // Called under the broker lock, never on the packet path.
    public void Sample(long now)
    {
        long delta = now - last;
        if (delta < 1000) return;
        long value = Total;
        if (samples.Count == 60) samples.Dequeue();
        samples.Enqueue(new(Wire.Now, (value - previous) * 1000 / delta));
        previous = value;
        last = now;
    }
}

internal sealed partial class Broker
{
    private readonly long started = Environment.TickCount64;
    private readonly RelayMeter meter = new();

    internal NetworkView Network()
    {
        lock (gate)
        {
            var connections = flows.Values.Select(f => new SessionView(f.Source.Id, f.Target.Id, f.Protocol,
                f.Draining ? "draining" : f.Relay?.Connected == true ? "relay" :
                f.Relay != null ? "pairing" : f.Granted ? "grant" : "pending",
                f.Created, f.Expires, f.Relay?.Reference, f.Relay?.Delivered ?? 0)).ToArray();
            return new(Ready, (Environment.TickCount64 - started) / 1000, clients.Keys.ToArray(),
                connections, meter.Total, meter.Samples);
        }
    }

    internal bool StopRelay(string reference)
    {
        lock (gate)
        {
            if (!Wire.IsHex(reference, 32)) return false;
            foreach (var (key, flow) in flows)
                if (flow.Relay?.Reference == reference)
                {
                    registry.Record("relay_stop", flow.Source.Id);
                    End(key, "closed");
                    return true;
                }
            return false;
        }
    }

    // Changing a live bucket could bypass a ceiling or terminate an in-flight
    // write. Swap only between relay sessions. Direct paths keep their grants.
    internal bool TrySetLimits(RelayLimits limits)
    {
        lock (gate)
        {
            if (relayCount != 0 || !registry.Config.Relay) return false;
            var updated = registry.Config with
            {
                MaxRelays = limits.MaxRelays, RelayMbps = limits.RelayMbps, RelayBytes = limits.RelayBytes
            };
            registry.ApplyLimits(updated);
            var previous = budget;
            budget = new(updated);
            previous.Dispose();
            registry.Record("limits");
            return true;
        }
    }
}
