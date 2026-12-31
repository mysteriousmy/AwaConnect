namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static string[] AdapterCommand(Agent node, JsonNode plan) =>
        [node.Exe, .. plan.A("args").Select(s => s.GetValue<string>())];

    private static Child Adapter(Scope scope, int pid, Agent node, string id, params string[] extra)
    {
        var plan = node.Call("networkPlan", new { id });
        Child adapter;
        using (Inside(pid)) adapter = scope.Own(new Child([.. AdapterCommand(node, plan), .. extra]));
        Until(() =>
        {
            adapter.Alive();
            return node.Status().A("adapters").Any(route => route.ToString() == id);
        });
        return adapter;
    }
    private static void Stopped(Child child, double seconds = 3) =>
        Check(child.Process.WaitForExit((int)(seconds * 1000)) && child.Process.ExitCode == 0);

    private static int AdapterCount(int pid) =>
        Regex.Matches(InNet(pid, ["ip", "-o", "link"]).Text, @"(?m)^\d+: awa").Count;
    private static void Ping(int pid, string ip, int timeout = 1, int size = 56) =>
        InNet(pid, ["ping", "-c", "1", "-W", timeout.ToString(), "-s", size.ToString(), ip]);

    private static Echo Nas(Scope scope, int home, bool restrict)
    {
        int nas = Machine(scope);
        Wire(home, "home", nas, "eth0", "192.168.77.1", "192.168.77.20");
        Forward(home);
        if (restrict) Nft(home, """
            table inet fw4 {
                chain forward { type filter hook forward priority filter; policy drop; }
            }
            """);
        using var ns = Inside(nas);
        return scope.Own(new Echo(host: "192.168.77.20"));
    }

    private static void Household(Options options)
    {
        Isolated();
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        (int, Agent) Device(int index, string name)
        {
            int pid = Machine(scope);
            string prefix = "10.20." + index;
            Wire(0, name, pid, "lan", prefix + ".1", prefix + ".2");
            Ip(pid, "route", "add", "default", "via", prefix + ".1");
            using var ns = Inside(pid);
            return (pid, c.Add(name));
        }
        var (hp, home) = Device(1, "Home");
        var (lp, laptop) = Device(2, "Laptop");
        var (pp, phone) = Device(3, "Phone");
        var target = Nas(scope, hp, false);
        c.Trust(home, laptop);
        c.Trust(home, phone);
        var group = home.Call("publishMesh", new { name = "Family", allow = new[] { laptop.Id, phone.Id } });
        var gateway = home.Call("publishMesh", new { name = "NAS", allow = new[] { laptop.Id }, subnet = "192.168.77.20/32" });
        home.Error("publishMesh", new { name = "Extra", allow = new[] { laptop.Id }, subnet = "192.168.77.0/24" });
        var addresses = home.Status()["personal"].At("addresses");
        Check(addresses.AsObject().Select(pair => pair.Value!.ToString()).Distinct().Count() == 3);
        var view = home.Call("networkPlan", new { id = group.Id() });
        Check(view.A("links").Length == 2);
        using (Inside(hp))
        {
            var bad = AdapterCommand(home, view);
            bad[^1] += "1";
            Check(Command(bad, timeout: 4, ok: false).Code != 0);
        }
        Check(home.Status().A("adapters").Length == 0);
        var worker = Adapter(scope, hp, home, group.Id());
        foreach (var (pid, client) in new[] { (lp, laptop), (pp, phone) })
        {
            var available = client.Discover(home);
            Check(available.Length == (client == laptop ? 2 : 1));
            var routes = available.Select(item => client.Call("connect", new { code = item["code"] }).Id()).ToArray();
            Check(client.Status()["personal"]!["addresses"].S(home.Id) == addresses.S(home.Id));
            Adapter(scope, pid, client, routes[0]);
        }
        Until(() => home.Sessions.Count(s => s.S("protocol") == "ip") == 3);
        foreach (int pid in new[] { hp, lp, pp }) Check(AdapterCount(pid) == 1);
        Ping(lp, addresses.S(home.Id));
        Ping(pp, addresses.S(home.Id));
        using (Inside(lp)) Tcp(target.Address).Dispose();
        bool LocalRoute(int pid, string address) => !InNet(pid, ["ip", "route", "get", address]).Text.Contains("awa");
        Check(LocalRoute(pp, "192.168.77.20"));
        home.Call("disable", new { id = gateway.Id() });
        Until(() => home.Status().A("adapters").Length == 2);
        home.Call("untrust", new { id = laptop.Id });
        Until(() => home.Status().A("adapters").Length == 1);
        worker.Alive();
        Ping(pp, addresses.S(home.Id));
        Until(() => LocalRoute(hp, addresses.S(laptop.Id)));
        home.Call("untrust", new { id = phone.Id });
        Stopped(worker);
        Console.WriteLine("Three devices, one TUN per node, NAS-only route and selective withdrawal passed");
    }

    private static void Mesh(Options options)
    {
        Isolated();
        Case("Atomic presets, LAN ACL, fragmented UDP and TUN", NetworkSharing);
        NewNetwork();
        Case("QUIC through a destination-dependent NAT", () => ReversePath(false));
        NewNetwork();
        Case("Reverse QUIC without peer address indications", () => ReversePath(true));
        NewNetwork();
        Case("Independent TCP withdrawal without reverse notifications", IndependentWithdrawal);
    }

    private static void ReversePath(bool forceReverse)
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        int pa = Network(scope, 1, "public", c.Port), pb = Network(scope, 2, "dependent", c.Port);
        // A return indication may reveal a fresh endpoint before the
        // scheduled reverse dial. Test that race in the ordinary case.
        // In the second case remove only the peer's 20-byte indications.
        // Keep the reverse handshake, data, and center signaling intact.
        if (forceReverse) Nft(pa, """
            table ip reverse_test {
                chain input {
                    type filter hook input priority 0; policy accept;
                    ip saddr 198.51.100.2 udp length 28 drop
                }
            }
            """);
        Agent a, b;
        Echo echo;
        using (Inside(pa)) a = c.Add("Laptop", exe: Native);
        using (Inside(pb))
        {
            b = c.Add("Home");
            echo = scope.Own(new Echo());
        }
        c.Trust(a, b);
        using (Inside(pa))
        using (Tcp(echo.Link(a, b).Dest))
        {
            var stream=a.Sessions.Single(s=>s.S("protocol")=="tcp");
            bool reverse=a.Event("reverse_direct");
            Console.WriteLine(reverse ? "Reverse handshake won" : "Forward handshake won");
            Check(stream.S("path")=="direct" && (!forceReverse || reverse),
                $"TCP path {stream.S("path")}, reverse event {reverse}");
        }
    }

    private static void NetworkSharing()
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        int pa = Network(scope, 1, "dual", c.Port), pb = Network(scope, 2, "dual", c.Port);
        var target = Nas(scope, pb, true);
        Agent a, b;
        Echo echo;
        using (Inside(pa)) a = c.Add("Laptop", exe: Native);
        using (Inside(pb))
        {
            b = c.Add("Home");
            echo = scope.Own(new Echo("udp"));
        }
        c.Trust(a, b);
        var batch = b.Call("preset", new { name = "Game", preset = "moonlight", host = Host, allow = new[] { a.Id } });
        echo.Publish(b, a);
        b.Call("publish", new { name = "Private", protocol = "tcp", target = "127.0.0.1:4321", allow = Array.Empty<string>() });
        Check(batch.I("count") == 7);
        var items = a.Discover(b);
        string code = batch.S("code");
        Check(items.Length == 2 && items[0].S("code") == code);
        Check(a.Call("preview", new { code }).S("preset") == "moonlight");
        using (Inside(pa))
        using (Datagram(Host, 48010))
        {
            Check(a.Error("connect", new { code }) == "port_busy");
            Check(a.Status().A("accesses").Length == 0);
        }
        var group = a.Call("connect", new { code });
        Check(group.A("addresses").Length == 7);
        using (Inside(pa))
        {
            a.Stop();
            using var busy = Datagram(Host, 48010);
            a.Start();
            Until(a.Online);
            var list = a.Status().A("accesses");
            // The group is atomic, but only the conflicting UDP listener is busy.
            Check(list.Length == 7 && list.All(x => x["bound"] == null));
            var failed = list.Single(x => x.S("error") == "port_busy");
            Check(failed.S("listen") == "127.0.0.1:48010" && failed.At("share").S("protocol") == "udp");
            Check(list.Count(x => x.S("error") == "bundle_pending") == 6);
        }
        a.Call("enable", new { id = group.Id() });
        Check(a.Status().A("accesses").Count(x => x["bound"] != null && x["error"] == null) == 7);
        foreach (var cidr in new[] { "192.168.84.1/24", "192.168.84.2/32", "192.168.84.3/32" })
            Ip(pa, "addr", "add", cidr, "dev", "lo");
        const string bind = "192.168.84.1", source = "192.168.84.2";
        var shared = a.Call("connect", new { code, bind, source });
        a.Call("disable", new { id = shared.Id() });
        Check(a.Status().A("accesses").Count(x => x.B("enabled")) == 7);
        a.Call("remove", new { id = shared.Id() });
        Check(a.Status().A("accesses").Length == 7);
        a.Call("disable", new { id = group.Id() });
        Check(!a.Status().A("accesses").Any(x => x.B("enabled")));
        a.Call("enable", new { id = group.Id() });
        Check(JsonNode.DeepEquals(a.Call("connect", new { code })["ids"], group["ids"]));
        a.Call("remove", new { id = group.Id() });
        Check(a.Status().A("accesses").Length == 0);
        code = items[1].S("code");
        var bridge = a.Call("connect", new { code, port = 24500, bind, source });
        using (Inside(pa))
        using (var client = Datagram(source))
        using (var denied = Datagram("192.168.84.3"))
        {
            var dest = IPEndPoint.Parse(bridge.A("addresses")[0].ToString());
            denied.SendTo("denied"u8, dest);
            client.SendTo("permitted"u8, dest);
            Check(client.ReadBytes(64).AsSpan().SequenceEqual("permitted"u8) && echo.Hits == 1);
        }
        a.Call("remove", new { id = bridge.Id() });
        var clash = b.Call("publishNetwork", new { name = "Overlap", peer = a.Id, subnet = "10.1.0.0/24" });
        var rejected = a.Call("connect", new { code = clash["code"] });
        var review = a.Call("networkPlan", new { id = rejected.Id() });
        // A new conflict can appear after the user reviewed a free alias.
        var collision = review.At("plan").S("alias");
        Ip(pa, "route", "add", "blackhole", collision);
        var conflicts = a.Call("networkPlan", new { id=rejected.Id() }).A("conflicts");
        Check(conflicts.Length == 1 && conflicts[0].ToString() == rejected.Id());
        Check(a.Fails("network", "up", "Overlap", "--json") == "subnet_overlap");
        using (Inside(pa))
        {
            var result = Command(AdapterCommand(a, review), timeout: 4, ok: false);
            Check(result.Code != 0 && result.Error.Contains("subnet_overlap"));
        }
        Check(a.Run("network", "alias", "Overlap", "auto", "--json").S("alias") != collision);
        Check(a.Call("networkPlan", new { id=rejected.Id() }).A("conflicts").Length == 0);
        Ip(pa, "route", "del", "blackhole", collision);
        Check(a.Status().A("adapters").Length == 0);
        a.Call("remove", new { id = rejected.Id() });
        b.Call("remove", new { id = clash.Id() });
        Console.WriteLine("Atomic restart, LAN source filter and route conflict checks passed");
        string address = "";
        foreach (string mode in new[] { "direct", "relay" })
        {
            address = a.Call("connect", new { code, mode }).A("addresses")[0].ToString();
            using var ns = Inside(pa);
            using var client = Udp(address, 4);
            foreach (int size in new[] { 0, 1101, 1392, 4096, 7300, 16384 }) client.RoundTrip(RandomBytes(size));
        }
        string route = items[1].S("mapping");
        b.Call("permit", new { id = route, allow = new[] { a.Id }, expires = 0 });
        string latest = b.Call("export", new { id = route }).S("code");
        string refreshed = a.Call("connect", new { code = latest }).A("addresses")[0].ToString();
        Check(refreshed == address && a.Error("connect", new { code }) == "stale_share");
        using (Inside(pa))
        using (var client = Udp(refreshed, 4)) client.RoundTrip("new-policy"u8);
        Console.WriteLine("Catalog, ACL, policy refresh and fragmented UDP direct + relay passed");
        foreach (string mode in new[] { "direct", "relay" })
        {
            string? subnet = mode == "direct" ? "192.168.77.0/24" : null;
            var share = b.Call("publishNetwork", new { name = "Home", peer = a.Id, subnet });
            var access = a.Call("connect", new { code = share["code"], mode });
            Check(access.B("adapter"));
            var home = Adapter(scope, pb, b, share.Id());
            var laptop = Adapter(scope, pa, a, access.Id());
            bool Active() => a.Sessions.Any(s => s.S("protocol") == "ip" && s.S("path") == mode);
            Until(Active);
            Ping(pa, share["network"].S("host"), 2, 1392);
            if (subnet != null)
            {
                Ping(pa, "192.168.77.20", 2);
                using (Inside(pa)) Tcp(target.Address, RandomBytes(8192)).Dispose();
            }
            b.Call("disable", new { id = share.Id() });
            Stopped(home);
            Until(() => !Active());
            a.Call("networkDown", new { id = access.Id() });
            Stopped(laptop);
            a.Call("remove", new { id = access.Id() });
            Check(!InNet(pb, ["nft", "list", "ruleset"]).Text.Contains("awaconnect-"));
            Check(AdapterCount(pa) == 0 && AdapterCount(pb) == 0);
            Console.WriteLine($"{mode} IP tunnel, revocation and cleanup passed");
        }
    }
}
