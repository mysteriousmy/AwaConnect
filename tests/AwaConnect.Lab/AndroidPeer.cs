namespace AwaConnect.Lab;

// This fixture only runs in the fresh, disconnected namespace created by
// tests/android/verify-emulator.sh. Neither an adb server nor USB is inherited.
internal static partial class AndroidLab
{
    private const string App = "org.awaconnect.mobile";
    private const string Activity = App + "/.MainActivity";
    private const string Gateway = "10.0.2.2";
    private const string State = "no_backup/state";
    private const string Service = ":agent";
    private const string Emulator = "emulator-5596";
    private static readonly string[] Modes = ["direct", "relay"];
    private static readonly string[] AdbStart = ["adb", "-P", "5043", "-s", Emulator];

    internal static void Sandbox(Options options)
    {
        CheckMapping();
        Check(Env("ANDROID_SERIAL") == Emulator && Env("ANDROID_ADB_SERVER_PORT") == "5043");
        Check(Env("ANDROID_AVD_HOME") == "/work/devices" && Env("HOME") == "/work");
        Check(!Directory.Exists("/dev/bus/usb") && Directory.GetCurrentDirectory() == "/work");
    }

    private static void Verify()
    {
        Sandbox(new Options([]));
        Check(Adb("emu", "avd", "name").Split('\n')[0].Trim() == "AwaPrivate");
        Check(Shell("getprop", "ro.kernel.qemu") == "1");
    }

    private static string Adb(params string[] args) => Command([.. AdbStart, .. args], timeout: 25).Value;
    private static string Probe(params string[] args) => Command([.. AdbStart, .. args], timeout: 20, ok: false).Value;
    private static string Shell(params string[] args) => Adb(["shell", "-T", .. args]);
    private static string Private(params string[] args) => Adb(["shell", "-T", "run-as", App, .. args]);
    private static bool Routed() => Probe("shell", "ip", "route", "get", Gateway).Contains(" dev ");
    private static int? ProcessId(string suffix = "") => int.TryParse(Probe("shell", "pidof", App + suffix), out int pid) && pid > 1 ? pid : null;
    private static int Pid(string suffix = "") => ProcessId(suffix) ?? throw new LabError("Missing Android app process");
    private static void Link()
    {
        Verify();
        if (!Routed()) Shell("cmd", "wifi", "connect-network", "AndroidWifi", "open");
        Until(Routed, 30, "Missing private emulator gateway");
    }

    // nc on some Android images discards the response if its stdin is closed
    // immediately. Keep it open until we read the first response byte. Never
    // place the IPC token in arguments or diagnostic output.
    private static JsonNode Request(string token, string op, object? values)
    {
        var body = Encoding.UTF8.GetBytes(Input(op, values));
        var header = Encoding.ASCII.GetBytes(
            "POST /v1/api HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\n" +
            $"X-Awa-Request: 1\r\nConnection: close\r\nAuthorization: Bearer {token}\r\nContent-Length: {body.Length}\r\n\r\n");
        using var proc = Process.Start(StartInfo([.. AdbStart, "shell", "-T", "run-as", App, "nc", "-q", "3", "-w", "5", "-U", State + "/control.sock"]))!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        using var output = new MemoryStream();
        var ct = limit.Token;
        try
        {
            var errors = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var input = proc.StandardInput.BaseStream;
            input.WriteAsync(header, ct).AsTask().GetAwaiter().GetResult();
            input.WriteAsync(body, ct).AsTask().GetAwaiter().GetResult();
            input.Flush();
            var stream = proc.StandardOutput.BaseStream;
            byte[] first = new byte[1];
            int count = stream.ReadAsync(first, ct).AsTask().GetAwaiter().GetResult();
            proc.StandardInput.Close();
            output.Write(first, 0, count);
            Task.WhenAll(stream.CopyToAsync(output, ct), errors, proc.WaitForExitAsync(ct)).WaitAsync(ct).GetAwaiter().GetResult();
            var bytes = output.GetBuffer().AsSpan(0, (int)output.Length);
            int offset = bytes.IndexOf("\r\n\r\n"u8);
            Check(proc.ExitCode == 0 && offset > 0 && offset + 4 < bytes.Length, "Android IPC reply unavailable");
            return JsonNode.Parse(bytes[(offset + 4)..]) ?? throw new LabError("Missing Android response");
        }
        finally { if (!proc.HasExited) proc.Kill(); }
    }

