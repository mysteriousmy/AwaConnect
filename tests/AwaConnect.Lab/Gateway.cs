using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    // All sockets and routes in this fixture belong to our isolated namespace.
    private sealed class RouterModel(string method, string wanIp)
    {
        internal const string Ip = "192.168.57.1", Local = "192.168.57.2";
        private const string Kind = "urn:schemas-upnp-org:service:WANIPConnection:1";
        private readonly byte[] wan = IPAddress.Parse(wanIp).GetAddressBytes();
        private readonly Dictionary<int, Dictionary<string, string>> records = [];
        private readonly List<(int Port, uint Lifetime)> changes = [];
        internal (int Port, uint Lifetime)[] Changes { get { lock (changes) return changes.ToArray(); } }
        internal bool Empty { get { lock (changes) return records.Count == 0; } }
        private byte[] Map(byte[] data)
        {
            lock (changes)
            {
                if (method == "PCP" && data.Length == 60)
                {
                    uint lifetime = ReadUInt32BigEndian(data.AsSpan(4));
                    ushort port = ReadUInt16BigEndian(data.AsSpan(40));
                    changes.Add((port, lifetime));
                    byte[] answer = new byte[60];
                    answer[0] = 2;
                    answer[1] = 129;
                    WriteUInt32BigEndian(answer.AsSpan(4), Math.Min(lifetime, 20));
                    data.AsSpan(24, 18).CopyTo(answer.AsSpan(24));
                    WriteUInt16BigEndian(answer.AsSpan(42), port);
                    answer[54] = answer[55] = 255;
                    wan.CopyTo(answer, 56);
                    return answer;
                }
                if (method == "NAT-PMP" && data is [0, 0]) return [0, 128, .. new byte[6], .. wan];
                if (method == "NAT-PMP" && data.Length == 12)
                {
                    uint lifetime = ReadUInt32BigEndian(data.AsSpan(8));
                    ushort port = ReadUInt16BigEndian(data.AsSpan(4));
                    changes.Add((port, lifetime));
                    byte[] answer = new byte[16];
                    answer[1] = (byte)(data[1] + 128);
                    WriteUInt16BigEndian(answer.AsSpan(8), port);
                    WriteUInt16BigEndian(answer.AsSpan(10), port);
                    WriteUInt32BigEndian(answer.AsSpan(12), Math.Min(lifetime, 20));
                    return answer;
                }
            }
            return [0, 128, 0, 1, 0, 0, 0, 0];
        }
        private (int, string) Soap(string action, string body)
        {
            var fields = Regex.Matches(body, @"<New(\w+)>([^<]*)</New\1>").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            int port = int.Parse(fields.GetValueOrDefault("ExternalPort", "0"));
            Dictionary<string, string> result = [];
            lock (changes)
            {
                switch (action)
                {
                    case "GetExternalIPAddress": result["ExternalIPAddress"] = wanIp; break;
                    case "GetSpecificPortMappingEntry":
                        if (!records.TryGetValue(port, out var mapping)) return (500, "<error><errorCode>714</errorCode></error>");
                        result = mapping;
                        break;
                    case "AddPortMapping":
                        Check(fields["InternalClient"] == Local && fields["Protocol"] == "UDP" && int.Parse(fields["InternalPort"]) == port);
                        changes.Add((port, uint.Parse(fields["LeaseDuration"])));
                        records[port] = fields;
                        break;
                    case "DeletePortMapping":
                        Check(records.Remove(port));
                        changes.Add((port, 0));
                        break;
                    default: throw new LabError("Unexpected router action");
                }
                return (200, "<response>" + string.Concat(result.Select(p => $"<New{p.Key}>{p.Value}</New{p.Key}>")) + "</response>");
            }
        }

        private void Http(Socket server)
        {
            using var client = server.Accept();
            client.Timeout(3);
            using var reader = new StreamReader(new NetworkStream(client), Encoding.UTF8);
            var request = reader.ReadLine()!.Split(' ');
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                var parts = line.Split(':', 2);
                headers[parts[0]] = parts[1].Trim();
            }
            int status = 200;
            string xml;
            if (request[0] == "GET")
            {
                Check(request[1] == "/igd");
                xml = $"<root><device><serviceList><service><serviceType>{Kind}</serviceType><controlURL>/map</controlURL></service></serviceList></device></root>";
            }
            else
            {
                Check(request[0] == "POST" && request[1] == "/map");
                var action = headers["SOAPAction"].Split('#')[1].Trim('"');
                int size = int.Parse(headers["Content-Length"]);
                Check(size is > 0 and <= 32768);
                var body = new char[size];
                Check(reader.ReadBlock(body) == size);
                (status, xml) = Soap(action, new string(body));
            }
            var data = Encoding.UTF8.GetBytes(xml);
            string reason = status == 200 ? "OK" : "Internal Server Error";
            client.SendAll([.. Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n"), .. data]);
        }

        internal void Start(Scope scope)
        {
            Socket BindUdp(string ip, int port)
            {
                var s = scope.Own(new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp));
                s.Bind(new IPEndPoint(IPAddress.Parse(ip), port));
                return s;
            }
            var service = BindUdp(Ip, 5351);
            var multicast = BindUdp("0.0.0.0", 1900);
            multicast.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(IPAddress.Parse("239.255.255.250"), IPAddress.Parse(Ip)));
            var server = scope.Own(Bound(Ip, listen: true));
            byte[] location = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nLocation: http://{server.LocalEndPoint}/igd\r\n\r\n");
            var cancel = scope.Own(new CancellationTokenSource());
            Task Serve(Socket sock, Action step) => Task.Run(() =>
            {
                while (!cancel.IsCancellationRequested)
                    if (sock.Poll(100000, SelectMode.SelectRead)) step();
            });
            static void Reply(Socket sock, Func<byte[], byte[]?> response)
            {
                EndPoint peer = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = new byte[4096];
                int n = sock.ReceiveFrom(data, ref peer);
                if (response(data[..n]) is { } result) sock.SendTo(result, peer);
            }
            var jobs = Task.WhenAll(Serve(service, () => Reply(service, Map)), Serve(server, () => Http(server)),
                Serve(multicast, () => Reply(multicast, _ => method == "UPnP IGD" ? location : null)));
            scope.Defer(() => { cancel.Cancel(); jobs.GetAwaiter().GetResult(); });
        }
    }

    private static void GatewayTest(Options options)
    {
        string method = options.Next();
        bool upstream = options.Flag("--upstream");
        options.End();
        Check(method is "PCP" or "NAT-PMP" or "UPnP IGD");
        Isolated();
        using var scope = new Scope();
        var root = scope.Own(new Temp()).Folder;
        int host = Machine(scope);
        const string mac = "02:00:00:00:57:01";
        Ip(0, "link", "add", "router", "type", "veth", "peer", "name", "lan", "netns", host.ToString());
        Ip(0, "link", "set", "router", "address", mac);
        Bind(0, "router", RouterModel.Ip);
        Bind(host, "lan", RouterModel.Local);
        Ip(host, "route", "add", "default", "via", RouterModel.Ip);
        Ip(host, "neigh", "replace", RouterModel.Ip, "dev", "lan", "lladdr", mac, "nud", "permanent");
        var model = new RouterModel(method, upstream ? "100.64.1.7" : "203.0.113.51");
        model.Start(scope);
        Agent a;
        using (Inside(host)) a = Fresh(scope, root, "Desk", []);
        var b = Fresh(scope, root, "Peer", ["--advertise", RouterModel.Ip]);
        PairFiles(root, a, b);
        var preview = a.Call("gateway");
        Check(preview.S("ip") == RouterModel.Ip && preview.S("local") == RouterModel.Local);
        Check(a.Error("paths", new { gateway = new string('0', 64) }) == "gateway_changed" && model.Changes.Length == 0);
        a.Call("paths", new { gateway = preview["token"] });
        Until(() => a.Status()["personal"].A("mapping").FirstOrDefault().Opt("method") == method, 12);
        var settings = a.Status().At("personal");
        Check(settings.A("mapping").First().B("firstHop") == upstream);
        Check(settings.B("mappedUdp") != upstream, "An upstream-only lease must not publish a private WAN IP");
        var first = model.Changes[0];
        Check(first.Port > 1023 && first.Lifetime == 1800);
        if (method == "PCP")
        {
            Until(() => model.Changes.Length > 1, 16);
            Check(model.Changes[1] == first);
        }
        if (method == "NAT-PMP") a.Stop();
        else a.Call("paths", new { gateway = "off" });
        Until(() => model.Changes[^1].Lifetime == 0, 7);
        Check(model.Changes[^1].Port == first.Port && model.Empty);
        Console.WriteLine("Gateway consent, finite mapping and release passed for " + method);
    }
}
