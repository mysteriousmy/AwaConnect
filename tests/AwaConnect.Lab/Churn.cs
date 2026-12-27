namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static readonly string[] TrafficPaths = ["direct", "relay"];
    private static JsonNode[] Applications(Agent n) => n.Sessions.Where(s => s.S("protocol") != "catalog").ToArray();
    private static void CheckMix(JsonNode[] sessions)
    {
        Check(sessions.Length == 4);
        foreach (var path in TrafficPaths)
            foreach (var p in new[] { "tcp", "udp" })
                Check(sessions.Count(s => s.S("path") == path && s.S("protocol") == p) == 1);
    }

    private static bool Roster(JsonNode state) => state.S("phase") == "online" &&
        state.A("devices").FirstOrDefault().On("online");

    private static void Churn(Options options)
    {
        int seconds = options.Int("--seconds", 150), period = options.Int("--period", 75);
        Check(seconds >= 15 && period >= 15);
        using var c = new Cluster(lease: 12);
        using var echo = new Echo();
        using var udp = new Echo("udp");
        var (a, b) = c.Pair();
        Agent[] peers = [a, b];
        string[] tcpDest = TrafficPaths.Select(mode => echo.Link(a, b, mode).Dest).ToArray();
        string[] udpDest = TrafficPaths.Select(mode => udp.Link(a, b, mode).Dest).ToArray();
        double start = Now;
        int cycles = 0;
        while (Now - start < seconds)
        {
            double target = start + Math.Min((cycles + 1) * period, seconds);
            var changing = peers[cycles % 2];
            double elapsed;
            using (var group = new Scope())
            {
                Socket[] Open() => tcpDest.Select(dest => group.Own(Tcp(dest))).ToArray();
                var old = Open();
                var sources = udpDest.Select(d => group.Own(Udp(d))).ToArray();
                void Packets() { foreach (var socket in sources) socket.RoundTrip(RandomBytes(512)); }
                Packets();
                var active = Applications(a);
                CheckMix(active);
                var original = active.ToDictionary(s => s.Id(), s => s.L("until"));
                bool Draining(JsonNode[] list)
                {
                    var entries = list.Where(s => s.B("draining")).ToArray();
                    return entries.Length == 4 && entries.All(s => original.GetValueOrDefault(s.Id()) == s.L("until"));
                }
                double clock = Now;
                changing.Call("reconnect");
                Until(() => peers.Select(n => n.Status()).All(s => Roster(s) && Draining(s.A("sessions"))), 5, "Incorrect grants during reconnect");
                var fresh = Open();
                elapsed = Math.Round((Now - clock) * 1000, 2);
                foreach (var stream in old.Concat(fresh)) stream.RoundTrip(RandomBytes(4096));
                Packets();
                long limit = original.Values.Max();
                Until(() =>
                {
                    var live = Applications(a);
                    Check(Draining(live));
                    return live.Count(s => !s.B("draining") && s.L("until") > limit) == 2;
                }, 9, "New grants did not renew");
                foreach (var stream in old) Check(stream.Closed(8));
                Until(() => peers.All(n => Applications(n).Length == 2), 5);
                Check(Epoch >= limit);
                foreach (var stream in fresh) stream.RoundTrip(RandomBytes(4096));
                Packets();
                var current = Applications(a);
                CheckMix(current);
                Check(current.All(s => !original.ContainsKey(s.Id()) && !s.B("draining")));
                foreach (var flow in current.Where(s => s.S("protocol") == "udp")) a.Call("disconnect", new { id = flow.Id() });
            }
            Idle(a, b);
            cycles++;
            Check(echo.Hits == cycles * 4 && udp.Hits == cycles * 6);
            Check(echo.Count == (4096 * 6 + 16) * cycles && udp.Count == 512 * 6 * cycles);
            Pause(target - Now);
            var sampled = peers.Select(n => n.Status()).ToArray();
            foreach (var s in sampled)
            {
                Check(s.S("phase") == "online" && s.A("sessions").Length == 0);
                Check(TrafficPaths.All(path => s["totals"].L(path) == 4 * cycles));
            }
            Print(new
            {
                round = cycles,
                elapsed = Math.Round(Now - start, 2),
                reconnected = changing == a ? "desktop" : "router",
                freshMs = elapsed,
                flows = cycles * 8,
                tcpBytes = echo.Count,
                udpBytes = udp.Count,
                pressure = sampled.Select(s => s["pressure"]),
                resources = Resources(c)
            });
        }
    }

    private static HashSet<string> Sessions(Agent[] peers)
    {
        HashSet<string>? previous = null;
        foreach (var n in peers)
        {
            var flows = Applications(n);
            CheckMix(flows);
            Check(!flows.Any(s => s.B("draining")));
            var ids = flows.Select(s => s.Id()).ToHashSet();
            Check(ids.Count == 4 && (previous == null || ids.SetEquals(previous)));
            previous = ids;
        }
        return previous!;
    }

    // Reuse the same UDP source sockets after killing and restarting each side.
    // The first application message, with no retry, must restore all four paths.
    private static void Restarts(Options options)
    {
        int count = options.Int("--count", 4);
        double period = options.Number("--period", 1);
        Check(count >= 1 && period is >= .2 and <= 600);
        Isolated();
        using var c = new Cluster(lease: 30);
        using var echo = new Echo();
        using var udp = new Echo("udp");
        using var lifetime = new Scope();
        var (a, b) = c.Pair();
        Agent[] peers = [a, b];
        var routes = TrafficPaths.Select((mode, i) => (
            Dest: echo.Link(a, b, mode, Address(Host, 19340 + i)).Dest,
            Source: lifetime.Own(Udp(udp.Link(a, b, mode, Address(Host, 19342 + i)).Dest, 6)))).ToArray();
        static void Packet(Socket sock) => sock.RoundTrip(RandomBytes(512));
        double start = Now;
        (Scope Group, Socket[] Streams) Begin(bool first)
        {
            var group = new Scope();
            try
            {
                List<Socket> sockets = [];
                foreach (var (dest, source) in routes)
                {
                    if (first) Packet(source);
                    sockets.Add(group.Own(Tcp(dest, RandomBytes(64))));
                    if (!first) Packet(source);
                }
                return (group, sockets.ToArray());
            }
            catch { group.Dispose(); throw; }
        }
        var (active, streams) = Begin(false);
        long packets = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var old = Sessions(peers);
                var peer = peers[i % 2];
                double before = Now;
                peer.Process.Kill();
                Check(peer.Process.WaitForExit(5000));
                peer.Start();
                Until(() => peers.All(n => Roster(n.Status())), 10, "Both rosters must be online");
                double online = Now;
                var previous = streams;
                bool udpFirst = (i & 2) != 0;
                double received;
                using (var oldGroup = active)
                {
                    (active, streams) = Begin(udpFirst);
                    received = Now;
                    foreach (var stream in previous) Check(stream.Closed(), "Old stream survived peer process exit");
                }
                var current = Sessions(peers);
                Check(!current.Overlaps(old));
                Check(echo.Hits == 2 * (i + 2) && udp.Hits == echo.Hits + packets);
                double deadline = start + (i + 1) * period;
                while (deadline > Now)
                {
                    Pause(Math.Min(12, deadline - Now));
                    foreach (var stream in streams) stream.RoundTrip(RandomBytes(4096));
                    foreach (var (_, source) in routes) Packet(source);
                    Check(Sessions(peers).SetEquals(current));
                    packets += 2;
                }
                Check(echo.Hits == 2 * (i + 2) && echo.Count == 64 * echo.Hits + 4096 * packets);
                Check(udp.Hits == 2 * (i + 2) + packets && udp.Count == 512 * udp.Hits);
                Print(new
                {
                    round = i + 1,
                    elapsed = Math.Round(Now - start, 2),
                    restart = peer == a ? "desktop" : "router",
                    udpFirst,
                    onlineMs = Math.Round((online - before) * 1000, 2),
                    fourEchoesMs = Math.Round((received - before) * 1000, 2),
                    oldClosed = true,
                    tcpBytes = echo.Count,
                    udpBytes = udp.Count,
                    pressure = peers.Select(n => n.Status()["pressure"]),
                    resources = Resources(c)
                });
            }
        }
        finally { active.Dispose(); }
    }
}
