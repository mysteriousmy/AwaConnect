using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static object Summary(Agent agent)
    {
        var state = agent.Status();
        return new { phase = state.S("phase"), events = state.A("events").Take(8).Select(e => e.S("code")), totals = state["totals"] };
    }

    private static bool HasTcpObservation(Agent agent) =>
        agent.Status()["personal"]?["observedTcp"]?.GetValue<bool>() == true;

    private static Task<T> InPeer<T>(int pid, Func<T> job)
    {
        Check(privateNetwork && pid > 0);
        return Task.Run(() =>
        {
            var previous = privateNetwork;
            privateNetwork = true;
            try
            {
                using var net = Inside(pid);
                return job();
            }
            finally { privateNetwork = previous; }
        });
    }

    private static (double First, double Last) PathRecovery(int pid, string dest, Agent a, Echo echo)
    {
        long hits = echo.Hits;
        using var old = Tcp(dest);
        var state = a.Status();
        Check(state.A("sessions").Any(s => s.S("path") == "direct"));
        long relay = state.At("totals").L("relay");
        double start = Now;
        CutUdp(pid, true);
        double[] delays;
        try
        {
            delays = Task.WhenAll(Enumerable.Range(0, 8).Select(i => InPeer(pid, () =>
            {
                using var sock = Tcp(dest, [.. "new flow"u8, (byte)i]);
                return Now - start;
            }))).GetAwaiter().GetResult();
            var after = a.Status().At("totals").L("relay");
            Check(after == relay + 8 && delays.Max() <= 5 && echo.Hits == hits + 9,
                $"Expected 8 fallback flows, 9 TCP accepts and completion within 5s, got {after - relay}, {echo.Hits - hits}, {delays.Max():F3}s");
        }
        finally { CutUdp(pid, false); }
        old.RoundTrip("can resume"u8);
        long direct = a.Status().At("totals").L("direct");
        using var recovered = Tcp(dest, "recovered");
        Check(a.Status().At("totals").L("direct") == direct + 1 && echo.Hits == hits + 10);
        return (delays.Min(), delays.Max());
    }

    private static JsonObject Independent(int attempts, int apid, int bpid, Agent a, Agent b, string route, string expected,
        string mode, Dictionary<int, Gateway> gateways)
    {
        List<double> times = [], ready = [], endToEnd = [];
        Dictionary<string, long> selected = new() { ["direct"] = 0, ["relay"] = 0 };
        Dictionary<string, int> carriers = [];
        var discovery = new[] { "observed", "pending" }.ToDictionary(k => k,
            _ => new Dictionary<string, long> { ["attempts"] = 0, ["direct"] = 0, ["relay"] = 0 });
        for (int i = 0; i < attempts; i++)
        {
            a.Stop();
            b.Stop();
            // Separate NAT tuples avoid collisions with conntrack entries from earlier trials.
            foreach (var (n, node) in new[] { (1, a), (2, b) })
            {
                node.Args = mode == "restart" ? [] : ["--udp-port", (31000 + n * 1000 + i).ToString()];
                if (mode is "rewrite" or "stacked-rewrite" or "dependent" or "stacked-dependent"
                    || n == 2 && mode is "one-dependent" or "public-dependent")
                {
                    var g = gateways[n];
                    var probe = mode is "rewrite" or "stacked-rewrite" ? "" :
                        $"add rule ip fixture post oifname \"outer\" udp dport {g.Port} snat to {g.Wan}.2:{45000 + i}";
                    Nft(g.Pid, $"""
                        flush chain ip fixture post
                        {probe}
                        add rule ip fixture post oifname "outer" ip protocol udp snat to {g.Wan}.2:{47000 + i}
                        add rule ip fixture post oifname "outer" masquerade
                        """);
                }
            }
            double startup = Now;
            using (Inside(apid)) a.Start();
            using (Inside(bpid)) b.Start();
            foreach (var (node, peer) in new[] { (a, b), (b, a) })
            {
                Until(() => node.Online() && node.Status().A("devices").Any(d => d.B("online") && d.Id() == peer.Id));
                if (PunchTcp(mode)) Until(() => TcpReady(node));
            }
            bool observed = false;
            var dest = Await(() =>
            {
                var status = a.Status();
                observed = status.A("observedFamilies").Length != 0;
                return status.A("accesses").FirstOrDefault(d => d.Id() == route)?.Opt("bound");
            });
            var stage = discovery[observed ? "observed" : "pending"];
            stage["attempts"]++;
            ready.Add((Now - startup) * 1000);
            JsonObject result;
            using (Inside(apid)) result = FirstResponse(dest, 1, startup: startup);
            if (result.I("successes") > 0)
            {
                times.Add(result.D("firstMs"));
                endToEnd.Add(result.D("fromStartupMs"));
                var counts = a.Status().At("totals");
                string carrier = Contact(a).S("carrier");
                carriers[carrier] = carriers.GetValueOrDefault(carrier) + 1;
                foreach (var k in selected.Keys)
                {
                    selected[k] += counts.L(k);
                    stage[k] += counts.L(k);
                }
            }
            if ((i + 1) % 10 == 0) Console.WriteLine($"Independent trials {i + 1}/{attempts}, successes {times.Count}");
        }
        return Fields(new
        {
            attempts,
            successes = times.Count,
            selected,
            carriers,
            expected,
            discoveryAtRequest = discovery,
            startupP95Ms = Percentile(ready, 95),
            startupToResponseP95Ms = Percentile(endToEnd, 95),
            responseP50Ms = Percentile(times, 50),
            responseP95Ms = Percentile(times, 95),
            responseP99Ms = Percentile(times, 99)
        });
    }

    private static JsonObject LossCase(string dest)
    {
        HashSet<int> received = [];
        using var socket = Udp(dest, 2);
        for (int i = 0; i < 3; i++)
        {
            socket.SendAll("test"u8);
            try { if (socket.ReadBytes(1024).AsSpan().SequenceEqual("test"u8)) break; }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { }
        }
        var payloads = new byte[200][];
        for (int i = 0; i < payloads.Length; i++)
        {
            var data = payloads[i] = RandomBytes(196);
            WriteInt32BigEndian(data, i);
            socket.SendAll(data);
            Pause(.002);
        }
        while (true)
        {
            try
            {
                var data = socket.ReadBytes(1024);
                if (data.AsSpan().SequenceEqual("test"u8)) continue;
                int i = ReadInt32BigEndian(data);
                Check(i >= 0 && i < payloads.Length && data.SequenceEqual(payloads[i]));
                received.Add(i);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { break; }
        }
        Check(received.Count > 0);
        return Fields(new { sent = payloads.Length, received = received.Count, corrupt = 0 });
    }

    private static void Topology(Options options)
    {
        int count = options.Int("--count", 100), mib = options.Int("--mib", 0), cold = options.Int("--cold", 0);
        int delay = options.Int("--delay", 0), peerDelay = options.Int("--peer-delay", delay);
        string? budget = options.Get("--max-cold-p95-ms");
        double loss = options.Number("--loss", 0);
        string mode = options.Next();
        bool baseline = options.Flag("--baseline");
        bool parallel = options.Flag("--parallel");
        bool randomHome = options.Flag("--random-home");
        string? lease = options.Get("--lease");
        options.End();
        Check(!randomHome || mode is "stacked-random" or "stacked-random-tcp" or "stacked-tcp" or "stacked-v6");
        Check(lease == null || randomHome && mode == "stacked-random" && cold == 0 && lease is "home" or "carrier" or "both");
        Check(mode is "public" or "single" or "dual" or "stacked" or "stacked-dependent" or "rewrite" or "collision" or
            "restart" or "dependent" or "blocked" or "disabled" or "cut" or "overlap" or
            "public-dependent" or "one-dependent" or "stacked-random" or "stacked-rewrite" ||
            NativeV6(mode) || PunchTcp(mode));
        Check(delay is >= 0 and <= 2000 && peerDelay is >= 0 and <= 2000 && loss is >= 0 and <= 100);
        Check(!parallel || loss == 0 && mode is not ("disabled" or "cut"));
        Check(budget == null || (cold > 0 && mode is not ("disabled" or "cut") && int.Parse(budget) >= 1));
        Check(mib is >= 0 and <= 1024 && count is >= 1 and <= 10000 && cold is >= 0 and <= 1000);
        Isolated();
        using var scope = new Scope();
        using var c = new Cluster(120, CenterIp, relay: mode != "disabled");
        Dictionary<int, Gateway> gateways = [];
        int apid = Network(scope, 1, mode, c.Port, delay, loss, gateways, randomHome);
        int bpid = Network(scope, 2, mode, c.Port, peerDelay, loss, gateways, randomHome, lease);
        Agent a, b;
        Echo echo, udp;
        using (Inside(apid)) a = c.Add("workstation", mode == "restart" ? [] : ["--udp-port", "41001"], Native);
        using (Inside(bpid))
        {
            b = c.Add("router", mode == "restart" ? [] : ["--udp-port", "41002"]);
            echo = scope.Own(new Echo());
            udp = scope.Own(new Echo("udp"));
        }
        c.Trust(a, b);
        if (PunchTcp(mode))
        {
            foreach (var node in new[] { a, b }) node.Call("paths", new { tcp = true, punch = true });
            Until(() => TcpReady(a) && TcpReady(b));
        }
        var result = Fields(new { topology = mode, baseline, delayMs = delay, peerDelayMs = peerDelay, lossPercent = loss });
        if (randomHome) result["randomHome"] = true;
        if (lease != null) result["lease"] = lease;
        try
        {
            var (service, access, dest) = echo.Link(a, b);
            var udest = udp.Link(a, b).Dest;
            if (PunchTcp(mode)) result["tcpAtRequest"] = Fields(new { source = HasTcpObservation(a), target = HasTcpObservation(b) });
            string expected = mode is "blocked" or "dependent" or "one-dependent" or "stacked-dependent"
                or "stacked-random" or "stacked-v6-filtered" or "stacked-random-tcp"
                || baseline && (NativeV6(mode) || PunchTcp(mode)) ? "relay" : "direct";
            if (lease == "both") expected = "direct";
            using (Inside(apid))
            {
                if (mode == "disabled")
                {
                    Check(Rejected(dest) && echo.Hits == 0 && a.Status().At("totals").L("relay") == 0);
                    result["denied"] = true;
                }
                else if (mode == "cut")
                {
                    List<(double First, double Last)> timings = [];
                    for (int i = 0; i < count; i++)
                    {
                        timings.Add(PathRecovery(apid, dest, a, echo));
                        Idle(a, b);
                    }
                    result["failover"] = Fields(new
                    {
                        attempts = count,
                        parallel = 8,
                        oldStreamResumed = count,
                        firstP95Seconds = Percentile(timings.Select(t => t.First), 95),
                        slowestSeconds = Math.Round(timings.Max(t => t.Last), 3)
                    });
                }
                else
                {
                    result["response"] = FirstResponse(dest, count);
                    result["totals"] = a.Status().At("totals").DeepClone();
                    if (mib > 0) result["bulk"] = Throughput(dest, mib);
                    if (loss > 0) result["udp"] = LossCase(udest);
                    else
                    {
                        using var client = Udp(udest, 10);
                        client.RoundTrip(RandomBytes(1000));
                        result["udp"] = true;
                        var flow = Applications(a).Single(f => f.S("protocol") == "udp");
                        result["udpPath"] = flow.S("path");
                        result["udpCarrier"] = flow.S("carrier");
                        result["udpFamily"] = flow.Opt("family");
                        if (parallel)
                        {
                            // Keep the UDP mapping active while additional app
                            // streams start, as in a game streaming session.
                            long hits = echo.Hits;
                            var before = a.Status().At("totals");
                            Task.WhenAll(Enumerable.Range(0, 6).Select(i => InPeer(apid, () =>
                            {
                                using var socket = Tcp(dest, [.. "parallel"u8, (byte)i]);
                                return true;
                            }))).GetAwaiter().GetResult();
                            client.RoundTrip(RandomBytes(1000));
                            var after = a.Status().At("totals");
                            long direct = after.L("direct") - before.L("direct");
                            long relay = after.L("relay") - before.L("relay");
                            result["parallel"] = Fields(new { direct, relay, accepts = echo.Hits - hits });
                            Check(direct + relay == 6 && echo.Hits == hits + 6);
                            Check((expected == "direct" ? direct : relay) == 6);
                            if (cold == 0)
                            {
                                using var last = Tcp(dest, "before revoke");
                                b.Call("disable", new { id = service.Id() });
                                Check(last.Closed() && Rejected(dest) && echo.Hits == hits + 7);
                                // A different service on this very same
                                // transport keeps its own, independent grant.
                                client.RoundTrip(RandomBytes(1000));
                                result["selectiveRevoke"] = true;
                            }
                        }
                        if (randomHome && mode == "stacked-random")
                        {
                            Check(flow.S("path") == expected);
                            if (expected == "direct") Check(flow.S("carrier") == "quic" && flow.S("family") == "ipv4");
                        }
                        if (NativeV6(mode) || PunchTcp(mode))
                        {
                            Check(flow.S("path") == expected);
                            if (expected == "direct")
                                Check(NativeV6(mode) ? flow.S("family") == "ipv6" : flow.S("carrier") == "tcp");
                        }
                    }
                    Check(result["totals"].L(expected) >= .95 * count && result["response"].I("successes") >= .99 * count);
                }
            }
            if (cold > 0 && mode is not ("cut" or "disabled"))
            {
                var runs = Independent(cold, apid, bpid, a, b, access.Id(), expected, mode, gateways);
                result["independent"] = runs;
                Check(runs.I("successes") >= .99 * cold && (mode == "collision" || runs.At("selected").L(expected) >= .95 * cold));
                if (budget != null) Check(runs.D("responseP95Ms") <= int.Parse(budget), "First response exceeded cold budget");
            }
        }
        catch
        {
            if (PunchTcp(mode)) result["tcpAtEnd"] = Fields(new { source = HasTcpObservation(a), target = HasTcpObservation(b) });
            Print(new { a = Summary(a), b = Summary(b), partial = result });
            throw;
        }
        Print(result);
    }
}
