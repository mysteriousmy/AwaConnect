namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Paths(Options options)
    {
        using var temp = new Temp();
        string home = MakeDir(temp.In("home")), work = MakeDir(temp.In("work"));
        Dictionary<string, string?> env = new() { ["HOME"] = home, ["XDG_STATE_HOME"] = "" };
        JsonNode Cli(string program, bool success, params string[] args) => Agent.Reply(
            Command([GetFullPath(program), .. args], timeout: 10, cwd: work, env: env, ok: false), success, args[0]);
        Case("Working directory never changes the default device identity", () =>
        {
            var first = Cli(Native, true, "init", "--name", "station");
            string expected = Combine(home, ".local/state/awaconnect");
            Check(File.Exists(Combine(expected, "profile.json")) && !Path.Exists(Combine(work, "awaconnect")));
            env["XDG_STATE_HOME"] = "relative";
            using var child = new Child([GetFullPath(Rust), "run"], cwd: temp.Folder, env: env);
            Until(() => File.Exists(Combine(expected, "ipc.json")));
            Check(Cli(Native, true, "status").Id() == first.Id());
            env["XDG_STATE_HOME"] = null;
            Check(Cli(Rust, true, "status").Id() == first.Id());
            Check(!Path.Exists(Combine(work, "relative")) && !Path.Exists(temp.In("relative")));
        });
        Case("XDG and explicit --data override", () =>
        {
            string state = temp.In("state with spaces");
            env["HOME"] = "";
            env["XDG_STATE_HOME"] = state;
            Cli(Rust, true, "init", "--name", "one");
            Check(File.Exists(Combine(state, "awaconnect/profile.json")));
            env["HOME"] = env["XDG_STATE_HOME"] = "relative";
            Cli(Native, true, "--data", temp.In("profile"), "init", "--name", "two");
            Check(File.Exists(temp.In("profile/profile.json")) && !Path.Exists(Combine(work, "relative")));
        });
        Case("Invalid HOME never writes below current directory", () =>
        {
            int index = 0;
            foreach (var program in new[] { Native, Rust })
            {
                env["HOME"] = "relative-" + index++;
                env["XDG_STATE_HOME"] = "";
                Check(Cli(program, false, "init", "--name", "station").ToString() == "data_directory_required");
                Check(!Path.Exists(Combine(work, "awaconnect")) && !Path.Exists(Combine(work, env["HOME"]!)));
            }
        });
    }

    private static JsonNode Member(Agent node, Agent member) => node.Status().A("devices").Single(p => p.Id() == member.Id);

    private static void Presence(Options options)
    {
        Case("Presence belongs to the device identity and current process", () =>
        {
            using var c = new Cluster();
            var (a, b) = c.Pair();
            var before = Member(a, b);
            Check(before.B("online") && before.L("lastSeen") > 0 && before.L("lastSeen") <= a.Status().L("now"));
            b.Stop();
            Until(() => !Member(a, b).B("online"));
            long frozen = Member(a, b).L("lastSeen");
            Check(frozen >= before.L("lastSeen"));
            var replacement = c.Add(before.S("name"));
            Until(() => a.Status().A("devices").Any(d => d.Id() == replacement.Id && d.B("online")));
            Check(!Member(a, replacement).B("trusted") && Member(a, b).B("trusted"));
            Until(() => Member(a, replacement).L("lastSeen") > frozen, 8);
            Check(Member(a, b).L("lastSeen") == frozen);
            Check(!Read(a.Profile).Contains("lastSeen") && !a.Call("diagnose").ToJsonString().Contains("lastSeen"));
            a.Restart();
            Until(a.Online);
            Check(Member(a, b)["lastSeen"] == null && Member(a, replacement).B("online"));
        });
        Case("Removed devices cannot inherit presence", () =>
        {
            using var c = new Cluster();
            var (a, b) = c.Pair();
            c.Admin("revoke", "--id", b.Id);
            Until(() => !Member(a, b).B("approved"));
            var removed = Member(a, b);
            Check(!removed.B("online") && removed.B("trusted") && removed["lastSeen"] == null);
            a.Call("untrust", new { id = b.Id });
            Check(a.Status().A("devices").Length == 0);
        });
    }

    private static void Conflict(Options options)
    {
        Case("Only one concurrent editor can commit", ConcurrentEdits);
        Case("Revocation and restart invalidate snapshots", InvalidateSnapshots);
        Case("Stale listener edits leave the live flow alone", StaleEdits);
    }

    private static void ConcurrentEdits()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var service = echo.Publish(b, a);
        string ifMatch = b.Status().S("configTag");
        using var barrier = new Barrier(2);
        var changes = new string[][] { [], [a.Id] }.Select(allow => Task.Run(() =>
        {
            Check(barrier.SignalAndWait(5000));
            return (allow, result: b.Send("permit", new { id = service.Id(), allow, ifMatch }));
        }));
        var result = Task.WhenAll(changes).GetAwaiter().GetResult();
        var winner = result.Single(item => item.result.B("ok"));
        Check(result.Single(item => !item.result.B("ok")).result.S("error") == "config_changed");
        var status = b.Status();
        var actual = status.A("services").Single();
        Check(status.S("configTag") != ifMatch && actual.L("revision") == service.L("revision") + 1);
        Check(actual["allow"].Same(winner.allow));
        Check(JsonNode.DeepEquals(status["services"], ReadJson(b.Profile)["services"]));
        Check(!Read(b.Profile).Contains("configTag") && !b.Call("diagnose").ToJsonString().Contains(status.S("configTag")));
    }

    private static void InvalidateSnapshots()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var (service, _, dest) = echo.Link(a, b);
        string tag = b.Status().S("configTag");
        b.Call("untrust", new { id = a.Id });
        b.Call("trust", new { id = a.Id });
        Check(service.L("revision") == b.Status().A("services")[0].L("revision"));
        foreach (bool restart in new[] { false, true })
        {
            if (restart)
            {
                tag = b.Status().S("configTag");
                b.Restart();
                Until(b.Online);
            }
            Check(b.Fails("permit", "--id", service.Id(), "--allow", a.Id, "--if-match", tag) == "config_changed");
            Check(Rejected(dest) && b.Status().A("services")[0].A("allow").Length == 0 && echo.Hits == 0);
        }
        var reply = b.Run("permit", "--id", service.Id(), "--allow", a.Id, "--if-match", b.Status().S("configTag"));
        Check(reply.L("revision") == service.L("revision") + 1);
    }

    private static void StaleEdits()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        string ifMatch = a.Status().S("configTag");
        var (service, route, dest) = echo.Link(a, b, "direct");
        string tag = a.Status().S("configTag");
        string id = route.Id();
        using (var stream = Tcp(dest))
        {
            (string, object)[] edits = [
                ("edit", new { ifMatch, id, mode = "relay" }),
                ("attach", new { ifMatch, code = service["code"], listen = "127.0.0.1:0" }),
                ("trust", new { ifMatch, id = b.Id }),
                ("publish", new { ifMatch, name = "another", protocol = "tcp", target = echo.Address, allow = new[] { b.Id } })
            ];
            foreach (var (op, fields) in edits)
                Check(a.Send(op, fields).Same(new { ok = false, error = "config_changed" }));
            Check(a.Status().S("configTag") == tag);
            stream.RoundTrip("alive"u8);
            Check(echo.Hits == 1 && a.Status().A("accesses").Single().Id() == id);
        }
        a.Call("disable", new { id });
        Check(a.Error("enable", new { id, ifMatch = tag }) == "config_changed");
        Check(!a.Status().A("accesses")[0].B("enabled"));
        a.Call("enable", new { id, ifMatch = a.Status()["configTag"] });
        Check(a.Status().A("accesses")[0].B("enabled"));
    }
}
