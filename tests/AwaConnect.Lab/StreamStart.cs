namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static readonly string[] DirectRelay = ["direct", "relay"];
    private static void Idle(Agent a, Agent b, double timeout = 7) =>
        Until(() => a.Sessions.Length == 0 && b.Sessions.Length == 0, timeout);

    private static IDisposable Suspend(params Agent[] agents)
    {
        var resume = new Finally(() =>
        {
            foreach (var node in agents)
                if (!node.Process.HasExited) Signal(node.Process, 18);
        });
        try
        {
            foreach (var node in agents)
            {
                var process = node.Process;
                Signal(process, 19);
                // Confirm the whole thread group is stopped before queuing bytes.
                Until(() =>
                {
                    node.Service!.Alive();
                    try
                    {
                        return Directory.GetDirectories($"/proc/{process.Id}/task").All(thread =>
                            File.ReadLines(Combine(thread, "status")).Single(s => s.StartsWith("State:")).Split()[1] == "T");
                    }
                    catch (FileNotFoundException) { return false; }
                });
            }
            return resume;
        }
        catch { resume.Dispose(); throw; }
    }

    private static Socket Bound(string ip = Host, int port = 0, bool listen = false)
    {
        var addr = IPAddress.Parse(ip);
        var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(addr, port));
            if (listen) socket.Listen(128);
            socket.Timeout(5);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static JsonNode Share(Agent b, Agent a, Socket listener, string name, string protocol = "tcp") =>
        b.Call("publish", new { name, protocol, allow = new[] { a.Id }, target = listener.LocalEndPoint!.ToString(), expires = 0 });

    private static void Prefix(Options options)
    {
        Case("Refused connections release the relay slot", RelayRefusal);
        Case("TCP preface, half-close and exact counters", HalfCloseCounters);
        Case("Server sends the first bytes", ServerBanner);
        Case("Reused connections still require the current policy", ReusePolicy);
        Case("Refused targets do not replay queued bytes", SingleDelivery);
    }

    private static void RelayRefusal()
    {
        using var c = new Cluster(limits: ["--max-relays", "1"]);
        using var unused = Bound();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var service = Share(b, a, unused, "closed");
        int[] sizes = [1, 4095, 4096, 4097, 65536];
        foreach (var path in DirectRelay.Reverse())
        {
            var route = a.Attach(service, path);
            for (int i = 0; i < int.Parse(Env("AWA_REFUSALS") ?? "32"); i++)
            {
                using (var stream = Connect(route.S("bound"), 5))
                {
                    stream.SendAll(RandomBytes(sizes[i % sizes.Length]));
                    Check(stream.Closed());
                }
                Idle(a, b);
                var last = Latest(a, route.Id());
                Check(last.S("error") == "target_refused" && last!["targetUs"] == null && last["replyUs"] == null);
            }
        }
        using var healthy = Tcp(echo.Link(a, b, "relay").Dest, "healthy");
        Check(echo.Hits == 1 && a.Status()["totals"].L("relay") == 1);
    }

    private static void HalfCloseCounters()
    {
        byte[] tail = "response-after-eof"u8.ToArray();
        int[] sizes = [0, 1, 4095, 4096, 4097, 32000, 131073];
        using var c = new Cluster();
        using var echo = new Echo(trailer: tail, chunk: 701);
        var (a, b) = c.Pair();
        long attempts = 0, received = 0, sent = 0;
        foreach (string path in DirectRelay)
        {
            string dest = echo.Link(a, b, path).Dest;
            foreach (int n in sizes)
            {
                using var stream = Connect(dest, 6);
                var data = RandomBytes(n);
                stream.SendAll(data);
                stream.Shutdown(SocketShutdown.Send);
                Check(stream.Exact(n + tail.Length).SequenceEqual(data.Concat(tail)));
                Check(stream.ReadBytes(1).Length == 0);
                sent += n;
                received += n + tail.Length;
                attempts++;
            }
            Idle(a, b);
            var left = a.Status().At("totals");
            var right = b.Status().At("totals");
            Check(left.L("sent") == sent && right.L("received") == sent);
            Check(left.L("received") == received && right.L("sent") == received);
            Check(echo.Hits == attempts && echo.Count == sent);
            Check(left.L(path) == sizes.Length && right.L(path) == sizes.Length);
        }
    }

    private static void ServerBanner()
    {
        using var c = new Cluster();
        using var listener = Bound(listen: true);
        var (a, b) = c.Pair();
        foreach (string path in DirectRelay)
        {
            var route = a.Attach(Share(b, a, listener, "banner"), path);
            using var client = Connect(route.S("bound"), 5);
            using var server = listener.Accept();
            server.Timeout(5);
            server.SendAll("Hello"u8);
            Check(client.Exact(5).AsSpan().SequenceEqual("Hello"u8));
            server.Shutdown(SocketShutdown.Send);
            Check(client.ReadBytes(1).Length == 0);
            client.SendAll("thanks"u8);
            client.Shutdown(SocketShutdown.Send);
            Check(server.Exact(6).AsSpan().SequenceEqual("thanks"u8));
            Check(server.ReadBytes(1).Length == 0);
        }
    }

    private static void ReusePolicy()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        foreach (var path in DirectRelay)
        {
            var (service, access, dest) = echo.Link(a, b, path);
            Tcp(dest, "valid").Dispose();
            Idle(a, b);
            var before = (a.Status()["totals"].L("sent"), echo.Hits, echo.Count);
            using (Suspend(b))
            using (var stream = Connect(dest, 5))
            {
                stream.SendAll(RandomBytes(8192));
                Until(() => a.Sessions.Length > 0);
                a.Call("disable", new { id = access.Id() });
                Check(stream.Closed());
            }
            Idle(a, b);
            b.Call("permit", new { id = service.Id(), allow = Array.Empty<string>() });
            a.Call("enable", new { id = access.Id() });
            dest = a.Status().A("accesses").Single(x => x.Id() == access.Id()).S("bound");
            Check(Rejected(dest));
            Check(before == (a.Status()["totals"].L("sent"), echo.Hits, echo.Count));
        }
    }

    private static void SingleDelivery()
    {
        using var c = new Cluster();
        var (a, b) = c.Pair();
        foreach (var mode in new[] { "auto", "direct", "relay" })
        {
            using var temp = new Echo();
            var (_, access, dest) = temp.Link(a, b, mode);
            temp.Dispose();
            foreach (int n in new[] { 1, 4096, 65536 })
            {
                using var stream = Connect(dest, 5);
                stream.SendAll(RandomBytes(n));
                Check(stream.Closed());
                Idle(a, b);
                var status = a.Status();
                var attempt = status.A("attempts").First(x => x.S("route") == access.Id());
                Check(attempt.S("error") == "target_refused" && attempt.S("path") == (mode == "auto" ? "direct" : mode));
                Check(attempt["targetUs"] == null && attempt["replyUs"] == null);
                Check(status["totals"].L("direct") + status["totals"].L("relay") == 0);
            }
        }
    }

    private static JsonNode? Latest(Agent node, string route) =>
        node.Status().A("attempts").FirstOrDefault(s => s.S("route") == route);
}
