namespace AwaConnect.Lab;

internal static partial class Lab
{
    // Model the Windows 7 laptop behind NAT. A can dial B but cannot
    // receive catalog notifications over a new inbound TCP connection.
    private static void IndependentWithdrawal()
    {
        using var scope = new Scope();
        var root = scope.Own(new Temp()).Folder;
        int pa = Machine(scope), pb = Machine(scope);
        Wire(pa, "eth0", pb, "eth0", "192.168.42.2", "192.168.42.1");
        Ip(pa, "route", "add", "default", "dev", "eth0");
        Ip(pb, "route", "add", "default", "dev", "eth0");
        Agent a, b;
        using (Inside(pa)) a = Fresh(scope, root, "Laptop", [], Native);
        using (Inside(pb)) b = Fresh(scope, root, "Home", []);
        PairFiles(root, a, b);
        a.Discover(b);
        Until(() => Contact(a).B("quicOpen"));
        EnableTcp(a);
        EnableTcp(b);
        a.Discover(b);
        Check(Contact(a).S("carrier") == "tcp");
        var share = b.Call("publishNetwork", new { name = "Home", peer = a.Id });
        string host = share["network"].S("host");
        var access = a.Call("connect", new { code = share["code"], mode = "direct" });
        var home = Adapter(scope, pb, b, share.Id());
        var laptop = Adapter(scope, pa, a, access.Id());
        bool Active() => a.Sessions.Any(s => s.S("protocol") == "ip" && s.S("carrier") == "tcp" && s.S("path") == "direct");
        Until(Active);
        Ping(pa, host, 2);
        using var reverse = Filter("outgoing", "tcp flags & (syn | ack) == syn drop; meta l4proto udp drop", pb);
        using var silence = Filter("silence", "meta l4proto udp drop", pa);
        b.Call("networkDown", new { id = share.Id() });
        Stopped(home);
        Until(() => !Active());
        Check(!a.Status().A("accesses").Single().B("withdrawn") && AdapterCount(pa) == 1);
        var restarted = Adapter(scope, pb, b, share.Id());
        Until(Active, 15);
        Ping(pa, host, 2);
        b.Call("remove", new { id = share.Id() });
        Stopped(restarted);
        Until(() => a.Status().A("accesses").Single().B("withdrawn"), 12);
        Stopped(laptop);
        Check(AdapterCount(pa) == 0 && AdapterCount(pb) == 0);
        Check(!InNet(pa, ["ip", "route", "get", host]).Text.Contains("awa"));
    }
}
