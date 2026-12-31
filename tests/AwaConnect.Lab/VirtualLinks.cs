namespace AwaConnect.Lab;

// Real devices here are Linux network namespaces inside an isolated test
// network. Never use the caller's network, adapters or saved identities.
internal static partial class Lab
{
    private static void VirtualLinks(Options options)
    {
        Isolated();
        string? only = options.Get("--case");
        string? uid = options.Get("--exit-uid");
        string? legacy = options.Get("--legacy");
        string? previous = options.Get("--pre-routing");
        void RunCase(string title, Action body)
        {
            if (only != null && only != title) return;
            if (selected > 0) NewNetwork();
            Case(title, body);
        }
        RunCase(nameof(IndependentHousehold), IndependentHousehold);
        RunCase(nameof(RoutedLan),RoutedLan);
        RunCase(nameof(MultiSubnet),MultiSubnet);
        RunCase(nameof(SubnetAliases), SubnetAliases);
        RunCase(nameof(IndependentAliases), IndependentAliases);
        RunCase(nameof(TwoGateways), () => TwoGateways(legacy));
        RunCase("ForwardMembers", () => MemberPaths(false));
        RunCase("DirectMembers", () => MemberPaths(true));
        RunCase(nameof(DualRoutes), DualRoutes);
        RunCase(nameof(ScopedDiscovery), ScopedDiscovery);
        RunCase(nameof(DirectedBroadcast), DirectedBroadcast);
        RunCase(nameof(BridgeGuests), BridgeGuests);
        if (uid != null) RunCase(nameof(ExitPolicy), () => ExitPolicy(uint.Parse(uid)));
        if (previous != null) RunCase(nameof(PreRoutingCatalog), () => PreRoutingCatalog(previous));
        if (legacy != null) RunCase(nameof(LegacyCatalog), () => LegacyCatalog(legacy));
        Check(selected > 0, "No enabled virtual link case matched");
    }

    private static (int Pid, Agent Node) VirtualNode(Scope scope, Cluster c, int index, string? exe = null)
    {
        int pid = Machine(scope);
        string prefix = $"10.20.{index}";
        Wire(0, $"device{index}", pid, "lan", prefix + ".1", prefix + ".2");
        Ip(pid, "route", "add", "default", "via", prefix + ".1");
        using var _ = Inside(pid);
        return (pid, c.Add($"Device{index}", exe: exe ?? (index == 1 ? Native : Rust)));
    }

    private static string Nic(string id, bool bridge = false) => (bridge ? "awb" : "awa") + id[..12];
    private static bool HasRoute(int pid, string address, string nic) =>
        InNet(pid, ["ip", "route", "get", address], ok: false).Text.Contains($"dev {nic} ");

    private static void RoutedLan()
    {
        using var scope = new Scope();
        var cluster = scope.Own(new Cluster(host: CenterIp));
        var (hp, pc) = VirtualNode(scope,cluster,1);
        var (ap, phone) = VirtualNode(scope,cluster,2);
        cluster.Trust(pc,phone);
        int router=Machine(scope), nas=Machine(scope);
        Wire(hp,"inside",router,"frompc","192.168.10.20","192.168.10.1");
        Wire(router,"tonas",nas,"inside","192.168.5.1","192.168.5.20");
        Ip(nas,"addr","add","192.168.5.21/24","dev","inside");
        Ip(nas,"route","add","default","via","192.168.5.1");
        Forward(router);
        Forward(hp);
        var rule=pc.Call("publishMesh",new {name="RoutedNAS",allow=new[]{phone.Id},subnet="192.168.5.0/24"});
        var args=AdapterCommand(pc,pc.Call("networkPlan",new{id=rule.Id()}));
        using(Inside(hp)) Check(Command(args,ok:false,timeout:4).Code!=0,"Default route cannot establish a private uplink");
        Ip(hp,"route","add","192.168.5.0/24","via","192.168.10.1","dev","inside");
        Ping(hp,"192.168.5.20");
        Adapter(scope,hp,pc,rule.Id());
        var access=phone.Call("connect",new{code=phone.Discover(pc).Single()["code"]});
        Adapter(scope,ap,phone,access.Id());
        Until(()=>pc.Sessions.Any(s=>s.S("protocol")=="ip"));
        string nic=Nic(access.Id());
        Check(HasRoute(ap,"192.168.5.20",nic) && !HasRoute(ap,"192.168.10.20",nic) && !HasRoute(ap,"192.168.6.20",nic));
        Ping(ap,"192.168.5.20");
        Ping(ap,"192.168.5.21");
        using(Inside(nas)){
            var echo=scope.Own(new Echo(host:"192.168.5.20"));
            using(Inside(ap))using(Tcp(echo.Address,"routed access")){}
        }
        Ip(router,"addr","add","192.168.10.2/24","dev","frompc");
        Ip(hp,"route","replace","192.168.5.0/24","via","192.168.10.2","dev","inside");
        Ping(hp,"192.168.5.20");
        Check(InNet(ap,["ping","-c","1","-W","1","192.168.5.20"],ok:false).Code!=0,"Wrong next hop");
        Ip(hp,"route","replace","192.168.5.0/24","via","192.168.10.1","dev","inside");
        Ping(ap,"192.168.5.20");
        pc.Call("disable",new{id=rule.Id()});
        Until(()=>pc.Status().A("adapters").Length==0);
        Console.WriteLine("Phone -> PC 192.168.10.20 -> router -> 192.168.5.0/24, TCP echo and both IPs passed; default and changed next hop blocked");
    }

