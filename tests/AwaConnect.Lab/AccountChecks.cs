namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static string Token(int bytes = 16) => Convert.ToHexStringLower(RandomBytes(bytes));
    private static string Encode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Decode(string data) =>
        Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/').PadRight((data.Length + 3) / 4 * 4, '='));
    private static JsonNode DecodeJson(string data) => Parse(Encoding.UTF8.GetString(Decode(data)));

    private static void AccountProjection()
    {
        using var c = new Cluster(dashboard: true);
        string password = Token();
        c.Api("personal/account", new { account = "home", password });
        string center = c.Api("connect").ToJsonString();
        var manager = c.Add("Manager", enroll: false);
        var member = c.Add("Member", enroll: false);
        var pending = c.Add("Pending", enroll: false);
        var credentials = new { center, account = "home", password };
        foreach (var node in new[] { manager, member })
        {
            var login = node.Call("login", credentials);
            c.Api("personal/review", new { id = node.Id, code = login["code"], approve = true, manager = node == manager });
        }
        var waiting = pending.Call("login", credentials);
        var outsider = c.Add("Outsider");

        // Check the actual mTLS response before a client can discard extra fields.
        string report = JsonSerializer.Serialize(new
        {
            items = Array.Empty<string>(),
            members = new[] { pending.Id, outsider.Id },
            acknowledged = Array.Empty<string>()
        });
        foreach (var node in new[] { manager, member, outsider })
        {
            using var client = new ControlChannel(c, node);
            var text = client.Exchange("POST", "/v1/personal/sync", node == outsider ? 403 : 200, report);
            if (node == outsider) continue;
            var data = Parse(text);
            Check(data.A("members").Select(n => n.ToString()).Order().SequenceEqual(new[] { manager.Id, member.Id }.Order()));
            data.AsObject().Remove("members");
            var request = new { id = pending.Id, name = "Pending", expires = waiting["expires"] };
            object[] requests = node == manager ? [request] : [];
            Check(data.Same(new { manager = node == manager, requests, stops = Array.Empty<string>() }));
        }
    }

    private static void LiveTransfer()
    {
        using var c = new Cluster(dashboard: true);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        c.Api("personal/account", new { account = "home", password = Token() });
        var (service, _, dest) = echo.Link(a, b, "direct");
        using var flow = Tcp(dest, "before");
        string code = c.Api("personal/transfer", new { id = b.Id }).S("code");
        a.Error("transfer", new { code });
        b.Error("transfer", new { code = code == "00000000" ? "00000001" : "00000000" });
        Check(c.Api("personal").A("members").Length == 0);
        b.Call("transfer", new { code });
        Until(() => b.Status()["account"].L("synced") > 0);
        Check(c.Api("personal").A("members").Single().ToString() == b.Id);
        Check(service.Id() == b.Status().A("services")[0].Id());
        b.Error("transfer", new { code });
        flow.RoundTrip("after"u8);
        Check(b.Sessions.Length == 1);
    }

    private static void AccountReceipts()
    {
        using var c = new Cluster(dashboard: true);
        using var echo = new Echo();
        var credentials = new { account = "home", password = Token() };
        c.Api("personal/account", credentials);
        c.Api("session", credentials, 401);
        var info = c.Api("personal");
        Check(info.A("members").Length == 0 && !info.Has("password"));
        var card = c.Api("connect");
        var a = c.Add("管理设备", enroll: false);
        var b = c.Add("家中电脑", enroll: false);
        a.Error("login", new { center = card.ToJsonString(), credentials.account, password = "wrong" });
        var first = a.Call("login", new { center = card.ToJsonString(), credentials.account, credentials.password });
        Check(first.Id() == a.Id && !a.Online());
        a.Error("loginCard");
        Check(c.Api("personal").A("requests")[0].Id() == a.Id);
        c.Api("devices/state", new { id = a.Id, state = "approved" }, 409);
        c.Api("personal/review", new { id = a.Id, code = "bad-code", approve = true }, 409);
        c.Api("personal/review", new { id = a.Id, code = first["code"], approve = true, manager = true });
        Until(() => a.Online() && a.Status()["account"].B("manager"));
        string[] parts = a.Call("loginCard").S("card").Split('.');
        Check(parts.Length == 3 && parts[0] == "awalogin1" && Decode(parts[1]).AsSpan().SequenceEqual("home"u8));
        var visible = DecodeJson(parts[2]);
        Check(visible.AsObject().Select(x => x.Key).ToHashSet().SetEquals(["title", "root", "endpoint", "instance"]));
        Check(visible.S("instance") == card.S("instance"));
        var second = b.Call("login", new { center = "awacenter1." + parts[2], credentials.account, credentials.password });
        Until(() => a.Status()["account"].A("requests").Length > 0);
        var review = new { id = b.Id, code = second["code"], approve = true };
        b.Error("review", review);
        a.Call("review", review);
        Until(() => new[] { a, b }.All(n => n.Online() && n.Status().A("devices").Any(d => d.B("trusted"))));
        Check(b.Status().A("services").Length == 0 && !a.Status().ToJsonString().Contains(credentials.password));
        var (service, _, dest) = echo.Link(a, b);
        Tcp(dest, "personal").Dispose();
        Until(() => c.Api("personal").A("reports").Any(r => r.A("items").Length > 0));
        b.Stop();
        c.Api("personal/stop", new { device = b.Id, mapping = service.Id() });
        Check(c.Api("personal").A("stops").Length == 1);
        b.Start();
        Until(() => c.Api("personal").A("stops").Length == 0);
        Check(!b.Status().A("services")[0].B("enabled") && Rejected(dest));

        b.Call("enable", new { id = service.Id() });
        Until(() => c.Api("personal").A("reports").SelectMany(r => r.A("items")).Any(i => i.B("enabled")));
        b.Call("sharing", new { enabled = false });
        Check(b.Status()["personal"].I("resumable") == 1);
        b.Call("disable", new { id = service.Id() });
        b.Call("sharing", new { enabled = true });
        Check(!b.Status().A("services")[0].B("enabled"));
        c.Api("devices/state", new { id = a.Id, state = "revoked" });
        Until(() => a.Status().S("phase") == "revoked");
        Until(() => b.Status().A("devices").Length == 0);
        Check(b.Status().A("services")[0].A("allow").Length == 0);
    }
}
