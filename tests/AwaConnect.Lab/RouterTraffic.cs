using System.Buffers.Binary;

namespace AwaConnect.Lab;

internal sealed partial class RouterVm
{
    // Fixed DNS A records in a disconnected TAP segment. No resolver or upstream access.
    private static readonly byte[] Request = Convert.FromHexString("01000001000000000000");
    private static readonly byte[] Answer = Convert.FromHexString("85800001000100000000");
    private static readonly byte[] Record = Convert.FromHexString("c00c00010001000000000004");
    private static readonly byte[] Question = "\u0003awa\u0004test\0\0\u0001\0\u0001"u8.ToArray();
    private static byte[] DesktopDns(byte[] data)
    {
        Check(data.Length >= 12 && (data[2..12].SequenceEqual(Request) ||
            data[2..12].SequenceEqual(Convert.FromHexString("01200001000000000000"))));
        byte[] query = [.. "\u0007desktop"u8, .. Question];
        Check(data[12..].SequenceEqual(query));
        return [.. data[..2], .. Answer, .. query, .. Record, 192, 0, 2, 21];
    }

    private static void RouterDns(Socket client, int cycle, string mode, Agent pc)
    {
        byte[] question = [.. "\u0006router"u8, .. Question];
        for (int i = 0; i < 8; i++)
        {
            byte[] tag = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(tag, (ushort)(0x5100 + 16 * cycle + i));
            byte[] request = [.. tag, .. Request, .. question];
            byte[] expected = [.. tag, .. Answer, .. question, .. Record, 192, 0, 2, 20];
            try
            {
                client.SendAll(request);
                Check(client.ReadBytes(2048).SequenceEqual(expected), "DNS reply mismatch");
            }
            catch (SocketException ex)
            {
                // Never retry or change the deadline. Keep only counters so a
                // timeout after a restart can be separated from failed setup.
                Console.Error.WriteLine($"DNS cycle {cycle}, {mode}, request {i + 1}, {ex.SocketErrorCode}");
                var state = pc.Status();
                Console.Error.WriteLine($"Local UDP drops {state.At("udpDrops").ToJsonString()}");
                foreach (var session in state.A("sessions").Where(s => s.Opt("protocol") == "udp" && s.Opt("path") == mode))
                    Console.Error.WriteLine($"UDP bytes sent {session.L("sent")}, received {session.L("received")}");
                throw;
            }
        }
    }

    private sealed record Times(double? procdOnlineSeconds, double? packageUpgradeSeconds,
        double? newAddressOnlineSeconds, Dictionary<string, List<double>> httpMs);

    private void CheckGateway(Child vm, Agent pc, string key, Socket fixture)
    {
        Check(Entry(vm, "AWA-LAN-READY", 35) == "1");
        var item = pc.Call("discover", new { id = key }).A("items").Single(i => i.S("name")=="LAN");
        var access = pc.Call("connect", new { code = item.S("code") });
        string id = access.Id(), alias = access.S("alias").Split('/')[0];
        Check(alias.StartsWith("10.230.", StringComparison.Ordinal));
        var plan = pc.Call("networkPlan", new { id });
        using var adapter = new Child([pc.Exe, .. plan.A("args").Select(s => s.GetValue<string>())]);
        Until(() => {
            adapter.Alive();
            return pc.Sessions.Any(s=>s.S("protocol")=="ip");
        }, 12);
        Run("ping", "-c", "1", "-W", "3", alias);
        Reply(fixture, "checked-lan");
        Until(() => !pc.Sessions.Any(s=>s.S("protocol")=="ip"), 12);
        pc.Call("networkDown", new { id });
        Run("ip", "addr", "del", "10.42.0.2/32", "dev", "awavm");
    }

