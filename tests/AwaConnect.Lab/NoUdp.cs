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
        var before = Notice();
        var (udp, _, datagrams) = audio.Link(a, b, "direct");
        using (var sock = Udp(datagrams))
        {
            sock.RoundTrip("audio"u8);
            Check(HasFlow(a, "udp", "direct", "tcp"));
        }
        DirectoryChange(before, udp);
        before = Notice();
        var (service, _, relay) = echo.Link(a, b, "relay");
        using (Tcp(relay, "h2 auto")) Check(HasFlow(a, "tcp", "relay", "h2"));
        DirectoryChange(before, service);
        Console.WriteLine("UDP blocked, TCP and UDP over direct TLS and HTTP/2 relay fallback passed");
    }
}
