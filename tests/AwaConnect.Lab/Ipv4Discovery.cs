namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Ipv4Discovery(Options options)
    {
        Isolated();
        if (options.Flag("--dual-return"))
        {
            V4Backup(true);
            return;
        }
        Case("Hot IPv6 path verifies IPv4 before leaving a dual NAT", () => V4Backup(false));
        NewNetwork();
        Case("IPv6 standby learns a port-dependent peer through the opposite direction", () => V4Backup(true));
        NewNetwork();
        Case("Cold synchronous helper discovery behind two stacked NATs", () => ColdHelper());
        NewNetwork();
        Case("Both public ports move behind two stacked NATs", () => ColdHelper(moved: true));
        NewNetwork();
        Case("Public initiator and port-dependent destination use reverse QUIC", () => ColdHelper(reverse: true));
        NewNetwork();
        Case("Helper shares only mutually paired edges across homes", CrossHomes);
        NewNetwork();
        Case("No implicit relay or trust in helper observations", () => ColdHelper(dependent: true));
        NewNetwork();
        Case("Private discovery defaults and blocked STUN preserve file pairing", ProbeSettings);
        NewNetwork();
        Case("One-step helper QR reuses its pinned identity without relay", HelperSetup);
        if (Environment.GetEnvironmentVariable("AWA_OLD_HELPER") is { Length: > 0 } legacy)
        {
            NewNetwork();
            Case("Original helper, new clients", () => ColdHelper(legacyServer: legacy));
            NewNetwork();
            Case("Original phone, new helper", () => ColdHelper(legacyPhone: legacy));
        }
    }

    private static JsonNode Ipv4(Agent a) => a.Status().At("nat").At("ipv4");

    private static (int Pid, Agent Client) NetworkClient(Scope scope, string root, int n, string mode, int port, string? exe = null)
    {
        int pid = Network(scope, n, mode, port);
        using var net = Inside(pid);
        var client = Fresh(scope, root, $"Device{n}", [], exe);
        client.Call("paths", new { transport = "quic" });
        return (pid, client);
    }

    private static void V4Backup(bool reverse)
    {
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        using var server = Datagram(CenterIp);
        var stun = (IPEndPoint)server.LocalEndPoint!;
        int pa = Network(scope, 1, reverse ? "public-v6" : "stacked-rewrite-v6", stun.Port);
        int pb = Network(scope, 2, reverse ? "stacked-dependent-v6" : "stacked-rewrite-v6", stun.Port);
        var a = scope.Own(new Agent(Combine(root, "host1"), Rust));
        var b = scope.Own(new Agent(Combine(root, "host2"), Rust));
        a.Init("Device1");
        b.Init("Device2");
        // Make the first deterministic verifier the public host. It cannot
        // reach the other host at the port sampled by the STUN fixture.
        if (string.CompareOrdinal(a.Id, b.Id) > 0) (a, b) = (b, a);
        using (Inside(pa)) a.Start();
        using (Inside(pb)) b.Start();
        foreach (var client in new[] { a, b }) client.Call("paths", new { transport = "quic" });
        PairFiles(root, a, b);
        Check(Ipv4(a).At("peers").S(b.Id) == "missing");
        if (!reverse) Check(Ipv4(b).At("peers").S(a.Id) == "missing");
        Echo echo;
        using (Inside(pb)) echo = scope.Own(new Echo());
        // A zero port is explicitly ephemeral across process restarts.
        string entry = echo.Link(a, b, "direct", Address(Host, Port())).Dest;
        using (Inside(pa))
        using (var original = Tcp(entry, "initial-v6"))
        {
            Check(a.Sessions.Any(s => s.Opt("family") == "ipv6" && s.S("path") == "direct"),
                $"Expected IPv6 before discovery. Sessions {string.Join(',', a.Sessions.Select(s => s.Opt("family") + "/" + s.Opt("path")))}");
            var observed = Task.Run(() => Reflect(server, null));
            a.Call("paths", new { stun = stun.ToString(), autoIpv4 = "custom" });
            Until(() => Ipv4(a).S("state") == "ready");
            // The second device joins after both initial advertisements.
            Pause(1.35);
            Check(Ipv4(b).S("state") == "off");
            b.Call("paths", new { stun = stun.ToString(), autoIpv4 = "custom" });
            var ports = observed.GetAwaiter().GetResult().Select(x => x.Port).ToHashSet();
            Check(reverse ? ports.Contains(43002) : ports.SetEquals([42001, 42002]));
            Until(() => Ipv4(a).At("peers").S(b.Id) == "verified" && Ipv4(b).At("peers").S(a.Id) == "verified",
                6, "no verified IPv4 backup on the working IPv6 connection");
            var refreshed = Task.Run(() => Reflect(server, null));
            foreach (int pid in new[] { pa, pb })
                Ip(pid, "addr", "add", "10.250.100.9/32", "dev", "lan");
            Check(refreshed.Wait(4000), "network changes did not wake automatic discovery");
            Check(refreshed.Result.Count == 2);
            Check(a.Call("pairExport", new { peer = b.Id }).B("hasPublicIpv4"));
            original.RoundTrip("ipv6-still-selected"u8);
            Check(a.Sessions.Any(s => s.Opt("family") == "ipv6"));
        }
        server.Dispose();
        foreach (var (pid, node) in new[] { (pa, a), (pb, b) })
        {
            node.Stop();
            using var net = Inside(pid);
            File.WriteAllText("/proc/sys/net/ipv6/conf/all/disable_ipv6", "1\n");
            node.Start();
        }
        Check(Ipv4(a).At("peers").S(b.Id) == "verified" && Ipv4(b).At("peers").S(a.Id) == "verified");
        Check(Listening(a) == entry, "the fixed local listener was not restored");
        using (Inside(pa))
        using (Tcp(entry, "survived-v6-loss"))
        {
            Check(a.Sessions.Any(s => s.S("path") == "direct" && s.Opt("family") == "ipv4" && s.B("offline")));
            Check(a.Status().At("totals").L("relay") == 0);
        }
        a.Call("untrust", new { id = b.Id });
        Check(!Ipv4(a).At("peers").Has(b.Id));
    }

    private static void ColdHelper(bool dependent = false, string? legacyServer = null, string? legacyPhone = null, bool moved = false, bool reverse = false)
    {
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        int port = Port();
        string mode = reverse ? "public-dependent" : dependent ? "stacked-dependent" : moved ? "stacked" : "stacked-rewrite";
        var (pa, a) = NetworkClient(scope, root, 1, mode, port);
        var (pb, b) = NetworkClient(scope, root, 2, mode, port, legacyPhone);
        // A newly confirmed file can already teach the public side a
        // working return address. Keep this a genuinely cold helper test
        // by withholding the phone uplink until the initial check expires.
        if (reverse) CutUdp(pb, true);
        PairFiles(root, a, b);
        string endpoint = Address(CenterIp, port);
        var server = new Agent(Combine(root, "relay-free"), legacyServer ?? Rust);
        var card = server.Run("helper-init", "--endpoint", endpoint).S("card");
        var helper = scope.Own(new Child([server.Exe, "--data", server.Home, "helper", "--listen", endpoint, "--allow", $"{a.Id},{b.Id}"]));
        if (reverse) Pause(1.5);
        Check(Ipv4(a).At("peers").S(b.Id) == "missing");
        a.Call("paths", new { helper = card });
        Until(() => a.Status().At("personal").At("helper").B("connected"));
        Check(a.Status().At("personal").At("helper").A("observed").Length == 0);
        // Start the dial BEFORE the other side registers.
        var waiting = InPeer(pa, () => a.Send("discover", new { id = b.Id }));
        Pause(.15);
        if (reverse) CutUdp(pb, false);
        b.Call("paths", new { helper = card });
        var result = waiting.GetAwaiter().GetResult();
        var status = a.Status().At("personal").At("helper");
        Check(status.B("coordinated") == (legacyServer == null));
        Check(status.A("active").Length == 0 && status.A("observed").Length == 1);
        Check(result.B("ok") != dependent, $"Unexpected cold helper result {result.Opt("error")}");
        Check(a.Status().At("totals").L("relay") == 0);
        if (reverse) Check(a.Event("reverse_direct"), "a reversed direct transport was required");
        if (dependent)
        {
            Check(a.Sessions.Length == 0 && !Contact(a).On("quicOpen"));
            // Reuse the same gateways, grants and helper identity. Enabling relay
            // only on the host and on one client must not route any payload.
            static JsonNode Helper(Agent node) => node.Status().At("personal").At("helper");
            helper.Dispose();
            Until(() => !Helper(a).B("connected") && !Helper(b).B("connected"));
            scope.Own(new Child([server.Exe, "--data", server.Home, "helper", "--listen", endpoint,
                "--allow", $"{a.Id},{b.Id}", "--relay"]));
            a.Call("paths", new { transport = "auto", helperRelay = true });
            b.Call("paths", new { transport = "auto" });
            Until(() => Helper(a).A("observed").Length == 1 && Helper(b).A("observed").Length == 1, 8);
            Check(Helper(a).A("active").Length == 0 && Helper(b).A("active").Length == 0);
            b.Call("paths", new { helperRelay = true });
            Until(() => Helper(a).A("active").Length == 1 && Helper(b).A("active").Length == 1, 8);
            Echo forwarded;
            using (Inside(pb)) forwarded = scope.Own(new Echo());
            using (Inside(pa))
            // The default includes two fresh checks before using an
            // explicitly permitted relay. Use the service setup allowance.
            using (var stream = Connect(forwarded.Link(a, b).Dest, 20))
            {
                stream.RoundTrip("explicit-relay"u8);
                Check(forwarded.Hits == 1 && forwarded.Count == "explicit-relay"u8.Length);
                Check(a.Sessions.Any(s => s.S("path") == "relay" && s.S("carrier") == "helper"));
                b.Call("paths", new { helperRelay = false });
                Check(stream.Closed());
            }
            return;
        }
        if (moved)
        {
            // Keep the signed pairing and stale verified entries. Change both
            // actual UDP sockets, leaving no old active path to exchange hints.
            Until(() => Ipv4(a).At("peers").S(b.Id) == "helper" && Ipv4(b).At("peers").S(a.Id) == "helper");
            a.Stop();
            b.Stop();
            a.Args = ["--udp-port", "37201"];
            b.Args = ["--udp-port", "37202"];
            using (Inside(pa)) a.Start();
            using (Inside(pb)) b.Start();
            Until(() => Ipv4(a).At("peers").S(b.Id) == "helper" && Ipv4(b).At("peers").S(a.Id) == "helper", 6);
            Check(a.Status().A("udpPorts")[0]!.GetValue<int>() == 37201 && b.Status().A("udpPorts")[0]!.GetValue<int>() == 37202);
            Check(a.Discover(b).Length == 0);
        }
        Echo echo;
        using (Inside(pb)) echo = scope.Own(new Echo());
        using (Inside(pa))
        using (var link = Tcp(echo.Link(a, b, "direct").Dest, "no-relay"))
        {
            Check(a.Sessions.Any(s => s.S("carrier") == "quic" && s.Opt("family") == "ipv4" && s.S("path") == "direct"));
            helper.Dispose();
            Until(() => !a.Status().At("personal").At("helper").B("connected"));
            if (reverse) Pause(3.2);
            link.RoundTrip("still-direct"u8);
        }
    }

    private static void CrossHomes()
    {
        using var scope = new Scope();
        var (root, a, x) = Independent(scope, "A", "X");
        var (other, b, y) = Independent(scope, "B", "Y");
        PairFiles(root, a, x);
        PairFiles(other, b, y);
        // A and B already have different independent identities.
        AddPhone(a, b, 7);
        string endpoint = Address(Host, Port());
        var server = new Agent(Combine(root, "helper"), Rust);
        string card = server.Run("helper-init", "--endpoint", endpoint).S("card");
        scope.Own(new Child([Rust, "--data", server.Home, "helper", "--listen", endpoint, "--allow", $"{a.Id},{x.Id},{b.Id},{y.Id}"]));
        foreach (var peer in new[] { a, b, x, y }) peer.Call("paths", new { helper = card });
        static bool Sees(Agent peer, params Agent[] others) => peer.Status().At("personal").At("helper").A("observed")
            .Select(s => s.GetValue<string>()).ToHashSet().SetEquals(others.Select(p => p.Id));
        Until(() => Sees(a, x, b) && Sees(b, a, y) && Sees(x, a) && Sees(y, b), 8, "discovery crossed independent grants");
        a.Call("untrust", new { id = b.Id });
        Check(Sees(a, x) && !Ipv4(a).At("peers").Has(b.Id));
        Until(() => Sees(a, x) && Sees(b, y) && Sees(x, a) && Sees(y, b), 8, "removed edge still announced");
    }

    private static void HelperSetup()
    {
        using var scope = new Scope();
        var (root, a, b) = Independent(scope);
        PairFiles(root, a, b);
        string endpoint = Address(Host, Port());
        var server = new Agent(Combine(root, "node"), Rust);
        string path = Combine(root, "helper.png");
        string output = Combine(root, "helper.log");
        string[] start = [Rust, "--data", server.Home, "helper", "--listen", endpoint, "--endpoint", endpoint, "--allow", $"{a.Id},{b.Id}"];
        string card;
        using (var child = new Child([.. start, "--png", path], output))
        {
            Until(() => { child.Alive(); return File.Exists(path) && File.ReadAllText(output).Contains("awahelp1."); });
            card = File.ReadAllLines(output).Single(s => s.StartsWith("awahelp1.", StringComparison.Ordinal));
            Check(a.Run("scan", path, "--json").S("fingerprint") == a.Call("helperPreview", new { card }).S("fingerprint"));
            Check(a.Status().At("personal")["helper"] == null);
            foreach (var p in new[] { a, b }) p.Call("paths", new { helper = card });
            Until(() => a.Status().At("personal").At("helper").A("observed").Length == 1);
            Check(!a.Status().At("personal").At("helper").B("relay"));
        }
        Until(() => !a.Status().At("personal").At("helper").B("connected"));
        string next = Combine(root, "restart.log");
        using var restart = new Child([.. start, "--qr"], next);
        Until(() => { restart.Alive(); return File.ReadAllText(next).Contains(card); });
        Until(() => a.Status().At("personal").At("helper").A("observed").Length == 1, 8);
        Check(a.Discover(b).Length == 0);
    }

    private static void ProbeSettings()
    {
        using var scope = new Scope();
        var (root, a, b) = Independent(scope);
        Check(Ipv4(a).S("provider") == "off");
        a.Error("paths", new { autoIpv4 = "custom" });
        a.Error("paths", new { autoIpv4 = "cloudflare", stun = Address(CenterIp, 3478) });
        a.Call("paths", new { autoIpv4 = "custom", stun = Address(CenterIp, 3478) });
        PairFiles(root, a, b);
        Until(() => Ipv4(a).S("state") == "unreachable");
        Check(!a.Call("pairExport", new { peer = b.Id }).B("hasPublicIpv4"));
        Check(a.Discover(b).Length == 0);
        a.Call("paths", new { stun = "off" });
        Check(Ipv4(a).S("provider") == "off");
        a.Call("paths", new { transport = "tcp", autoIpv4 = "cloudflare" });
        Check(Ipv4(a).S("state") == "transport");
        a.Call("paths", new { autoIpv4 = "off" });
    }
}
