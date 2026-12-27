namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void ScanBehindProxy()
    {
        using var scope = new Scope();
        var root = scope.Own(new Temp()).Folder;
        int desk = Machine(scope), phone = Machine(scope);
        foreach (var (name, address) in new[] { ("br-012345abcdef", "172.19.0.1"), ("proxy", "198.18.0.1") })
        {
            Ip(desk, "link", "add", name, "type", "dummy");
            Ip(desk, "link", "set", name, "multicast", "on");
            Bind(desk, name, address);
        }
        Ip(desk, "route", "add", "default", "dev", "proxy");
        Ip(desk, "link", "add", "br0", "type", "veth", "peer", "name", "wlan0", "netns", phone.ToString());
        Bind(desk, "br0", "192.168.50.8");
        Bind(phone, "wlan0", "192.168.50.9");
        Agent a, b;
        using (Inside(desk)) b = Fresh(scope, root, "Desk", []);
        using (Inside(phone)) a = Fresh(scope, root, "Phone", []);
        var offer = b.Call("pairExport", new { days = 1, autoReply = true });
        JsonNode Hints(JsonNode pair) => a.Call("pairInspect", new { document = pair["document"] }).At("hints");
        var hints = Hints(offer);
        Check(IPEndPoint.Parse(hints.A("udp").Single().GetValue<string>()).Address.ToString() == "192.168.50.8");
        var sent = ScanRequest(a, offer);
        Until(() => a.Status()["pairExchange"].S("phase") == "waiting");
        Check(b.Status()["pairExchange"].S("phase") == "incoming");
        Check(a.Status().A("devices").Length == 0 && b.Status().A("devices").Length == 0);
        ConfirmPair(b, offer, sent);
        Until(() => b.Status().B("direct") && a.Status().B("direct"));
        Check(a.Discover(b).Length == 0 && Contact(b).B("quicOpen"));
        var update = b.Call("pairExport", new { peer = a.Id });
        Check(JsonNode.DeepEquals(Hints(update)["udp"], hints["udp"]));
    }

    private static void Rediscovery(Options options)
    {
        Isolated();
        Case("Single scan on real LAN behind virtual default route", ScanBehindProxy);
        using var scope = new Scope();
        var root = scope.Own(new Temp()).Folder;
        int pa = Machine(scope), pb = Machine(scope);
        Ip(pa, "link", "add", "eth0", "type", "veth", "peer", "name", "eth0", "netns", pb.ToString());
        Agent Start(int pid, int index)
        {
            Bind(pid, "eth0", "192.168.11." + index);
            Ip(pid, "route", "add", "default", "dev", "eth0");
            using var ns = Inside(pid);
            var node = Fresh(scope, root, "Device" + index, []);
            node.Call("paths", new { lan = true });
            return node;
        }

        var a = Start(pa, 1);
        var b = Start(pb, 2);
        PairFiles(root, a, b);
        foreach (var (client, pid, index) in new[] { (a, pa, 1), (b, pb, 2) })
        {
            client.Stop();
            Ip(pid, "addr", "del", $"192.168.11.{index}/24", "dev", "eth0");
            Bind(pid, "eth0", "192.168.22." + (index + 10));
            using (Inside(pid)) client.Start();
        }
        bool Nearby(Agent node, Agent peer) => node.Status()["personal"].A("nearby").Any(v => v.GetValue<string>() == peer.Id);
        Until(() => Nearby(a, b) && Nearby(b, a), 20);
        Echo echo;
        using (Inside(pb)) echo = scope.Own(new Echo());
        using (Inside(pa))
        {
            var (_, _, dest) = echo.Link(a, b, "direct");
            using var stream = Tcp(dest, "new-network");
            Check(a.Sessions[0].B("offline"));
        }
        a.Call("paths", new { lan = false });
        Check(a.Status()["personal"].A("nearby").Length == 0);
        Console.WriteLine("Signed LAN refresh after both paired devices changed address passed");
    }
}
