using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace AwaConnect.Lab;

// One authenticated connection, so revocation is checked on the existing
// stream. Credentials always belong to a disposable local cluster.
internal sealed class ControlChannel : IDisposable
{
    private readonly SslStream stream;
    private readonly HttpClient client;
    private int requests;
    internal ControlChannel(Cluster c, Agent? device = null, SslProtocols protocol = SslProtocols.Tls13)
    {
        using var root = X509CertificateLoader.LoadCertificateFromFile(Combine(c.Home, "control.crt"));
        using var key = ECDsa.Create();
        using var cert = Certificate();
        X509Certificate2? Certificate()
        {
            if (device == null) return null;
            byte[] secret = File.ReadAllBytes(device.FileAt("identity.pk8"));
            try
            {
                key.ImportPkcs8PrivateKey(secret, out var length);
                Check(length == secret.Length);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
            string data = ReadJson(device.Profile)["center"].S("certificate");
            using var leaf = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(data));
            return leaf.CopyWithPrivateKey(key);
        }
        stream = new SslStream(new NetworkStream(Connect(Address(c.Ip, c.Port), 4), true));
        try
        {
            stream.AuthenticateAsClient(new SslClientAuthenticationOptions
            {
                TargetHost = c.Ip,
                EnabledSslProtocols = protocol,
                AllowTlsResume = false,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { root },
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck
                },
                ClientCertificates = cert == null ? null : [cert],
                LocalCertificateSelectionCallback = cert == null ? null : (_, _, _, _, _) => cert
            });
            Check(stream.SslProtocol == protocol && stream.NegotiatedApplicationProtocol == SslApplicationProtocol.Http11);
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectCallback = (_, _) =>
                {
                    Check(Interlocked.Increment(ref requests) == 1, "Unexpected reconnection");
                    return ValueTask.FromResult<Stream>(stream);
                }
            };
            // The stream is already TLS-authenticated. This handler supplies
            // HTTP framing only, with no second TLS layer.
            client = new(handler) { BaseAddress = new Uri("http://" + Address(c.Ip, c.Port)), Timeout = TimeSpan.FromSeconds(4) };
        }
        catch { stream.Dispose(); throw; }
    }

    internal string Exchange(string method, string path, int expected, string? json = null,
        Dictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (headers != null)
            foreach (var (name, value) in headers)
                Check(request.Headers.TryAddWithoutValidation(name, value));
        using var response = client.SendAsync(request).GetAwaiter().GetResult();
        Check((int)response.StatusCode == expected, $"Expected status {expected}, got {(int)response.StatusCode}");
        Check(!response.Headers.Contains("Server") && response.Headers.CacheControl?.ToString() == "no-store");
        Check(response.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff");
        return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }

    public void Dispose() { client.Dispose(); stream.Dispose(); }
}

internal static partial class Lab
{
    private static void Transport(Options options)
    {
        Case("Local health probe with offline DNS", ProbeInstance);
        Case("TLS 1.3, ALPN, session policy and anonymous routes", VerifyTls);
        Case("Revocation on an existing mTLS connection", RevokeConnection);
        Case("Foreign client certificates", ForeignIdentity);
        Case("Enrollment input validation and limits", Enrollment);
        Case("Invitation, IPC and payload privacy in logs and metadata", PrivateLogs);
    }

    private static void ProbeInstance()
    {
        using var c = new Cluster(domain: "private-control.invalid");
        Check(c.Admin("health") == "ok");
        string other = c.FileAt("other");
        Command([.. ServerCommand, "init", "--data", other, "--endpoint", $"https://private-control.invalid:{c.Port}"], timeout: 8);
        var probe = Command([.. ServerCommand, "health", "--data", other], timeout: 8, ok: false);
        Check(probe.Code != 0 && probe.Bytes.Length == 0 && !probe.Error.Contains(c.Fingerprint));
        c.Stop();
        Check(c.Execute("health").Code != 0);
        c.Start();
        Check(c.Admin("health") == "ok");
    }

    private static void VerifyTls()
    {
        using var c = new Cluster();
        try
        {
            using var old = new ControlChannel(c, protocol: SslProtocols.Tls12);
            throw new LabError("TLS 1.2 accepted");
        }
        catch (Exception e) when (e is AuthenticationException or IOException or SocketException) { }
        using var client = new ControlChannel(c);
        Check(client.Exchange("GET", "/healthz", 204) == "");

        // A server may issue a stateful ticket and still forbid resumption.
        // If issued, pass the actual ticket to a second, independent client.
        using var root = X509CertificateLoader.LoadCertificateFromFile(Combine(c.Home, "control.crt"));
        string pem = c.FileAt("root.pem"), session = c.FileAt("session.pem");
        File.WriteAllText(pem, root.ExportCertificatePem());
        foreach (string option in new[] { "-sess_out", "-sess_in" })
        {
            var handshake = Command(["openssl", "s_client", "-connect", Address(c.Ip, c.Port), "-tls1_3",
                "-verify_ip", c.Ip, "-CAfile", pem, "-verify_return_error", "-alpn", "http/1.1", "-ign_eof", option, session],
                $"GET /healthz HTTP/1.1\r\nHost: {c.Ip}:{c.Port}\r\nConnection: close\r\n\r\n", 8, ok: false);
            string result = handshake.Text;
            // Kestrel may close the transport after the complete, bodyless HTTP 204.
            // Reject every other error and require a fully verified new handshake.
            Check(handshake.Code == 0 || handshake.Code == 1 && handshake.Error.Contains("unexpected eof while reading"));
            Check(result.Contains("Verify return code: 0 (ok)"));
            Check(result.Contains("New, TLSv1.3") && result.Contains("HTTP/1.1 204") && !result.Contains("Reused,"));
            if (!File.Exists(session)) break;
        }
        foreach (var path in new[] { "/v1/control", "/v1/relay" }) client.Exchange("GET", path, 401);
        client.Exchange("POST", "/v1/renew", 401);
        client.Exchange("GET", "/v1/control?test=1", 403);
        client.Exchange("GET", "/v1/control", 403, headers: new() { ["Origin"] = "https://example.invalid" });
        client.Exchange("GET", "/v1/devices", 404);
        client.Exchange("POST", "/v1/approve", 404);
    }

