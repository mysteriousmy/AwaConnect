namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void NetDelay(int pid, string device, int delay) =>
        InNet(pid, ["tc", "qdisc", "replace", "dev", device, "root", "netem", "delay", $"{delay}ms"]);
    private static void Segment(int pid, string device = "lan") =>
        InNet(pid, ["ethtool", "-K", device, "gso", "off", "tso", "off", "tx-udp-segmentation", "off"]);

    private static JsonObject Established(string address, int count)
    {
        using var stream = Connect(address);
        stream.NoDelay = true;
        List<double> elapsed = [];
        for (int i = 0; i <= count; i++)
        {
            byte[] data = RandomBytes(128);
            double start = Now;
            stream.RoundTrip(data);
            if (i != 0) elapsed.Add((Now - start) * 1000);
        }
        return Fields(new { samples = elapsed.Count, p50Ms = Percentile(elapsed, 50), p95Ms = Percentile(elapsed, 95) });
    }

    private static void Latency(Options options)
    {
        string network = options.Get("--network", "dual")!, mode = options.Get("--path", "auto")!;
        int edge = options.Int("--edge-ms", 10), count = options.Int("--count", 100);
        int payload = options.Int("--payload", 128), messages = options.Int("--messages", 100);
        string? limit = options.Get("--max-new-p95-ms");
        Check(network is "dual" or "blocked" && mode is "direct" or "auto" or "relay");
        Check(network != "blocked" || mode != "direct");
        Check(edge is >= 0 and <= 75 && payload is >= 1 and <= 65536 && count is >= 1 and <= 500 && messages is >= 1 and <= 500);
        Isolated();
        using var scope = new Scope();
        using var c = new Cluster(120, CenterIp);
        Dictionary<int, Gateway> gates = [];
        int left = Network(scope, 1, network, c.Port, edge, gateways: gates), right = Network(scope, 2, network, c.Port, edge, gateways: gates);
        if (edge != 0) foreach (var g in gates.Values) NetDelay(g.Pid, "inner", edge);
        Agent a, b;
        Echo echo;
        using (Inside(left)) a = c.Add("desktop", exe: Native);
        using (Inside(right))
        {
            b = c.Add("router");
            echo = scope.Own(new Echo());
        }
        c.Trust(a, b);
        string address = echo.Link(a, b, mode).Dest;
        string expected = mode == "relay" || network == "blocked" ? "relay" : "direct";
        JsonObject cold, newFlow, onStream;
        using (Inside(left))
        {
            cold = FirstResponse(address, 1, payload);
            newFlow = FirstResponse(address, count, payload);
            onStream = Established(address, messages);
        }
        Idle(a, b);
        var state = a.Status();
        Print(new
        {
            network,
            mode,
            newFlowBytes = payload,
            centerRttMs = edge * 2,
            peerRttMs = edge * 4,
            cold,
            newFlow,
            onStream,
            totals = state["totals"],
            observedCenterUs = state["pingUs"]
        });
        Check(cold.I("successes") == 1 && newFlow.I("successes") == count);
        Check(echo.Hits == count + 2 && state["totals"].L(expected) == echo.Hits);
        if (limit != null) Check(newFlow.D("p95Ms") <= int.Parse(limit), "New flow latency budget exceeded");
    }

    private static void Soak(Options options)
    {
        int seconds = options.Int("--seconds", 86400), interval = options.Int("--outage-every", 20);
        double period = options.Number("--period", 15);
        string network = options.Get("--network", "loopback")!;
        Check(seconds > 0 && interval > 0 && period > 0 && double.IsFinite(period) && network is "loopback" or "asymmetric");
        using var scope = new Scope();
        Agent a, b;
        Echo echo;
        int left = 0;
        bool asymmetric = network == "asymmetric";
        if (asymmetric) Isolated();
        using var c = new Cluster(10, asymmetric ? CenterIp : Host);
        if (asymmetric)
        {
            left = Network(scope, 1, "dual", c.Port, 8);
            int right = Network(scope, 2, "dual", c.Port, 40);
            using (Inside(left)) a = c.Add("Desktop", exe: Native);
            using (Inside(right))
            {
                b = c.Add("Router");
                echo = scope.Own(new Echo());
            }
            c.Trust(a, b);
        }
        else
        {
            (a, b) = c.Pair();
            echo = scope.Own(new Echo());
        }
        string[] paths = [echo.Link(a, b).Dest, echo.Link(a, b, "relay").Dest];
        var rng = new Random(20261223);
        int round = 0, outages = 0;
        long flows = 0, total = 0;
        double started = Now;
        while (Now - started < seconds)
        {
            double cycle = Now;
            if (round > 0 && round % interval == 0)
            {
                Socket open;
                using (asymmetric ? Inside(left) : null) open = Tcp(paths[0]);
                using var direct = open;
                c.Crash();
                Until(() => !a.Online() && !b.Online());
                using (asymmetric ? Inside(left) : null) Check(Rejected(paths[0]));
                direct.RoundTrip("live"u8);
                c.Start();
                foreach (var node in new[] { a, b }) node.Call("reconnect");
                foreach (var node in new[] { a, b }) Until(() => Roster(node.Status()));
                flows++;
                total += 8;
                outages++;
            }
            using var workers = new SemaphoreSlim(8);
            int[] sizes = Enumerable.Range(0, 12).Select(_ => rng.Next(1, 65537)).ToArray();
            var tasks = sizes.Select((size, j) =>
            {
                double Transfer()
                {
                    workers.Wait();
                    try
                    {
                        byte[] payload = RandomBytes(size);
                        double start = Now;
                        using var client = Connect(paths[j % 2]);
                        client.SendAll(payload);
                        client.Shutdown(SocketShutdown.Send);
                        Check(client.Exact(size).SequenceEqual(payload) && client.Closed());
                        return 1000 * (Now - start);
                    }
                    finally { workers.Release(); }
                }
                return asymmetric ? InPeer(left, Transfer) : Task.Run(Transfer);
            });
            var times = Task.WhenAll(tasks).GetAwaiter().GetResult();
            flows += sizes.Length;
            total += sizes.Sum();
            Idle(a, b, 8);
            round++;
            Pause(Math.Max(.05, period - (Now - cycle)));
            JsonNode[] statuses = [a.Status(), b.Status()];
            Check(echo.Hits == flows && echo.Count == total);
            foreach (var state in statuses)
            {
                var counters = state.At("totals");
                Check(state.S("phase") == "online" && state.A("sessions").Length == 0);
                Check(counters.L("sent") == total && counters.L("received") == total);
                Check(counters.L("direct") + counters.L("relay") == flows);
            }
            Check(statuses[0]["totals"].L("failed") == outages);
            Print(new
            {
                network,
                elapsed = Math.Round(Now - started, 2),
                round,
                flows,
                resources = Resources(c),
                traffic = statuses[0]["totals"],
                outages,
                directBatchP95Ms = Percentile(times.Where((_, i) => i % 2 == 0), 95),
                relayBatchP95Ms = Percentile(times.Where((_, i) => i % 2 == 1), 95),
                pressure = statuses.Select(s => s["pressure"]),
                sessions = statuses.Select(s => s.A("sessions").Length)
            });
        }
    }
}
