using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void AssistantNode(Options options)
    {
        Isolated();
        Case("Bilateral helper access and relay opt-out", HelperRelay);
        NewNetwork();
        Case("STUN uses the same QUIC socket across pairing", SamePort);
        NewNetwork();
        Case("Independent file pair after STUN exit behind two rewriting NATs", FileBehindNat);
    }

    private static void HelperRelay()
    {
        using var scope = new Scope();
        var (root, a, b) = Independent(scope);
        PairFiles(root, a, b);
        string endpoint = Address(Host, Port());
        var helper = new Agent(Combine(root, "helper"), Rust);
        var info = helper.Run("helper-init", "--endpoint", endpoint);
        scope.Own(new Child([Rust, "--data", helper.Home, "helper", "--listen", endpoint, "--allow", $"{a.Id},{b.Id}", "--relay"]));
        string card = info.S("card");
        Check(a.Call("helperPreview", new { card }).S("fingerprint") == info.S("fingerprint"));
        a.Error("paths", new { helper = "bad" });
        a.Error("helperCard");
        a.Call("paths", new { helper = card, helperRelay = true });
        var exported = a.Call("helperCard");
        Check(exported.Same(new { card, address = endpoint }));
        b.Call("paths", new { helper = exported["card"] });
        bool Any(Agent node, string key) => node.Status()["personal"]!["helper"].A(key).Length > 0;
        Until(() => Any(a, "observed") && Any(b, "observed"));
        Check(!Any(a, "active"));
        a.Call("paths", new { transport = "relay" });
        Check(a.Error("discover", new { id = b.Id }) == "helper_unavailable");
        b.Call("paths", new { helperRelay = true });
        Until(() => Any(a, "active") && Any(b, "active"));
        a.Discover(b);
        Check(Contact(a).S("carrier") == "helper");
        a.Call("paths", new { transport = "auto" });
        using var silence = Blackout();
        using var echo = new Echo();
        var (_, _, dest) = echo.Link(a, b);
        using (var stream = Tcp(dest, "via-independent-relay"))
        {
            Check(a.Sessions.Any(s => s.S("carrier") == "helper" && s.B("offline") && s.S("path") == "relay"));
            b.Call("paths", new { helperRelay = false });
            Check(stream.Closed());
        }
        // A listener may still be waiting for its allowed direct attempts.
        // Require an actual close and prove no second payload reached the target.
        var noRelay = echo.Link(a, b, "direct").Dest;
        long count = echo.Count;
        var timer = Stopwatch.StartNew();
        Check(Rejected(noRelay, 16));
        Console.WriteLine($"Direct-only listener closed after {timer.ElapsedMilliseconds} ms");
        Check(echo.Hits == 1 && echo.Count == count);
    }

    private static Socket Datagram(string host = Host, int port = 0)
    {
        IPAddress address = IPAddress.Parse(host);
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(address, port));
            socket.Timeout(5);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    // A lab-only IPv4 binding response. Record the observed source of each request.
    private static List<IPEndPoint> Reflect(Socket server, string? advertised, bool strict = false, bool keepAlive = false,
        Action<IPAddress>? served = null)
    {
        server.Timeout(15);
        List<IPEndPoint> seen = [];
        while (seen.Count < 2)
        {
            EndPoint peer = server.LocalEndPoint!;
            byte[] data = new byte[128];
            int size = server.ReceiveFrom(data, ref peer);
            if (keepAlive && size == 20 && data.AsSpan(0, 8).SequenceEqual(Convert.FromHexString("001100002112A442")))
                continue; // The pairing offer may refresh its lease while the reply is in transit.
            if (strict) Check(size == 20 && data.AsSpan(0, 8).SequenceEqual(Convert.FromHexString("000100002112A442")));
            if (size < 20 || data[0] != 0 || data[1] != 1) continue;
            var remote = (IPEndPoint)peer;
            var address = advertised == null ? remote.Address : IPAddress.Parse(advertised);
            byte[] response = [1, 1, 0, 12, .. data[4..20], 0, 32, 0, 8, 0, 1, 0, 0, .. address.GetAddressBytes()];
            WriteUInt16BigEndian(response.AsSpan(26), (ushort)(remote.Port ^ 0x2112));
            for (int i = 0; i < 4; i++) response[28 + i] ^= data[i + 4];
            server.SendTo(response, peer);
            served?.Invoke(remote.Address);
            if (advertised != null || !seen.Contains(remote)) seen.Add(remote);
        }
        return seen;
    }

    private static void SamePort()
    {
        using var scope = new Scope();
        var (root, a, b) = Independent(scope);
        Ip(0, "addr", "add", "192.0.2.88/32", "dev", "lo");
        using var server = Datagram("192.0.2.88");
        var log = Task.Run(() => Reflect(server, "198.51.100.80"));
        b.Call("paths", new { stun = server.LocalEndPoint!.ToString() });
        PairFiles(root, a, b);
        b.Run("pair-export", "--peer", a.Id, "--out", Combine(root, "update"));
        var seen = log.GetAwaiter().GetResult();
        Check(seen[0].Port == seen[1].Port);
        foreach (string name in new[] { "home.awapair", "update" })
        {
            var hint = a.Run("pair-inspect", "--file", Combine(root, name));
            Check(hint["hints"].A("udp").Any(item => item.ToString() == $"198.51.100.80:{seen[0].Port}"));
        }
    }

    private static void FileBehindNat()
    {
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        using var server = Datagram(CenterIp);
        int port = ((IPEndPoint)server.LocalEndPoint!).Port;
        var log = Task.Run(() => Reflect(server, null));
        (int, Agent) Node(int n)
        {
            int host = Network(scope, n, "rewrite", port);
            using var ns = Inside(host);
            var node = Fresh(scope, root, "paired" + n, []);
            node.Call("paths", new { stun = Address(CenterIp, port) });
            return (host, node);
        }
        var (pa, a) = Node(1);
        var (pb, b) = Node(2);
        PairFiles(root, a, b);
        var seen = log.GetAwaiter().GetResult();
        Check(seen.Select(ep => ep.ToString()).ToHashSet().SetEquals(["192.0.2.2:42001", "198.51.100.2:42002"]));
        server.Dispose();
        Echo echo;
        using (Inside(pb)) echo = scope.Own(new Echo());
        using (Inside(pa))
        using (Tcp(echo.Link(a, b, "direct").Dest, "file-only"))
        {
            Check(a.Sessions.Any(s => s.S("path") == "direct" && s.B("offline")));
            Check(a.Status()["personal"]!["helper"] == null);
        }
    }
}
