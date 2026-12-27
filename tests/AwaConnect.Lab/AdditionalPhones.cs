namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void AddPhone(Agent pc, Agent phone, int days, Socket? active = null)
    {
        int count = pc.Status().A("devices").Length;
        var offer = pc.Call("pairExport", new { days, autoReply = true });
        var sent = ScanRequest(phone, offer);
        Until(() => phone.Status()["pairExchange"]?.Opt("phase") == "waiting", 6);
        Check(pc.Status()["pairExchange"].S("fingerprint") == sent.S("fingerprint"));
        Check(pc.Status().A("devices").Length == count);
        active?.RoundTrip("waiting for confirmation"u8);
        ConfirmPair(pc, offer, sent);
        Until(() => phone.Status().A("devices").Any(d => d.Id() == pc.Id && d.L("pairUntil") == offer.L("until"))
            && !phone.Status().Has("pairExchange") && phone.Status().B("direct") && pc.Status().B("direct"));
        active?.RoundTrip("after confirmation"u8);
        Check(pc.Status().A("devices").Single(d => d.Id() == phone.Id).L("pairUntil") == offer.L("until"));
        pc.Error("pairFinish", new { ticket = offer["ticket"], fingerprint = sent["fingerprint"] });
    }

    private static void AdditionalPhones()
    {
        using var scope = new Scope();
        var (root, pc, one) = Independent(scope, "HomePC", "OnePlus");
        var two = Fresh(scope, root, "Phone2");
        AddPhone(pc, one, 7);
        long firstExpiry = one.Status()["personal"].L("pairUntil");
        using var left = new Echo();
        using var right = new Echo();
        var first = left.Link(one, pc, "direct", Address(Host, Port()));
        int pid = pc.Process.Id;
        using var stream = Tcp(first.Dest);
        AddPhone(pc, two, 1, stream);
        Check(pc.Process.Id == pid && pc.Status().A("devices").Length == 2);
        Check(pc.Status().A("devices").Single(d => d.Id() == one.Id).L("pairUntil") == firstExpiry);
        Check(two.Discover(pc).Length == 0 && one.Discover(pc).Length == 1);
        Check(two.Status().A("devices").Single().Id() == pc.Id);
        Check(one.Status().A("devices").Single().Id() == pc.Id);
        var second = right.Link(two, pc, "direct", Address(Host, Port()));
        using var other = Tcp(second.Dest, "other phone");
        stream.RoundTrip("two concurrent devices"u8);
        var address = pc.Call("pairExport", new { peer = two.Id });
        var packet = new { document = address["document"], fingerprint = address["fingerprint"] };
        Check(one.Error("pairImport", packet) == "pair_mismatch");
        two.Call("pairImport", packet);
        pc.Call("untrust", new { id = one.Id });
        Check(stream.Closed() && pc.Status().A("devices").Single().Id() == two.Id);
        other.RoundTrip("survivor"u8);
        AddPhone(pc, one, 30, other);
        Check(one.Discover(pc).Length == 0, "Re-pairing cannot restore a removed ACL");
        Check(two.Discover(pc).Length == 1);
        pc.Restart();
        Until(() => pc.Status().S("phase") == "paired");
        Check(one.Discover(pc).Length == 0 && two.Discover(pc).Length == 1);
        using var after = Tcp(second.Dest, "after restart");
        pc.Call("untrust", new { id = two.Id });
        Check(after.Closed() && pc.Status().A("devices").Single().Id() == one.Id);
        pc.Call("untrust", new { id = one.Id });
        Check(pc.Status().S("phase") == "unpaired" && !pc.Status()["personal"].B("pair"));
        AddPhone(pc, two, 7);
        Check(two.Discover(pc).Length == 0);
    }

    // Three real isolated TUNs. A pair is not a route and a shared PC is
    // not an implicit router between its guests.
    private static (int, Agent) HouseholdDevice(Scope scope, string root, int index, string name)
    {
        int pid = Machine(scope);
        string prefix = $"10.20.{index}";
        Wire(0, $"device{index}", pid, "lan", prefix + ".1", prefix + ".2");
        Ip(pid, "route", "add", "default", "via", prefix + ".1");
        using var _ = Inside(pid);
        return (pid, Fresh(scope, root, name, ["--advertise", prefix + ".2"]));
    }

    private static void IndependentHousehold()
    {
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        var (hp, home) = HouseholdDevice(scope, root, 1, "HomePC");
        var (ap, a) = HouseholdDevice(scope, root, 2, "OnePlus");
        var (bp, b) = HouseholdDevice(scope, root, 3, "Phone2");
        AddPhone(home, a, 7);
        AddPhone(home, b, 1);
        var publication = home.Call("publishMesh", new { name = "Family", allow = new[] { a.Id, b.Id } });
        var ips = home.Status()["personal"].At("addresses");
        var homeIp = ips.S(home.Id);
        var aIp = ips.S(a.Id);
        var bIp = ips.S(b.Id);
        static string Join(Agent guest, Agent owner) =>
            guest.Call("connect", new { code = guest.Discover(owner).Single()["code"] }).Id();
        string left = Join(a, home), right = Join(b, home);
        Adapter(scope, hp, home, publication.Id());
        var first = Adapter(scope, ap, a, left);
        var second = Adapter(scope, bp, b, right);
        Until(() => home.Sessions.Count(s => s.S("protocol") == "ip") == 2);
        void Spokes()
        {
            Ping(ap, homeIp); Ping(hp, aIp);
            Ping(bp, homeIp); Ping(hp, bIp);
            foreach (int pid in new[] { hp, ap, bp }) Check(AdapterCount(pid) == 1);
        }
        void Separate()
        {
            Check(!InNet(ap, ["ip", "route", "get", bIp]).Text.Contains("dev awa"));
            Check(!InNet(bp, ["ip", "route", "get", aIp]).Text.Contains("dev awa"));
        }
        Spokes();
        Separate();
        AddPhone(a, b, 7);
        Check(b.Discover(a).Length == 0);
        Spokes();
        Separate();
        Console.WriteLine("HomePC <-> OnePlus and HomePC <-> Phone2, no route between phones including after pairing");
        var phones = a.Call("publishMesh", new { name = "Phones", allow = new[] { b.Id } });
        string cross = Join(b, a);
        a.Call("networkDown", new { id = left });
        b.Call("networkDown", new { id = right });
        Stopped(first); Stopped(second);
        Adapter(scope, ap, a, phones.Id());
        Adapter(scope, bp, b, cross);
        Until(() => a.Sessions.Count(s => s.S("protocol") == "ip") == 2 &&
            b.Sessions.Count(s => s.S("protocol") == "ip") == 2);
        Spokes();
        Ping(ap, bIp); Ping(bp, aIp);
        Console.WriteLine("All six directions passed after explicit phone-to-phone authorization");
        a.Call("untrust", new { id = b.Id });
        Until(() => a.Status().A("adapters").Length == 1);
        Spokes();
        Check(!InNet(ap, ["ip", "route", "get", bIp]).Text.Contains("dev awa"));
        Console.WriteLine("Withdrawing the phone link preserves both PC links");
    }

    private static void MemberPaths(bool direct)
    {
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        var (hp, home) = HouseholdDevice(scope, root, 1, "HomePC");
        var (ap, a) = HouseholdDevice(scope, root, 2, "OnePlus");
        var (bp, b) = HouseholdDevice(scope, root, 3, "Phone2");
        var (cp, c) = HouseholdDevice(scope, root, 4, "Guest");
        AddPhone(home, a, 7);
        AddPhone(home, b, 1);
        AddPhone(home, c, 7);
        var keys = new[] { a.Id, b.Id };
        home.Error("publishMesh", new { name = "Invalid", allow = keys, interconnect = true, subnet = "192.168.5.0/24" });
        home.Error("publishMesh", new { name = "Invalid", allow = new[] { a.Id }, interconnect = true });
        home.Error("publishMesh", new { name = "Invalid", allow = keys, memberDirect = true });
        var publication = home.Call("publishMesh", new { name = "Family", allow = keys, kind = "discovery", interconnect = true, memberDirect = direct });
        home.Call("publishMesh", new { name = "Guest", allow = new[] { c.Id } });
        var ips = home.Status()["personal"].At("addresses");
        string homeIp = ips.S(home.Id), aIp = ips.S(a.Id), bIp = ips.S(b.Id), cIp = ips.S(c.Id);
        string Join(Agent guest, int pid)
        {
            var offer = guest.Discover(home).Single();
            string id = guest.Call("connect", new { code = offer["code"] }).Id();
            Adapter(scope, pid, guest, id);
            return id;
        }
        var hub = Adapter(scope, hp, home, publication.Id());
        string left = Join(a, ap), right = Join(b, bp), third = Join(c, cp);
        Until(() => home.Sessions.Count(s => s.S("protocol") == "ip") == 3);
        string a6 = a.Call("networkPlan", new { id = left }).S("local6");
        string b6 = b.Call("networkPlan", new { id = right }).S("local6");
        Check(HasRoute(ap, bIp, Nic(left)) && HasRoute(bp, aIp, Nic(right)));
        Check(!HasRoute(ap, cIp, Nic(left)) && !HasRoute(cp, aIp, Nic(third)));
        void All()
        {
            Ping(ap, homeIp); Ping(hp, aIp);
            Ping(bp, homeIp); Ping(hp, bIp);
            Ping(ap, bIp); Ping(bp, aIp);
            Ping(ap, b6); Ping(bp, a6);
            Ping(cp, homeIp);
            Check(a.Status().A("devices").Single().Id() == home.Id && b.Status().A("devices").Single().Id() == home.Id);
        }
        All();
        Console.WriteLine("One publication, no cross-pairing, all six directions plus IPv6, unrelated guest excluded");
        static bool Connected(Agent phone, string route, string target) =>
            phone.Status()["memberPaths"]?[route]?.AsArray().Any(ip => ip?.ToString() == target) == true;
        bool Direct() => Connected(a, left, bIp) && Connected(b, right, aIp);
        bool Forwarded() => !Connected(a, left, bIp) && !Connected(b, right, aIp);
        if (direct)
        {
            Until(Direct, 10);
            // A transit packet cannot cross the hub with TTL=1.
            InNet(ap, ["ping", "-c", "1", "-t", "1", "-s", "1360", "-W", "2", bIp]);
            InNet(bp, ["ping", "-c", "1", "-t", "1", "-s", "1350", "-W", "2", a6]);
            Console.WriteLine("One-hop authenticated direct IPv4 + IPv6 on the original TUN, including large frames");
            Nft(0, """
                table inet cut_direct {
                    chain forward { type filter hook forward priority filter; policy accept;
                        ip saddr 10.20.2.2 ip daddr 10.20.3.2 drop
                        ip saddr 10.20.3.2 ip daddr 10.20.2.2 drop
                    }
                }
                """);
            Until(Forwarded, 6);
            All();
            Console.WriteLine("Blocking the direct route preserves the same virtual addresses through the PC");
            InNet(0, ["nft", "delete", "table", "inet", "cut_direct"]);
            Until(Direct, 12);
        }
        else
        {
            Check(Forwarded());
            Check(InNet(ap, ["ping", "-c", "1", "-t", "1", "-W", "1", bIp], ok: false).Code != 0);
        }
        using (var phone = Listener(bp, Nic(right), "239.255.255.250", 1900))
        {
            var token = RandomBytes(18);
            Announce(ap, Nic(left), aIp, "239.255.255.250", 1900, token);
            ExpectAnnouncement(phone, aIp, token, "239.255.255.250");
        }
        home.Call("untrust", new { id = b.Id });
        Until(() => home.Status().A("adapters").Length == 2);
        Until(Forwarded, 6);
        Ping(ap, homeIp);
        Ping(cp, homeIp);
        hub.Alive();
        Check(InNet(ap, ["ping", "-c", "1", "-W", "1", bIp], ok: false).Code != 0, "Revoked phone still reachable");
    }

    private static void ReverseInvitations()
    {
        using var scope = new Scope();
        var (root, home, a) = Independent(scope, "HomePC", "OnePlus");
        var b = Fresh(scope, root, "Phone2");
        AddPhone(home, a, 7);
        AddPhone(b, home, 1);
        Check(home.Discover(b).Length == 0 && b.Discover(home).Length == 0);
        Check(a.Discover(home).Length == 0 && a.Status().A("devices").Length == 1);
        AddPhone(home, b, 7);
        using var echo = new Echo();
        var link = echo.Link(home, b, "direct", Address(Host, Port()));
        using var stream = Tcp(link.Dest);
        home.Call("disconnectPeer", new { id = b.Id });
        Check(stream.Closed() && home.Status().A("devices").Length == 2);
        using var fresh = Tcp(link.Dest, "access restored");
        AddPhone(b, a, 1, fresh);
        Check(b.Discover(a).Length == 0 && a.Discover(b).Length == 0);
        var address = home.Call("pairExport", new { peer = b.Id });
        b.Call("pairImport", new { document = address["document"], fingerprint = address["fingerprint"] });
        home.Restart();
        Until(() => home.Status().S("phase") == "paired");
        Check(home.Discover(b).Length == 1 && b.Discover(home).Length == 0);
    }

    private static void LegacyPairing()
    {
        using var scope = new Scope();
        var (root, pc, one) = Independent(scope);
        PairFiles(root, pc, one);
        pc.Stop();
        // Match the profile layout written by v0.1.2.
        var profile = ReadJson(pc.Profile);
        var book = profile["personal"]!["pair"]!;
        var grant = book["peers"]![one.Id]!;
        profile["personal"]!["pair"] = new JsonObject
        {
            ["peer"] = one.Id,
            ["credential"] = book["credential"]!.DeepClone(),
            ["network"] = book["network"]!.DeepClone(),
            ["issuer"] = grant["issuer"]!.DeepClone(),
            ["hints"] = grant["hints"]!.DeepClone(),
            ["until"] = grant["until"]!.DeepClone()
        };
        File.WriteAllText(pc.Profile, profile.ToJsonString());
        pc.Start();
        Until(() => pc.Status().S("phase") == "paired");
        Check(pc.Discover(one).Length == 0);
        pc.Stop();
        profile["trusted"] = new JsonObject();
        File.WriteAllText(pc.Profile, profile.ToJsonString());
        pc.Start();
        Until(() => pc.Status().B("direct"));
        Check(pc.Status().A("devices").Length == 0 && pc.Status().S("phase") == "unpaired");
        AddPhone(pc, one, 7);
        Check(pc.Discover(one).Length == 0);
    }
}
