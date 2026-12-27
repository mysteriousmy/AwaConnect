namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static JsonObject Interactive(Socket client, CancellationToken stop)
    {
        List<double> elapsed = [];
        while (!stop.WaitHandle.WaitOne(50))
        {
            byte[] payload = RandomBytes(64);
            double start = Now;
            client.RoundTrip(payload);
            elapsed.Add((Now - start) * 1000);
        }
        Check(elapsed.Count > 0);
        return Fields(new { count = elapsed.Count, p50Ms = Percentile(elapsed, 50), p95Ms = Percentile(elapsed, 95), maxMs = Percentile(elapsed, 100) });
    }

    private static void Competing(Options options)
    {
        int delay = options.Int("--delay", 20), kbit = options.Int("--kbit", 20000), limit = options.Int("--limit", 150);
        int count = options.Int("--count", 256), mib = options.Int("--mib", 16);
        double loss = options.Number("--loss", .2);
        string path = options.Get("--path", "direct")!;
        string? congestion = options.Get("--congestion");
        bool keep = options.Flag("--keep-gso"), host = options.Flag("--host-queue");
        Check(delay is >= 0 and <= 100 && kbit is >= 500 and <= 1000000 && limit is >= 5 and <= 1000);
        Check(loss is >= 0 and <= 5 && count is >= 5 and <= 2000 && mib is >= 1 and <= 128);
        Check(path is "direct" or "relay" && congestion is null or "cubic" or "bbr");
        Isolated();
        var result = Fields(new { egress = new { delay, kbit, limit, loss, count, mib, path, congestion, keep_gso = keep, host_queue = host, reorder = 0, duplicate = 0 } });
        var queue = new QueueSettings(delay, loss, 0, 0, kbit, limit);
        // Pin both agents, including their automatically generated catalog traffic.
        // Prime a single authenticated channel before publishing so a reverse
        // notification handshake cannot skew the bulk transport measurement.
        string[] flags = congestion == null ? ["--mode", path] : ["--mode", path, "--congestion", congestion];
        using var scope = new Scope();
        using var c = new Cluster(120, CenterIp);
        Dictionary<int, Gateway> gates = [];
        int start = host ? delay : 0;
        int left = Network(scope, 1, "dual", c.Port, start, gateways: gates), right = Network(scope, 2, "dual", c.Port, start, gateways: gates);
        if (!keep) { Segment(left); Segment(right); }
        if (!host) foreach (var g in gates.Values) NetDelay(g.Pid, "outer", delay);
        Agent a, b;
        Echo echo, audio;
        using (Inside(left)) a = c.Add("workstation", flags, Native);
        using (Inside(right))
        {
            b = c.Add("router", flags);
            echo = scope.Own(new Echo());
            audio = scope.Own(new Echo("udp"));
        }
        c.Trust(a, b);
        using var net = Inside(left);
        Check(a.Discover(b).Length == 0);
        Idle(a, b);
        var clients = AudioSources(scope, a, b, audio, path);
        var dest = echo.Link(a, b, path).Dest;
        using var stream = Connect(dest, 15);
        stream.NoDelay = true;
        stream.RoundTrip("ready"u8);
        var active = Applications(a);
        Check(active.Length == 3 && active.All(s => s.S("path") == path));
        if (host) { queue.Apply(left); queue.Apply(right); }
        else foreach (var g in gates.Values) queue.Apply(g.Pid, "outer");
        using var stop = new CancellationTokenSource();
        result["before"] = Resources(c);
        var small = Task.Run(() => Interactive(stream, stop.Token));
        var bulk = InPeer(left, () => Throughput(dest, mib));
        try
        {
            result["udp"] = MeasurePackets(clients, count, 10, 3);
            result["bulk"] = bulk.WaitAsync(TimeSpan.FromSeconds(180)).GetAwaiter().GetResult();
        }
        finally
        {
            stop.Cancel();
            result["interactive"] = small.WaitAsync(TimeSpan.FromSeconds(17)).GetAwaiter().GetResult();
        }
        result["after"] = Resources(c);
        JsonNode[] states = [a.Status(), b.Status()];
        result["localDrops"] = JsonSerializer.SerializeToNode(states.Select(s => s["totals"].L("dropped")));
        var connections = states.Select(s => s["pressure"].I("quicConnections")).ToArray();
        result["quicConnections"] = JsonSerializer.SerializeToNode(connections);
        Print(result);
        Check(connections.All(v => v == (path == "direct" ? 1 : 0)));
    }
}
