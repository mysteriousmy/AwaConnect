namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Mode(string path, int mode)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(path, (UnixFileMode)mode);
    }
    private static int Mode(string path) =>
        OperatingSystem.IsLinux() ? (int)File.GetUnixFileMode(path) : throw new PlatformNotSupportedException();

    private static void Routes(Options options)
    {
        Case("Route import requires new grants and share codes", NewGrants);
        Case("Imported listeners require review", ImportedAccess);
        Case("Invalid imports preserve the existing profile", InvalidRoutes);
    }

    private static void NewGrants()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var (service, _, dest) = echo.Link(a, b, "direct");
        Tcp(dest).Dispose();
        string path = c.FileAt("routes.json");
        string digest = b.Run("routes-export", "--out", path).S("sha256");
        string raw = Read(path);
        Check(Mode(path) == 0x180 && digest == Digest(path));
        Check(b.Fails("routes-export", "--out", path) == "file_exists" && Read(path) == raw);
        var data = Parse(raw);
        Check(data.AsObject().Select(v => v.Key).ToHashSet().SetEquals(["version", "created", "instance", "services", "accesses"]));
        Check(data.A("services")[0].A("allow").Single().ToString() == a.Id && data.S("instance") == c.Fingerprint);
        Check(!raw.Contains(b.Id) && !raw.Contains("certificate") && !raw.Contains("private"));
        var node = c.Add("新节点", exe: Native);
        string[] args = ["routes-import", "--file", path, "--sha256", digest];
        Check(node.Fails(args) == "agent_already_running");
        node.Stop();
        Check(node.Fails([.. args[..^1], new string('0', 64)]) == "backup_mismatch");
        Check(node.Run(args).Same(new { services = 1, accesses = 0, enabled = 0 }));
        Check(node.Fails(args) == "routes_not_empty");
        node.Start();
        Until(node.Online);
        var status = node.Status();
        Check(status.Id() == node.Id && !status.A("devices").Any(d => d.B("trusted")));
        var restored = status.A("services").Single();
        Check(restored.S("target") == echo.Address && !restored.B("enabled"));
        Check(restored.Id() != service.Id() && restored.A("allow").Length == 0);
        b.Call("disable", new { id = service.Id() });
        Check(Rejected(dest));
        c.Trust(a, node);
        node.Call("enable", new { id = restored.Id() });
        Check(node.Error("export", new { id = restored.Id() }) == "forbidden");
        node.Call("permit", new { id = restored.Id(), allow = new[] { a.Id } });
        var rebound = a.Attach(node.Call("export", new { id = restored.Id() }));
        using (Tcp(rebound.S("bound"))) Check(echo.Hits == 2);
        Check(Rejected(dest));
    }

    private static void ImportedAccess()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var service = echo.Link(a, b, "relay").Service;
        var node = c.Add("新工作站");
        string output = c.FileAt("routes.json");
        var export = a.Run("routes-export", "--out", output);
        node.Stop();
        var result = node.Run("routes-import", "--file", output, "--sha256", export.S("sha256"));
        Check(result.Same(new { services = 0, accesses = 1, enabled = 0 }));
        node.Start();
        Until(node.Online);
        var route = node.Status().A("accesses").Single();
        Check(!route.B("enabled") && route["bound"] == null && route.S("mode") == "relay");
        Check(node.Error("enable", new { id = route.Id() }) == "not_trusted");
        c.Trust(node, b);
        var dest = node.Call("enable", new { id = route.Id() }).S("bound");
        Check(Rejected(dest) && echo.Hits == 0);
        b.Call("permit", new { id = service.Id(), allow = new[] { node.Id } });
        Check(Rejected(dest));
        string code = b.Call("export", new { id = service.Id() }).S("code");
        node.Call("edit", new { id = route.Id(), code });
        using (Tcp(dest)) Check(echo.Hits == 1);
    }

    private static void InvalidRoutes()
    {
        using var first = new Cluster();
        using var second = new Cluster();
        using var echo = new Echo();
        var (a, b) = first.Pair();
        echo.Publish(b, a);
        string path = first.FileAt("export");
        var report = b.Run("routes-export", "--out", path);
        var other = second.Add("无关实例");
        other.Stop();
        string original = Read(other.Profile);
        void Refuse(string digest, string reason)
        {
            Check(other.Fails("routes-import", "--file", path, "--sha256", digest) == reason);
            Check(Read(other.Profile) == original);
        }
        Refuse(report.S("sha256"), "instance_mismatch");
        var data = ReadJson(path);
        data["instance"] = second.Fingerprint;
        data.A("services")[0]["target"] = "0.0.0.0:1234";
        File.WriteAllText(path, data.ToJsonString());
        Refuse(Digest(path), "invalid_service");
        data["privateKey"] = "discard";
        File.WriteAllText(path, data.ToJsonString());
        Refuse(Digest(path), "invalid_backup");
    }
}
