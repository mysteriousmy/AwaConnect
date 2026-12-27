namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static JsonNode ChangeNetwork(Agent node, string? target)
    {
        var previous = node.Status();
        var old = node.Ipc;
        string fingerprint = previous.Id();
        var ifMatch = previous["configTag"];
        if (target == null) node.Call("reset", new { fingerprint, ifMatch });
        else node.Call("switchNetwork", new { network = target, fingerprint, ifMatch });
        Until(() =>
        {
            try { return node.Ipc.S("token") != old.S("token"); }
            catch (FileNotFoundException) { return false; }
        }, 12, "Agent did not switch profiles");
        var current = node.Status();
        Check(node.Process.Id == old.I("pid"));
        Check(current.Id() != previous.Id() && !JsonNode.DeepEquals(previous["configTag"], current["configTag"]));
        Check(current.S("networkKind") == (target ?? "center") && current["web"] == null);
        return current;
    }

    private static void CenterSwitch()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair("--advertise", Host);
        var (_, route, dest) = echo.Link(a, b, "direct", Address(Host, Port()));
        using var stream = Tcp(dest);
        var standalone = ChangeNetwork(a, "independent");
        Check(stream.Closed());
        Check(standalone["center"] == null && standalone.A("devices").Length == 0 && standalone.A("accesses").Length == 0);
        Check(Rejected(dest));
        a.Restart();
        Check(a.Status().Id() == standalone.Id());
        Check(a.Error("login", new { center = "bad", account = "home", password = "bad" }) == "wrong_network");
        Check(a.Call("pairExport", new { days = 1 }).S("kind") == "offer");
        var restored = ChangeNetwork(a, "center");
        Check(restored.Id() == a.Id && restored.A("accesses")[0].Id() == route.Id());
        Until(a.Online);
        using (Tcp(dest, "restored")) Check(echo.Hits == 2);
        var again = ChangeNetwork(a, "independent");
        Check(again.Id() == standalone.Id() && again["personal"].B("inviting"));
    }

    private static long Grant(Agent a, Agent b, JsonNode service, int days = 1)
    {
        b.Call("offline", new { id = service.Id(), peer = a.Id, days });
        Until(() => new[] { a, b }.All(n => n.Status()["personal"].A("permits").Any(g => g.S("mapping") == service.Id())));
        return a.Status()["personal"].A("permits").First(g => g.S("mapping") == service.Id()).L("until");
    }

    private static void CenterOutage()
    {
        using var c = new Cluster(lease: 5);
        using var echo = new Echo();
        using var other = new Echo();
        var (a, b) = c.Pair();
        var (service, _, dest) = echo.Link(a, b, listen: Address(Host, Port()));
        string restricted = other.Link(a, b).Dest;
        long expiry = Grant(a, b, service);
        using (var stream = Tcp(dest))
        using (var ungranted = Tcp(restricted))
        {
            double start = Now;
            c.Stop();
            Until(() => !a.Online() && !b.Online());
            Check(ungranted.Closed(7));
            Pause(start + 5.4 - Now);
            stream.RoundTrip("still alive"u8);
            using (Tcp(dest, "new flow")) Check(Rejected(restricted));
        }
        foreach (var node in new[] { a, b })
        {
            node.Restart();
            Check(node.Status()["personal"].A("permits")[0].L("until") == expiry);
        }
        using var live = Tcp(dest);
        c.Admin("revoke", "--id", a.Id);
        c.Start();
        b.Call("reconnect");
        Until(b.Online);
        Check(live.Closed());
        Check(b.Status()["personal"].A("permits").Length == 0);
        b.Restart();
        Check(b.Status()["personal"].A("permits").Length == 0);
    }

    private static void CacheIntegrity()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var (service, _, dest) = echo.Link(a, b, "direct", Address(Host, Port()));
        Grant(a, b, service);
        c.Stop();
        Until(() => !a.Online() && !b.Online());
        a.Stop();
        string cache = a.FileAt("offline-v1.cache");
        var data = ReadJson(cache);
        data["data"]!["floor"] = 0;
        File.WriteAllText(cache, data.ToJsonString());
        a.Start();
        Check(a.Status()["personal"].A("permits").Length == 0 && Rejected(dest));
    }

    private static void OfflineUdp()
    {
        using var c = new Cluster();
        using var echo = new Echo("udp");
        var (a, b) = c.Pair();
        var (service, _, dest) = echo.Link(a, b);
        Grant(a, b, service);
        c.Stop();
        Until(() => !a.Online() && !b.Online());
        using var socket = Udp(dest, 4);
        socket.RoundTrip("audio"u8);
        b.Call("offline", new { id = service.Id(), peer = a.Id, days = 0 });
        Until(() => b.Sessions.Length == 0);
        Check(b.Status()["personal"].A("permits").Length == 0);
        b.Error("offline", new { id = service.Id(), peer = a.Id, days = 30 });
    }

    private static void PersonalOutage(Options options)
    {
        using var center = new Cluster(lease: 120);
        using var echo = new Echo();
        using var other = new Echo();
        var (a, b) = center.Pair();
        var (service, _, dest) = echo.Link(a, b, "direct");
        string restricted = other.Link(a, b, "direct").Dest;
        long expiry = Grant(a, b, service, 7);
        using var link = Tcp(dest);
        using var onlineOnly = Tcp(restricted);
        center.Stop();
        double start = Now;
        Until(() => !a.Online() && !b.Online());
        Console.WriteLine("Center stopped, exercising the original direct socket");
        int count = 0;
        byte[] payload = [0, 0, 0, 0, .. Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("continuity", 1024)))];
        while (true)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(payload, count);
            link.RoundTrip(payload);
            if (count++ % 15 == 0) Tcp(dest, "new offline stream").Dispose();
            if (Now - start > 305) break;
            Pause(1);
        }
        Check(onlineOnly.Closed(2));
        Check(a.Status()["personal"].A("permits")[0].L("until") == expiry);
        Console.WriteLine($"Direct connection passed {Now - start:F2}s, {count} exchanges");
        using var fresh = Tcp(dest, "post-300");
        center.Start();
        a.Call("reconnect");
        b.Call("reconnect");
        Until(() => a.Online() && b.Online());
        link.RoundTrip("returned"u8);
        b.Call("disable", new { id = service.Id() });
        Check(link.Closed());
        Console.WriteLine("Resync, online-only expiry and local stop confirmed");
    }
}
