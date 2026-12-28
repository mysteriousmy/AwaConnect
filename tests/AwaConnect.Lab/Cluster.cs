namespace AwaConnect.Lab;

internal class Agent(string home, string exe, params string[] args) : IDisposable
{
    internal string Home { get; } = home;
    internal string Exe { get; } = exe;
    internal string[] Args { get; set; } = args;
    internal string Id { get; set; } = "";
    internal Child? Service { get; set; }
    internal Process Process => Service!.Process;
    internal string FileAt(string name) => Combine(Home, name);
    internal string IpcPath => FileAt("ipc.json");
    internal JsonNode Ipc => ReadJson(IpcPath);
    internal string Profile => FileAt("profile.json");

    internal static JsonNode Reply(Result result, bool success, string operation)
    {
        var reply = result.Json;
        Check(reply.B("ok") == success && success == (result.Code == 0),
            $"{operation} returned {result.Code}, reason {reply.Opt("error")}");
        return success ? reply["data"] ?? new JsonObject() : reply.At("error");
    }

    internal virtual JsonNode Cli(bool success, params string[] command) =>
        Reply(Command([Exe, "--data", Home, .. command], ok: false), success, command[0]);
    internal JsonNode Run(params string[] command) => Cli(true, command);
    internal string Fails(params string[] command) => Cli(false, command).GetValue<string>();
    internal void Init(string name) => Id = Run("init", "--name", name).Id();

    internal virtual void Start()
    {
        Service?.Dispose();
        Service = new([Exe, "--data", Home, "run", .. Args], FileAt("agent.log"));
        Until(() =>
        {
            Service.Alive();
            try { return Ipc.I("pid") == Service.Pid; }
            catch (FileNotFoundException) { return false; }
        }, message: "Agent IPC not ready");
    }

    internal HttpClient Client(JsonNode ipc)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        string address = ipc.S("address");
        if (address == "localhost")
        {
            var path = new UnixDomainSocketEndPoint(FileAt("control.sock"));
            handler.ConnectCallback = async (_, token) =>
            {
                var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await sock.ConnectAsync(path, token);
                    return new NetworkStream(sock, ownsSocket: true);
                }
                catch { sock.Dispose(); throw; }
            };
        }
        return new(handler) { BaseAddress = new("http://" + address), Timeout = TimeSpan.FromSeconds(32) };
    }

    internal virtual JsonNode Send(string op, object? fields = null)
    {
        var ipc = Ipc;
        using var client = Client(ipc);
        client.DefaultRequestHeaders.Add("X-Awa-Request", "1");
        client.DefaultRequestHeaders.Authorization = new("Bearer", ipc.S("token"));
        using var body = new StringContent(Input(op, fields), Encoding.UTF8, "application/json");
        using var response = client.PostAsync("/v1/api", body).GetAwaiter().GetResult();
        var reply = Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        Check(reply.B("ok") == (response.StatusCode == HttpStatusCode.OK), $"{op} inconsistent status {response.StatusCode}");
        return reply;
    }

    internal JsonNode Call(string op, object? fields = null)
    {
        var reply = Send(op, fields);
        Check(reply.B("ok"), $"{op} failed with {reply.Opt("error")}");
        return reply["data"] ?? new JsonObject();
    }
    internal string Error(string op, object? fields = null)
    {
        var reply = Send(op, fields);
        Check(!reply.B("ok"), op + " unexpectedly succeeded");
        return reply.S("error");
    }
    internal JsonNode Status() => Call("status");
    internal bool Online() => Status().S("phase") == "online";
    internal JsonNode[] Sessions => Status().A("sessions");
    internal JsonNode[] Discover(Agent peer) => Call("discover", new { id = peer.Id }).A("items");
    internal JsonNode Attach(JsonNode service, string mode = "auto", string listen = "127.0.0.1:0") =>
        Call("attach", new { code = service["code"], listen, mode });
    internal bool Event(string code) => Status().A("events").Any(e => e.S("code") == code);
    internal virtual void Stop()
    {
        Service?.Dispose();
        Service = null;
    }
    internal void Restart() { Stop(); Start(); }
    public void Dispose() => Stop();
}

internal sealed class Cluster : IDisposable
{
    private readonly Temp dir = new();
    internal string Folder => dir.Folder;
    internal string Home { get; set; }
    internal string FileAt(string name) => dir.In(name);
    internal string Ip { get; set; }
    internal int Port { get; set; }
    internal readonly List<Agent> Agents = [];
    internal string Fingerprint { get; }
    internal Child? Server { get; private set; }
    internal string[] ServeArgs { get; set; }
    private readonly bool dashboard;
    internal int Dashboard { get; private set; }
    private string token = "";
    private readonly Func<string, string[], string>? installed;

