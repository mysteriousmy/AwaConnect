namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static JsonNode Queue(int pid, string device)
    {
        var queues = InNet(pid, ["tc", "-j", "-s", "qdisc", "show", "dev", device]).Json.AsArray();
        var root = queues.Single(q => q.On("root"))!;
        Check(root.S("kind") == "netem");
        return root;
    }

    private static readonly string[] SwitchPorts = ["to-desktop", "to-router"];
    private const string SegmentPrefix = "10.76.10.";
    private static int[] Switch(Scope scope)
    {
        Ip(0, "link", "add", "switch", "type", "bridge");
        Bind(0, "switch", SegmentPrefix + "1");
        return SwitchPorts.Select((port, index) =>
        {
            int host = Machine(scope);
            Ip(0, "link", "add", port, "type", "veth", "peer", "name", "lan", "netns", host.ToString());
            Ip(0, "link", "set", port, "master", "switch");
            Ip(0, "link", "set", port, "up");
            Bind(host, "lan", SegmentPrefix + (index + 2));
            Segment(0, port);
            Segment(host);
            InNet(0, ["tc", "qdisc", "replace", "dev", port, "root", "netem", "delay", "1ms", "rate", "1000000kbit", "limit", "512"]);
            return host;
        }).ToArray();
    }

    private static Dictionary<string, long>[] Counters(int[] peers) => SwitchPorts.Zip(peers, (port, pid) =>
    {
        var q = Queue(0, port);
        Check(q["options"]?["rate"].L("rate") == 125000000);
        var lines = File.ReadLines($"/proc/{pid}/net/snmp").Where(l => l.StartsWith("Udp:", StringComparison.Ordinal))
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..]).ToArray();
        Check(lines.Length == 2 && lines[0].Length == lines[1].Length);
        var counters = new[] { "bytes", "packets", "drops" }.ToDictionary(k => k, k => q.L(k));
        foreach (string k in new[] { "RcvbufErrors", "SndbufErrors", "InDatagrams" })
            counters.Add(k, long.Parse(lines[1][Array.IndexOf(lines[0], k)]));
        return counters;
    }).ToArray();

    private static void Gigabit(Options options)
    {
        int mib = options.Int("--mib", 128), count = options.Int("--count", 100), trials = options.Int("--trials", 5), cold = options.Int("--cold", 0);
        bool check = options.Flag("--check");
        Check(mib is >= 1 and <= 1024 && count is >= 1 and <= 1000 && trials is >= 1 and <= 30 && cold is >= 0 and <= 1000);
        Isolated();
        Print(new
        {
            kernel = Run("uname", "-r"),
            machine = Run("uname", "-m"),
            cpus = Environment.ProcessorCount,
            mode = "lan",
            mbitPerReceiver = 1000,
            delayMs = 1,
            mtu = 1500,
            packetLimit = 512,
            parameters = new { mib, count, cold, trials, check }
        });
        using var scope = new Scope();
        var peers = Switch(scope);
        using var c = new Cluster(120, SegmentPrefix + "1");
        Agent a, b;
        Echo target;
        using (Inside(peers[0])) a = c.Add("desktop", exe: Native);
        using (Inside(peers[1]))
        {
            b = c.Add("router");
            target = scope.Own(new Echo(host: SegmentPrefix + "3"));
        }
        c.Trust(a, b);
        var auto = target.Link(a, b).Route;
        if (cold > 0)
        {
            var outcome = Independent(cold, peers[0], peers[1], a, b, auto.Id(), "direct", "lan", []);
            Print(new { independent = outcome });
            Check(outcome["selected"].L("direct") >= .95 * cold && outcome["selected"].L("relay") == 0);
            Check(outcome.L("successes") == target.Hits);
        }
        Dictionary<string, string> endpoints = new()
        {
            ["plain"] = target.Address,
            ["direct"] = target.Link(a, b, "direct").Dest,
            ["relay"] = target.Link(a, b, "relay").Dest
        };
        long hits = target.Hits;
        void VerifyPath(JsonNode prior, string mode, int expected)
        {
            var current = a.Status().At("totals");
            foreach (string key in TrafficPaths) Check(current.L(key) - prior.L(key) == (key == mode ? expected : 0));
        }
        foreach (var (mode, dest) in endpoints)
        {
            var prior = a.Status().At("totals");
            JsonObject latency;
            using (Inside(peers[0])) latency = FirstResponse(dest, count);
            Print(new { mode, latency });
            Check(latency.I("errors") == 0);
            Idle(a, b);
            VerifyPath(prior, mode, count);
        }
        Check(target.Hits == hits + 3 * count);
        var names = endpoints.Keys.ToArray();
        var rates = names.ToDictionary(k => k, _ => new List<double>());
        for (int turn = 0; turn < trials; turn++)
        {
            for (int j = 0; j < names.Length; j++)
            {
                string mode = names[(j + turn) % names.Length];
                hits = target.Hits;
                var prior = a.Status().At("totals");
                var queues = Counters(peers);
                var before = Resources(c);
                JsonObject bulk;
                using (Inside(peers[0])) bulk = Throughput(endpoints[mode], mib);
                Idle(a, b);
                var after = Resources(c);
                var diff = queues.Zip(Counters(peers), (first, last) => first.Keys.ToDictionary(k => k, k => last[k] - first[k])).ToArray();
                var cpu = before.ToDictionary(p => p.Key, p => Math.Round(after[p.Key].D("cpuSeconds") - p.Value.D("cpuSeconds"), 3));
                rates[mode].Add(bulk.D("goodputMbps"));
                Print(new { mode, trial = turn + 1, bulk, cpuSeconds = cpu, processes = after, receiveQueues = diff });
                Check(target.Hits == hits + 1);
                Check(diff.All(v => v["bytes"] >= mib * 1024L * 1024), "Bypassed shaped link");
                VerifyPath(prior, mode, 1);
            }
        }
        var median = rates.ToDictionary(p => p.Key, p =>
        {
            var r = p.Value.Order().ToArray();
            return Math.Round((r[(r.Length - 1) / 2] + r[r.Length / 2]) / 2, 2);
        });
        Print(new { medianMbps = median, minimumMbps = rates.ToDictionary(p => p.Key, p => p.Value.Min()) });
        if (check)
        {
            Check(median["plain"] is >= 700 and <= 1010, "Check the unencrypted baseline");
            Check(median["direct"] >= 300 && median["relay"] >= 100);
        }
    }
}
