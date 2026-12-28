using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void SessionRecovery(Options options)
    {
        Isolated();
        Case("Reconnect and atomically restore seven loopback listeners", RestorePreset);
        NewNetwork();
        Case("Private NAT behavior sampling and trusted category exchange", BehaviorDiscovery);
    }

    private static void RelayCatalog(Options options)
    {
        int delay = options.Int("--delay", 18);
        int count = options.Int("--count", 3);
        int hold = options.Int("--hold", 0);
        bool force = options.Flag("--force");
        options.End();
        Check(delay is >= 0 and <= 200 && count is >= 1 and <= 100 && hold is >= 0 and <= 120);
        Isolated();
        using var scope = new Scope();
        using var c = new Cluster(120, CenterIp, relay: true);
        Dictionary<int, Gateway> gateways = [];
        int mobile = Network(scope, 1, "stacked-dependent", c.Port, delay, 0, gateways);
        int home = Network(scope, 2, "stacked-dependent", c.Port, delay / 3, 0, gateways);
        Agent phone, desk;
        using (Inside(mobile)) phone = c.Add("phone", ["--udp-port", "41001"], Native);
        using (Inside(home))
        {
            desk = c.Add("desktop", ["--udp-port", "41002"]);
            scope.Own(new Echo(port: 47984));
            scope.Own(new Echo(port: 47989, response: _ => "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray()));
            scope.Own(new Echo("udp", port: 47998));
        }
        c.Trust(phone, desk);
        phone.Call("paths", new { tcp = true, transport = force ? "relay" : "auto", carrier = "h2" });
        desk.Call("paths", new { tcp = true });
        desk.Call("preset", new { name = "Moonlight", host = Host, allow = new[] { phone.Id }, preset = "moonlight" });
        try
        {
            for (int i = 0; i < count; i++)
            {
                var offer = phone.Discover(desk).Single();
                if (i == 0) phone.Call("connect", new { code = offer["code"] });
                var routes = phone.Status().A("accesses");
                Check(routes.Length == 7 && routes.All(r => r.B("enabled") && r.Opt("bound") != null));
                Until(() => phone.Status().A("sessions").Length == 0 && desk.Status().A("sessions").Length == 0);
            }
            Check(!desk.Event("interrupted") && !phone.Event("interrupted"), "Clean catalog exchange recorded as interrupted");
            var id = phone.Status().A("accesses").Single(a => a.S("bound").EndsWith(":47984", StringComparison.Ordinal)).Id();
            Check(phone.Error("checkMoonlight", new { id = desk.Id }) == "unknown_route");
            var info = phone.Call("checkMoonlight", new { id });
            Check(info.L("http") == 200);
            var check = phone.Status().A("attempts").Single();
            Check(check.S("path") == "relay" && check.S("carrier") == "h2" && check["replyUs"] != null);
            Until(() => Applications(desk).Length == 0);
            using (Inside(mobile))
            {
                using var tcp = Tcp(Address(Host, 47984), "test");
                using var udp = Udp(Address(Host, 47998), 8);
                udp.RoundTrip(RandomBytes(1040));
                tcp.RoundTrip(RandomBytes(2048));
                Check(Applications(desk).Length == 2 && Applications(desk).All(s => s.S("path") == "relay" && s.S("carrier") == "h2"));
                var initial = Applications(desk).Select(x => x.Id()).ToHashSet();
                for (int n = 0; n < hold; n++)
                {
                    Pause(1);
                    udp.RoundTrip(RandomBytes(1150));
                    tcp.RoundTrip(RandomBytes(2048));
                }
                Check(initial.SetEquals(Applications(desk).Select(x => x.Id())), "Active streams were replaced");
                Print(new { catalogs = count, listeners = 7, tcp = true, udp = true, hold, info, phone = Summary(phone), desk = Summary(desk) });
            }
            phone.Call("disable", new { id });
            Check(phone.Error("checkMoonlight", new { id }) == "moonlight_listener");
        }
        catch
        {
            Print(new { phone = Summary(phone), desk = Summary(desk) });
            throw;
        }
    }

    private static void RestorePreset()
    {
        using var scope = new Scope();
        var (root, phone, desk) = Independent(scope);
        PairFiles(root, phone, desk);
        using var endpoint = Datagram("127.0.0.2", 47998);
        var route = desk.Call("preset", new { name = "Moonlight", host = "127.0.0.2", allow = new[] { phone.Id }, preset = "moonlight" });
        var access = phone.Call("connect", new { code = route["code"] });
        var original = phone.Status().A("accesses").Select(x => x.Id()).ToHashSet();
        Check(original.Count == 7);
        JsonNode[] Entries() => phone.Status().A("accesses");
        bool Ready() => Entries().Count(x => original.Contains(x.Id()) && x.B("enabled") && x.Opt("bound") != null && !x.B("withdrawn")) == 7;
        void Exchange(Socket client)
        {
            byte[] data = RandomBytes(1040);
            client.SendAll(data);
            EndPoint remote = endpoint.LocalEndPoint!;
            byte[] packet = new byte[data.Length];
            Check(endpoint.ReceiveFrom(packet, ref remote) == data.Length && packet.SequenceEqual(data));
            endpoint.SendTo(packet, remote);
            Check(client.ReadBytes().SequenceEqual(data));
        }
        Check(Ready());
        using var udp = Udp(Address(Host, 47998));
        Exchange(udp);
        JsonNode Video() => Applications(desk).Single(s => s.On("video"));
        var video = Video();
        Check(video.S("senderControl") == "stream");
        Until(() => Video().Opt("senderControl") == null, 4);
        Exchange(udp);
        Check(Video().Id() == video.Id() && Video().S("senderControl") == "stream");
        phone.Call("disconnectPeer", new { id = desk.Id });
        Check(phone.Discover(desk).Length == 1 && Ready());
        Exchange(udp);

        // Simulate a restart with just the final UDP port still occupied.
        // Do not steal it or leave the other six listening by themselves.
        phone.Stop();
        using (var busy = Datagram(Host, 48010))
        {
            phone.Start();
            Check(phone.Discover(desk).Length == 1);
            var blocked = Entries();
            Check(blocked.Length == 7 && blocked.All(x => x.Opt("bound") == null));
            Check(blocked.Count(x => x.Opt("error") == "port_busy") == 1);
        }
        Check(phone.Discover(desk).Length == 1 && Ready());
        Exchange(udp);
        desk.Call("sharing", new { enabled = false });
        Until(() => phone.Discover(desk).Length == 0 && Entries().All(x => x.B("withdrawn") && x.Opt("bound") == null));
        desk.Call("sharing", new { enabled = true });
        Until(() => phone.Discover(desk).Length == 1 && Ready());
        Exchange(udp);
        phone.Call("disable", new { id = access.Id() });
        phone.Restart();
        Check(phone.Discover(desk).Length == 1 && Entries().All(x => !x.B("enabled") && !x.B("withdrawn") && x.Opt("bound") == null));
        phone.Call("enable", new { id = access.Id() });
        Exchange(udp);
        desk.Call("disable", new { id = route.Id() });
        Until(() => phone.Discover(desk).Length == 0 && Entries().All(x => x.B("withdrawn")));
        desk.Call("permit", new { id = route.Id(), allow = new[] { phone.Id }, expires = 0 });
        desk.Call("enable", new { id = route.Id() });
        Check(phone.Discover(desk).Length == 1 && Entries().All(x => !x.B("enabled") && x.B("withdrawn")));
    }

    private static void BehaviorDiscovery()
    {
        // No default route. Both synthetic public addresses are assigned
        // only to loopback in this throwaway network namespace.
        const string primary = "11.22.33.44", second = "11.22.33.45";
        Ip(0, "addr", "add", primary + "/32", "dev", "lo");
        Ip(0, "addr", "add", second + "/32", "dev", "lo");
        using var scope = new Scope();
        var (root, a, b) = Independent(scope);
        PairFiles(root, a, b);
        for (int variant = 0; variant < 5; variant++)
        {
            int port = 35780 + variant * 2;
            using var aa = Datagram(primary, port);
            using var ba = Datagram(second, port);
            using var ab = Datagram(primary, port + 1);
            using var bb = Datagram(second, port + 1);
            var service = aa.LocalEndPoint!.ToString()!;
            using var stop = new CancellationTokenSource();
            var responder = Task.Run(() => SimulatedStun([aa, ba, ab, bb], variant, stop.Token));
            try
            {
                a.Call("paths", new { stun = service, natCheck = true });
                var nat = Await(() =>
                {
                    var value = a.Call("nat");
                    return value["sample"] == null ? null : value;
                }, 7);
                Check(!nat.ToJsonString().Contains(primary, StringComparison.Ordinal));
                string expected = variant switch { 0 => "independent", 1 => "address", 2 => "addressPort", _ => "unknown" };
                Check(nat["sample"].S("mapping") == expected, nat.ToJsonString());
                Check(nat["sample"].S("filtering") == expected, nat.ToJsonString());
                Check(nat.S("state") == (variant switch { 2 => "inferred", 3 or 4 => "single", _ => "ok" }));
                b.Discover(a);
                var peers = b.Call("nat")["peers"]!;
                if (variant < 3) Check(peers[a.Id].S("mapping") == expected && peers[a.Id].S("filtering") == expected);
                else Check(peers[a.Id] == null);
            }
            finally
            {
                stop.Cancel();
                responder.GetAwaiter().GetResult();
            }
        }
        a.Call("paths", new { stun = "off" });
        Check(!a.Run("nat", "--refresh").B("enabled"));
    }

    private static void SimulatedStun(Socket[] sockets, int kind, CancellationToken stop)
    {
        List<Socket> ready = [];
        while (!stop.IsCancellationRequested)
        {
            ready.Clear();
            ready.AddRange(sockets);
            Socket.Select(ready, null, null, 50000);
            foreach (var server in ready)
            {
                int index = Array.IndexOf(sockets, server);
                byte[] msg = new byte[128];
                EndPoint peer = server.LocalEndPoint!;
                int n = server.ReceiveFrom(msg, ref peer);
                if (n is not (20 or 28) || msg[0] != 0 || msg[1] != 1) continue;
                int flags = n == 28 ? msg[27] : 0;
                if ((flags == 6 && kind >= 1) || (flags == 2 && kind >= 2)) continue;
                int src = flags switch { 6 => 3, 2 => 2, _ => index };
                var origin = (IPEndPoint)sockets[src].LocalEndPoint!;
                var other = kind == 4 ? new IPEndPoint(IPAddress.Loopback, 3479) : (IPEndPoint)sockets[3 - src].LocalEndPoint!;
                int mapped = 34000 + (kind switch { 1 => index % 2, 2 => index, _ => 0 });
                byte[] Attr(byte high, byte low, IPEndPoint endpoint) =>
                    [high, low, 0, 8, 0, 1, (byte)(endpoint.Port >> 8), (byte)endpoint.Port, .. endpoint.Address.GetAddressBytes()];
                byte[] result = [1, 1, 0, 12, .. msg[4..20], 0, 32, 0, 8, 0, 1, 0, 0, 198, 51, 100, 7];
                WriteUInt16BigEndian(result.AsSpan(26), (ushort)(mapped ^ 0x2112));
                for (int i = 0; i < 4; i++) result[28 + i] ^= msg[i + 4];
                if (kind != 3)
                {
                    result = [.. result, .. Attr(128, 43, origin), .. Attr(128, 44, other)];
                    result[3] = 36;
                }
                sockets[src].SendTo(result, peer);
            }
        }
    }
}
