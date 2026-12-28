namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static bool TcpReady(Agent node) => node.Status()["personal"]?["tcpPorts"]?[0]?.GetValue<int>() > 0;
    private static bool HasFlow(Agent node, string protocol, string path, string carrier) =>
        node.Sessions.Any(s => s.S("protocol") == protocol && s.S("path") == path && s.S("carrier") == carrier);

    private static void PinnedTransports()
    {
        using var center = new Cluster(serveArgs: ["--quic-port", "41003"]);
        using var echo = new Echo();
        var (a, b) = center.Pair();
        foreach (var node in new[] { a, b }) node.Call("paths", new { tcp = true });
        Until(() => TcpReady(a) && TcpReady(b));
        var (service, _, dest) = echo.Link(a, b);
        void Verify(string path, string carrier)
        {
            a.Discover(b);
            var last = Contact(a);
            Check(last.S("path") == path && last.S("carrier") == carrier);
            using var fresh = Tcp(dest, "new flow");
            Check(HasFlow(a, "tcp", path, carrier));
        }

        a.Run("paths", "--transport", "quic");
        Check(a.Status()["personal"].S("transport") == "quic");
        Check(a.Error("discover", new { id = b.Id, mode = "relay" }) == "path_conflict");
        using (var active = Tcp(dest, "original"))
        {
            a.Call("paths", new { transport = "tcp" });
            Check(a.Error("paths", new { tcp = false }) == "path_conflict");
            Verify("direct", "tcp");
            active.RoundTrip("still"u8);
            b.Call("paths", new { tcp = false });
            Check(a.Error("discover", new { id = b.Id }) == "tcp_unavailable");
            Check(Rejected(dest));
            b.Call("paths", new { tcp = true });
            Until(() => TcpReady(b));
            a.Call("paths", new { transport = "quic" });
            Verify("direct", "quic");
            foreach (var carrier in new[] { "tcp", "wss", "h2", "quic" })
            {
                a.Call("paths", new { transport = "relay", carrier });
                Check(a.Error("discover", new { id = b.Id, mode = "direct" }) == "path_conflict");
                Verify("relay", carrier);
            }
        }
        a.Call("paths", new { transport = "auto", carrier = "auto" });
        b.Call("disable", new { id = service.Id() });
        Console.WriteLine("Pinned direct and relay transports passed, active stream retained");
    }

    private static void NoUdp(Options options)
    {
        int cycles = options.Int("--cycles", 1);
        Check(cycles is >= 1 and <= 32);
        Isolated();
        PinnedTransports();
        using var c = new Cluster(serveArgs: ["--quic-port", "41003"]);
        using var echo = new Echo();
        using var audio = new Echo("udp");
        var a = c.Add("workstation", ["--udp-port", "41001"], Native);
        var b = c.Add("home", ["--udp-port", "41002"]);
        c.Trust(a, b);
        foreach (var node in new[] { a, b }) node.Call("paths", new { tcp = true, punch = true });
        Until(() => TcpReady(a) && TcpReady(b));
        using var cut = Filter("noup", "udp dport { 41001, 41002, 41003 } drop");
        JsonNode? Notice() => Contact(a)["catalog"];
        JsonNode Changed(JsonNode? previous, string kind) => Await(() =>
        {
            var current = Notice();
            return current.Opt("change") == kind && !JsonNode.DeepEquals(current, previous) ? current : null;
        }, 9, "Missing " + kind + " notice with UDP disabled");
        void DirectoryChange(JsonNode? previous, JsonNode service)
        {
            var added = Changed(previous, "added");
            b.Call("disable", new { id = service.Id() });
            Changed(added, "removed");
        }
        a.Call("paths", new { transport = "quic" });
        Check(a.Error("discover", new { id = b.Id }) == "direct_unreachable");
        a.Call("paths", new { transport = "auto" });
        var (tcp, _, direct) = echo.Link(a, b, "direct");
        using (Tcp(direct, "tcp tls")) Check(HasFlow(a, "tcp", "direct", "tcp"));
        DirectoryChange(null, tcp);
        for (int i = 0; i < cycles; i++)
        {
            var before = Notice();
            var (udp, route, datagrams) = audio.Link(a, b, "direct");
            // Keep the first mapping open while a second client and a
            // directory notification need their own authenticated flow.
            using (var sock = Udp(datagrams))
            using (var other = Udp(datagrams))
            {
                try
                {
                    sock.RoundTrip("audio"u8);
                    other.RoundTrip("second"u8);
                    sock.RoundTrip("still"u8);
                }
                catch (SocketException error)
                {
                    // Keep the first datagram and the 5 s deadline meaningful.
                    // Report only counters and state transitions, never credentials.
                    Console.Error.WriteLine($"UDP echo {error.SocketErrorCode}, target hits {audio.Hits}");
                    var attempt = a.Status().A("attempts").SingleOrDefault(t => t.S("route") == route.Id());
                    Console.Error.WriteLine($"Cycle {i+1}, channel {attempt?["channelUs"]}, target {attempt?["targetUs"]}, error {attempt?["error"]}");
                    foreach (var node in new[] { a, b })
                    {
                        Console.Error.WriteLine(Fields(Summary(node)));
                        foreach (var s in node.Sessions)
                            Console.Error.WriteLine($"{s.Opt("protocol")} {s.Opt("path")} {s.Opt("carrier")} sent={s["sent"]} received={s["received"]} setupUs={s["setupUs"]}");
                    }
                    throw;
                }
                Check(a.Sessions.Count(s => s.S("protocol") == "udp" && s.S("path") == "direct" && s.S("carrier") == "tcp") == 2);
            }
            DirectoryChange(before, udp);
        }
        var prior = Notice();
        var (service, _, relay) = echo.Link(a, b, "relay");
        using (Tcp(relay, "h2 auto")) Check(HasFlow(a, "tcp", "relay", "h2"));
        DirectoryChange(prior, service);
        Console.WriteLine("UDP blocked, TCP and UDP over direct TLS and HTTP/2 relay fallback passed");
    }
}
