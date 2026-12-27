namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static string Rewrite(string code, object fields)
    {
        var data = DecodeJson(code[5..]);
        foreach (var (key, value) in Fields(fields)) data[key] = value?.DeepClone();
        return "awa1." + Encode(Encoding.UTF8.GetBytes(data.ToJsonString()));
    }

    private static void NetworkChecks(Options options)
    {
        Case("Response integrity and availability accounting", ResponseChecks);
        Case("Enrollment alias checked before ticket consumption", EnrollmentName);
        Case("Out of range expiry", ExpiryRange);
        Case("Suspended sender cannot forward after lease expiry", () => SleepExpiry(false));
        Case("Sleeping peers cannot reuse an expired grant", () => SleepExpiry(true));
        Case("Automatic certificate renewal", AutoRenewal);
        Case("Live certificate renewal", LiveRenewal);
        Case("Concurrent TCP payloads with half close", ConcurrentTransfers);
        Case("UDP isolation, limits and reclamation", DatagramIsolation);
        Case("Oversized UDP requests and replies preserve session", () =>
        {
            using var c = new Cluster();
            var (a, b) = c.Pair();
            foreach (var mode in DirectRelay) Oversized(a, b, mode);
        });
        Case("BBR and CUBIC interoperability", Congestion);
        Case("Private services, stale descriptors and same-name third peer", PrivatePolicy);
        Case("Selective disable and revocation within five seconds", RapidRevoke);
        Case("Lease renewal and control interruption", LeaseRenewal);
        Case("Disconnect, restart and untrust", FixedPort);
        Case("No relay retry after target refusal", NoRetry);
        Case("IPv6-only route", IPv6Only);
        Case("Relay-only mode has no UDP endpoint", RelayOnly);
    }

    private static void ResponseChecks()
    {
        using var changed = new Echo(response: data => [.. data.Select(x => (byte)(x ^ 1))]);
        using var extra = new Echo(trailer: "extra"u8.ToArray());
        foreach (var (echo, error) in new[] { (changed, "mismatch"), (extra, "trailing") })
        {
            try { FirstResponse(echo.Address, 1); throw new LabError("Bad response accepted"); }
            catch (LabError e) when (e.Message.Contains(error)) { }
        }
        using var reserved = Bound();
        var result = FirstResponse(reserved.LocalEndPoint!.ToString()!, 2);
        Check(result.I("attempts") == 2 && result.I("errors") == 2 && result.I("successes") == 0);
        Check(result["firstMs"] == null && result["p95Ms"] == null);
    }

    private static void EnrollmentName()
    {
        using var c = new Cluster();
        var a = c.Add("Linux", exe: Native, enroll: false);
        string file = c.FileAt("once.invite");
        c.Admin("invite", "--out", file);
        JsonNode Enroll(string name) => a.Send("join", new { invite = ReadJson(file), fingerprint = c.Fingerprint, name });
        Check(Enroll("X\u202e Y").S("error") == "invalid_name");
        Check(a.Status().S("name") == "Linux" && c.AdminJson("devices").AsArray().Count == 0);
        Check(Enroll("书房电脑").B("ok") && a.Status().S("name") == "书房电脑");
        Check(c.AdminJson("devices").AsArray().Single().S("name") == "书房电脑");
    }
    private static void ExpiryRange()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        Check(b.Error("publish", new { name = "测试", protocol = "tcp", target = echo.Address, allow = new[] { a.Id }, expires = ulong.MaxValue }) == "invalid_request");
        Check(b.Status().A("services").Length == 0 && echo.Hits == 0);
    }

    private static void SleepExpiry(bool both)
    {
        using var c = new Cluster(lease: 5);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        using var stream = Tcp(echo.Link(a, b, "direct").Dest, "granted");
        Check(echo.Count == 7);
        long expiry = Math.Max(a.Sessions[0].L("until"), b.Sessions[0].L("until"));
        using (Suspend(both ? [a, b] : [a]))
        {
            stream.SendAll("buffered before expiration"u8);
            if (!both) { c.Crash(); Until(() => !b.Online()); }
            Pause(5.3);
            Check(!both || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > expiry * 1000);
            Check(echo.Count == 7);
        }
        Check(stream.Closed());
        Idle(a, b);
        Check(echo.Count == 7 && echo.Hits == 1);
    }

    private static void AutoRenewal()
    {
        using var c = new Cluster();
        var a = c.Add("快到期的设备", exe: Native);
        a.Stop();
        var profile = ReadJson(a.Profile);
        string first = profile["center"].S("certificate");
        profile["center"]!["expires"] = Epoch + 10 * 86400;
        File.WriteAllText(a.Profile, profile.ToJsonString());
        a.Start();
        Until(() => a.Status()["center"].L("expires") > Epoch + 300 * 86400, 11);
        var current = ReadJson(a.Profile);
        Check(current.Id() == a.Id && first != current["center"].S("certificate") && a.Event("certificate_renewed"));
    }

    private static void LiveRenewal()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        c.Add("Pending", approve: false).Error("renew");
        string direct = echo.Link(a, b, "direct", Address(Host, Port())).Dest;
        string relay = echo.Link(a, b, "relay", Address(Host, Port())).Dest;
        using (var one = Tcp(direct))
        using (var two = Tcp(relay))
        {
            var before = a.Sessions.Select(s => s.Id()).ToHashSet();
            Check(before.Count == 2);
            foreach (var node in new[] { a, b })
            {
                var old = ReadJson(node.Profile).At("center");
                var renewed = node.Call("renew");
                var current = ReadJson(node.Profile).At("center");
                Check(renewed.Id() == node.Id && old.S("certificate") != current.S("certificate"));
                Check(old.S("issuer") == current.S("issuer") && renewed.L("expires") >= old.L("expires"));
            }
            one.RoundTrip("still here"u8);
            two.RoundTrip("still here"u8);
            Check(before.SetEquals(a.Sessions.Select(s => s.Id())));
            Tcp(relay, "new handshake").Dispose();
        }
        a.Restart();
        b.Restart();
        Until(() => a.Online() && b.Online());
        foreach (var addr in new[] { direct, relay }) Tcp(addr, "new certificate").Dispose();
        c.Admin("revoke", "--id", a.Id);
        Until(() => a.Status().S("phase") == "revoked");
        Check(a.Error("renew") == "renewal_refused");
    }

    private static void ConcurrentTransfers()
    {
        using var c = new Cluster();
        using var echo = new Echo(trailer: "complete"u8.ToArray(), pause: .0001);
        var (a, b) = c.Pair();
        foreach (var mode in DirectRelay)
        {
            string dest = echo.Link(a, b, mode).Dest;
            Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
            {
                byte[] data = [.. RandomBytes(34591 + index * 497), 0, (byte)index];
                using var client = Connect(dest);
                client.SendAll(data);
                client.Shutdown(SocketShutdown.Send);
                Check(client.Exact(data.Length).SequenceEqual(data));
                Check(client.Exact(8).AsSpan().SequenceEqual("complete"u8) && client.Closed());
            });
            Idle(a, b);
            Check(a.Status()["totals"].I(mode) == 32);
        }
        Check(echo.Hits == 64 && a.Status()["totals"].I("failed") == 0 && b.Status()["totals"].I("failed") == 0);
    }

    private static void DatagramIsolation()
    {
        using var c = new Cluster();
        using var echo = new Echo("udp");
        var (a, b) = c.Pair();
        foreach (var mode in DirectRelay)
        {
            var (service, access, dest) = echo.Link(a, b, mode);
            using var x = Udp(dest);
            using var y = Udp(dest);
            foreach (int size in new[] { 0, 25, 1100, 1101, 1392, 4096, 16384, 3, 1040 })
            {
                byte[] p = RandomBytes(size), q = RandomBytes(37);
                x.SendAll(p);
                y.SendAll(q);
                Check(y.ReadBytes().SequenceEqual(q) && x.ReadBytes().SequenceEqual(p));
            }
            long before = echo.Hits;
            x.SendAll(RandomBytes(16385));
            Until(() => a.Status()["totals"].L("dropped") >= (mode == "direct" ? 1 : 2));
            Check(echo.Hits == before && a.Sessions.Length == 2);
            b.Call("disable", new { id = service.Id() });
            Idle(a, b);
            x.SendAll("stopped"u8);
            Until(() => a.Status().A("events")[0].S("code") == "forbidden");
            Check(echo.Hits == before);
            a.Call("remove", new { id = access.Id() });
            Until(() => a.Status().A("accesses").Length == 0);
        }
    }

    private static void Oversized(Agent a, Agent b, string mode)
    {
        byte[] marker = RandomBytes(29), oversized = RandomBytes(16385);
        using var echo = new Echo("udp", response: bytes => bytes.SequenceEqual(marker) ? oversized : bytes);
        var (service, route, dest) = echo.Link(a, b, mode);
        using var client = Udp(dest);
        long Dropped(Agent node) => node.Status()["totals"].L("dropped");
        long before = Dropped(a), other = Dropped(b);
        string[] Active() => [.. a.Sessions.Where(s => s.S("route") == route.Id()).Select(s => s.Id())];
        client.SendAll(oversized);
        Until(() => Dropped(a) == before + 1);
        Check(echo.Hits == 0 && Active().Length == 0);
        client.RoundTrip(RandomBytes(1100));
        string session = Active().Single();
        client.SendAll(oversized);
        Until(() => Dropped(a) == before + 2);
        client.SendAll(marker);
        Until(() => Dropped(b) == other + 1);
        client.RoundTrip(RandomBytes(47));
        Check(echo.Hits == 3 && Active().Single() == session);
        foreach (var (node, expected) in new[] { (a, before + 2), (b, other + 1) })
        {
            var reasons = node.Status().At("udpDrops");
            Check(reasons.Same(new { oversized = expected, capacity = 0, expired = 0, closed = 0 }));
            Check(JsonNode.DeepEquals(reasons, node.Call("diagnose")["udpDrops"]));
        }
        b.Call("disable", new { id = service.Id() });
        Until(() => Active().Length == 0);
        a.Call("remove", new { id = route.Id() });
    }

    private static void Congestion()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        using var udp = new Echo("udp");
        var a = c.Add("computer", ["--congestion", "bbr"], Native);
        var b = c.Add("router");
        c.Trust(a, b);
        Check(a.Status().S("congestion") == "bbr" && b.Status().S("congestion") == "cubic");
        Check(a.Call("diagnose").S("congestion") == "bbr");
        using var tcp = Tcp(echo.Link(a, b, "direct").Dest);
        using var client = Udp(udp.Link(a, b, "direct").Dest);
        foreach (int size in new[] { 0, 1100, 88 }) client.RoundTrip(RandomBytes(size));
        var status = a.Status();
        Check(status["pressure"].I("quicConnections") == 1);
        Check(status.A("sessions").Select(s => s.S("protocol")).ToHashSet().SetEquals(["tcp", "udp"]));
        foreach (var session in status.A("sessions"))
        {
            var path = session.At("quic");
            Check(path.I("mtu") >= 1200 && path.L("packetsSent") > 0 && path.L("cwnd") > 0);
            Check(path.L("packetsLost") >= 0 && !path.Has("address"));
        }
        Check(b.Status()["totals"].L("relay") == 0);
    }

    private static void PrivatePolicy()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var other = c.Add("工作站");
        Check(other.Status().S("name") == a.Status().S("name") && other.Id != a.Id);
        var local = echo.Publish(b, []);
        Check(local["code"] == null && b.Error("export", new { id = local.Id() }) == "forbidden");
        var (service, access, dest) = echo.Link(a, b);
        string code = service.S("code");
        var fields = DecodeJson(code[5..]);
        Check(fields.AsObject().Select(v => v.Key).ToHashSet()
            .SetEquals(["version", "instance", "peer", "mapping", "revision", "name", "protocol"]));
        const string listen = "127.0.0.1:0";
        Check(other.Error("attach", new { code, listen }) == "not_trusted");
        c.Trust(other, b);
        Check(Rejected(other.Attach(service).S("bound")));
        foreach (var changes in new object[] { new { mapping = local.Id() }, new { revision = 2 }, new { mapping = new string('0', 32) } })
            Check(Rejected(a.Call("attach", new { code = Rewrite(code, changes), listen }).S("bound")));
        void Invalid(object edit, string expected) => Check(a.Error("attach", new { code = Rewrite(code, edit), listen }) == expected);
        Invalid(new { instance = new string('0', 64) }, "instance_mismatch");
        Invalid(new { target = echo.Address }, "invalid_share");
        Invalid(new { name = "<bad>" }, "invalid_share");
        Check(echo.Hits == 0);
        using (var socket = Tcp(dest))
        {
            var updated = b.Call("permit", new { id = service.Id(), allow = new[] { a.Id } });
            Check(updated.I("revision") == 2 && socket.Closed());
        }
        Check(Rejected(dest) && echo.Hits == 1);
        var fresh = b.Call("export", new { id = service.Id() });
        a.Call("edit", new { id = access.Id(), code = fresh["code"] });
        using (Tcp(dest)) Check(echo.Hits == 2);
        Check(a.Error("edit", new { id = access.Id(), code }) == "stale_share");
    }

    private static void RapidRevoke()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var (service, _, dest) = echo.Link(a, b);
        string relay = echo.Link(a, b, "relay").Dest;
        using var first = Tcp(dest);
        using var second = Tcp(relay);
        double start = Now;
        b.Call("disable", new { id = service.Id() });
        Check(first.Closed() && Rejected(dest) && Now - start < 5);
        second.RoundTrip("alive"u8);
        b.Call("enable", new { id = service.Id() });
        using var third = Tcp(dest);
        start = Now;
        c.Admin("revoke", "--id", a.Id);
        Check(third.Closed() && second.Closed() && Rejected(dest));
        Until(() => a.Status().S("phase") == "revoked", 4);
        double elapsed = Now - start;
        Console.WriteLine($"Revoke, close two paths, forbid and resync {elapsed * 1000:F1} ms");
        Check(elapsed < 5 && echo.Hits == 3);
    }

    private static void LeaseRenewal()
    {
        using var c = new Cluster(lease: 5);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string dest = echo.Link(a, b).Dest;
        using (var sock = Tcp(dest))
        {
            long first = a.Sessions[0].L("until");
            Until(() => a.Sessions[0].L("until") > first, 5);
            c.Crash();
            Until(() => !a.Online() && !b.Online());
            Check(Rejected(dest));
            sock.RoundTrip("still leased"u8);
            Check(sock.Closed(5.3) && echo.Hits == 1);
        }
        c.Start();
        a.Call("reconnect");
        b.Call("reconnect");
        Until(() => a.Online() && b.Online());
        using (Tcp(dest)) Check(echo.Hits == 2);
    }

    private static void FixedPort()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string listen = Address(Host, Port());
        var (service, access, dest) = echo.Link(a, b, listen: listen);
        var code = service["code"];
        Check(access.S("bound") == listen);
        Check(a.Error("attach", new { code, listen }) == "port_busy");
        Check(a.Error("attach", new { code, listen = "0.0.0.0:9000" }) == "loopback_only");
        Check(a.Error("publish", new { name = "bad", protocol = "tcp", target = listen }) == "management_target");
        using (var socket = Tcp(dest))
        {
            a.Call("disconnect", new { id = a.Sessions[0].Id() });
            Check(socket.Closed());
        }
        a.Stop();
        Check(Rejected(dest));
        a.Start();
        Until(a.Online);
        Check(a.Status().A("accesses")[0].S("bound") == listen);
        using (var socket = Tcp(dest))
        {
            b.Call("untrust", new { id = a.Id });
            Check(socket.Closed() && Rejected(dest));
        }
        Check(b.Status().A("services")[0].A("allow").Length == 0 && echo.Hits == 2);
    }

    private static void NoRetry()
    {
        using var c = new Cluster();
        var (a, b) = c.Pair();
        string dest;
        using (var echo = new Echo()) dest = echo.Link(a, b).Dest;
        Check(Rejected(dest));
        Until(() => a.Event("target_refused"));
        Check(a.Status()["totals"].I("relay") == 0);
    }

    private static void IPv6Only()
    {
        using var c = new Cluster(host: "::1");
        using var echo = new Echo(host: "::1");
        var (a, b) = c.Pair();
        using var stream = Tcp(echo.Link(a, b, "direct", "[::1]:0").Dest, "IPv6");
        Check(a.Sessions[0].S("path") == "direct" && a.Status()["totals"].I("relay") == 0);
    }

    private static void RelayOnly()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var a = c.Add("laptop", ["--mode", "relay"], Native);
        var b = c.Add("router", ["--mode", "relay"]);
        c.Trust(a, b);
        var (service, _, dest) = echo.Link(a, b);
        using (Tcp(dest))
            foreach (var node in new[] { a, b })
                Check(!node.Status().B("direct") && node.Sessions[0].S("path") == "relay");
        Check(a.Error("attach", new { code = service["code"], mode = "direct", listen = "127.0.0.1:0" }) == "path_conflict");
    }
}
