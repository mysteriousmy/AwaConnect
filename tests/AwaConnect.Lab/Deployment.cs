namespace AwaConnect.Lab;

// Only for the disposable Debian installation described in verification/distribution.
// Tests exercise two real deployments. They never select or switch a production image.
internal sealed class Deployment
{
    private const string Base = "/opt/awaconnect";
    private const string Client = "client/agent/awaconnect";
    private const string AgentPath = Base + "/" + Client;
    private const string ServerPath = Base + "/server/awaconnect-server";
    private static readonly string[] Compose = ["sudo", "-n", "env", "AWA_STATE_DIR=/var/lib/awacontainer", "docker", "compose"];
    private static readonly string[] Paths = ["direct", "relay"];
    private readonly string mode;
    private readonly bool compose;
    private readonly string data;

    private Deployment(Options options)
    {
        mode = options.Next();
        Check(mode is "systemd" or "compose");
        Check(OperatingSystem.IsLinux() && Env("AWA_DISPOSABLE_GUEST") == "1" && Euid() != 0 &&
            Run("systemd-detect-virt", "--vm") is "kvm" or "qemu", "Only an isolated QEMU deployment guest is supported");
        compose = mode == "compose";
        data = compose ? "/var/lib/awacontainer" : "/var/lib/awaconnect";
    }
    private Cluster Open() => new(data, compose ? 7443 : 7555, Admin);

