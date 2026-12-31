namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void IndependentAliases()
    {
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        var (hp, home) = HouseholdDevice(scope, root, 1, "HomePC");
        var (ap, laptop) = HouseholdDevice(scope, root, 2, "Laptop");
        var (bp, phone) = HouseholdDevice(scope, root, 3, "Phone");
        AddPhone(home, laptop, 7);
        AddPhone(home, phone, 7);
        var nas = Nas(scope, hp, false);
        int nearby = Machine(scope);
        Wire(ap, "nearby", nearby, "eth0", "192.168.77.100", "192.168.77.20");
        var site = home.Call("publishMesh", new {
            name = "Servers", allow = new[] { laptop.Id, phone.Id }, subnet = "192.168.77.0/24"
        });
        Adapter(scope, hp, home, site.Id());
        JsonNode Access(Agent receiver) => receiver.Call("connect", new {code = receiver.Discover(home).Single()["code"]});
        var a = Access(laptop);
        var b = Access(phone);
        Check(a.S("alias") == "10.230.77.0/24" && b["alias"] == null);
        var left = Adapter(scope, ap, laptop, a.Id());
        var right = Adapter(scope, bp, phone, b.Id());
        Until(() => home.Sessions.Count(s => s.S("protocol") == "ip") == 2);
        Check(HasRoute(ap, "192.168.77.20", "nearby"));
        Ping(ap, "10.230.77.20");
        Ping(bp, "192.168.77.20");
        using (Inside(ap)) using (Tcp("10.230.77.20:" + IPEndPoint.Parse(nas.Address).Port)) { }
        using (Inside(bp)) using (Tcp(nas.Address)) { }
        Check(nas.Hits == 2);
        laptop.Call("networkDown", new {id=a.Id()});
        Stopped(left);
        right.Alive();
        Check(!HasRoute(ap, "10.230.77.20", Nic(a.Id())) && HasRoute(ap, "192.168.77.20", "nearby"));
        Ping(bp, "192.168.77.20");
        Console.WriteLine("Independent pairs reached the same NAS via separate receiver choices. Stopping one preserved the other.");
    }

    private static void TwoGateways(string? legacy)
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (hp, home) = VirtualNode(scope, c, 1);
        var (bp, branch) = VirtualNode(scope, c, 2, legacy);
        var (ap, laptop) = VirtualNode(scope, c, 3);
        var first = Nas(scope, hp, false);
        var second = Nas(scope, bp, false);
        const string subnet = "192.168.77.20/32";
        const string pin = "10.240.77.20/32", other = "10.230.77.20/32";
        void Publish(int pid, Agent node, string name)
        {
            c.Trust(node, laptop);
            var share = node.Call("publishMesh", new { name, allow = new[]{laptop.Id}, subnet });
            Adapter(scope, pid, node, share.Id());
        }
        Publish(hp, home, "Home");
        Publish(bp, branch, "Branch");
        var a = laptop.Run("use", home.Id, "Home", "--json");
        Check(a["alias"] == null && a.S("subnet") == subnet);
        // Even an explicitly paused entry should keep its address on resume.
        laptop.Call("disable", new {id = a.Id()});
        var b = laptop.Run("use", branch.Id, "Branch", "--mode", "relay", "--json");
        Check(b.S("alias") == other);
        Check(laptop.Fails("network", "alias", "Branch", "off", "--json") == "subnet_overlap");
        laptop.Call("enable", new {id = a.Id()});
        Check(laptop.Run("network", "lookup", "Home", "192.168.77.20", "--json").S("local") == "192.168.77.20");
        Check(laptop.Run("network", "alias", "Home", "auto", "--json").S("alias") != other);
        Check(laptop.Run("network", "alias", "Home", "off", "--json")["alias"] == null);
        Check(laptop.Run("use", home.Id, "Home", "--alias", pin, "--json").S("alias") == pin);
        Check(laptop.Run("network", "ls", "--json").A("networks").Length == 2);
        Check(laptop.Run("network", "lookup", "Branch", "192.168.77.20", "--json").S("local") == "10.230.77.20");
        Check(laptop.Fails("network", "lookup", "Branch", "192.168.77.21", "--json") == "invalid_subnet");
        var plan = laptop.Run("network", "plan", "Home", "--json");
        Check(plan.ToString().Contains(other) && plan.ToString().Contains(pin));
        var worker = Adapter(scope, ap, laptop, a.Id());
        // New sessions are visible while their path is still "opening".
        // Check both gateways and the pinned relay in the same snapshot.
        Until(() =>
        {
            var links = laptop.Sessions.Where(s => s.S("protocol") == "ip").ToArray();
            return links.Length == 2
                && links.Any(s => s.S("peer") == home.Id && s.S("path") != "opening")
                && links.Any(s => s.S("peer") == branch.Id && s.S("path") == "relay");
        }, message: "Both gateway links must be ready and Branch must use the relay");
        var nic = Nic(a.Id());
        void Use(string prefix, Echo server)
        {
            string ip = prefix.Split('/')[0];
            Check(HasRoute(ap, ip, nic));
            Ping(ap, ip);
            using var ns = Inside(ap);
            using var connection = Tcp(ip + ":" + IPEndPoint.Parse(server.Address).Port, "same host IP");
        }
        Check(!HasRoute(ap, "192.168.77.20", nic) && !HasRoute(ap, "10.230.77.21", nic));
        Use(pin, first);
        Use(other, second);
        Check(first.Hits == 1 && second.Hits == 1);
        home.Call("disable", new { id = home.Status().A("services").Single().Id() });
        Check(laptop.Discover(home).Length == 0);
        Until(() => !HasRoute(ap, "10.240.77.20", nic));
        worker.Alive();
        Use(other, second);
        Check(first.Hits == 1 && second.Hits == 2);
        Console.WriteLine("Two gateways with the same /32: CLI auto/manual, grouped aliases and selective withdrawal passed");
    }

    private static void SubnetAliases()
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (hp, gateway) = VirtualNode(scope, c, 1);
        var (ap, laptop) = VirtualNode(scope, c, 2);
        var (_, guest) = VirtualNode(scope, c, 3);
        c.Trust(gateway, laptop);
        c.Trust(gateway, guest);
        Ip(hp, "link", "add", "br-test", "type", "bridge");
        Bind(hp, "br-test", "192.168.1.1");
        Forward(hp);
        (int Pid, Echo Tcp, Echo Udp) Server(int suffix)
        {
            int pid = Machine(scope);
            string end = "sw" + suffix, ip = "192.168.1." + suffix;
            Ip(hp, "link", "add", end, "type", "veth", "peer", "name", "eth0", "netns", pid.ToString());
            Ip(hp, "link", "set", end, "master", "br-test");
            Ip(hp, "link", "set", end, "up");
            Bind(pid, "eth0", ip);
            using var _ = Inside(pid);
            return (pid, scope.Own(new Echo("tcp", ip, port:8080)), scope.Own(new Echo("udp", ip, port:8080)));
        }
        var first = Server(20);
        var second = Server(21);
        int nearby = Machine(scope);
        Wire(ap, "nearby", nearby, "eth0", "192.168.1.100", "192.168.1.20");
        Echo local;
        using (Inside(nearby)) local = scope.Own(new Echo("tcp", "192.168.1.20", port:8080));
        const string subnet = "192.168.1.0/24";
        var lan = gateway.Call("publishMesh", new { name="Servers", allow=new[]{laptop.Id}, subnet });
        var host = Adapter(scope, hp, gateway, lan.Id());
        var offer = laptop.Discover(gateway).Single();
        Check(guest.Discover(gateway).Length == 0);
        Check(offer["alias"] == null && offer.At("network").S("subnet") == subnet);
        Ip(ap, "route", "add", "blackhole", "10.230.1.0/24");
        var saved = laptop.Call("connect", new { code=offer["code"] });
        string id = saved.Id(), alias = saved.S("alias");
        Check(alias == "10.231.1.0/24" && saved.S("subnet") == subnet);
        Check(laptop.Error("networkAlias", new { id, alias="off" }) == "subnet_overlap");
        Check(laptop.Error("networkAlias", new { id, alias="10.240.0.0/16" }) == "invalid_alias");
        Check(laptop.Error("networkAlias", new { id, alias="8.8.8.0/24" }) == "invalid_alias");
        Check(gateway.Error("networkAlias", new { id=lan.Id(), alias="auto" }) == "unknown_route");
        Ip(ap, "route", "del", "blackhole", "10.230.1.0/24");
        using (Inside(ap)) laptop.Restart();
        Until(laptop.Online);
        var plan = laptop.Call("networkPlan", new { id });
        Check(plan.At("plan").S("alias") == alias);
        Check(laptop.Call("connect", new { code=offer["code"] }).S("alias") == alias);
        var forged = AdapterCommand(laptop, plan);
        forged[Array.IndexOf(forged, "--alias") + 1] = "10.240.1.0/24";
        using (Inside(ap)) Check(Command(forged, ok:false, timeout:5).Code != 0);
        Check(AdapterCount(ap) == 0);
        var receiver = Adapter(scope, ap, laptop, id);
        Until(() => gateway.Sessions.Any(s => s.S("protocol") == "ip"));
        Check(laptop.Error("networkAlias", new { id, alias="next" }) == "adapter_busy");
        Check(HasRoute(ap, "192.168.1.20", "nearby") && !HasRoute(ap, "10.231.2.20", Nic(id)));
        var translated = laptop.Run("network", "lookup", "Servers", "192.168.1.21", "--json");
        Check(translated.S("local") == "10.231.1.21" && translated.B("active"));
        using (Inside(ap)) using (Tcp(local.Address, "local")) { }
        Check(local.Hits == 1 && first.Tcp.Hits == 0);
        foreach (var (suffix, server) in new[] { (20, first), (21, second) })
        {
            string ip = "10.231.1." + suffix;
            Check(HasRoute(ap, ip, Nic(id)));
            Ping(ap, ip);
            using (Inside(ap))
            {
                using var stream = Tcp(ip + ":8080", RandomBytes(12013));
                using var udp = Udp(ip + ":8080");
                udp.RoundTrip(RandomBytes(997));
                Check(InNet(server.Pid, ["ss","-tn"]).Text.Contains("192.168.1.1:"));
            }
            Check(server.Tcp.Hits == 1 && server.Udp.Hits == 1);
        }
        Check(local.Hits == 1);
        Check(InNet(ap, ["ping","-c","1","-W","1","10.231.1.1"],ok:false).Code != 0);
        gateway.Call("disable", new { id=lan.Id() });
        Stopped(host);
        Check(laptop.Discover(gateway).Length == 0);
        Stopped(receiver);
        Check(!HasRoute(ap, "10.231.1.20", Nic(id)) && HasRoute(ap, "192.168.1.20", "nearby"));
        Check(!InNet(hp, ["nft","list","ruleset"]).Text.Contains("awaconnect-"));
        using (Inside(ap)) using (Tcp(local.Address, "local again")) { }
        Check(local.Hits == 2 && first.Tcp.Hits == 1);
        Console.WriteLine("Overlapping LANs: local .20 retained, two remote hosts on TCP/UDP 8080 and ICMP, restart, pinning and withdrawal passed");
    }
}
