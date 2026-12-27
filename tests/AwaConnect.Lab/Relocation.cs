using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Relocation(Options options)
    {
        Case("Anonymous move probe never blocks local revocation", MoveProbe);
        Case("Invalid endpoints and unrelated instances leave flows intact", BadEndpoints);
        Case("Center restore at a new endpoint requires approval", RestoreAndMove);
        Case("Restore settings checked before creating state", ValidateMove);
    }

    private static void MoveProbe()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var (_, route, dest) = echo.Link(a, b, "direct");
        using var stream = Tcp(dest);
        using var reached = new ManualResetEventSlim();
        using var reply = new ManualResetEventSlim();
        using var listener = Bound(listen: true);
        using var leaf = X509CertificateLoader.LoadCertificateFromFile(Combine(c.Home, "https.crt"));
        using var key = ECDsa.Create();
        byte[] pk = File.ReadAllBytes(Combine(c.Home, "https.pk8"));
        try { key.ImportPkcs8PrivateKey(pk, out _); }
        finally { CryptographicOperations.ZeroMemory(pk); }
        using var server = leaf.CopyWithPrivateKey(key);
        var probe = Task.Run(() =>
        {
            using var peer = listener.Accept();
            peer.Timeout(5);
            using var tls = new SslStream(new NetworkStream(peer));
            tls.AuthenticateAsServer(new SslServerAuthenticationOptions
            {
                ServerCertificate = server,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                ClientCertificateRequired = true,
                // This lab only accepts an anonymous probe.
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate == null
            });
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            Check(tls.RemoteCertificate == null);
            Check(reader.ReadLine() == "GET /healthz HTTP/1.1");
            Check(reader.ReadLine()?.StartsWith("Host:", StringComparison.OrdinalIgnoreCase) == true);
            Check(reader.ReadLine() == "");
            reached.Set();
            Check(reply.Wait(4000));
            tls.Write("HTTP/1.1 307 Temporary Redirect\r\nLocation: /other\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
        });
        string endpoint = "https://" + listener.LocalEndPoint;
        var move = Task.Run(() => a.Send("relocate", new { endpoint, fingerprint = c.Fingerprint }));
        try
        {
            if (!reached.Wait(4000)) { probe.GetAwaiter().GetResult(); throw new LabError("Probe not received"); }
            a.Call("disable", new { id = route.Id() });
            Check(stream.Closed(1) && !move.IsCompleted);
        }
        finally { reply.Set(); }
        probe.GetAwaiter().GetResult();
        Check(move.Wait(5000) && move.Result.S("error") == "center_protocol");
        Check(!listener.Poll(10000, SelectMode.SelectRead));
        Check(a.Online() && a.Status()["center"].S("endpoint") == $"https://{Host}:{c.Port}");
    }

    private static void BadEndpoints()
    {
        using var c = new Cluster();
        using var other = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string dest = echo.Link(a, b).Dest;
        string old = Read(a.Profile);
        using var stream = Tcp(dest);
        void Refuse(string endpoint, string fingerprint, string expected)
        {
            Check(a.Fails("relocate", "--endpoint", endpoint, "--fingerprint", fingerprint) == expected);
            Check(Read(a.Profile) == old && a.Online());
            stream.RoundTrip(RandomBytes(256));
        }
        Refuse($"https://{Host}:{other.Port}", other.Fingerprint, "instance_mismatch");
        Refuse($"https://{Host}:{other.Port}", c.Fingerprint, "center_tls");
        Refuse($"https://{Host}:{c.Port}/", c.Fingerprint, "endpoint_unchanged");
        foreach (string endpoint in new[] { "http://localhost", "https://name@localhost", "https://localhost/path",
            "https://localhost:0", "https://localhost/?x", "https://localhost/#x", "https://localhost/../",
            "https://localhost\\other", "https://127.0.0.1:\t8443" })
            Refuse(endpoint, c.Fingerprint, "invalid_endpoint");
        Check(echo.Hits == 1);
    }

    private static void RestoreAndMove()
    {
        using var c = new Cluster(lease: 120);
        using var echo = new Echo();
        using var scope = new Scope();
        var (a, b) = c.Pair();
        var lost = c.Add("Lost");
        c.Admin("revoke", "--id", lost.Id);
        Until(() => lost.Status().S("phase") == "revoked");
        string[] ports = [.. DirectRelay.Select(path => echo.Link(a, b, path).Dest)];
        var before = a.Status();
        string image = c.FileAt("snapshot"), hash = Snapshot(c, image);
        Socket[] opened = [.. ports.Select(dest => scope.Own(Tcp(dest)))];
        c.Stop();
        Until(() => !a.Online() && !b.Online());
        opened[0].RoundTrip("old"u8);
        c.Home = c.FileAt("moved");
        c.Ip = "127.0.0.2";
        c.Port = Port(c.Ip);
        string url = $"https://{c.Ip}:{c.Port}";
        c.Admin("restore", "--from", image, "--sha256", hash, "--endpoint", url, "--listen", c.Ip);
        var info = c.AdminJson("info");
        var config = info.At("config");
        Check(info.S("fingerprint") == c.Fingerprint && config.I("stunPort") == c.Port);
        Check(config.S("endpoint") == url && config.S("listen") == c.Ip && config.I("leaseSeconds") == 120);
        c.Start();
        foreach (var node in new[] { a, b, lost })
        {
            var result = node.Run("relocate", "--endpoint", url + "/", "--fingerprint", c.Fingerprint);
            Check(result.Same(new { endpoint = url, instance = c.Fingerprint }));
            Until(() => node.Status().S("phase") == (node == lost ? "revoked" : "pending"));
            Check(node.Status()["center"].S("endpoint") == url && node.Status().Id() == node.Id);
            if (node == a) Check(opened[0].Closed(2) && ports.All(Rejected));
        }
        Check(opened[1].Closed() && JsonNode.DeepEquals(before["accesses"], a.Status()["accesses"]) && echo.Hits == 2);
        c.Approve(a);
        Check(ports.All(Rejected));
        c.Approve(b);
        WaitForMember(a, b);
        foreach (var (path, address) in DirectRelay.Zip(ports))
        {
            using (Tcp(address, RandomBytes(32768))) Check(a.Sessions[0].S("path") == path);
            Until(() => a.Sessions.Length == 0);
        }
        a.Restart();
        Until(a.Online);
        Check(a.Status()["center"].S("endpoint") == url && Member(a, b).B("trusted") && echo.Hits == 4);
        var devices = c.AdminJson("devices").AsArray().ToDictionary(d => d.Id(), d => d.S("state"));
        Check(devices.Count == 3 && devices[a.Id] == "approved" && devices[b.Id] == "approved" && devices[lost.Id] == "revoked");
    }

    private static void ValidateMove()
    {
        using var c = new Cluster();
        string image = c.FileAt("snapshot"), hash = Snapshot(c, image), output = c.FileAt("unused");
        foreach (var (option, value) in new[] { ("--endpoint", "http://localhost:7443"), ("--endpoint", "https://host/path"),
            ("--listen", "invalid"), ("--stun-port", "65536") })
        {
            ServerRefuses(output, "restore", "--from", image, "--sha256", hash, option, value);
            Check(!Path.Exists(output));
        }
        c.Home = output;
        c.Admin("restore", "--from", image, "--sha256", hash, "--endpoint", "https://home.example:9001", "--listen", "0.0.0.0", "--stun-port", "0");
        Check(c.AdminJson("info")["config"].I("stunPort") == 0);
    }
}
