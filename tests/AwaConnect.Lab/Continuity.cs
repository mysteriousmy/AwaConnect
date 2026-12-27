namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Continuity(Options options)
    {
        int seconds = options.Int("--seconds", 86400), lease = options.Int("--lease", 30);
        double period = options.Number("--period", 12);
        string? congestion = options.Get("--congestion");
        Check(seconds > 0 && period is > 0 and < 40 && congestion is null or "cubic" or "bbr");
        using var c = new Cluster(lease);
        using var stream = new Echo();
        using var udp = new Echo("udp");
        using var owner = new Scope();
        string[] flags = congestion == null ? [] : ["--congestion", congestion];
        var a = c.Add("工作站", flags, Native);
        var b = c.Add("家庭节点", flags);
        c.Trust(a, b);
        Agent[] peers = [a, b];
        Check(peers.All(n => n.Status().S("congestion") == (congestion ?? "cubic")));
        Dictionary<string, Socket> sockets = [];
        foreach (var mode in TrafficPaths)
        {
            sockets["tcp-" + mode] = owner.Own(Tcp(stream.Link(a, b, mode).Dest));
            var sock = owner.Own(Udp(udp.Link(a, b, mode).Dest, 10));
            sock.RoundTrip("ping"u8);
            sockets["udp-" + mode] = sock;
        }
        static Dictionary<string, long> Deadlines(Agent n) => Applications(n).ToDictionary(s => s.Id(), s => s.L("until"));
        var original = Deadlines(a);
        Check(original.Count == 4);
        Until(() => original.Keys.ToHashSet().SetEquals(Deadlines(b).Keys));
        double start = Now;
        int iteration = 0;
        long total = 16, renewal = 0;
        while (Now - start < seconds)
        {
            double cycle = Now;
            iteration++;
            Dictionary<string, double> response = [];
            foreach (var (key, sock) in sockets)
            {
                int size = sock.SocketType == SocketType.Dgram ? 1100 : iteration % 60 == 0 ? 1048576 : 16384;
                byte[] bytes = RandomBytes(size);
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, iteration);
                Encoding.ASCII.GetBytes(key, bytes.AsSpan(8));
                double sent = Now;
                sock.RoundTrip(bytes);
                response[key] = Math.Round(1000 * (Now - sent), 3);
                total += size;
            }
            var grants = peers.Select(Deadlines).ToArray();
            Check(grants.All(g => g.Keys.ToHashSet().SetEquals(original.Keys)), "Session changed");
            renewal = grants.Min(g => original.Min(pair => g[pair.Key] - pair.Value));
            Check(renewal >= 0);
            foreach (var n in peers)
            {
                var state = n.Status();
                var counts = state.At("totals");
                Check(state.S("phase") == "online" && counts.L("failed") == 0 && counts.L("dropped") == 0);
                Check(TrafficPaths.All(path => counts.L(path) == 2));
            }
            Check(stream.Hits == 2 && udp.Hits == 2 * (iteration + 1) && stream.Count + udp.Count == total);
            Pause(period - (Now - cycle));
            Print(new
            {
                elapsed = Math.Round(Now - start, 2),
                round = iteration,
                resources = Resources(c),
                responseMs = response,
                @checked = total,
                renewedSeconds = renewal,
                sessions = original.Count,
                pressure = peers.Select(n => n.Status()["pressure"])
            });
        }
        if (seconds > lease + period) Check(renewal > 0);
        foreach (var n in peers)
            Until(() =>
            {
                var totals = n.Status().At("totals");
                return totals.L("sent") == total && totals.L("received") == total;
            });
    }
}
