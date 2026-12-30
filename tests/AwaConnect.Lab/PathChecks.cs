namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static bool Observed(JsonNode state, string family = "ipv4") =>
        state.A("observedFamilies").Any(n => n.GetValue<string>() == family);
    private static string? Listening(Agent node, string? id = null) =>
        node.Status().A("accesses").FirstOrDefault(row => id == null || row.Id() == id)?.Opt("bound");

    private static void Backoff(Options options)
    {
        Isolated();
        bool fixedPort = options.Flag("--fixed");
        using var scope = new Scope();
        using var c = new Cluster(120, CenterIp);
        int left = Network(scope, 1, "dual", c.Port), right = Network(scope, 2, "dual", c.Port);
        Agent a, b;
        Echo echo;
        using (Inside(left)) a = c.Add("desktop", fixedPort ? ["--udp-port", "41001"] : [], Native);
        using (Inside(right))
        {
            b = c.Add("router");
            echo = scope.Own(new Echo());
        }
        c.Trust(a, b);
        foreach (var node in new[] { a, b }) Until(() => Observed(node.Status()));
        var local = echo.Link(a, b).Route.Id();
        var direct = echo.Link(a, b, "direct").Route.Id();
        Dictionary<string, double> times = [];
        void Access(string name, string path, string? id = null)
        {
            string dest = Listening(a, id ?? local)!;
            using (Inside(left))
            {
                double start = Now;
                using var sock = Tcp(dest, name);
                times[name] = Math.Round((Now - start) * 1000, 2);
                Check(Applications(a).Single().S("path") == path);
            }
            Idle(a, b);
        }
        CutUdp(left, true);
        try
        {
            Access("first", "relay");
            Access("fast", "relay");
            Pause(5.15);
            Access("retry", "relay");
            if (!fixedPort)
            {
                // A new coordinated search uses the full window even if
                // the last attempt failed. A blocked observer cannot issue
                // usable pairs, so it must not consume the extra attempts.
                var trace = a.Status().At("nat").At("traversal");
                Check(trace.B("preparingApp") && trace.I("retryIndex")==0 && trace.I("retryLimit")==2);
                Check(trace.S("path")=="relay" && trace.I("durationMs")>=3500);
            }
            Pause(5.15);
            Access("backoff", "relay");
        }
        finally { CutUdp(left, false); }
        Access("forced", "direct", direct);
        Access("restored", "direct");
        a.Call("reconnect");
        Until(a.Online);
        CutUdp(left, true);
        try { Access("again", "relay"); }
        finally { CutUdp(left, false); }
        a.Call("reconnect");
        Until(a.Online);
        Access("newGeneration", "direct");
        Check(echo.Hits == times.Count);
        Print(new { successfulRoundTrips = echo.Hits, latencyMs = times });
        double full = Math.Min(times["first"], times["again"]);
        Check(full > 650);
        Check(new[] { "fast", "backoff", "forced", "newGeneration" }.All(key => times[key] < 500));
        if (fixedPort) Check(times["retry"] > 140 && times["retry"] < full);
        else Check(times["retry"] is >=3500 and <5000);
    }

    private static void Overlap(Options options)
    {
        int count = options.Int("--count", 100), delay = options.Int("--delay", 5);
        Check(count is >= 1 and <= 1000 && delay is >= 0 and <= 250);
        Isolated();
        using var scope = new Scope();
        using var center = new Cluster(120, CenterIp);
        int aNs = Network(scope, 1, "overlap", center.Port, delay), bNs = Network(scope, 2, "overlap", center.Port, delay);
        Agent a, b;
        Echo left, right;
        using (Inside(aNs))
        {
            a = center.Add("First", ["--udp-port", "41001"], Native);
            left = scope.Own(new Echo());
        }
        using (Inside(bNs))
        {
            b = center.Add("Second", ["--udp-port", "41001"]);
            right = scope.Own(new Echo());
        }
        center.Trust(a, b);
        right.Link(a, b);
        left.Link(b, a);
        (Agent Node, int Pid)[] peers = [(a, aNs), (b, bNs)];
        using var barrier = new Barrier(2);
        List<double> elapsed = [];
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                foreach (var (node, _) in peers) node.Stop();
                foreach (var (node, pid) in peers) using (Inside(pid)) node.Start();
            }
            foreach (var (node, _) in peers)
                Until(() =>
                {
                    var s = node.Status();
                    return Observed(s) && Roster(s) && s.A("accesses")[0]["bound"] != null;
                }, message: "Missing observed address, peer or listener");
            var results = Task.WhenAll(peers.Select(p => InPeer(p.Pid, () =>
            {
                string dest = Listening(p.Node)!;
                Check(barrier.SignalAndWait(10000));
                return FirstResponse(dest, 1);
            }))).GetAwaiter().GetResult();
            Check(results.All(r => r.I("successes") == 1), "Simultaneous dial failed at round " + (i + 1));
            elapsed.AddRange(results.Select(r => r.D("firstMs")));
            foreach (var (node, _) in peers)
            {
                var totals = node.Status().At("totals");
                Check(totals.L("direct") == 2 && totals.L("relay") == 0);
            }
            Check(left.Hits == i + 1 && right.Hits == i + 1, "Missing or repeated target connection");
        }
        Print(new { topology = "overlapping LAN and UDP port", edgeMs = delay, rounds = count, direct = elapsed.Count, p95Ms = Percentile(elapsed, 95) });
    }

    private static long DropCount(int pid, string table)
    {
        var rules = InNet(pid, ["nft", "-j", "list", "table", "ip", table]).Json;
        return rules.A("nftables").Where(entry => entry.Has("rule"))
            .SelectMany(entry => entry["rule"].A("expr")).Where(expr => expr.Has("counter")).Sum(expr => expr["counter"].L("packets"));
    }

    private static void Handshake(Options options)
    {
        int count = options.Int("--count", 5), delay = options.Int("--delay", 0), drops = options.Int("--drop", 3);
        string? budget = options.Get("--max-channel-ms");
        Check(count is >= 1 and <= 1000 && delay is >= 0 and <= 250 && drops is >= 1 and <= 3 && (budget == null || int.Parse(budget) > 0));
        Isolated();
        using var scope = new Scope();
        using var center = new Cluster(120, CenterIp);
        int left = Network(scope, 1, "public", center.Port, delay), right = Network(scope, 2, "public", center.Port, delay);
        Agent a, b;
        Echo echo;
        using (Inside(left)) a = center.Add("workstation", exe: Native);
        using (Inside(right))
        {
            b = center.Add("router");
            echo = scope.Own(new Echo());
        }
        center.Trust(a, b);
        string route = echo.Link(a, b).Route.Id();
        List<double> setup = [], reply = [];
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                using (Inside(left)) a.Start();
                using (Inside(right)) b.Start();
            }
            foreach (var agent in new[] { a, b })
                Until(() =>
                {
                    var s = agent.Status();
                    return Roster(s) && Observed(s) && s["pingUs"] != null;
                });
            string dest = Await(() => Listening(a, route));
            Nft(left, $$"""
                table ip burst {
                    chain output {
                        type filter hook output priority filter; policy accept;
                        oifname "lan" ip daddr 198.51.100.2 udp length >= 1208 limit rate 1/hour burst {{drops}} packets counter drop
                    }
                }
                """);
            try
            {
                using var net = Inside(left);
                using var socket = Tcp(dest, "after initial loss");
                Check(echo.Hits == i + 1 && DropCount(0, "burst") == drops);
                var report = Latest(a, route)!;
                Check(report.S("path") == "direct" && report["replyUs"] != null && report["error"] == null);
                setup.Add((report.L("channelUs") - report.L("grantUs")) / 1000d);
                reply.Add(report.L("replyUs") / 1000d);
            }
            finally
            {
                InNet(left, ["nft", "delete", "table", "ip", "burst"]);
                a.Stop();
                b.Stop();
            }
        }
        double? p95 = Percentile(setup, 95);
        Print(new { droppedPerTrial = drops, egressDelayMs = delay, direct = echo.Hits, p95ChannelMs = p95, p95ReplyMs = Percentile(reply, 95) });
        if (budget != null) Check(p95 <= int.Parse(budget), "Second QUIC retransmission exceeded budget");
    }
}