    private Times Traffic(Child vm, Agent pc, string key, Socket fixture, Func<bool> online)
    {
        string file = Entry(vm, "AWA-SHARE"), dns = Entry(vm, "AWA-DNS");
        string Attach(string code, string mode) => pc.Call("attach", new { code, listen = "127.0.0.1:0", mode }).S("bound");
        using var tcp = new Echo();
        using var udp = new Echo("udp", response: DesktopDns);
        using var scope = new Scope();
        // Keep the same UDP sockets across both procd restarts and the package upgrade.
        var destinations = Modes.ToDictionary(mode => mode, mode => (address: Attach(file, mode), client: scope.Own(Udp(Attach(dns, mode), 12))));
        string Publish(Echo service) => pc.Call("publish", new
        {
            name = "desktop-" + service.Protocol,
            protocol = service.Protocol,
            target = service.Address,
            allow = new[] { key }
        }).S("code");
        string[] codes = [Publish(tcp), Publish(udp)];
        var httpMs = Modes.ToDictionary(mode => mode, _ => new List<double>());
        double? restarted = null, updated = null, reconnected = null;
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.ConnectionClose = true;
        for (int cycle = 1; cycle <= (upgrade ? 3 : package ? 2 : 1); cycle++)
        {
            if (cycle == 2)
            {
                Reply(fixture, "restart");
                Check(Entry(vm, "AWA-KILL") == "1");
                double start = Now;
                Check(Entry(vm, "AWA-RESTART", 45) == "ok");
                Until(online);
                restarted = Math.Round(Now - start, 3);
                Check(tcp.Hits == 2 && udp.Hits == 2);
            }
            if (cycle == 3)
            {
                if (gateway)
                {
                    // A service on the isolated host sits behind the guest. The receiver
                    // must reach it by an alias, with requests returning via the gateway.
                    Run("ip", "addr", "add", "10.42.0.2/32", "dev", "awavm");
                }
                Reply(fixture, "upgrade");
                if (gateway) CheckGateway(vm, pc, key, fixture);
                Stage(fixture, "update");
                Reply(fixture, "staged");
                double start = Now;
                if (unplug)
                {
                    Check(Entry(vm, "AWA-BEFORE-MOVE") == "online");
                    updated = Math.Round(Now - start, 3);
                    Check(Entry(vm, "AWA-NEW-ADDRESS") == "1");
                    double restored = Now;
                    Check(Entry(vm, "AWA-AFTER-MOVE") == "online");
                    reconnected = Math.Round(Now - restored, 3);
                }
                Check(Entry(vm, "AWA-UPGRADE", 60) == "ok");
                Until(online);
                updated ??= Math.Round(Now - start, 3);
                Check(tcp.Hits == 4 && udp.Hits == 4);
            }
            // The optional LAN check opens additional catalog/IP sessions.
            // Compare each transport to its own baseline, not the other path.
            var totals = pc.Status().At("totals");
            var prior = Modes.ToDictionary(mode => mode, mode => totals.L(mode));
            if (!gateway || cycle < 3) Check(prior.Values.All(n => n == 4 * (cycle - 1)));
            else Check(prior["direct"] > 8 && prior["relay"] == 8);
            foreach (var (mode, (address, client)) in destinations)
            {
                double start = Now;
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{address}/sample.bin");
                using var response = http.Send(request);
                Check(response.StatusCode == HttpStatusCode.OK &&
                    response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().SequenceEqual(sample), "HTTP payload mismatch");
                httpMs[mode].Add(Math.Round((Now - start) * 1000, 2));
                Check(pc.Status()["totals"].L(mode) == prior[mode] + 1);
                RouterDns(client, cycle, mode, pc);
                Check(pc.Status()["totals"].L(mode) == prior[mode] + 2);
            }
            if (cycle == 1) Reply(fixture, "codes", Encoding.ASCII.GetBytes(string.Join('\n', codes) + "\n"));
            else Reply(fixture, "repeat", address: cycle == 3 && unplug ? "10.42.0.16" : Original);
            foreach (var mode in Modes)
            {
                Check(Entry(vm, $"AWA-OUT-{cycle}-{mode}", 35) == "ok");
                Check(pc.Status()["totals"].L(mode) == prior[mode] + 4);
            }
            Check(tcp.Hits == 2 * cycle && tcp.Count == 2 * cycle * sample.Length && udp.Hits == 2 * cycle);
            Console.WriteLine($"Round {cycle}: bidirectional TCP and UDP over direct and relay passed");
        }
        return new(restarted, updated, reconnected, httpMs);
    }
}