    private static void Create(string path, ReadOnlySpan<byte> bytes)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        file.Write(bytes);
    }

    private string Admin(string action, string[] args)
    {
        string[] prefix = compose ? [.. Compose, "exec", "-T", "center", "/opt/awaconnect/awaconnect-server"] :
            ["sudo", "-n", "-u", "awaconnect", ServerPath];
        string store = compose ? "/state" : data;
        string[] command = [.. prefix, action, "--data", store];
        if (action != "invite") return Run([.. command, .. args]);
        Check(args.Length == 2 && args[0] == "--out");
        string file = Convert.ToHexString(RandomBytes(16)) + ".invite";
        var path = Combine(data, file);
        Run([.. command, "--out", Combine(store, file)]);
        try { Create(args[1], Command(["sudo", "-n", "cat", path]).Bytes); }
        finally { Run("sudo", "-n", "unlink", path); }
        return "";
    }

    private void Restart(Cluster c)
    {
        if (compose)
        {
            string Id() => Run([.. Compose, "ps", "-q", "center"]);
            string previous = Id();
            Command([.. Compose, "up", "-d", "--force-recreate", "--wait", "--wait-timeout", "75"], timeout: 95);
            Check(previous.Length > 0 && previous != Id());
        }
        else Run("sudo", "-n", "systemctl", "restart", "awaconnect-server.service");
        Until(() =>
        {
            try { return c.Admin("health") == "ok"; }
            catch (LabError) { return false; }
        });
        Check(c.Fingerprint == c.AdminJson("info").S("fingerprint"));
    }

    internal static void Roundtrip(Options options)
    {
        var test = new Deployment(options);
        options.End();
        using var c = test.Open();
        Check(c.AdminJson("devices").AsArray().Count == 0, "Requires an empty test registry");
        using var echo = new Echo();
        using var udp = new Echo("udp");
        using var scope = new Scope();
        var a = c.Add("Laptop", exe: AgentPath);
        var b = c.Add("Home", exe: AgentPath);
        c.Trust(a, b);
        List<string> ports = [];
        foreach (var path in Paths)
        {
            string target = echo.Link(a, b, path).Dest;
            ports.Add(target);
            using (var socket = Tcp(target, RandomBytes(512 * 1024))) Check(a.Sessions.Single().S("path") == path);
            Until(() => a.Sessions.Length == 0);
        }
        test.Restart(c);
        Until(() => a.Online() && b.Online(), 35);
        foreach (var (node, remote) in new[] { (a, b), (b, a) })
            Until(() => node.Status().A("devices").Any(p => p.Id() == remote.Id && p.B("online")));
        var streams = ports.Select(endpoint => scope.Own(Tcp(endpoint))).ToArray();
        foreach (var path in Paths) scope.Own(Udp(udp.Link(a, b, path).Dest, 8)).RoundTrip(RandomBytes(997));
        Check(a.Sessions.Select(s => s.S("path")).Order().SequenceEqual(["direct", "direct", "relay", "relay"]));
        double start = Now;
        c.Admin("revoke", "--id", a.Id);
        Until(() => a.Status().S("phase") == "revoked" && b.Sessions.Length == 0);
        Check(streams.All(s => s.Closed()) && ports.All(Rejected));
        double elapsed = Now - start;
        Check(elapsed <= 5);
        test.Restart(c);
        var roster = c.AdminJson("devices").AsArray().ToDictionary(d => d.Id(), d => d.S("state"));
        Check(roster.Count == 2 && roster[a.Id] == "revoked" && roster[b.Id] == "approved");
        Until(b.Online, 35);
        a.Restart();
        Until(() => a.Status().S("phase") == "revoked");
        Check(ports.All(Rejected) && echo.Hits == 4);
        Print(new { test.mode, restarts = 2, revokeMs = Math.Round(elapsed * 1000, 2), persisted = true });
    }

    private static JsonObject Snapshot(Cluster c)
    {
        var devices = new JsonObject();
        foreach (var device in c.AdminJson("devices").AsArray()) devices.Add(device.Id(), device!.DeepClone());
        return new JsonObject { ["info"] = c.AdminJson("info"), ["devices"] = devices, ["agent"] = Parse(Run(AgentPath, "status")).At("data").Id() };
    }

    internal static void Upgrade(Options options)
    {
        var test = new Deployment(options);
        string state = GetFullPath(options.Required("--state"));
        bool baseline = options.Flag("--baseline");
        options.End();
        Check(!state.StartsWith(Base + "/") && new FileInfo(state).LinkTarget == null, "Use an ordinary file outside the installation");
        using var c = test.Open();
        var snapshot = Snapshot(c);
        if (baseline)
        {
            var states = snapshot.At("devices").AsObject().Select(kv => kv.Value.S("state"));
            Check(states.Order().SequenceEqual(["approved", "revoked"]));
            Create(state, JsonSerializer.SerializeToUtf8Bytes(snapshot));
            Console.WriteLine(test.mode + " recorded baseline");
            return;
        }
        Check(JsonNode.DeepEquals(snapshot, ReadJson(state)), "Instance, identity or registry changed");
        using var echo = new Echo();
        using var udp = new Echo("udp");
        using var scope = new Scope();
        Agent Add(string version) => c.Add(version, exe: Combine(Base, "versions", version, Client));
        var a = Add("before");
        var b = Add("candidate");
        c.Trust(a, b);
        List<Socket> streams = [];
        List<string> ports = [];
        int verified = 0;
        foreach (var (source, other) in new[] { (a, b), (b, a) })
            foreach (var path in Paths)
            {
                var payload = RandomBytes(128 * 1024);
                string target = echo.Link(source, other, path).Dest;
                streams.Add(scope.Own(Tcp(target, payload)));
                ports.Add(target);
                byte[] marker = RandomBytes(1037);
                scope.Own(Udp(udp.Link(source, other, path).Dest, 8)).RoundTrip(marker);
                verified += payload.Length + marker.Length;
            }
        foreach (var agent in new[] { a, b })
            Check(agent.Sessions.Select(s => s.S("path")).Order().SequenceEqual(Paths.SelectMany(p => Enumerable.Repeat(p, 4))));
        double start = Now;
        c.Admin("revoke", "--id", b.Id);
        Until(() => b.Status().S("phase") == "revoked" && a.Sessions.Length == 0);
        Check(streams.All(s => s.Closed()) && ports.All(Rejected) && echo.Hits == 4);
        double elapsed = Now - start;
        Check(elapsed <= 5);
        c.Admin("revoke", "--id", a.Id);
        Until(() => a.Status().S("phase") == "revoked");
        var changed = Snapshot(c);
        var updated = JsonSerializer.SerializeToUtf8Bytes(changed);
        var registry = changed.At("devices").AsObject();
        foreach (var id in new[] { a.Id, b.Id }) Check(registry.At(id).S("state") == "revoked" && registry.Remove(id));
        Check(JsonNode.DeepEquals(snapshot, changed), "Unrelated records changed");
        var temp = state + "." + Convert.ToHexString(RandomBytes(8));
        Create(temp, updated);
        File.Move(temp, state, true);
        Print(new
        {
            test.mode,
            previousDevices = registry.Count,
            addedRevocations = 2,
            verifiedRoundtripBytes = verified,
            revokeMs = Math.Round(elapsed * 1000, 2)
        });
    }
}
