namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Lifecycle(Options options)
    {
        Case("Revocation survives a dial failure", RevokeAndRetry);
        Case("Matching names grant no cross-instance rights", DifferentInstances);
        Case("Foreign or redirected invitations are rejected", ForeignInvitation);
        Case("Canceled pending offers never reach a late target", CancelOffer);
        Case("Backpressure is bounded and isolated", SlowReader);
        Case("Continuous traffic allows superseded QUIC paths to drain", DrainConnections);
        Case("Old grants drain only to their initial deadlines", OriginalDeadlines);
        Case("Local expiry takes precedence over a longer center lease", LocalExpiry);
        Case("Occupied saved port can be enabled after release", OccupiedListener);
    }

    private static void RevokeAndRetry()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string dest = echo.Link(a, b).Dest;
        using (var stream = Tcp(dest))
        {
            c.Admin("revoke", "--id", a.Id);
            Until(() => a.Status().S("phase") == "revoked", 4);
            Check(stream.Closed() && !a.Event("offline"));
        }
        c.Stop();
        using (var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Bind(IPEndPoint.Parse(Address(Host, c.Port)));
            listener.Listen();
            listener.Timeout(4);
            a.Call("reconnect");
            listener.Accept().Dispose();
            double end = Now + .7;
            while (Now < end) { Check(a.Status().S("phase") == "revoked"); Pause(.04); }
        }
        Check(Rejected(dest) && echo.Hits == 1);
    }

    private static void DifferentInstances()
    {
        using var one = new Cluster();
        using var two = new Cluster();
        using var e1 = new Echo();
        using var e2 = new Echo();
        var (a, b) = one.Pair();
        var (x, y) = two.Pair();
        Check(one.Fingerprint != two.Fingerprint && a.Id != x.Id && b.Id != y.Id);
        Check(a.Status().S("name") == x.Status().S("name") && b.Status().S("name") == y.Status().S("name"));
        var (first, _, left) = e1.Link(a, b);
        var (second, _, right) = e2.Link(x, y);
        const string listen = "127.0.0.1:0";
        Check(x.Error("attach", new { code = first["code"], listen }) == "instance_mismatch");
        Check(a.Error("attach", new { code = second["code"], listen }) == "instance_mismatch");
        string code = Rewrite(first.S("code"), new { instance = two.Fingerprint });
        Check(x.Error("attach", new { code, listen }) == "not_trusted");
        code = Rewrite(first.S("code"), new { instance = two.Fingerprint, peer = y.Id });
        Check(Rejected(x.Call("attach", new { code, listen }).S("bound")));
        Check(e1.Hits == 0 && e2.Hits == 0);
        using var local = Tcp(left, "left");
        using var other = Tcp(right, "right");
        one.Admin("revoke", "--id", a.Id);
        Until(() => b.Sessions.Length == 0);
        other.RoundTrip("still private"u8);
        Check(Rejected(left) && e1.Hits == 1 && e2.Hits == 1);
    }

    private static JsonNode Invite(Cluster c, string name = "once.invite")
    {
        string path = c.FileAt(name);
        c.Admin("invite", "--out", path);
        return ReadJson(path);
    }

    private static void ForeignInvitation()
    {
        using var one = new Cluster();
        using var two = new Cluster();
        var guest = one.Add("移动端", enroll: false);
        var left = Invite(one);
        var right = Invite(two);
        JsonNode Join(JsonNode invite) => guest.Send("join", new { invite, fingerprint = one.Fingerprint });
        Check(Join(right).S("error") == "instance_mismatch");
        foreach (var (key, error) in new[] { ("endpoint", "center_tls"), ("token", "invite_rejected") })
        {
            var changed = left.DeepClone();
            changed[key] = right[key]!.DeepClone();
            Check(Join(changed).S("error") == error);
        }
        Check(guest.Status().S("phase") == "unpaired");
        Check(one.AdminJson("devices").AsArray().Count == 0 && two.AdminJson("devices").AsArray().Count == 0);
        Check(Join(left).B("ok") && one.AdminJson("devices").AsArray().Single().Id() == guest.Id);
        Check(two.AdminJson("devices").AsArray().Count == 0);
    }

    private static void CancelOffer()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        int expected = 0;
        foreach (var mode in DirectRelay)
        {
            var (_, route, dest) = echo.Link(a, b, mode);
            using (Suspend(b))
            using (var source = Connect(dest, 3))
            {
                source.SendAll("cancel before consent"u8);
                var session = Await(() => a.Sessions.FirstOrDefault());
                Check(session.S("path") == "opening");
                a.Call("disconnect", new { id = session.Id() });
                Check(source.Closed());
                Until(() => a.Sessions.Length == 0);
            }
            using (Tcp(dest, "next"))
            {
                expected++;
                Check(echo.Hits == expected && echo.Count == expected * 4);
            }
            Idle(a, b);
            a.Call("disable", new { id = route.Id() });
            Until(() => Rejected(dest));
        }
    }

    private static void SlowReader()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        using var sink = Bound();
        sink.ReceiveBufferSize = 4096;
        sink.Listen(2);
        var (a, b) = c.Pair();
        foreach (var path in DirectRelay)
        {
            var offer = Share(b, a, sink, "slow");
            string dest = a.Attach(offer, path).S("bound");
            string other = echo.Link(a, b, path).Dest;
            using (var source = Connect(dest, 5))
            using (sink.Accept())
            {
                source.SendBufferSize = 131072;
                source.Timeout(.25);
                byte[] block = new byte[65536];
                Array.Fill(block, (byte)'X');
                int total = 0;
                const int limit = 64 * 1024 * 1024;
                while (total < limit)
                    try { total += source.Send(block); }
                    catch (SocketException e) when (e.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock) { break; }
                Check(total is > 0 and < limit);
                using var live = Tcp(other, "parallel");
                Check(a.Sessions.Length == 2);
                double start = Now;
                b.Call("disable", new { id = offer.Id() });
                Until(() => a.Sessions.Length == 1 && b.Sessions.Length == 1);
                Check(source.Closed() && Now - start < 5);
                live.RoundTrip("still live"u8);
                Console.WriteLine($"{path} stalled at {total} bytes");
            }
            Idle(a, b);
            Check(Rejected(dest));
        }
    }

    private static void DrainConnections()
    {
        using var c = new Cluster(lease: 10);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string dest = echo.Link(a, b, "direct").Dest;
        int Links(Agent node) => node.Status()["pressure"].I("quicConnections");
        for (int generation = 0; generation < 6; generation++)
        {
            Tcp(dest, [(byte)generation]).Dispose();
            Idle(a, b);
            a.Call("reconnect");
            Until(() => a.Online() && a.Status()["pingUs"] != null && b.Status().A("devices")[0].B("online"));
        }
        using var live = Tcp(dest);
        int left = Links(a), right = Links(b);
        Check(Math.Min(left, right) >= 4);
        string id = a.Sessions[0].Id();
        double start = Now;
        Until(() =>
        {
            live.RoundTrip("same"u8);
            if (Links(a) == 1 && Links(b) == 1) return true;
            Pause(.25);
            return false;
        }, 25, "Retained superseded QUIC paths");
        Check(a.Sessions.Single().Id() == id && echo.Hits == 7);
        Console.WriteLine($"Connection counts {left}, {right} drained to one per peer in {Now - start:F2}s");
    }

    private static void OriginalDeadlines()
    {
        const int lease = 8;
        using var c = new Cluster(lease: lease);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var nodes = new[] { a, b };
        string[] paths = [.. DirectRelay.Select(path => echo.Link(a, b, path).Dest)];
        using var peer = Tcp(paths[0]);
        using var relay = Tcp(paths[1]);
        var original = a.Sessions;
        var old = original.ToDictionary(s => s.Id(), s => s.L("until"));
        var expiry = original.ToDictionary(s => s.S("path"), s => s.L("until"));
        Check(old.Count == 2);
        a.Call("reconnect");
        Until(() => nodes.All(n => n.Online() && n.Sessions.Count(s => s.B("draining")) == 2), 4);
        Until(() => Epoch > old.Values.Max() - lease, 2);
        using var fresh = Tcp(paths[0], "fresh");
        using var newRelay = Tcp(paths[1], "fresh-relay");
        peer.RoundTrip("original"u8);
        relay.RoundTrip("original"u8);
        var first = a.Sessions.Where(s => !old.ContainsKey(s.Id())).ToDictionary(s => s.Id(), s => s.L("until"));
        Check(first.Count == 2 && first.Values.Min() > old.Values.Max());
        Until(() => a.Sessions.Count(s => first.TryGetValue(s.Id(), out var last) && s.L("until") > last) == 2, 6);
        foreach (var node in nodes)
            Check(node.Sessions.Where(s => s.B("draining")).ToDictionary(s => s.Id(), s => s.L("until"))
                .OrderBy(p => p.Key).SequenceEqual(old.OrderBy(p => p.Key)));
        Dictionary<Socket, long> pending = new() { [peer] = expiry["direct"], [relay] = expiry["relay"] };
        double Clock() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        while (pending.Count > 0)
        {
            List<Socket> events = [.. pending.Keys];
            Socket.Select(events, null, null, TimeSpan.FromSeconds(Math.Max(0, pending.Values.Min() + .75 - Clock())));
            Check(events.Count > 0, "Draining stream exceeded original expiry");
            foreach (var stream in events)
            {
                Check(pending.Remove(stream, out var deadline) && stream.Closed(.1));
                Check(Clock() - deadline is >= 0 and < .75);
            }
        }
        Until(() => nodes.All(n => n.Sessions.Length == 2));
        fresh.RoundTrip("still here"u8);
        newRelay.RoundTrip("still here"u8);
        Check(echo.Hits == 4);
    }

    private static void LocalExpiry()
    {
        using var c = new Cluster(lease: 90);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        long expires = Epoch + 3;
        var offer = echo.Publish(b, a, expires: expires);
        string[] addresses = [.. DirectRelay.Select(mode => a.Attach(offer, mode).S("bound"))];
        using var direct = Tcp(addresses[0]);
        using var relay = Tcp(addresses[1]);
        Check(b.Sessions.Select(s => s.L("until")).SequenceEqual([expires, expires]));
        Check(direct.Closed(4) && relay.Closed(2));
        Idle(a, b);
        Check(Epoch >= expires && addresses.All(Rejected) && echo.Hits == 2);
        Check(b.Error("export", new { id = offer.Id() }) == "expired");
    }

    private static void OccupiedListener()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        int port = Port();
        string desired = Address(Host, port);
        var (_, access, dest) = echo.Link(a, b, "direct", desired);
        a.Stop();
        using (Bound(Host, port, true))
        {
            a.Start();
            Until(a.Online);
            var current = a.Status().A("accesses").Single();
            Check(current.S("listen") == desired && current["bound"] == null && current.S("error") == "port_busy");
            Check(a.Error("enable", new { id = access.Id() }) == "port_busy" && echo.Hits == 0);
        }
        Check(a.Call("enable", new { id = access.Id() }).S("bound") == desired);
        using (Tcp(dest)) Check(echo.Hits == 1);
    }
}
