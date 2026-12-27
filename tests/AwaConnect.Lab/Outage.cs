namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void DropLink(int pid, bool drop)
    {
        if (drop)
            Nft(pid, """
                table inet blackout {
                    chain output { type filter hook output priority filter; policy accept; oifname "lan" drop; }
                    chain input { type filter hook input priority filter; policy accept; iifname "lan" drop; }
                }
                """);
        else InNet(pid, ["nft", "delete", "table", "inet", "blackout"]);
    }

    private static void Move(int pid, string device, string subnet, int old, int current)
    {
        Ip(pid, "addr", "del", $"{subnet}.{old}/24", "dev", device);
        Ip(pid, "addr", "add", $"{subnet}.{current}/24", "dev", device);
        Ip(pid, "route", "replace", "default", "via", subnet + ".1");
    }

    private static int? Watchers()
    {
        const string file = "/proc/thread-self/net/netlink";
        if (!File.Exists(file)) return null;
        return File.ReadLines(file).Skip(1).Count(line =>
        {
            var row = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return row[1] == "0" && (Convert.ToUInt32(row[3], 16) & 0x550) != 0;
        });
    }

    private static bool TryExchange(Socket stream, byte[] marker)
    {
        stream.Timeout(3);
        try { stream.RoundTrip(marker); return true; }
        catch (Exception e) when (e is SocketException or EndOfStreamException) { return false; }
    }

    private static void Outage(Options options)
    {
        int attempts = options.Int("--count", 1);
        string? budget = options.Get("--max-recovery-ms");
        bool rust = options.Flag("--rust"), spread = options.Flag("--spread");
        string kind = options.Next();
        Check(kind is "blackout" or "roam" or "revoke" or "unplug");
        Check(attempts is >= 1 and <= 200 && (kind != "revoke" || attempts == 1));
        Check(budget == null || kind != "revoke" && int.Parse(budget) > 0);
        Isolated();
        bool unplug = kind == "unplug";
        int outageSeconds = unplug ? 18 : 10;
        using var scope = new Scope();
        using var c = new Cluster(45, CenterIp);
        Dictionary<int, Gateway> gates = [];
        int left = Network(scope, 1, "dual", c.Port, gateways: gates), right = Network(scope, 2, "dual", c.Port, gateways: gates);
        Agent a, b;
        string listen;
        using (Inside(left))
        {
            a = c.Add("station", ["--udp-port", "41101"], rust ? Rust : Native);
            listen = Address(Host, Port());
        }
        using var bytes = new MemoryStream();
        Echo echo;
        using (Inside(right))
        {
            b = c.Add("node", ["--udp-port", "41102"], rust ? Native : Rust);
            echo = scope.Own(new Echo(response: data => { lock (bytes) bytes.Write(data); return data; }));
        }
        c.Trust(a, b);
        var (_, route, dest) = echo.Link(a, b, listen: listen);
        string fallback = echo.Link(a, b, "relay").Dest;
        bool Both() => Roster(a.Status()) && Roster(b.Status());
        List<JsonObject> samples = [];
        using var net = Inside(left);
        for (int i = 0; i < attempts; i++)
        {
            Until(Both);
            byte[] tag = RandomBytes(32);
            byte[] Marker(string name) => [.. Encoding.ASCII.GetBytes(name), .. tag];
            byte[] Stamp(int k)
            {
                var data = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data, k);
                return [.. "fresh"u8, .. data, .. tag];
            }
            int requests = 0;
            var result = new JsonObject
            {
                ["round"] = i + 1,
                ["noticedMs"] = null,
                ["newMs"] = null,
                ["path"] = null,
                ["oldDirect"] = false,
                ["oldRelay"] = false,
                ["requests"] = 0
            };
            using (var direct = Tcp(dest, Marker("first")))
            using (var relay = Tcp(fallback, Marker("second")))
            {
                Check(Applications(a).Select(s => s.S("path")).ToHashSet().SetEquals(TrafficPaths));
                if (spread)
                {
                    int shift = (i * 1543) % 4000;
                    result["shiftMs"] = shift;
                    Pause(shift / 1000d);
                }
                (int old, int current) = i % 2 == 0 ? (2, 3) : (3, 2);
                int? before = null;
                if (unplug)
                {
                    before = Watchers();
                    Check(before is null or 0);
                    Ip(left, "link", "set", "lan", "down");
                    Ip(left, "addr", "del", $"10.1.0.{old}/24", "dev", "lan");
                }
                else DropLink(left, true);
                double start = Now, removed;
                try
                {
                    if (kind == "roam")
                    {
                        Move(left, "lan", "10.1.0", old, current);
                        Move(gates[1].Pid, "outer", "192.0.2", old, current);
                    }
                    if (kind == "revoke")
                    {
                        c.Admin("revoke", "--id", a.Id);
                        Until(() => b.Sessions.Length == 0);
                    }
                    while (Now - start < outageSeconds)
                    {
                        if (result["noticedMs"] == null && !a.Online())
                        {
                            result["noticedMs"] = Math.Round((Now - start) * 1000, 3);
                            Check(Rejected(dest));
                        }
                        Pause(.05);
                    }
                    if (unplug)
                    {
                        int? listeners = Watchers();
                        Check(listeners is null or 0 or 1);
                        result["subscriptionsBeforeReturn"] = listeners;
                    }
                }
                finally
                {
                    removed = Now;
                    if (unplug)
                    {
                        Ip(left, "link", "set", "lan", "up");
                        Ip(left, "addr", "add", $"10.1.0.{current}/24", "dev", "lan");
                        Ip(left, "route", "replace", "default", "via", "10.1.0.1");
                    }
                    else DropLink(left, false);
                }
                double Since() => Math.Round((Now - removed) * 1000, 3);
                Check(Listening(a, route.Id()) == listen);
                if (kind == "revoke")
                {
                    Until(() => a.Status().S("phase") == "revoked", 25);
                    result["revokedMs"] = Since();
                    Check(a.Sessions.Length == 0 && Rejected(dest) && Rejected(fallback));
                    Check(direct.Closed() && relay.Closed() && echo.Hits == 2);
                    Print(result);
                    return;
                }
                while (Since() < 25000)
                {
                    if (!Both()) { Pause(.025); continue; }
                    // Distinct markers identify any replay independently of route selection.
                    byte[] payload = Stamp(requests++);
                    result["requests"] = requests;
                    try
                    {
                        using var fresh = Tcp(dest, payload);
                        result["newMs"] = Since();
                        result["path"] = Latest(a, route.Id()).S("path");
                        break;
                    }
                    catch (Exception e) when (e is SocketException or EndOfStreamException) { Pause(.05); }
                }
                Check(result["newMs"] != null, "Did not recover in 25s");
                if (unplug)
                {
                    Check(result["noticedMs"] != null && Watchers() == before, "Missing link loss or leaked network subscription");
                    result["networkHints"] = a.Status().A("events").Count(e => e.S("code") == "network_available");
                }
                result["oldDirect"] = TryExchange(direct, Marker("oldDirect"));
                result["oldRelay"] = TryExchange(relay, Marker("oldRelay"));
            }
            try { Idle(a, b, 12); }
            catch { Print(new { result, sender = Summary(a), receiver = Summary(b) }); throw; }
            byte[] received;
            lock (bytes) { received = bytes.ToArray(); bytes.SetLength(0); }
            int Count(byte[] token) => received.AsSpan().Count(token);
            Check(Count(Marker("first")) == 1 && Count(Marker("second")) == 1 && Count(Stamp(requests - 1)) == 1);
            for (int n = 0; n < requests; n++) Check(Count(Stamp(n)) <= 1);
            Check(Count(Marker("oldDirect")) <= 1 && Count(Marker("oldRelay")) <= 1);
            samples.Add(result);
            Print(result);
        }
        double[] times = samples.Select(s => s.D("newMs")).ToArray();
        Print(new
        {
            mode = kind,
            outageSeconds,
            source = rust ? "rust" : "native",
            attempts,
            spread,
            samples = samples.Count,
            notice = samples.Count(s => s["noticedMs"] != null),
            newDirect = samples.Count(s => s.S("path") == "direct"),
            oldDirect = samples.Count(s => s.B("oldDirect")),
            oldRelay = samples.Count(s => s.B("oldRelay")),
            firstTry = samples.Count(s => s.I("requests") == 1),
            observedSubscriptions = samples.Count(s => s["subscriptionsBeforeReturn"]?.GetValue<int>() == 1),
            p50Ms = Percentile(times, 50),
            p95Ms = Percentile(times, 95),
            maxMs = times.Max()
        });
        if (budget != null) Check(times.Max() <= int.Parse(budget), "Slow recovery");
    }
}
