using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private sealed record QueueSettings(int delay, double loss, double duplicate, double reorder, int kbit, int limit)
    {
        internal void Apply(int pid, string device = "lan", uint? seed = null)
        {
            List<string> command = ["tc", "qdisc", "replace", "dev", device, "root", "netem", "delay", delay + "ms", "loss", loss + "%", "duplicate", duplicate + "%"];
            if (reorder > 0) command.AddRange(["reorder", reorder + "%"]);
            if (kbit > 0) command.AddRange(["rate", kbit + "kbit", "limit", limit.ToString()]);
            if (seed != null) command.AddRange(["seed", seed.Value.ToString()]);
            InNet(pid, command.ToArray());
        }
    }

    private static Socket[] AudioSources(Scope scope, Agent a, Agent b, Echo echo, string path)
    {
        var dest = echo.Link(a, b, path).Dest;
        return Enumerable.Range(0, 2).Select(_ =>
        {
            var socket = scope.Own(Udp(dest, 8));
            byte[] marker = RandomBytes(65);
            socket.RoundTrip(marker);
            // Identical application messages are still distinct datagrams.
            socket.SendAll(marker);
            socket.SendAll(marker);
            Check(socket.ReadBytes(2048).SequenceEqual(marker) && socket.ReadBytes(2048).SequenceEqual(marker));
            return socket;
        }).ToArray();
    }

    private static JsonObject MeasurePackets(Socket[] peers, int count, double interval, double deadline, int? size = null)
    {
        int[] sizes = [36, 196, 512, 1100];
        int n = peers.Length;
        var schedule = new byte[count * n][];
        for (int j = 0; j < schedule.Length; j++)
        {
            int i = j / n;
            var data = schedule[j] = RandomBytes(size ?? sizes[i % 4]);
            WriteInt32BigEndian(data, i);
        }
        bool[] seen = new bool[schedule.Length];
        int[] perSource = new int[n], maximum = Enumerable.Repeat(-1, n).ToArray();
        int reordered = 0, duplicates = 0, countSent = 0;
        List<double> rtt = [];
        double[] sent = new double[schedule.Length];
        double next = Now;
        var ready = new List<Socket>(n);
        while (true)
        {
            double now = Now;
            if (countSent < schedule.Length && now >= next)
            {
                sent[countSent] = now;
                peers[countSent % n].SendAll(schedule[countSent]);
                countSent++;
                next = now + interval / 1000;
            }
            bool complete = countSent == schedule.Length;
            if (complete && (now >= sent[^1] + deadline || (rtt.Count == countSent && now >= sent[^1] + .5))) break;
            int timeout = complete ? 50000 : (int)Math.Max(0, (next - Now) * 1e6);
            ready.Clear();
            ready.AddRange(peers);
            Socket.Select(ready, null, null, timeout);
            foreach (var sock in ready)
            {
                byte[] data = sock.ReadBytes();
                double received = Now;
                int number = ReadInt32BigEndian(data);
                int index = Array.IndexOf(peers, sock);
                int pos = checked(number * n + index);
                Check(pos >= 0 && pos < countSent, "Unexpected UDP sequence");
                Check(schedule[pos].SequenceEqual(data), "Wrong endpoint, data or datagram boundary");
                if (seen[pos]) { duplicates++; continue; }
                seen[pos] = true;
                perSource[index]++;
                if (number < maximum[index]) reordered++;
                maximum[index] = Math.Max(number, maximum[index]);
                rtt.Add((received - sent[pos]) * 1000);
            }
        }
        Check(perSource.All(k => k != 0) && duplicates == 0);
        return Fields(new
        {
            sent = countSent,
            received = rtt.Count,
            perSource,
            within250Ms = rtt.Count(t => t <= 250),
            within500Ms = rtt.Count(t => t <= 500),
            sendDurationMs = Math.Round(1000 * (sent[^1] - sent[0]), 3),
            missing = countSent - rtt.Count,
            reordered,
            unexpectedDuplicates = duplicates,
            corrupt = 0,
            p50Ms = Percentile(rtt, 50),
            p95Ms = Percentile(rtt, 95),
            p99Ms = Percentile(rtt, 99),
            maxMs = Math.Round(rtt.Max(), 3)
        });
    }

    private static object QueueCounts(int pid, string device, uint? seed)
    {
        var q = Queue(pid, device);
        if (seed != null) Check(q["options"].L("seed") == seed);
        return new[] { "packets", "drops", "duplicated", "reordered" }.Where(k => q.Has(k)).ToDictionary(k => k, k => q.L(k));
    }
    private static JsonObject DatagramExpiry(Agent a, Agent b, Socket[] sockets)
    {
        var old = Applications(a).Select(s => s.Id()).ToHashSet();
        Check(old.Count == sockets.Length);
        foreach (var s in sockets) s.RoundTrip(RandomBytes(73));
        double start = Now;
        Idle(a, b, 55);
        double elapsed = Now - start;
        Check(elapsed is >= 43 and < 55);
        foreach (var s in sockets) s.RoundTrip(RandomBytes(87));
        var reopened = Applications(a).Select(s => s.Id()).ToHashSet();
        Check(reopened.Count == sockets.Length && !old.Overlaps(reopened));
        return Fields(new { idleSeconds = Math.Round(elapsed, 3), released = old.Count, reusedSources = reopened.Count });
    }
    private static void UdpQuality(Options options)
    {
        int delay = options.Int("--delay", 50), count = options.Int("--count", 256), kbit = options.Int("--kbit", 0), limit = options.Int("--limit", 100);
        int? size = options.Get("--size") is string len ? int.Parse(len) : null;
        uint? seed = options.Get("--seed") is string s ? uint.Parse(s) : null;
        double loss = options.Number("--loss", 10), duplicate = options.Number("--duplicate", 0), reorder = options.Number("--reorder", 0);
        double interval = options.Number("--interval", 5), deadline = options.Number("--deadline", 6);
        string path = options.Get("--path", "both")!;
        string? congestion = options.Get("--congestion");
        bool warm = options.Flag("--warm-delay"), gateway = options.Flag("--gateway"), idle = options.Flag("--idle");
        Check(path is "direct" or "relay" or "both" && congestion is null or "cubic" or "bbr");
        Check(delay is >= 1 and <= 500 && count is >= 1 and <= 1000 && size is null or >= 8 and <= 16384);
        Check(interval is >= .2 and <= 20 && deadline is >= 1 and <= 10 && kbit is >= 0 and <= 1000000 && limit is >= 1 and <= 10000);
        Check(seed is null or >= 1 and < uint.MaxValue && new[] { loss, duplicate, reorder }.All(v => v is >= 0 and <= 50));
        var queue = new QueueSettings(delay, loss, duplicate, reorder, kbit, limit);
        var result = Fields(new { egress = new { delay, loss, duplicate, reorder, count, size, path, congestion, warm_delay = warm, gateway, seed, kbit, limit, interval, deadline, idle } });
        Isolated();
        using var scope = new Scope();
        using var c = new Cluster(30, CenterIp);
        Dictionary<int, Gateway> gates = [];
        int startDelay = warm && !gateway ? delay : 0;
        int left = Network(scope, 1, "dual", c.Port, startDelay, gateways: gates), right = Network(scope, 2, "dual", c.Port, startDelay, gateways: gates);
        int[] links = [left, right];
        string device = gateway ? "outer" : "lan";
        if (gateway)
        {
            foreach (var pid in links) Segment(pid);
            links = [gates[1].Pid, gates[2].Pid];
            if (warm) foreach (var pid in links) NetDelay(pid, device, delay);
        }
        string[] flags = congestion == null ? [] : ["--congestion", congestion];
        Agent a, b;
        Echo echo;
        using (Inside(left)) a = c.Add("workstation", flags, Native);
        using (Inside(right))
        {
            b = c.Add("router", flags);
            echo = scope.Own(new Echo("udp"));
        }
        c.Trust(a, b);
        using var net = Inside(left);
        string[] paths = path == "both" ? TrafficPaths : [path];
        var sockets = paths.ToDictionary(p => p, p => AudioSources(scope, a, b, echo, p));
        var active = Applications(a);
        Check(active.Length == paths.Length * 2 && paths.All(p => active.Count(flow => flow.S("path") == p) == 2));
        for (int i = 0; i < 2; i++) queue.Apply(links[i], device, seed + (uint)i);
        foreach (var (mode, clients) in sockets)
        {
            result[mode] = MeasurePackets(clients, count, interval, deadline, size);
            Console.WriteLine(mode + " " + result[mode]!.ToJsonString());
        }
        result["links"] = JsonSerializer.SerializeToNode(links.Select((pid, i) => QueueCounts(pid, device, seed + (uint)i)));
        foreach (int pid in links) InNet(pid, ["tc", "qdisc", "del", "dev", device, "root"]);
        JsonNode[] snapshots = [a.Status(), b.Status()];
        result["localDrops"] = JsonSerializer.SerializeToNode(snapshots.Select(v => v["totals"].L("dropped")));
        result["byCause"] = JsonSerializer.SerializeToNode(snapshots.Select(v => v["udpDrops"]));
        foreach (var state in snapshots)
            if (state["udpDrops"] is JsonObject reasons)
                Check(reasons.Sum(p => p.Value!.GetValue<long>()) == state["totals"].L("dropped") && reasons.L("oversized") == 0);
        if (idle) result["expiry"] = DatagramExpiry(a, b, sockets.Values.SelectMany(v => v).ToArray());
        Print(result);
    }
}