    private sealed class Mobile : Agent
    {
        internal int AgentPid { get; }
        internal string Token { get; }
        internal Mobile() : base(State, "")
        {
            var ipc = Parse(Private("cat", State + "/ipc.json"));
            AgentPid = ipc.I("pid");
            Check(AgentPid == Pid(AndroidLab.Service));
            Token = ipc.S("token");
            Id = Status().Id();
        }
        internal override JsonNode Send(string op, object? fields = null) => Request(Token, op, fields);
    }

    private static (Cluster Center, Agent Peer, Echo Echo) Pair(Scope scope, Mobile phone, bool gateway = false)
    {
        Link();
        Run("ip", "addr", "add", Gateway + "/32", "dev", "lo");
        scope.Defer(() => Run("ip", "addr", "del", Gateway + "/32", "dev", "lo"));
        var c = scope.Own(gateway ? new Cluster(30, Gateway, listen: "0.0.0.0") : new Cluster(30));
        if (!gateway)
        {
            var address = "tcp:" + c.Port;
            Adb("reverse", address, address);
            scope.Defer(() => Probe("reverse", "--remove", address));
        }
        string ticket = c.FileAt("mobile-invite");
        c.Admin("invite", "--out", ticket);
        phone.Call("join", new { invite = ReadJson(ticket), fingerprint = c.Fingerprint });
        File.Delete(ticket);
        c.Approve(phone);
        var peer = c.Add("工作站", ["--advertise", Gateway], Native);
        c.Trust(phone, peer);
        return (c, peer, scope.Own(new Echo()));
    }

    private static string Forward(Scope scope, string address)
    {
        var port = int.Parse(Adb("forward", "tcp:0", "tcp:" + IPEndPoint.Parse(address).Port));
        scope.Defer(() => Probe("forward", "--remove", "tcp:" + port));
        return Address(Host, port);
    }
    private static string[] Listeners(Scope scope, Mobile phone, Agent peer, Echo echo, bool fixedPorts = true) =>
        [.. Modes.Select((mode, i) => Forward(scope, echo.Link(phone, peer, mode, Address(Host, fixedPorts ? 24021 + i : 0)).Dest))];

