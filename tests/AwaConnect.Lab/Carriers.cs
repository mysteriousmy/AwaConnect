namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Carriers(Options args)
    {
        bool quic = args.Flag("--quic");
        List<(string, string)> pairs = [("tcp", "tcp"), ("wss", "h2"), ("h2", "wss"), ("auto", "auto")];
        if (quic) pairs.AddRange([("quic", "quic"), ("quic", "h2")]);
        using var center = new Cluster(serveArgs: quic ? ["--quic-port", Port().ToString()] : []);
        using var echo = new Echo();
        var (a, b) = center.Pair();
        var (_, _, dest) = echo.Link(a, b, "relay");
        foreach (var (left, right) in pairs)
        {
            a.Call("paths", new { carrier = left });
            b.Call("paths", new { carrier = right });
            using var stream = Tcp(dest, "relay");
            stream.RoundTrip(RandomBytes(300000));
            foreach (var (node, expected) in new[] { (a, left), (b, right) })
            {
                string actual = expected == "auto" ? (quic ? "quic" : "h2") : expected;
                Check(node.Sessions.Any(s => s.S("path") == "relay" && s.S("carrier") == actual));
            }
            stream.Shutdown(SocketShutdown.Send);
            Check(stream.ReadBytes(1).Length == 0);
            Console.WriteLine($"Authenticated relay {left} + {right} passed");
        }
        if (quic) RelayConfiguration();
    }

    private static void RelayConfiguration()
    {
        int alternate = Port();
        using var center = new Cluster(120, dashboard: true, serveArgs: ["--stun-alt-port", alternate.ToString()]);
        var (a, b) = center.Pair();
        foreach (var node in new[] { a, b })
            node.Call("paths", new { transport = "relay", carrier = "auto" });
        void Published(int port) => Until(() => a.Status().I("relayQuicPort") == port && b.Status().I("relayQuicPort") == port,
            message: "Clients did not receive the new UDP relay port");
        void Idle() => Until(() => center.Api("state")["network"].A("connections").Length == 0);
        void EmptyCatalog(string protocol)
        {
            var result = a.Call("discover", new { id = b.Id });
            Check(result.A("items").Length == 0 && result.S("path") == "relay" && result.S("carrier") == protocol);
            Idle();
            foreach (var agent in new[] { a, b })
            {
                var contact = Contact(agent);
                Check(contact.On("relayVerified") && !contact.On("quicOpen") && contact.S("carrier") == protocol);
                Check(contact.At("traffic").L("sent") == 0 && contact.At("traffic").L("received") == 0);
                Check(agent.Status()["totals"].L("relay") == 0);
            }
        }
        JsonNode Set(int previous, int port, int expect = 204) =>
            center.Api("relay/quic", new { previous, port }, expect);
        Published(0);
        EmptyCatalog("h2");
        var view = center.Api("state");
        Check(view.On("quicSupported") && !view.On("quicFixed"));
        foreach (int invalid in new[] { 1, 65536, center.Port, alternate })
            Check(Set(0, invalid, 400).S("code") == "quic_invalid");
        int first = Port();
        Set(0, first);
        Published(first);
        EmptyCatalog("quic");
        using (var occupied = Datagram())
        {
            int port = ((IPEndPoint)occupied.LocalEndPoint!).Port;
            Check(Set(first, port, 409).S("code") == "quic_bind");
        }
        Check(Set(0, first, 409).S("code") == "quic_changed");
        using var echo = new Echo();
        var (_, _, dest) = echo.Link(a, b, "relay");
        using (var stream = Tcp(dest, "relay"))
        {
            stream.RoundTrip(RandomBytes(4096));
            Check(Set(first, 0, 409).S("code") == "quic_busy");
            stream.RoundTrip(RandomBytes(4096));
        }
        Idle();
        foreach (var agent in new[] { a, b })
        {
            Until(() => agent.Sessions.Length == 0);
            var traffic = Contact(agent).At("traffic");
            const int payload = 5 + 2 * 4096; // Tcp sends "relay" on open.
            Check(traffic.L("sent") == payload && traffic.L("received") == payload);
        }
        int next = Port();
        Set(first, next);
        Published(next);
        using (Datagram(Host, first)) { }
        Check(!Contact(a).On("relayVerified"));
        Check(center.AdminJson("info")["config"].I("quicPort") == next);
        center.Start();
        Check(center.Api("state").I("quicPort") == next);
        center.Stop();
        using (Datagram(Host, next))
        {
            center.Start();
            var degraded = center.Api("state");
            Check(degraded["quicPort"] == null && degraded.At("config").I("quicPort") == next);
            Check(Set(0, next, 409).S("code") == "quic_bind");
            Set(0, 0);
            Check(!center.AdminJson("info")["config"].Has("quicPort"));
        }
        Set(0, next);
        Until(() => a.Online() && b.Online(), timeout: 20);
        Set(next, 0);
        Published(0);
        using (Datagram(Host, next)) { }
        using (var stream = Tcp(dest, "relay"))
        {
            stream.RoundTrip(RandomBytes(4096));
            Check(a.Sessions.Any(s => s.S("carrier") == "h2"));
        }
        center.Start(new() { ["AWA_QUIC_PORT"] = first.ToString() });
        Check(center.Api("state").On("quicFixed"));
        Check(Set(first, 0, 409).S("code") == "quic_fixed");
        Check(!center.AdminJson("info")["config"].Has("quicPort"));
        Console.WriteLine("Hot QUIC port change, rollback, active grants, idle confirmation and H2 fallback passed");
    }

    // Only run the marked tour from a trusted checkout, in an isolated loopback lab.
    private static void Quickstart(Options options)
    {
        Check(Euid() != 0, "Run the tour as an ordinary Linux user");
        string doc = Read(Combine(Root, "docs/quickstart.md"));
        string body = doc.Split("<!-- begin-verified-tour -->")[1].Split("<!-- end-verified-tour -->")[0];
        var blocks = Regex.Matches(body, @"^```bash\n(.+?)^```$", RegexOptions.Multiline | RegexOptions.Singleline);
        Check(blocks.Count == 3);
        var before = Run("ip", "-o", "link");
        string script = string.Join("\n", blocks.Select(m => m.Groups[1].Value));
        var proc = Command(["unshare", "--user", "--map-root-user", "--net", "--pid", "--fork",
            "--kill-child", "--mount-proc", "bash", "-ec", "ip link set lo up; exec bash -s"],
            script, timeout: 90, cwd: Root);
        Check(before == Run("ip", "-o", "link"));
        var lines = proc.Value.Split('\n');
        Check(lines.Count(s => s == "AwaConnect OK") == 2);
        Check(lines.Count(s => s == "approved") == 2 && lines.Count(s => s == "revoked") == 1);
        Check(lines[^1].Replace(" ", "").Contains("\"state\":\"revoked\""));
        Console.WriteLine("Passed two approvals, fixed port, HTTP echo over auto + relay, disable and revoke");
    }
}
