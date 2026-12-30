namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Ports(Options options)
    {
        foreach (var protocol in new[] { "tcp", "udp" })
            Case($"Preferred receiver port ({protocol})", () => PreferredPort(protocol));
        Case("Preferred receiver port respects fixed listeners after restart", PreferredPortOrder);
        foreach (var protocol in new[] { "tcp", "udp" })
            foreach (var mode in new[] { "direct", "auto" })
                Case($"First request after publisher crash ({protocol}, {mode})", () => FirstRequest(protocol, mode));
        Case("Same UDP source port after publisher restart", SameSource);
        Case("Reconnect keeps the leased stream alive", ReconnectStream);
        Case("Stable QUIC ports without flash rewrites", StablePorts);
        Case("An occupied port never changes fixed-port policy", BusyPort);
        Case("Reserved access takes precedence over a cached port", ReservedAccess);
        Case("Invalid or linked hints cannot overwrite foreign data", LinkedHint);
    }

    private static void PreferredPort(string protocol)
    {
        using var c = new Cluster();
        var (a, b) = c.Pair();
        int port = Port();
        string wanted = Address(Host, port);
        // Both agents use the same isolated namespace. A distinct loopback
        // address lets us occupy the recipient's port independently.
        using var echo = new Echo(protocol, "127.0.0.2", port: port);
        var published = b.Run("publish", "--name", "Demo", "--protocol", protocol,
            "--target", echo.Address, "--allow", a.Id, "--same-port");
        string code = published.S("code");
        var offer = a.Discover(b).Single();
        Check(offer.I("preferredPort") == port && offer.S("code") == code);
        Check(a.Call("preview", new { code }).I("preferredPort") == port);
        Check(!Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(code.AsSpan(5)))
            .Contains("127.0.0.2"));
        void Verify(string address)
        {
            using var client = Connect(address, udp: protocol == "udp");
            client.RoundTrip("echo"u8);
        }
        string Bound() => a.Status().A("accesses").Single().S("bound");
        string id;
        using (var busy = new Echo(protocol, port: port))
        {
            Check(a.Error("connect", new { code, port }) == "port_busy");
            var result = a.Call("connect", new { code });
            id = result.Id();
            string fallback = result.A("addresses").Single().ToString();
            Check(fallback != wanted && fallback == Bound() && IPEndPoint.Parse(fallback).Port > 0);
            Verify(fallback);
            Check(busy.Hits == 0 && echo.Hits == 1);
            Check(a.Call("connect", new { code }).Id() == id && Bound() == fallback);
        }
        a.Restart();
        Until(() => a.Online() && Member(a, b).B("online"));
        Check(Bound() == wanted);
        Verify(wanted);
        // Pinning the automatically chosen port and returning to auto must
        // not compete with our own listener, even after a policy edit.
        a.Call("connect", new { code, port });
        Check(Bound() == wanted && a.Status().A("accesses").Single().S("listen") == wanted);
        Verify(wanted);
        a.Call("edit", new { id, listen = Address(Host, 0) });
        Check(Bound() == wanted && a.Status().A("accesses").Single().S("listen") == Address(Host, 0));
        Verify(wanted);
        int explicitPort = Port();
        string manual = Address(Host, explicitPort);
        a.Call("connect", new { code, port = explicitPort });
        Check(Bound() == manual);
        Verify(manual);
        b.Run("permit", "--id", published.Id(), "--allow", a.Id, "--same-port", "false");
        var plain = a.Discover(b).Single();
        Check(plain["preferredPort"] == null && plain.S("code") != code);
        a.Call("connect", new { code = plain.S("code") });
        Check(Bound() == manual);
        a.Call("remove", new { id });
        b.Call("permit", new { id = published.Id(), allow = new[] { a.Id }, samePort = true });
        var updated = b.Call("export", new { id = published.Id() });
        Check(a.Attach(updated).S("bound") == wanted);
        Verify(wanted);
    }

    private static void PreferredPortOrder()
    {
        using var c = new Cluster();
        var (a, b) = c.Pair();
        int port = Port();
        string fixedAddress = Address(Host, port);
        using var first = new Echo("udp", "127.0.0.2");
        using var second = new Echo("udp", "127.0.0.3", port: port);
        a.Attach(first.Publish(b, a), listen: fixedAddress);
        var offer = b.Call("publish", new { name = "Second", protocol = "udp", target = second.Address,
            samePort = true, allow = new[] { a.Id } });
        string id = a.Attach(offer).Id();
        a.Restart();
        Until(() => a.Online() && Member(a, b).B("online"));
        var entries = a.Status().A("accesses");
        Check(entries.Single(x => x.Id() != id).S("bound") == fixedAddress);
        string fallback = entries.Single(x => x.Id() == id).S("bound");
        Check(fallback != fixedAddress);
        using var stream = Udp(fallback);
        stream.RoundTrip("second"u8);
        Check(second.Hits == 1 && first.Hits == 0);
    }

    private static void Crash(Agent node)
    {
        node.Process.Kill();
        Check(node.Process.WaitForExit(5000));
    }

    private static void RestartPublisher(Agent a, Agent b)
    {
        Crash(b);
        Until(() => !Member(a, b).B("online"));
        b.Start();
        Until(() => b.Online() && Member(a, b).B("online"));
    }

    private static void FirstRequest(string protocol, string mode)
    {
        using var c = new Cluster(lease: 30);
        using var echo = new Echo(protocol);
        var (a, b) = c.Pair();
        string dest = echo.Link(a, b, mode).Dest;
        string file = b.FileAt("quic-ports.json"), saved = Read(file);
        void Request(string value)
        {
            using var socket = protocol == "tcp" ? Connect(dest) : Udp(dest, 4);
            socket.RoundTrip(Encoding.UTF8.GetBytes(value));
        }
        Request("before");
        RestartPublisher(a, b);
        Check(saved == Read(file));
        Request("after");
        var totals = a.Status().At("totals");
        Check(totals.I("direct") == 2 && totals.I("relay") == 0 && echo.Hits == 2 && echo.Count == "beforeafter".Length);
    }

    private static void SameSource()
    {
        using var c = new Cluster(lease: 30);
        using var echo = new Echo("udp");
        var (a, b) = c.Pair();
        using var client = Udp(echo.Link(a, b, "direct").Dest, 3);
        client.RoundTrip("before"u8);
        string previous = a.Sessions[0].Id();
        RestartPublisher(a, b);
        client.RoundTrip("after"u8);
        Check(a.Sessions.Single().Id() != previous && a.Status()["totals"].I("direct") == 2);
        Check(echo.Hits == 2 && echo.Count == "beforeafter".Length);
    }

    private static void ReconnectStream()
    {
        using var c = new Cluster(lease: 20);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string dest = echo.Link(a, b, "direct").Dest;
        using var stream = Tcp(dest, "before");
        var original = a.Sessions[0];
        b.Call("reconnect");
        Until(() => a.Sessions[0].B("draining"));
        Until(() => b.Online() && Member(a, b).B("online"));
        using var fresh = Tcp(dest, "fresh");
        stream.RoundTrip("original"u8);
        var old = a.Sessions.Single(s => s.Id() == original.Id());
        Check(old.B("draining") && old.L("until") == original.L("until") && echo.Hits == 2);
    }

    private static int Hint(string path) => ReadJson(path)[0]!.GetValue<int>();
    private static void StablePorts()
    {
        using var c = new Cluster();
        var a = c.Add("portable", exe: Native);
        string path = a.FileAt("quic-ports.json"), original = Read(path);
        int first = Hint(path);
        Check(first >= 32768 && Run("stat", "-c", "%a", path) == "600");
        string before = Run("stat", "-c", "%i %y", path);
        foreach (bool crash in new[] { false, true })
        {
            if (crash) Crash(a); else a.Stop();
            a.Start();
            Until(a.Online);
            Check(Read(path) == original && Run("stat", "-c", "%i %y", path) == before);
            try { using var other = Datagram(Host, first); throw new LabError("QUIC port not held"); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { }
        }
    }

    private static void BusyPort()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string path = a.FileAt("quic-ports.json");
        int port = Hint(path);
        a.Stop();
        using var busy = Datagram(Host, port);
        void Start(params string[] args)
        {
            a.Args = args;
            a.Restart();
            Until(a.Online);
        }
        Start("--udp-port", port.ToString());
        Check(!a.Status().B("direct") && a.Event("udp_port_busy"));
        Start("--udp-port", "0");
        Check(a.Status().B("directIpv4") && Hint(path) == port);
        Start();
        Check(Hint(path) != port);
        using var stream = Tcp(echo.Link(a, b, "direct").Dest);
        Check(a.Status()["totals"].I("direct") == 1);
    }

    private static void ReservedAccess()
    {
        using var c = new Cluster();
        using var echo = new Echo("udp");
        var (a, b) = c.Pair();
        int port = Port();
        string dest = echo.Link(a, b, "direct", Address(Host, port)).Dest;
        a.Stop();
        string path = a.FileAt("quic-ports.json");
        File.WriteAllText(path, $"[{port},0]");
        a.Start();
        Until(a.Online);
        Until(() => a.Status().A("accesses")[0]["bound"] != null);
        Check(Hint(path) != port);
        using var client = Udp(dest);
        client.RoundTrip("retained"u8);
    }

    private static void PrivateFile(string path, string value)
    {
        File.WriteAllText(path, value);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path, (UnixFileMode)0x180);
    }

    private static void LinkedHint()
    {
        using var c = new Cluster();
        var a = c.Add("router");
        a.Stop();
        string path = a.FileAt("quic-ports.json");
        File.WriteAllText(path, new string('[', 40));
        a.Start();
        Until(a.Online);
        Check(a.Status().B("directIpv4"));
        a.Stop();
        string unrelated = c.FileAt("unrelated");
        PrivateFile(unrelated, "leave this unchanged");
        foreach (bool symlink in new[] { false, true })
        {
            File.Delete(path);
            if (symlink) File.CreateSymbolicLink(path, unrelated);
            else Run("ln", unrelated, path);
            a.Start();
            Until(a.Online);
            Check(a.Status().B("directIpv4") && Read(unrelated) == "leave this unchanged");
            Run("test", path, "-ef", unrelated);
            a.Stop();
        }
    }
}
