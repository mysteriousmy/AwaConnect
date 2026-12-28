namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static JsonNode PrivateInput(Agent node, string value, params string[] args)
    {
        var result = Command([node.Exe, "--data", node.Home, .. args, "--json"], value + "\n", 15);
        Check(result.Json.B("ok") && !(result.Text + result.Error).Contains(value));
        return result.Json.At("data");
    }

    private static void PersonalLogin()
    {
        using var c = new Cluster(dashboard: true);
        string password = Convert.ToHexStringLower(RandomBytes(17));
        c.Api("personal/account", new { account = "owner", password });
        var manager = c.Add("Manager", enroll: false);
        var phone = c.Add("Phone", enroll: false);
        var tablet = c.Add("Tablet", enroll: false);
        var card = c.Api("connect");
        var first = PrivateInput(manager, password, "auth", card.ToJsonString(), "owner", "--fingerprint",
            card.S("instance"), "--password-stdin");
        c.Api("personal/review", new { id = manager.Id, code = first["code"], approve = true, manager = true });
        Until(() => manager.Online() && manager.Status()["account"].B("manager"));
        string login = c.FileAt("login.png"), approval = c.FileAt("approve.png");
        manager.Run("qr", "login", "--png", login, "--json");
        var second = PrivateInput(phone, password, "auth", login, "--password-stdin");
        Until(() => manager.Status()["account"].A("requests").Length > 0);
        PrivateInput(manager, second.S("code"), "approve", "Phone");
        Until(phone.Online);
        PrivateInput(tablet, password, "auth", login, "--password-stdin");
        tablet.Run("qr", "approval", "--png", approval, "--json");
        Until(() => manager.Status()["account"].A("requests").Any(r => r.Id() == tablet.Id));
        manager.Run("scan", approval, "--json");
        Check(!tablet.Online());
        manager.Run("scan", approval, "--apply", "--json");
        Until(tablet.Online);
        Check(tablet.Status().A("services").Length == 0);
    }

    private static void ConsoleChecks(Options args)
    {
        if (Euid() == 0) Isolated(); else OnlyLoopback();
        using (var temp = new Temp())
        using (var cli = new Agent(temp.In("cli"), Rust))
        {
            var first = cli.Run("start", "--name", "Console", "--json");
            try
            {
                Check(cli.Run("up", "--json").Id() == first.Id());
                Check(cli.Run("ls", "--json").S("name") == "Console");
                var result = Command([Rust, "--data", cli.Home, "request"], "{\"op\":\"diagnose\"}", timeout: 10);
                Check(result.Json["data"].S("version") == first.S("version"));
            }
            finally { cli.Run("stop"); }
        }
        foreach (string executable in new[] { Rust, Native })
        {
            using var session = new Temp();
            using var local = new Agent(session.In("rapid restart"), executable);
            string id = local.Run("start", "--json").Id();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    int pid = local.Ipc.I("pid");
                    local.Run("stop");
                    Check(!File.Exists(local.IpcPath), "Stop returned before the previous IPC endpoint closed");
                    Check(local.Run("start", "--json").Id() == id && local.Ipc.I("pid") != pid);
                    Pause(.25);
                    Check(local.Status().Id() == id);
                }
            }
            finally { if (File.Exists(local.IpcPath)) Command([executable, "--data", local.Home, "stop"], ok: false); }
        }
        using (var scope = new Scope())
        {
            var (root, desk, phone) = Independent(scope);
            string invite = Combine(root, "inv.png"), signed = Combine(root, "invite.awapair"), qr = Combine(root, "share.png");
            var first = desk.Run("pair", "--days", "1", "--png", invite, "--out", signed, "--json");
            Check(first.B("png") && first.S("scope") == "none");
            if (OperatingSystem.IsLinux()) Check(((int)File.GetUnixFileMode(invite) & 63) == 0);
            Check(desk.Fails("pair", "--json") == "active_invite");
            desk.Run("cancel-pair", "--json");
            Check(!desk.Status()["personal"].B("inviting"));
            var second = desk.Run("pair", "--png", qr, "--json");
            Check(desk.Fails("pair", "--png", invite, "--json") == "file_exists");
            string fp = phone.Run("scan", qr, "--json").S("fingerprint");
            Check(fp == second.S("fingerprint") && fp != phone.Run("pair-inspect", "--file", signed).S("fingerprint"));
            Check(!phone.Status()["personal"].B("pair"));
            Check(phone.Fails("scan", qr, "--send", "--fingerprint", first.S("fingerprint"), "--json") == "pair_mismatch");
            var reply = phone.Run("scan", qr, "--send", "--fingerprint", fp, "--json");
            Until(() => desk.Status()["pairExchange"].S("phase") == "incoming");
            Check(desk.Fails("accept", "not-a-code", "--json") == "pair_mismatch");
            desk.Run("accept", reply.S("fingerprint")[..8].ToUpperInvariant(), "--json");
            Until(() => desk.Status()["personal"].B("pair") && phone.Status()["personal"].B("pair"));
            Check(desk.Status().A("services").Length == 0 && phone.Run("ls", "Desk", "--json").A("items").Length == 0);
            Check(desk.Run("share", "moonlight", "--to", "Home", "--json").I("count") == 7);
            string serviceQr = Combine(root, "service.png");
            desk.Run("qr", "share", "Moonlight", "--png", serviceQr, "--json");
            var preview = phone.Run("scan", serviceQr, "--json");
            Check(preview.S("preset") == "moonlight" && phone.Status().A("accesses").Length == 0);
            var initial = phone.Run("use", "Desk", "moonlight", "--mode", "direct", "--json");
            Check(phone.Status().A("accesses").Length == 7 && initial["check"].B("ok") == false);
            var same = phone.Run("use", "Desk", "moonlight", "--no-check", "--json");
            Check(same.B("reused") && same.Id() == initial.Id() && same.S("mode") == "direct");
            string service = desk.Status().A("services")[0].Id();
            desk.Run("disable", "--id", service);
            Until(() => phone.Status().A("accesses").All(a => a.B("withdrawn")));
            desk.Run("enable", "--id", service);
            Until(() => phone.Status().A("accesses").All(a => a.B("enabled") && !a.B("withdrawn") && !string.IsNullOrEmpty(a.Opt("bound"))));
            var current = phone.Run("use", "Desk", "moonlight", "--no-check", "--json");
            Check(current.B("reused") && current.S("mode") == "direct" && current.Id() == initial.Id());
            phone.Run("disable", "--id", current.Id());
            Check(phone.Fails("use", "Desk", "moonlight", "--json") == "mapping_paused");
            Check(phone.Run("use", "Desk", "moonlight", "--resume", "--no-check", "--json").B("resumed"));
            var snapshot = phone.Run("watch", "Desk", "--count", "1", "--json");
            Check(snapshot.A("devices").Single().S("name") == "Desk" && snapshot["account"] is null && snapshot["pairExchange"] is null);
            desk.Run("unshare", "Moonlight", "--json");
            Until(() => phone.Status().A("accesses").All(a => a.B("withdrawn") && string.IsNullOrEmpty(a.Opt("bound"))));
            phone.Run("close", "Moonlight", "--json");
            Check(phone.Status().A("accesses").Length == 0);
            using var echo = new Echo();
            desk.Run("share", "tcp://" + echo.Address, "--to", phone.Id[..12], "--name", "Echo", "--for", "2h", "--json");
            Check(desk.Status().A("services")[0].L("expires") - Epoch is >= 7180 and <= 7200);
            var local = phone.Run("use", "Desk", "--json");
            using var stream = Tcp(local.A("addresses")[0].GetValue<string>(), "cli echo");
            Console.WriteLine("Passed CLI startup, stdin, QR invite, cancel, review, seven Moonlight ports, withdrawal and echo");
        }
        using (var scope = new Scope())
        {
            var (root, desk, phone) = Independent(scope);
            string offer = Combine(root, "offer.png"), answer = Combine(root, "reply.png");
            var invitation = desk.Run("pair", "--png", offer, "--json");
            Check(phone.Fails("reply", offer, "--png", answer, "--json") == "fingerprint_required");
            Check(phone.Fails("reply", offer, "--fingerprint", new string('0', 64), "--png", answer, "--json") == "pair_mismatch");
            Check(!File.Exists(answer));
            var reply = phone.Run("reply", offer, "--fingerprint", invitation.S("fingerprint"), "--png", answer, "--json");
            desk.Run("pair-import", "--file", answer, "--fingerprint", reply.S("fingerprint"));
            Check(desk.Status().A("devices").Single().B("trusted"));
            desk.Run("publish-mesh", "--name", "Home", "--allow", phone.Id);
            var plan = desk.Run("network", "plan", "Home", "--json");
            Check(!plan.B("active") && plan.S("approval").Length == 64);
            Check(desk.Fails("network", "up", "Home", "--json") == "confirmation_required");
            Check(desk.Fails("network", "up", "Home", "--approve", "wrong", "--json") == "config_changed");
            Check(desk.Run("network", "ls", "--json").A("networks").Length == 1);
            Console.WriteLine("Passed manual QR reply and network plan approval checks");
        }
        Case("Pinned login, QR login, manager approval by name and QR", PersonalLogin);
    }
}
