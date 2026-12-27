namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static string BackupHash(string info) => info.Split('\n')[0].TrimEnd().Split(' ')[^1];
    private static string Snapshot(Cluster c, string folder) => BackupHash(c.Admin("backup", "--plaintext", "--out", folder));

    private static void ServerRefuses(string home, string action, params string[] args)
    {
        var result = Command([.. ServerCommand, action, "--data", home, .. args], ok: false, timeout: 10);
        Check(result.Code != 0 && result.Bytes.Length == 0 && !result.Error.Contains(home));
    }

    private static void Backup(Options options)
    {
        string age = Env("AWA_AGE") ?? Run("which", "age");
        string Identity(string path)
        {
            string keygen = Combine(GetDirectoryName(age)!, "age-keygen");
            Run(keygen, "-o", path);
            Mode(path, 0x180);
            return Run(keygen, "-y", path);
        }
        Case("Recipient, digest and reenrollment on encrypted restore", () =>
        {
            using var c = new Cluster();
            using var echo = new Echo();
            var (a, b) = c.Pair();
            var dest = echo.Link(a, b, "direct").Dest;
            Tcp(dest).Dispose();
            string key = c.FileAt("identity with spaces"), recipient = Identity(key), output = c.FileAt("encrypted");
            var info = c.Admin("backup", "--recipient", recipient, "--age", age, "--out", output);
            Check(!info.Contains(recipient));
            string hash = BackupHash(info);
            string file = Combine(output, "snapshot.age");
            Check(Directory.GetFileSystemEntries(output).Single() == file);
            byte[] bytes = File.ReadAllBytes(file);
            Check(bytes.AsSpan().StartsWith("age-encryption.org/v1"u8) && Digest(file) == hash);
            Check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(a.Id)) < 0 && Mode(file) == 0x180);
            Check(bytes.AsSpan().IndexOf(File.ReadAllBytes(Combine(c.Home, "devices.pk8"))) < 0);
            string other = c.FileAt("unrelated"), restore = c.FileAt("restored");
            Identity(other);
            string[] Args(string identity, string digest) => ["--age", age, "--from", output, "--sha256", digest, "--identity", identity];
            ServerRefuses(restore, "restore", Args(other, hash));
            Check(!Directory.Exists(restore));
            Mode(key, 0x1a4);
            ServerRefuses(restore, "restore", Args(key, hash));
            Mode(key, 0x180);
            Check(!Directory.Exists(restore));
            File.WriteAllBytes(file, bytes[..^10]);
            ServerRefuses(restore, "restore", Args(key, hash));
            ServerRefuses(restore, "restore", Args(key, Digest(file)));
            Check(!Directory.Exists(restore));
            File.WriteAllBytes(file, bytes);
            c.Stop();
            c.Home = restore;
            c.Admin("restore", Args(key, hash));
            Check(c.AdminJson("info").S("fingerprint") == c.Fingerprint);
            Check(c.AdminJson("devices").AsArray().Select(d => d.S("state")).SequenceEqual(["pending", "pending"]));
            c.Start();
            ReconnectPending(a, b);
            Check(Rejected(dest));
            c.Approve(a);
            c.Approve(b);
            WaitForMember(a, b);
            using (Tcp(dest)) Check(echo.Hits == 2);
        });
        Case("Bad encryption settings never create a snapshot", () =>
        {
            using var c = new Cluster();
            string recipient = Identity(c.FileAt("identity"));
            string[][] invalid = [
                [], ["--recipient", "not-a-key"],
                ["--recipient", recipient, "--plaintext", "--age", age],
                ["--recipient", recipient, "--age", "age"],
                ["--recipient", recipient, "--age", c.FileAt("absent")],
                ["--recipient", recipient, "--age", "/bin/cat"]
            ];
            for (int i = 0; i < invalid.Length; i++)
            {
                string output = c.FileAt("attempt-" + i);
                ServerRefuses(c.Home, "backup", ["--out", output, .. invalid[i]]);
                Check(!Directory.Exists(output) || Directory.GetFileSystemEntries(output).Length == 0);
            }
        });
    }

    private static void ReconnectPending(params Agent[] nodes)
    {
        foreach (var node in nodes) node.Call("reconnect");
        Until(() => nodes.All(n => n.Status().S("phase") == "pending"));
    }

    private static void WaitForMember(Agent a, Agent b) =>
        Until(() => a.Status().A("devices").Any(d => d.Id() == b.Id && d.B("online")));

    private static void Recovery(Options options)
    {
        Case("Private server state, links and read-only storage", PrivateState);
        Case("Restore rejects shared files and linked directories", RefuseLinks);
        Case("An old backup cannot grant access to a lost device", LostDevice);
        Case("No unrequested listeners or implicit instance initialization", AmbientConfig);
    }

    private static void PrivateState()
    {
        using var c = new Cluster();
        c.Stop();
        string output = c.FileAt("unsafe.invite");
        void Refuse()
        {
            ServerRefuses(c.Home, "invite", "--out", output);
            Check(!File.Exists(output));
        }

        foreach (var name in new[] { "control.pk8", "devices.pk8", "https.pk8", "registry.sqlite", "instance.json" })
        {
            string path = Combine(c.Home, name), other = c.FileAt(name);
            Check(Mode(path) == 0x180);
            Mode(path, 0x1a0);
            Refuse();
            Mode(path, 0x180);
            File.Move(path, other);
            File.CreateSymbolicLink(path, other);
            Refuse();
            File.Delete(path);
            File.Move(other, path);
            Run("ln", path, other);
            Refuse();
            File.Delete(other);
        }
        string database = Combine(c.Home, "registry.sqlite");
        Mode(database, 0x100);
        Refuse();
        Mode(database, 0x180);
        foreach (var name in new[] { "registry.sqlite-wal", "registry.sqlite-shm", "registry.sqlite-journal", "service.lock" })
        {
            string path = Combine(c.Home, name), other = c.FileAt(name);
            if (File.Exists(path)) File.Move(path, other);
            File.CreateSymbolicLink(path, c.FileAt("absent"));
            Refuse();
            Check(!Path.Exists(c.FileAt("absent")));
            File.Delete(path);
            if (File.Exists(other)) File.Move(other, path);
        }
        c.Start();
        Check(c.Fingerprint == c.AdminJson("info").S("fingerprint"));
    }

    private static void RefuseLinks()
    {
        using var c = new Cluster();
        string backup = c.FileAt("backup"), hash = Snapshot(c, backup);
        string path = Combine(backup, "snapshot.json"), dest = c.FileAt("unwritten");
        Mode(path, 0x1a4);
        ServerRefuses(dest, "restore", "--from", backup, "--sha256", hash);
        Check(!Path.Exists(dest));
        Mode(path, 0x180);
        string alias = c.FileAt("linked");
        Directory.CreateSymbolicLink(alias, backup);
        ServerRefuses(dest, "restore", "--from", alias + "/", "--sha256", hash);
        Check(!Path.Exists(dest));
    }

    private static void LostDevice()
    {
        using var c = new Cluster(lease: 15);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var lost = c.Add("遗失设备");
        c.Trust(lost, b);
        var service = echo.Publish(b, [a, lost]);
        string[] dests = [.. new[] { a, lost }.Select(agent => agent.Attach(service).S("bound"))];
        foreach (var dest in dests) Tcp(dest).Dispose();
        string ticket = c.FileAt("old-invite");
        c.Admin("invite", "--out", ticket);
        string image = c.FileAt("backup"), hash = Snapshot(c, image);
        string snapshot = Combine(image, "snapshot.json");
        Check(hash.Length == 64 && (Mode(snapshot) & 63) == 0 && !Read(snapshot).Contains(ReadJson(ticket).S("token")));
        c.Admin("revoke", "--id", lost.Id);
        Until(() => !lost.Online());
        c.Stop();
        Until(() => !a.Online() && !b.Online());
        c.Home = c.FileAt("restore");
        c.Admin("restore", "--from", image, "--sha256", hash);
        Check(c.Fingerprint == c.AdminJson("info").S("fingerprint"));
        var records = c.AdminJson("devices").AsArray();
        Check(records.Count == 3 && records.All(d => d.S("state") == "pending"));
        c.Admin("renew-https");
        c.Start();
        ReconnectPending(a, b, lost);
        Check(dests.All(Rejected));
        var other = c.Add("兑换测试", enroll: false);
        Check(other.Fails("join", "--file", ticket, "--fingerprint", c.Fingerprint) == "invite_rejected");
        c.Admin("deny", "--id", lost.Id);
        lost.Call("reconnect");
        c.Approve(a);
        c.Approve(b);
        WaitForMember(a, b);
        using (Tcp(dests[0])) Check(Rejected(dests[1]));
        Check(echo.Hits == 3);
    }

    private static void AmbientConfig()
    {
        using var c = new Cluster();
        string empty = c.FileAt("missing");
        ServerRefuses(empty, "serve", "--admin-port", "0");
        Check(!Path.Exists(empty));
        c.Stop();
        string other = Address(Host, Port());
        c.Start(new() { ["Kestrel__Endpoints__Ambient__Url"] = "http://" + other, ["ASPNETCORE_URLS"] = "http://" + other });
        try { using var extra = Connect(other); throw new LabError("Unexpected listener"); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { }
        Check(c.Add("本机", exe: Native).Online());
        Check(c.Execute("renew-https").Code != 0);
    }
}