    private static void VerifyWeb(Mobile phone)
    {
        var status = phone.Status();
        Check(status.B("webAvailable") && status["web"] == null);
        Check(!Marker("web"), "The optional web console was extracted on service startup");
        string host = phone.Call("webEnable").S("address");
        Check(Marker("web"));
        Check(host.StartsWith("127.0.0.1:"));
        using var scope = new Scope();
        scope.Defer(() => phone.Call("webDisable"));
        var address = Forward(scope, host);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false })
        { BaseAddress = new Uri("http://" + address), Timeout = TimeSpan.FromSeconds(5) };
        var headers = client.DefaultRequestHeaders;
        headers.Host = host;
        headers.Add("Origin", "http://" + host);
        headers.Add("X-Awa-Request", "1");
        string Exchange(string path, object? value = null, int expected = 200)
        {
            using var req = new HttpRequestMessage(value == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (value != null) req.Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
            using var reply = client.Send(req);
            Check((int)reply.StatusCode == expected);
            return reply.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        Check(Exchange("/").Contains("AwaConnect") && Exchange("/_framework/dotnet.js").Contains("dotnet"));
        var body = new { op = "status" };
        Exchange("/v1/api", body, 401);
        var auth = Parse(Exchange("/v1/login", new { code = phone.Call("webCode").S("code") })).At("data");
        headers.Authorization = new("Bearer", auth.S("token"));
        headers.Add("X-Awa-Csrf", auth.S("csrf"));
        Check(Parse(Exchange("/v1/api", body)).At("data").Id() == phone.Id);
        phone.Call("webLock");
        Exchange("/v1/api", body, 401);
        scope.Dispose();
        Check(phone.Status()["web"] == null);
        Console.WriteLine("Local Web assets, login, lock and stop passed");
    }

    private static void Shortcut()
    {
        const string action = App + ".SOFTWARE";
        var manifest = Adb("shell", "dumpsys", "shortcut");
        Check(manifest.Contains("software_display") && manifest.Contains(action));
        int ui = Pid();
        for (int i = 0; i < 3; i++)
        {
            var status = Shell("am", "start", "-W", "-f", "0x1000c000", "-a", action, "-n", Activity);
            Check(status.Contains("Status: ok"));
            Until(() => Adb("shell", "dumpsys", "activity", "activities").Contains(action), 8, "No launcher action");
            Check(Pid() == ui);
        }
        Pause(.5);
        Check(ui == Pid());
    }
    private static int Mappings()
    {
        var names = Private("cat", $"/proc/{Pid()}/maps").Split('\n')
            .Where(l => l.Contains("/NotoSansCJK") && l.Contains(".ttc")).Select(l => l.Split(' ')[^1]).ToArray();
        Check(names.Length > 0 && names.Distinct().Count() == names.Length, "Missing or duplicate CJK mapping");
        return names.Length;
    }

    internal static void Peer(Options options)
    {
        Verify();
        if (options.Flag("--health")) { Print(Health()); return; }
        if (options.Flag("--check"))
        {
            var data = new Mobile().Call("diagnose");
            Print(new { diagnostics = data.AsObject().Count });
            return;
        }
        int seconds = options.Int("--seconds", 70), batches = options.Int("--shortcut", 0);
        Check(batches >= 0 && seconds > 0);
        Link();
        var phone = new Mobile();
        Check(phone.Status().S("phase") == "unpaired");
        int ui = Pid(), service = Pid(Service);
        Check(ui != service);
        VerifyWeb(phone);
        using var scope = new Scope();
        var (c, peer, echo) = Pair(scope, phone);
        var streams = Listeners(scope, phone, peer, echo, false).Select(dest => scope.Own(Connect(dest, 10))).ToArray();
        int exchanges = 0;
        void Exchange()
        {
            exchanges++;
            for (int i = 0; i < streams.Length; i++)
            {
                var data = RandomBytes(8192);
                data[0] = (byte)i;
                try { streams[i].RoundTrip(data); }
                catch (Exception e) when (e is IOException or SocketException)
                {
                    // Isolated test devices only. Do not print payloads, addresses or identifiers.
                    static string Paths(Agent agent) => string.Join(",",
                        agent.Sessions.Select(s => $"{s.Opt("protocol")}/{s.Opt("path")}/{s.Opt("carrier")}"));
                    Console.Error.WriteLine($"Android {Modes[i]} echo {exchanges} failed, " +
                        $"phone=[{Paths(phone)}], peer=[{Paths(peer)}], target opens={echo.Hits}");
                    throw;
                }
            }
        }
        Exchange();
        var before = phone.Sessions.ToDictionary(s => s.Id(), s => s.S("path"));
        Check(before.Values.Order().SequenceEqual(Modes));
        bool Same() => phone.Sessions.ToDictionary(s => s.Id(), s => s.S("path")).OrderBy(p => p.Key).SequenceEqual(before.OrderBy(p => p.Key));
        Print(new { connectedKiB = Memory() });
        int fonts = 0;
        for (int i = 0; i < batches; i++)
        {
            Shortcut();
            Check(Pid() == ui && Pid(Service) == service && Same());
            Exchange();
            fonts = Mappings();
        }
        if (batches > 0) Print(new { relaunches = batches * 3, fonts, afterKiB = Memory() });
        CloseUi();
        double start = Now;
        int rounds = 0;
        while (Now - start < seconds) { Exchange(); rounds++; Pause(.25); }
        Check(UiClosed() && Pid(Service) == service && Same() && echo.Hits == 2);
        Open();
        Check(Pid() != ui && Pid(Service) == service);
        Exchange();
        double elapsed = Now - start, revoking = Now;
        c.Admin("revoke", "--id", phone.Id);
        Until(() => phone.Status().S("phase") == "revoked" && peer.Sessions.Length == 0, 5);
        Check(streams.All(s => s.Closed()) && phone.Sessions.Length == 0 && echo.Hits == 2);
        double revokeMs = Math.Round((Now - revoking) * 1000, 2);
        Check(revokeMs < 5000);
        Print(new
        {
            seconds = Math.Round(elapsed, 2),
            rounds,
            revokeMs,
            sameAgent = true,
            openedTargets = echo.Hits,
            paths = Modes,
            uiRestart = true,
            verifiedPayloadBytes = 8192L * 2 * (rounds + 2 + batches)
        });
    }
}
