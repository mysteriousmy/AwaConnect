namespace AwaConnect.Lab;

internal static partial class Lab
{
    private const string Center6 = "2001:db8::1", Domain = "hub.awaconnect.test";
    private static void Resolver(Scope scope)
    {
        Check(privateNetwork);
        // CLONE_NEWNS unshares the calling thread's filesystem context too.
        // Only files in the disposable directory are opened for writing.
        const string link = "/proc/thread-self/ns/mnt";
        string original = new FileInfo(link).LinkTarget!;
        Check(Unshare(0x20000) == 0 && new FileInfo(link).LinkTarget != original);
        Run("mount", "--make-rprivate", "/");
        var dir = scope.Own(new Temp());
        foreach (var (file, content) in new[]{
            ("hosts",$"127.0.0.1 localhost\n::1 localhost\n{Center6} {Domain}\n{CenterIp} {Domain}\n"),
            ("nsswitch.conf","passwd: files\ngroup: files\nhosts: files\nnetworks: files\n")})
        {
            File.WriteAllText(dir.In(file), content);
            Run("mount", "--bind", dir.In(file), "/etc/" + file);
            scope.Defer(() => Run("umount", "/etc/" + file));
        }
        Check(Dns.GetHostAddresses(Domain).Select(ip => ip.ToString()).ToHashSet().SetEquals([CenterIp, Center6]));
    }
    private static int Dual(Scope scope, int n, int port)
    {
        int pid = Network(scope, n, "public", port);
        string subnet = $"2001:db8:{n}::";
        Ip(0, "-6", "addr", "add", subnet + "1/64", "dev", "wan" + n, "nodad");
        Ip(pid, "-6", "addr", "add", subnet + "2/64", "dev", "lan", "nodad");
        Ip(pid, "-6", "route", "add", "default", "via", subnet + "1");
        return pid;
    }
    private static void DualStack(Options options)
    {
        int attempts = options.Int("--attempts", 1);
        Check(attempts >= 1);
        Isolated();
        using var scope = new Scope();
        Ip(0, "-6", "addr", "add", Center6 + "/128", "dev", "lo", "nodad");
        File.WriteAllText("/proc/sys/net/ipv6/conf/all/forwarding", "1\n");
        Resolver(scope);
        using var c = new Cluster(120, CenterIp, domain: Domain, listen: "::");
        int[] pids = [Dual(scope, 1, c.Port), Dual(scope, 2, c.Port)];
        Agent a, b;
        Echo echo;
        using (Inside(pids[0]))
        {
            var families = Dns.GetHostAddresses(Domain).Select(ip => ip.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4);
            Print(new { resolverOrder = families });
            a = c.Add("desktop", exe: Native);
        }
        using (Inside(pids[1]))
        {
            b = c.Add("router");
            echo = scope.Own(new Echo());
        }
        c.Trust(a, b);
        Agent[] peers = [a, b];
        foreach (var node in peers)
            Until(() => node.Status()["observedFamilies"].Same(new[] { "ipv4", "ipv6" }), 4, "Expected both same-port discovery results");
        var route = echo.Link(a, b, "direct").Route.Id();
        List<JsonObject> stats = [];
        foreach (var (ctrl, data) in new[] { (6, 4), (4, 6), (6, 6), (4, 4) })
        {
            List<double> ready = [], times = [];
            for (int i = 0; i < attempts; i++)
            {
                foreach (var node in peers) node.Stop();
                if (i == 0) foreach (int pid in pids)
                    Nft(pid, $$"""
                        table inet paths {
                            chain output {
                                type filter hook output priority filter; policy accept;
                                meta nfproto ipv{{ctrl}} tcp dport {{c.Port}} drop
                                meta nfproto ipv{{data}} udp dport != {{c.Port}} drop
                            }
                        }
                        """);
                double start = Now;
                foreach (var (node, pid) in peers.Zip(pids)) using (Inside(pid)) node.Start();
                foreach (var (node, peer) in new[] { (a, b), (b, a) })
                {
                    Until(() => node.Online() && node.Status().A("devices").Any(d => d.Id() == peer.Id && d.B("online")), 4,
                        "Controller fallback timed out");
                    Check(node.Status().S("controlFamily") == "ipv" + (10 - ctrl));
                }
                ready.Add(1000 * (Now - start));
                string addr = Listening(a, route)!;
                using var net = Inside(pids[0]);
                start = Now;
                using var socket = Tcp(addr, RandomBytes(128));
                times.Add(1000 * (Now - start));
                foreach (var node in peers)
                {
                    var flow = Applications(node).Single();
                    Check(flow.S("path") == "direct" && flow.S("family") == "ipv" + (10 - data));
                    Check(node.Status()["totals"].L("relay") == 0);
                }
            }
            foreach (var pid in pids) InNet(pid, ["nft", "delete", "table", "inet", "paths"]);
            stats.Add(Fields(new
            {
                control = 10 - ctrl,
                direct = 10 - data,
                attempts,
                successes = times.Count,
                readyP95Ms = Percentile(ready, 95),
                firstP95Ms = Percentile(times, 95)
            }));
            Print(stats[^1]);
        }
        Check(echo.Hits == attempts * 4);
        Print(new { dualStack = stats, hits = echo.Hits });
    }
}
