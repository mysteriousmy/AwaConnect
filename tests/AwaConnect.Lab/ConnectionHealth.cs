namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void ConnectionHealth(Options options)
    {
        Isolated();
        using var scope = new Scope();
        var (_, a, b) = Independent(scope, "desk", "home");
        var offer = b.Call("pairExport", new { days = 7, autoReply = true });
        JsonNode sent;
        using (Blackout())
        {
            var first = ScanRequest(a, offer);
            a.Call("pairCancel", new { ticket = first["ticket"] });
            Check(a.Status()["pairExchange"] == null);
            sent = ScanRequest(a, offer);
            Until(() => a.Status()["pairExchange"]?["round"]?.GetValue<int>() > 1);
            var pending = a.Status().At("pairExchange");
            Check(pending.S("phase") == "sending" && pending.I("remaining") is > 0 and < 30);
            Check(a.Status().A("devices").Length == 0 && b.Status()["pairExchange"].S("phase") == "listening");
        }
        Until(() => a.Status()["pairExchange"].S("phase") == "waiting");
        Check(b.Status()["pairExchange"].S("fingerprint") == sent.S("fingerprint"));
        Check(a.Status().A("devices").Length == 0 && b.Status().A("devices").Length == 0);
        ConfirmPair(b, offer, sent);
        Until(() => a.Status().B("direct") && b.Status().B("direct"));
        Console.WriteLine("Delayed QR delivery, cancellation and explicit confirmation passed");
        Case("Share additions, pause, resume, removal and expiry", () => Notices(a, b));
        using var echo = new Echo();
        var (_, _, dest) = echo.Link(a, b, "direct", Address(Host, Port()));
        using var stream = Tcp(dest, "connected");
        using (Blackout()) Pause(.6);
        stream.RoundTrip("1"u8);
        Check(Contact(a).B("quicOpen") && Contact(b).B("quicOpen"));
        double elapsed;
        using (Blackout())
        {
            double start = Now;
            Until(() => Contact(a).On("interrupted") && Contact(b).On("interrupted"), 5);
            foreach (var node in new[] { a, b })
            {
                Check(!Contact(node).B("quicOpen"));
                var sessions = node.Sessions;
                Check(sessions.Length != 0 && sessions.All(s => s.B("interrupted")));
            }
            elapsed = Now - start;
        }
        stream.RoundTrip("2"u8);
        Until(() => Contact(a).B("quicOpen") && Contact(b).B("quicOpen"));
        Console.WriteLine($"Both peers marked interruption in {elapsed:F2}s. Existing stream recovered.");
    }

    private static void Notices(Agent a, Agent b)
    {
        JsonNode Changed(string kind, JsonNode? previous = null)
        {
            var notice = Await(() =>
            {
                var item = Contact(a)["catalog"];
                return item.Opt("change") == kind && !JsonNode.DeepEquals(item, previous) ? item : null;
            }, 5, "No notice of type " + kind);
            Check(notice.AsObject().Count == 2 && notice.Id().Length == 16);
            Check(a.Status().A("accesses").Length == 0 && Contact(b)["catalog"] == null);
            return notice;
        }

        var app = b.Call("preset", new { name = "Moonlight", host = Host, allow = new[] { a.Id }, preset = "moonlight" });
        var first = Changed("added");
        Check(!Contact(a).B("quicOpen") && (Contact(a)["at"]?.GetValue<long>() ?? 0) == 0);
        Check(a.Discover(b).Length == 1);
        Until(() => Contact(a).B("quicOpen") && Contact(b).B("quicOpen"));
        b.Call("sharing", new { enabled = false });
        var second = Changed("removed", first);
        Check(a.Discover(b).Length == 0);
        b.Call("sharing", new { enabled = true });
        var third = Changed("added", second);
        Check(!JsonNode.DeepEquals(first, third));
        b.Call("disable", new { id = app.Id() });
        var fourth = Changed("removed", third);
        Check(a.Discover(b).Length == 0);
        using var echo = new Echo();
        echo.Publish(b, a, expires: Epoch + 4);
        Changed("removed", Changed("added", fourth));
        Check(a.Discover(b).Length == 0);
    }

    private static void EnableTcp(Agent node, bool punch = true)
    {
        node.Call("paths", new { transport = "tcp", punch });
        Until(() => node.Status()["personal"]!["tcpPorts"]![0]!.GetValue<int>() > 0);
    }

    private static IDisposable ReverseOnly(Agent target)
    {
        int port = target.Status()["personal"]!["tcpPorts"]![0]!.GetValue<int>();
        return Filter("asym", $"tcp dport {port} tcp flags & (syn | ack) == syn drop");
    }

    private static void PeerUpdates(Options options)
    {
        Isolated();
        Case("Cold TCP path", () => ChangeTransport(false));
        Case("QUIC to TCP", () => ChangeTransport(true));
    }

    private static void ChangeTransport(bool warm)
    {
        using var scope = new Scope();
        var (root, a, b) = Independent(scope);
        PairFiles(root, a, b);
        if (warm)
        {
            a.Discover(b);
            Until(() => Contact(a).B("quicOpen"));
        }
        EnableTcp(a);
        Check(a.Error("discover", new { id = b.Id }) == "tcp_unavailable");
        EnableTcp(b);
        using (ReverseOnly(b))
        {
            a.Discover(b);
            Until(() => b.Event("tcp_coordinated"));
        }
        Check(Contact(a).S("carrier") == "tcp");
        foreach (var node in new[] { a, b })
        {
            var status = node.Status();
            Check(status.Id() == node.Id);
            Check(!status["personal"].B("lan") && status["personal"].S("transport") == "tcp");
        }
        using var echo = new Echo();
        var (service, _, dest) = echo.Link(a, b);
        using (Tcp(dest, "fixed tcp")) Check(a.Sessions.Any(s => s.S("carrier") == "tcp"));
        using (Blackout())
        {
            a.Discover(b);
            b.Discover(a);
            Check(Contact(a).S("carrier") == "tcp" && Contact(b).S("carrier") == "tcp");
        }
        using var another = new Echo();
        var (_, _, other) = another.Link(a, b);
        using (var connection = Tcp(dest, "before withdrawal"))
        {
            b.Call("remove", new { id = service.Id() });
            Check(connection.Closed());
        }
        Until(() => a.Status().A("accesses")[0].B("withdrawn"));
        Check(string.IsNullOrEmpty(a.Status().A("accesses")[0].Opt("bound")));
        try { using var probe = Connect(dest); throw new LabError("Withdrawn listener still accepts connections"); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { }
        Tcp(other, "not affected").Dispose();
        a.Restart();
        Check(a.Status().A("accesses")[0].B("withdrawn"));
    }
}