    // A fresh installation in the deployment guest manages its own process.
    internal Cluster(string home, int port, Func<string, string[], string> admin)
    {
        installed = admin;
        Home = home;
        Ip = Host;
        Port = port;
        ServeArgs = [];
        try
        {
            var info = AdminJson("info");
            Check(info["config"].S("endpoint") == "https://" + Address(Host, port));
            Check(Admin("health") == "ok");
            Fingerprint = info.S("fingerprint");
        }
        catch { Dispose(); throw; }
    }

    internal Cluster(int lease = 10, string host = Host, bool relay = true, string[]? limits = null,
        string? domain = null, string? listen = null, string[]? serveArgs = null, bool dashboard = false)
    {
        Home = dir.In("center");
        Ip = host;
        Port = Lab.Port(host);
        ServeArgs = serveArgs ?? [];
        this.dashboard = dashboard;
        try
        {
            string authority = domain == null ? Address(host, Port) : $"{domain}:{Port}";
            string[] extra = relay ? [] : ["--no-relay"];
            // Individual fixtures opt in with --quic-port on serve. Multiple
            // lab centers share loopback and cannot all reserve UDP 7444.
            Admin("init", ["--endpoint", "https://" + authority, "--listen", listen ?? host, "--quic-port", "0",
                "--lease-seconds", lease.ToString(), ..extra, ..limits ?? []]);
            Fingerprint = AdminJson("info").S("fingerprint");
            Start();
        }
        catch { Dispose(); throw; }
    }

    internal Result Execute(string action, params string[] options) =>
        Command([.. ServerCommand, action, "--data", Home, .. options], timeout: 10, ok: false);
    internal string Admin(string action, params string[] options)
    {
        if (installed != null) return installed(action, options);
        var result = Execute(action, options);
        Check(result.Code == 0, $"Server {action} failed with code {result.Code}");
        return result.Value;
    }
    internal JsonNode AdminJson(string action, params string[] options) => Parse(Admin(action, options));
    internal void Start(Dictionary<string, string?>? env = null)
    {
        Server?.Dispose();
        Dashboard = dashboard ? Lab.Port() : 0;
        Server = new([.. ServerCommand, "serve", "--data", Home, "--admin-port", Dashboard.ToString(), .. ServeArgs], dir.In("server.log"), env: env);
        Until(() =>
        {
            Server.Alive();
            try
            {
                if (dashboard) return Api("site").S("title").Length != 0;
                using var socket = Connect(Address(Ip, Port), .15);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or HttpRequestException) { return false; }
        }, message: "Center startup timeout");
        if (dashboard) token = Api("session", new { code = Admin("admin-code") }).S("token");
    }

    internal JsonNode Api(string path, object? body = null, int? expect = null)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(5) };
        string origin = $"http://{Host}:{Dashboard}";
        client.DefaultRequestHeaders.Add("X-Awa-Admin", "1");
        client.DefaultRequestHeaders.Add("Origin", origin);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, origin + "/api/" + path);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = client.Send(request);
        Check(expect == null ? response.IsSuccessStatusCode : (int)response.StatusCode == expect,
            $"Dashboard returned {(int)response.StatusCode}");
        var data = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return data.Length == 0 ? new JsonObject() : Parse(data);
    }

    internal Agent Add(string name, string[]? args = null, string? exe = null, bool approve = true, bool enroll = true,
        Func<string, string, string[], Agent>? factory = null)
    {
        string path = dir.In("node" + Agents.Count);
        var node = factory?.Invoke(path, exe ?? Rust, args ?? []) ?? new Agent(path, exe ?? Rust, args ?? []);
        Agents.Add(node);
        node.Init(name);
        node.Start();
        if (!enroll) return node;
        var ticket = dir.In("ticket-" + GetFileName(path));
        Admin("invite", "--out", ticket);
        var info = node.Run("inspect", "--file", ticket);
        Check(info.S("instance") == Fingerprint && !info.Has("token"));
        var reply = node.Run("join", "--file", ticket, "--fingerprint", Fingerprint);
        Check(reply.Same(new { id = node.Id, phase = "pending" }));
        File.Delete(ticket);
        if (approve) Approve(node);
        return node;
    }
    internal void Approve(Agent node)
    {
        Admin("approve", "--id", node.Id);
        node.Call("reconnect");
        Until(node.Online, message: "mTLS control channel did not open");
    }
    internal void Trust(Agent a, Agent b)
    {
        foreach (var (node, peer) in new[] { (a, b), (b, a) })
        {
            Until(() => node.Status().A("devices").Any(p => p.B("online") && p.Id() == peer.Id));
            node.Call("trust", new { id = peer.Id });
        }
    }
    internal (Agent A, Agent B) Pair(params string[] args)
    {
        Agent a = Add("工作站", args, Native), b = Add("家庭节点");
        Trust(a, b);
        return (a, b);
    }
    internal void Stop()
    {
        Server?.Dispose();
        Server = null;
    }
    internal void Crash()
    {
        Server!.Process.Kill();
        Check(Server.Process.WaitForExit(3000));
        Stop();
    }
    public void Dispose()
    {
        foreach (var node in Agents) node.Dispose();
        Stop();
        dir.Dispose();
    }
}