    private static void RevokeConnection()
    {
        using var c = new Cluster();
        var node = c.Add("station", approve: false);
        using var client = new ControlChannel(c, node);
        client.Exchange("GET", "/v1/control", 425);
        client.Exchange("GET", "/v1/relay", 425);
        client.Exchange("POST", "/v1/renew", 403);
        c.Approve(node);
        client.Exchange("GET", "/v1/control", 400, headers: new()
        {
            ["Connection"] = "Upgrade",
            ["Upgrade"] = "websocket",
            ["Sec-WebSocket-Version"] = "13",
            ["Sec-WebSocket-Protocol"] = "awaconnect.v0",
            ["Sec-WebSocket-Key"] = Convert.ToBase64String(RandomBytes(16))
        });
        client.Exchange("GET", "/v1/relay", 403, headers: new()
        {
            ["Connection"] = "Upgrade",
            ["Upgrade"] = "awaconnect-stream-v1",
            ["Awa-Session"] = new string('0', 32)
        });
        client.Exchange("POST", "/v1/renew", 400, "{}");
        c.Admin("revoke", "--id", node.Id);
        client.Exchange("GET", "/v1/control", 403);
        client.Exchange("POST", "/v1/renew", 403);
        Until(() => node.Status().S("phase") == "revoked");
    }

    private static void ForeignIdentity()
    {
        using var local = new Cluster();
        using var other = new Cluster();
        var foreign = other.Add("station");
        try
        {
            using var client = new ControlChannel(local, foreign);
            client.Exchange("GET", "/v1/control", 403);
            throw new LabError("Foreign certificate reached HTTP");
        }
        catch (Exception e) when (e is AuthenticationException or SocketException or IOException or HttpRequestException) { }
        Check(local.AdminJson("devices").AsArray().Count == 0);
    }

    private static void Enrollment()
    {
        using var c = new Cluster();
        string ticket = c.FileAt("test.invite");
        c.Admin("invite", "--out", ticket);
        var value = ReadJson(ticket);
        using var client = new ControlChannel(c);
        foreach (string part in new[] { "\"name\":\"A\",\"name\":\"B\"", "\"name\":null", "\"Name\":\"A\"",
            "\"name\":\"A\",\"unknown\":1", "\"name\":42" })
            client.Exchange("POST", "/v1/enroll", 400,
                "{\"token\":\"" + value.S("token") + "\",\"csr\":\"bad\"," + part + "}");
        Check(c.AdminJson("devices").AsArray().Count == 0);
        var guest = c.Add("guest", enroll: false);
        guest.Call("join", new { invite = value, fingerprint = c.Fingerprint });
        Check(guest.Status().S("phase") == "pending");
        string sample = JsonSerializer.Serialize(new { name = "A", token = "invalid", csr = "invalid" });
        for (int i = 0; i < 13; i++) client.Exchange("POST", "/v1/enroll", i < 6 ? 403 : 429, sample);
        Check(c.AdminJson("devices").AsArray().Single().Id() == guest.Id);
    }

    private static void PrivateLogs()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string ticket = c.FileAt("unused.invite");
        c.Admin("invite", "--out", ticket);
        byte[] data = RandomBytes(128);
        foreach (string mode in new[] { "direct", "relay" }) Tcp(echo.Link(a, b, mode).Dest, data).Dispose();
        List<byte[]> secrets = [Encoding.UTF8.GetBytes(ReadJson(ticket).S("token")), data];
        List<byte[]> logs = [File.ReadAllBytes(c.FileAt("server.log")), Encoding.UTF8.GetBytes(c.Admin("audit"))];
        foreach (var node in new[] { a, b })
        {
            secrets.Add(Encoding.UTF8.GetBytes(node.Ipc.S("token")));
            logs.Add(File.ReadAllBytes(node.FileAt("agent.log")));
            logs.Add(Encoding.UTF8.GetBytes(node.Call("diagnose").ToJsonString()));
        }
        logs.AddRange(Directory.GetFiles(c.Home, "registry.sqlite*").Select(File.ReadAllBytes));
        foreach (byte[] log in logs)
            foreach (byte[] secret in secrets) Check(log.AsSpan().IndexOf(secret.AsSpan()) < 0);
        Check(echo.Count == 2 * data.Length);
    }
}