    private static void DualRoutes()
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (pa, a) = VirtualNode(scope, c, 1);
        var (pb, b) = VirtualNode(scope, c, 2);
        c.Trust(a, b);
        foreach (int mtu in new[] { 1279, 1501 })
            Check(b.Error("publishNetwork", new { name = "MTU", peer = a.Id, kind = "dual", mtu }) == "invalid_network");
        foreach (string kind in new[] { "dual", "discovery", "bridge", "exit" })
            Check(b.Error("publishNetwork", new { name = "LAN", peer = a.Id, kind, subnet = "192.168.1.0/24" }) == "invalid_network");
        Check(b.Status().A("services").Length == 0);

        foreach (var (mode, mtu) in new[] { ("direct", 1280), ("relay", 1500) })
        {
            var grant = b.Call("publishNetwork", new { name = "Dual", peer = a.Id, kind = "dual", mtu });
            var item = a.Discover(b).Single();
            var access = a.Call("connect", new { code = item["code"], mode });
            var client = a.Call("networkPlan", new { id = access.Id() });
            var server = b.Call("networkPlan", new { id = grant.Id() });
            string a6 = client.S("local6"), b6 = client.S("remote6");
            Check(a6 != b6 && a6 == server.S("remote6") && b6 == server.S("local6"));
            Check(client.I("mtu") == mtu && server.I("mtu") == mtu && !client.B("active"));
            Check(!HasRoute(pa, b6, Nic(access.Id())) && AdapterCount(pb) == 0);
            using (Inside(pa))
            {
                var bad = AdapterCommand(a, client);
                bad[^1] = "1420";
                Check(Command(bad, ok: false).Code != 0 && AdapterCount(pa) == 0);
            }
            Ip(pa, "-6", "route", "add", b6 + "/128", "dev", "lo");
            using (Inside(pa))
                Check(Command(AdapterCommand(a, client), ok: false).Error.Contains("subnet_overlap"));
            Ip(pa, "-6", "route", "del", b6 + "/128", "dev", "lo");
            var host = Adapter(scope, pb, b, grant.Id());
            var guest = Adapter(scope, pa, a, access.Id());
            Until(() => a.Sessions.Any(s => s.S("protocol") == "ip" && s.S("path") == mode));
            Check(HasRoute(pa, b6, Nic(access.Id())));
            Check(InNet(pa, ["ip", "link", "show", Nic(access.Id())]).Text.Contains($"mtu {mtu} "));
            Ping(pa, client.S("remote"), 2, mtu - 28);
            Ping(pa, b6, 2, mtu - 48);
            Ping(pb, a6, 2);
            Echo tcp, udp;
            using (Inside(pb))
            {
                tcp = scope.Own(new Echo(host: b6));
                udp = scope.Own(new Echo("udp", b6));
            }
            using (Inside(pa))
            {
                using var stream = Tcp(tcp.Address, RandomBytes(8192));
                using var sock = Udp(udp.Address);
                sock.RoundTrip(RandomBytes(mtu - 48));
            }
            b.Call("disable", new { id = grant.Id() });
            Stopped(host);
            a.Call("networkDown", new { id = access.Id() });
            Stopped(guest);
            Check(!HasRoute(pa, b6, Nic(access.Id())) && AdapterCount(pa) + AdapterCount(pb) == 0);
            a.Call("remove", new { id = access.Id() });
            b.Call("remove", new { id = grant.Id() });
            Console.WriteLine($"Verified {mode} IPv4 and IPv6 echo, IPv6 TCP and UDP, MTU {mtu}, approval and cleanup");
        }
    }

    private static int IfIndex(int pid, string nic) =>
        int.Parse(InNet(pid, ["ip", "-o", "link", "show", "dev", nic]).Text.Split(':')[0]);

    private static Socket Listener(int pid, string nic, string dest, int port)
    {
        int index = IfIndex(pid, nic);
        using var ns = Inside(pid);
        var ip = IPAddress.Parse(dest);
        bool v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        var sock = Datagram(v6 ? "::" : "0.0.0.0", port);
        try
        {
            if (v6)
                sock.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.AddMembership, new IPv6MulticastOption(ip, index));
            else if (ip.GetAddressBytes()[0] is >= 224 and < 240)
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(ip, index));
            return sock;
        }
        catch { sock.Dispose(); throw; }
    }

    // Bind to a specific virtual interface, just like a per-interface game
    // browser. Do not put a multicast route on the machine's default LAN.
    private static void Announce(int pid, string nic, string local, string dest, int port, byte[] token)
    {
        int index = IfIndex(pid, nic);
        using var ns = Inside(pid);
        var ip = IPAddress.Parse(dest);
        using var sock = Datagram(local);
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) ip.ScopeId = index;
        else sock.EnableBroadcast = true;
        // Linux SOL_SOCKET / SO_BINDTODEVICE. No interface name comes from a peer.
        sock.SetRawSocketOption(1, 25, Encoding.ASCII.GetBytes(nic + "\0"));
        Check(sock.SendTo(token, new IPEndPoint(ip, port)) == token.Length);
    }

    private static void ExpectAnnouncement(Socket listener, string source, byte[] token, string dest)
    {
        Check(listener.Poll(1_500_000, SelectMode.SelectRead), "No delivery for " + dest);
        byte[] buffer = new byte[64];
        EndPoint remote = listener.LocalEndPoint!;
        int n = listener.ReceiveFrom(buffer, ref remote);
        Check(((IPEndPoint)remote).Address.Equals(IPAddress.Parse(source)));
        Check(buffer.AsSpan(0, n).SequenceEqual(token));
    }

    private static void ScopedDiscovery()
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (home, server) = VirtualNode(scope, c, 1);
        var (left, game) = VirtualNode(scope, c, 2);
        var (right, quiet) = VirtualNode(scope, c, 3);
        var (third, guest) = VirtualNode(scope, c, 4);
        c.Trust(server, guest);
        c.Trust(server, game);
        c.Trust(server, quiet);
        var group = server.Call("publishMesh", new { name = "Game", allow = new[] { game.Id, guest.Id }, kind = "discovery", mtu = 1360 });
        server.Call("publishMesh", new { name = "Work", allow = new[] { quiet.Id }, kind = "dual", mtu = 1480 });
        var hostPlan = server.Call("networkPlan", new { id = group.Id() });
        if (hostPlan["plan"].S("peer") != game.Id)
            hostPlan = server.Call("networkPlan", new { id = hostPlan.A("links").Single(p => p.S("peer") == game.Id).Id() });
        Check(hostPlan.I("mtu") == 1360 && hostPlan.A("links").Length == 2);
        var master = Adapter(scope, home, server, group.Id());
        string Join(Agent node, int pid)
        {
            var item = node.Discover(server).Single();
            var route = node.Call("connect", new { code = item["code"] });
            Adapter(scope, pid, node, route.Id());
            return Nic(route.Id());
        }
        string sender = Nic(group.Id()), receiver = Join(game, left), other = Join(quiet, right);
        string extra = Join(guest, third);
        Until(() => server.Sessions.Count(s => s.S("protocol") == "ip") == 3);
        Check(AdapterCount(home) == 1);
        foreach (var (dst, port) in new[] { ("255.255.255.255", 40601), ("239.255.255.250", 1900), ("224.0.0.251", 5353),
            ("ff02::fb", 5353), ("ff02::c", 1900), ("ff12::1234", 40800) })
        {
            string source = hostPlan.S(dst.Contains(':') ? "local6" : "local");
            using var allowed = Listener(left, receiver, dst, port);
            using var second = Listener(third, extra, dst, port);
            using var excluded = Listener(right, other, dst, port);
            byte[] token = RandomBytes(24);
            Announce(home, sender, source, dst, port, token);
            ExpectAnnouncement(allowed, source, token, dst);
            ExpectAnnouncement(second, source, token, dst);
            Check(!excluded.Poll(40_000, SelectMode.SelectRead), "Discovery leaked to a unicast-only peer");
            Console.WriteLine($"Verified scoped delivery to {dst} on port {port}");
        }
        using (var wrongPort = Listener(left, receiver, "224.0.0.251", 5354))
        {
            Announce(home, sender, hostPlan.S("local"), "224.0.0.251", 5354, RandomBytes(24));
            Check(!wrongPort.Poll(120_000, SelectMode.SelectRead));
        }
        using (var owner = Listener(home, sender, "239.255.255.250", 1900))
        using (var sibling = Listener(third, extra, "239.255.255.250", 1900))
        {
            var token = RandomBytes(24);
            Announce(left, receiver, hostPlan.S("remote"), "239.255.255.250", 1900, token);
            ExpectAnnouncement(owner, hostPlan.S("remote"), token, "239.255.255.250");
            Check(!sibling.Poll(100_000, SelectMode.SelectRead), "The hub must never forward one peer's announcements to another");
        }
        server.Call("untrust", new { id = game.Id });
        Until(() => !HasRoute(home, hostPlan.S("remote6"), sender));
        master.Alive();
        Ping(third, hostPlan.S("local6"));
        server.Call("untrust", new { id = guest.Id });
        Ping(right, hostPlan.S("local6"));
        server.Call("untrust", new { id = quiet.Id });
        Stopped(master);
        Check(AdapterCount(home) == 0);
    }

    private static void DirectedBroadcast()
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (pa, a) = VirtualNode(scope, c, 1);
        var (pb, b) = VirtualNode(scope, c, 2);
        c.Trust(a, b);
        var grant = b.Call("publishNetwork", new { name = "Game", peer = a.Id, kind = "discovery", host = "10.220.0.5" });
        var route = a.Call("connect", new { code = grant["code"] });
        Ip(pa, "-4", "route", "add", "10.220.0.7/32", "dev", "lo");
        using (Inside(pa))
        {
            var review = a.Call("networkPlan", new { id = route.Id() });
            Check(Command(AdapterCommand(a, review), ok: false).Error.Contains("subnet_overlap"));
        }
        Ip(pa, "-4", "route", "del", "10.220.0.7/32", "dev", "lo");
        var host = Adapter(scope, pb, b, grant.Id());
        var client = Adapter(scope, pa, a, route.Id());
        Until(() => a.Sessions.Any(s => s.S("protocol") == "ip"));
        const string dest = "10.220.0.7";
        Check(HasRoute(pa, dest, Nic(route.Id())) && HasRoute(pb, dest, Nic(grant.Id())));
        using var listener = Listener(pb, Nic(grant.Id()), dest, 40503);
        byte[] token = RandomBytes(24);
        Announce(pa, Nic(route.Id()), "10.220.0.6", dest, 40503, token);
        ExpectAnnouncement(listener, "10.220.0.6", token, dest);
        b.Call("networkDown", new { id = grant.Id() });
        a.Call("networkDown", new { id = route.Id() });
        Stopped(host);
        Stopped(client);
        Check(!HasRoute(pa, dest, Nic(route.Id())) && !HasRoute(pb, dest, Nic(grant.Id())));
    }

    private static void BridgeGuests()
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (pa, a) = VirtualNode(scope, c, 1);
        var (pb, b) = VirtualNode(scope, c, 2);
        c.Trust(a, b);
        Check(b.Error("publishMesh", new { name = "Mesh", allow = new[] { a.Id }, kind = "bridge" }) == "invalid_network");
        Check(b.Error("publishNetwork", new { name = "Bad", peer = a.Id, kind = "bridge", host = "10.213.4.5" }) == "invalid_network");
        var grant = b.Call("publishNetwork", new { name = "Lab", peer = a.Id, kind = "bridge", host = "10.213.4.1" });
        var route = a.Call("connect", new { code = grant["code"] });
        var host = Adapter(scope, pb, b, grant.Id());
        var client = Adapter(scope, pa, a, route.Id());
        Until(() => a.Sessions.Any(s => s.S("protocol") == "ip"));
        Ping(pa, "10.213.4.1", 2);
        Ping(pb, "10.213.4.2", 2);
        int Guest(int owner, string id, int suffix)
        {
            int guest = Machine(scope);
            string br = Nic(id, true);
            var before = InNet(owner, ["ip", "-o", "link", "show", "master", br]).Text;
            Check(before.Contains(Nic(id)) && !before.Contains("lan"));
            Ip(owner, "link", "add", "guest", "type", "veth", "peer", "name", "vnic", "netns", guest.ToString());
            Ip(owner, "link", "set", "guest", "master", br, "up");
            Ip(guest, "link", "set", "vnic", "address", $"02:ac:0a:d5:04:{suffix:x2}", "mtu", "1420", "up");
            Ip(guest, "addr", "add", $"10.213.4.{suffix}/28", "broadcast", "+", "dev", "vnic");
            return guest;
        }
        int ga = Guest(pa, route.Id(), 8), gb = Guest(pb, grant.Id(), 3);
        Ping(ga, "10.213.4.3", 2);
        Ping(gb, "10.213.4.8", 2, 1392);
        using (var udp = Listener(ga, "vnic", "10.213.4.15", 40750))
        {
            byte[] token = RandomBytes(24);
            Announce(gb, "vnic", "10.213.4.3", "10.213.4.15", 40750, token);
            ExpectAnnouncement(udp, "10.213.4.3", token, "10.213.4.15");
        }
        Ip(pa, "link", "delete", "guest");
        Ip(pb, "link", "delete", "guest");
        b.Call("networkDown", new { id = grant.Id() });
        a.Call("networkDown", new { id = route.Id() });
        Stopped(host);
        Stopped(client);
        foreach (int pid in new[] { pa, pb })
        {
            string devices = InNet(pid, ["ip", "-o", "link"]).Text;
            Check(devices.Contains("lan") && !devices.Contains("awb") && !devices.Contains("awa"));
        }
    }

    // A second mapped UID is needed to distinguish the test application from
    // the agent. This runs only when explicitly requested in a multi-UID lab.
    private static void ExitPolicy(uint uid)
    {
        Check(uid > 0 && uid < uint.MaxValue);
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (pa, a) = VirtualNode(scope, c, 1);
        var (pb, b) = VirtualNode(scope, c, 2);
        c.Trust(a, b);
        Forward(pb);
        Nft(pb, """
            table inet fw4 {
                chain forward { type filter hook forward priority filter; policy drop; }
            }
            """);
        // The exit excludes documentation IPs. Assign a unicast stand-in to
        // our own loopback *only* after isolation, never contact a public host.
        const string target = "11.52.61.7";
        Ip(0, "address", "add", target + "/32", "dev", "lo");
        var source = new IPEndPoint(IPAddress.Parse(target), 0);
        using var sink = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        sink.Bind(source);
        sink.Listen(4);
        int port = ((IPEndPoint)sink.LocalEndPoint!).Port;
        void ConfirmSource(uint user, string expected)
        {
            using var ns = Inside(pa);
            string[] args = ["/bin/bash", "-ec", "echo hi >/dev/tcp/$1/$2", "echo", target, port.ToString()];
            if (user != 0) args = ["setpriv", "--reuid", user.ToString(), "--regid", user.ToString(), "--clear-groups", .. args];
            Command(args, timeout: 4);
            Check(sink.Poll(1_000_000, SelectMode.SelectRead));
            using var inbound = sink.Accept();
            inbound.Timeout(2);
            Check(((IPEndPoint)inbound.RemoteEndPoint!).Address.ToString() == expected);
            Check(inbound.Exact(3).AsSpan().SequenceEqual("hi\n"u8));
        }
        void ConfirmUdp()
        {
            using var udp = Datagram(target);
            int dest = ((IPEndPoint)udp.LocalEndPoint!).Port;
            Child app;
            using (Inside(pa)) app = scope.Own(new Child(["setpriv", "--reuid", uid.ToString(), "--regid", uid.ToString(),
                "--clear-groups", "/bin/bash", "-ec", "exec 3<>/dev/udp/$1/$2; echo game >&3; reply=$(head -c 5 <&3); test \"$reply\" = play",
                "roundtrip", target, dest.ToString()]));
            Check(udp.Poll(2_000_000, SelectMode.SelectRead));
            EndPoint endpoint = udp.LocalEndPoint!;
            byte[] packet = new byte[16];
            int n = udp.ReceiveFrom(packet, ref endpoint);
            Check(((IPEndPoint)endpoint).Address.ToString() == "10.20.2.2");
            Check(packet.AsSpan(0, n).SequenceEqual("game\n"u8));
            udp.SendTo("play\n"u8, endpoint);
            Stopped(app);
        }
        string Routes() => InNet(pa, ["ip", "-4", "rule"]).Text;
        string Main() => InNet(pa, ["ip", "-4", "route", "show", "default"]).Text;
        string Via(string destination) => InNet(pa, ["ip", "-4", "route", "get", destination, "uid", uid.ToString()]).Text;
        string before = Routes(), original = Main();
        ConfirmSource(uid, "10.20.1.2");
        var grant = b.Call("publishNetwork", new { name = "Exit", peer = a.Id, kind = "exit" });
        var route = a.Call("connect", new { code = grant["code"] });
        var plan = a.Call("networkPlan", new { id = route.Id() });
        Check(plan.B("requiresExitUid") && !plan.B("active"));
        using (Inside(pa))
        {
            var args = AdapterCommand(a, plan);
            Check(Command(args, ok: false).Error.Contains("exit_uid_required"));
            Check(Command([.. args, "--exit-uid", "0"], ok: false).Error.Contains("exit_uid_required"));
        }
        Check(before == Routes() && AdapterCount(pa) == 0);
        var host = Adapter(scope, pb, b, grant.Id());
        var client = Adapter(scope, pa, a, route.Id(), "--exit-uid", uid.ToString());
        Check(Main() == original && Via(target).Contains(Nic(route.Id())));
        foreach (string excluded in new[] { "10.6.5.4", "100.64.6.4", "192.168.1.12", "172.31.3.4", CenterIp })
            Check(Via(excluded).Contains("dev lan "));
        ConfirmSource(uid, "10.20.2.2");
        ConfirmSource(0, "10.20.1.2");
        ConfirmUdp();
        b.Call("disable", new { id = grant.Id() });
        Stopped(host);
        Stopped(client, 6);
        Check(Routes() == before && Main() == original);
        foreach (int pid in new[] { pa, pb })
        {
            Check(AdapterCount(pid) == 0);
            string rules = InNet(pid, ["nft", "list", "ruleset"]).Text;
            Check(!rules.Contains("awaconnect-") && !rules.Contains("awac_"));
            Check(!InNet(pid, ["ip", "-4", "route", "show", "table", "all"]).Text.Contains("throw "));
        }
        ConfirmSource(uid, "10.20.1.2");
    }

    // A pre-routing peer must never see the first subnet as if it represented
    // the entire authorization. Ordinary grants on the same carrier still work.
    private static void PreRoutingCatalog(string previous)
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (pa, a) = VirtualNode(scope, c, 1, previous);
        var (pb, b) = VirtualNode(scope, c, 2);
        c.Trust(a, b);
        var grant = b.Call("publishNetwork", new { name = "Ordinary", peer = a.Id });
        b.Call("publishNetwork", new { name = "Routed", peer = a.Id, subnet = "172.24.10.0/24",
            routing = new { routes = new[] { "172.24.30.25/32" } } });
        b.Call("publishNetwork", new { name = "Native", peer = a.Id, subnet = "172.24.20.0/24",
            routing = new { preserveSource = true } });
        var visible = a.Discover(b).Single();
        Check(visible.S("code") == grant.S("code"));
        var route = a.Call("connect", new { code = visible["code"] });
        Adapter(scope, pb, b, grant.Id());
        Adapter(scope, pa, a, route.Id());
        Until(() => a.Sessions.Any(s => s.S("protocol") == "ip"));
        Ping(pa, grant["network"].S("host"), 2);
        Check(a.Discover(b).Single().S("name") == "Ordinary");
    }

    private static void LegacyCatalog(string legacy)
    {
        using var scope = new Scope();
        var c = scope.Own(new Cluster(host: CenterIp));
        var (pa, a) = VirtualNode(scope, c, 1, legacy);
        var (pb, b) = VirtualNode(scope, c, 2);
        c.Trust(a, b);
        var grant = b.Call("publishNetwork", new { name = "Ordinary", peer = a.Id });
        b.Call("publishNetwork", new { name = "Dual", peer = a.Id, kind = "dual" });
        b.Call("publishNetwork", new { name = "Custom", peer = a.Id, mtu = 1350 });
        var visible = a.Discover(b).Single();
        Check(visible.S("code") == grant.S("code"));
        var route = a.Call("connect", new { code = visible["code"] });
        Adapter(scope, pb, b, grant.Id());
        Adapter(scope, pa, a, route.Id());
        Until(() => a.Sessions.Any(s => s.S("protocol") == "ip"));
        Ping(pa, grant["network"].S("host"), 2);
        Check(a.Discover(b).Single().S("name") == "Ordinary");
    }
}
