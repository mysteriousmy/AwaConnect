namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static int CenterSockets(Agent node, int port)
    {
        string root = "/proc/" + node.Process.Id;
        var links = new HashSet<string>();
        foreach (var fd in Directory.EnumerateFiles(Combine(root, "fd")))
            try
            {
                if (new FileInfo(fd).LinkTarget is { } value) links.Add(value);
            }
            catch (FileNotFoundException) { }
        string remote = $"0100007F:{port:X4}";
        return File.ReadLines(Combine(root, "net/tcp")).Skip(1)
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Count(fields => fields[2] == remote && fields[3] == "01" && links.Contains($"socket:[{fields[9]}]"));
    }

    private static void Preflight(Options options)
    {
        Case("Bounded relay preparation and cancellation", () =>
        {
            using var c = new Cluster();
            using var echo = new Echo();
            using var scope = new Scope();
            var (a, b) = c.Pair();
            var (_, route, dest) = echo.Link(a, b, "relay");
            Until(() => CenterSockets(a, c.Port) == 1);
            using (Suspend(b))
            {
                Socket[] streams = [.. Enumerable.Range(0, 12).Select(_ => scope.Own(Connect(dest, 4)))];
                foreach (var stream in streams) stream.SendAll("unissued"u8);
                Until(() => a.Sessions.Length == 12, 2);
                Until(() => CenterSockets(a, c.Port) == 5, 1.5, "Expected one control and four preflight connections");
                for (int i = 0; i < 4; i++)
                {
                    Check(CenterSockets(a, c.Port) == 5);
                    Check(a.Sessions.All(s => s.S("path") == "opening" && s.L("until") == 0 && s.L("sent") == 0));
                    Pause(.05);
                }
                a.Call("disable", new { id = route.Id() });
                Until(() => a.Sessions.Length == 0 && CenterSockets(a, c.Port) == 1);
                Check(streams.All(s => s.Closed()));
            }
            Until(() => b.Sessions.Length == 0);
            a.Call("enable", new { id = route.Id() });
            string address = Await(() => a.Status().A("accesses")[0].Opt("bound"));
            using (Tcp(address, "authorized"))
                Check(echo.Hits == 1 && echo.Count == "authorized".Length && a.Status()["totals"].L("relay") == 1);
            Until(() => CenterSockets(a, c.Port) == 1 && CenterSockets(b, c.Port) == 1);
        });
        Case("Unselected relay leaves no extra sockets", () =>
        {
            using var c = new Cluster();
            using var echo = new Echo();
            using var scope = new Scope();
            var (a, b) = c.Pair();
            string[] dests = [echo.Link(a, b).Dest, echo.Link(a, b, "direct").Dest];
            Socket[] streams;
            using (Suspend(b))
            {
                streams = [.. dests.Select(dest => scope.Own(Connect(dest, 4)))];
                foreach (var stream in streams) stream.SendAll("pending"u8);
                Until(() => a.Sessions.Length == streams.Length);
                for (int i = 0; i < 4; i++) { Check(CenterSockets(a, c.Port) == 1); Pause(.05); }
                Check(echo.Hits == 0);
            }
            foreach (var stream in streams) Check(stream.Exact(7).AsSpan().SequenceEqual("pending"u8));
            Check(a.Status()["totals"].L("relay") == 0 && echo.Hits == streams.Length);
        });
    }

    private static void Limits(Options options)
    {
        Case("Limited relay slot and recovery", () =>
        {
            using var c = new Cluster(limits: ["--max-relays", "1"]);
            using var echo = new Echo();
            var (a, b) = c.Pair();
            string relay = echo.Link(a, b, "relay").Dest, direct = echo.Link(a, b, "direct").Dest;
            using (var first = Tcp(relay))
            {
                Check(Rejected(relay) && a.Event("capacity") && echo.Hits == 1);
                using (Tcp(direct)) first.RoundTrip("existing"u8);
            }
            Idle(a, b);
            using (Tcp(relay)) Check(echo.Hits == 3);
        });
        Case("Bidirectional per-session byte ceiling", () =>
        {
            const int limit = 131072;
            using var c = new Cluster(limits: ["--relay-bytes", limit.ToString()]);
            using var echo = new Echo();
            var (a, b) = c.Pair();
            string dest = echo.Link(a, b, "relay").Dest;
            using (var client = Tcp(dest))
            {
                var block = RandomBytes(8192);
                int count = 0;
                for (int i = 0; i < 10; i++)
                {
                    try { client.RoundTrip(block); count += block.Length; }
                    catch (EndOfStreamException) { break; }
                    catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.Shutdown) { break; }
                }
                Check(count > limit / 4 && count < limit / 2 && client.Closed());
            }
            Idle(a, b);
            using (Tcp(dest)) Check(echo.Hits == 2);
        });
        Case("Shared relay rate and revocation under backpressure", () =>
        {
            using var c = new Cluster(lease: 15, limits: ["--relay-mbps", "2"]);
            using var echo = new Echo();
            var (a, b) = c.Pair();
            string dest = echo.Link(a, b, "relay").Dest;
            var block = RandomBytes(128 * 1024);
            using var one = Tcp(dest);
            using var two = Tcp(dest);
            double start = Now;
            Parallel.Invoke(() => one.RoundTrip(block), () => two.RoundTrip(block));
            double elapsed = Now - start;
            Check(elapsed is > 1.75 and < 7);
            Console.WriteLine($"Shared 2 Mbps, 512 KiB {elapsed:F3}s");
            one.SendAll(block);
            two.SendAll(block);
            start = Now;
            c.Admin("revoke", "--id", a.Id);
            Idle(a, b, 4);
            Check(Now - start < 5 && Rejected(dest));
        });
        Case("Atomic offline changes to limits preserve identity", () =>
        {
            using var c = new Cluster();
            var initial = c.AdminJson("info");
            var config = initial.At("config");
            Check(config.I("maxRelays") == 128 && config.L("relayBytes") == 64L << 30 && config.I("relayMbps") == 0);
            void Refuse(string key, int value)
            {
                Check(c.Execute("limits", "--" + key, value.ToString()).Code != 0);
                Check(JsonNode.DeepEquals(initial, c.AdminJson("info")));
            }
            Refuse("max-relays", 8);
            c.Stop();
            Refuse("max-relays", 0);
            Refuse("max-relays", 129);
            Refuse("relay-mbps", -2);
            Refuse("relay-mbps", 100001);
            Refuse("relay-bytes", 1024);
            c.Admin("limits", "--max-relays", "2", "--relay-mbps", "12", "--relay-bytes", "1048576");
            var updated = c.AdminJson("info");
            config["maxRelays"] = 2;
            config["relayMbps"] = 12;
            config["relayBytes"] = 1048576;
            Check(config.Same(updated["config"]) && initial.S("fingerprint") == updated.S("fingerprint"));
            c.Start();
            var (a, b) = c.Pair();
            using var echo = new Echo();
            using (Tcp(echo.Link(a, b, "relay").Dest)) Check(echo.Hits == 1);
        });
    }
}
