using System.IO.Compression;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void ControlChecks(Options options)
    {
        static void Local(string title, Action<Browser, Agent> body) => Case(title, () =>
        {
            using var scope = new Scope();
            var browser = new Browser(scope);
            body(browser, browser.Node);
        });
        Local("New names match enrollment and share preview rules", (_, node) =>
        {
            string target = Address(Host, Port());
            foreach (string name in new[] { "NAS²", "书房 Ⅷ", "a\u0345", "A\u200dB", "A\U00020000", new string('字', 49), " 前缀", "后缀 " })
                Check(node.Error("publish", new { name, protocol = "tcp", target }) == "invalid_name");
            Check(node.Status().A("services").Length == 0);
            string[] names = ["书房 NAS-01 (A_B).", "Café ٣", new string('字', 48)];
            foreach (string name in names) node.Call("publish", new { name, protocol = "tcp", target });
            Check(node.Status().A("services").Select(s => s.S("name")).SequenceEqual(names));
        });
        Local("Legacy names remain readable but cannot enroll unchanged", (_, node) =>
        {
            node.Call("publish", new { name = "NAS", protocol = "tcp", target = Address(Host, Port()) });
            node.Stop();
            var data = ReadJson(node.Profile);
            data["name"] = "书房 Ⅷ";
            data.A("services")[0]["name"] = "NAS²";
            File.WriteAllText(node.Profile, data.ToJsonString());
            node.Start();
            var before = node.Status();
            Check(before.S("name") == "书房 Ⅷ" && before.A("services")[0].S("name") == "NAS²" && before.Id() == node.Id);
            var invite = new { version = 1, endpoint = "https://127.0.0.1:0", token = new string('0', 64), root = "AA==", expires = 0 };
            string fingerprint = new('1', 64);
            Check(node.Error("join", new { invite, fingerprint }) == "invalid_name");
            Check(node.Error("join", new { invite, fingerprint, name = "书房 8" }) == "invite_expired");
            Check(node.Status().S("name") == "书房 Ⅷ");
        });
        Local("Anonymous live resource counts", (_, node) =>
        {
            var m = node.Status().At("pressure");
            Check(m.AsObject().Count == 5 && m.I("quicConnections") == 0 && m.I("pendingControl") == 0 &&
                m.I("liveTasks") >= 1 && m.I("readyGlobal") >= 0 && m.I("workers") >= 1);
        });
        Local("Origin, CSRF, code reuse and cross transport", (web, node) =>
        {
            Check(web.Request().Status == 401);
            var code = web.Login();
            Check(web.Request().Status == 200 && web.Redeem(code).Status == 401);
            (string Key, string? Value, int Expected)[] cases = [
                ("Origin",null,403),("Origin","null",403),("Origin","http://example.invalid",403),
                ("Host","example.invalid",403),("X-Awa-Request",null,403),("Content-Type","text/plain",403),
                ("X-Awa-Csrf",null,401),("X-Awa-Csrf","bogus",401),
                ("Authorization","Bearer "+web.Ipc.S("token"),401)];
            foreach (var (key, value, expected) in cases)
                Check(web.Request(replace: [(key, value)]).Status == expected, key + " should be rejected");
            Check(web.Request("/v1/api?op=status").Status == 403);
            Check(web.Request(ipc: true).Status == 403 && web.Request(ipc: true, replace: [("Origin", null)]).Status == 401);
            Check(web.Post(new { op = "webCode" }) == 422);
            Check(web.Post(new { op = "status", unexpected = "yes" }) == 400);
            Check(web.Post(new { op = new string('z', 18000) }) == 400);
            Check(web.Post(new { op = "logout" }) == 200 && web.Request().Status == 401 && !node.Status().Has("webCodeId"));
        });
        Local("Only native sees an unredeemed code handle", (web, node) =>
        {
            web.Login();
            var original = node.Call("webCode");
            var current = node.Call("webCode");
            Check(original.S("displayId") != current.S("displayId"));
            var state = node.Status();
            Check(state.S("webCodeId") == current.S("displayId") && !state.ToJsonString().Contains(current.S("code")));
            Check(!web.Request().Json.At("data").Has("webCodeId"));
            Check(web.Redeem(original.S("code")).Status == 401 && web.Redeem(current.S("code")).Status == 200);
            Check(!node.Status().Has("webCodeId"));
        });
        Local("Native rejects browser origin before receiving any body", (web, node) =>
        {
            using var conn = web.Open(true);
            conn.SendAll(web.Head(8192, ipc: true, replace: [("Authorization", "Bearer " + web.Ipc.S("token"))]));
            var reply = Browser.Reply(conn);
            Check(reply.Status == 403 && reply.Json.S("error") == "bad_origin");
            Check(node.Status().Id().Length > 0 && web.Request().Status == 401);
        });
        Local("Rate limit, session rotation and lock", (web, node) =>
        {
            var code = node.Call("webCode").S("code");
            for (int i = 0; i < 5; i++) Check(web.Redeem("wrong").Status == 401);
            Check(web.Redeem(code).Status == 401);
            web.Login();
            var (token, csrf) = (web.Token, web.Csrf);
            web.Login();
            Check(web.Request(replace: [("Authorization", token), ("X-Awa-Csrf", csrf)]).Status == 401);
            Check(web.Request().Status == 200);
            code = node.Call("webCode").S("code");
            node.Call("webLock");
            Check(web.Request().Status == 401 && web.Redeem(code).Status == 401);
        });
        Local("Dynamic console is IPC only and closes existing browser", (web, node) =>
        {
            web.Login();
            var state = node.Status();
            string fingerprint = state.Id(), ifMatch = state.S("configTag");
            Check(web.Post(new { op = "reset", fingerprint, ifMatch }) == 422);
            Check(web.Post(new { op = "switchNetwork", network = "independent", fingerprint, ifMatch }) == 422);
            Check(node.Status().Id() == state.Id());
            foreach (var op in new[] { "stop", "webDisable", "webEnable", "webLock", "webCode" })
                Check(web.Post(new { op }) == 422);
            Check(web.Post(new { op = "relocate", endpoint = "https://127.0.0.1:7100", fingerprint = new string('0', 64) }) == 422);
            node.Call("webDisable");
            Check(node.Status()["web"] == null && node.Error("webCode") == "web_disabled");
            Check(Rejected(web.Address));
            Check(node.Error("webEnable", new { port = 80 }) == "invalid_request");
            Check(node.Call("webEnable", new { port = web.Listen }).S("address") == web.Address);
            Check(node.Error("webEnable") == "web_already_running" && web.Request().Status == 401);
            web.Login();
            Check(web.Request().Status == 200);
            node.Call("stop");
            Check(node.Process.WaitForExit(3000) && node.Process.ExitCode == 0 && !File.Exists(node.IpcPath));
        });
        Local("Logout cancels incomplete writes", (web, node) =>
        {
            web.Login();
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(new { op = "publish", name = "test", protocol = "tcp", target = "127.0.0.1:5000" });
            using var delayed = web.Open();
            delayed.SendAll([.. web.Head(data.Length), .. data[..^1]]);
            Pause(.08);
            Check(web.Post(new { op = "logout" }) == 200);
            delayed.SendAll(data.AsSpan(^1));
            Check(Browser.Reply(delayed).Status == 401 && node.Status().A("services").Length == 0);
        });
        Local("Static bundle rejects links and path traversal", BundlePaths);
        ControlFiles(Local);
        PinIsolation();
    }

    private static void BundlePaths(Browser web, Agent node)
    {
        string frame = MakeDir(Combine(web.Web, "_framework"));
        File.WriteAllText(Combine(frame, "sample.wasm"), "wasm");
        File.CreateSymbolicLink(Combine(frame, "leak.js"), node.IpcPath);
        Run("ln", node.IpcPath, Combine(frame, "alias.wasm"));
        Run("ln", node.FileAt("identity.pk8"), Combine(frame, "packed.wasm.gz"));
        File.WriteAllText(Combine(web.Web, "main.js"), "local");
        File.CreateSymbolicLink(Combine(web.Web, "main.js.br"), node.IpcPath);
        var reply = web.Request("/", get: true, replace: [("Accept-Encoding", "gzip")]);
        Check(reply.Status == 200 && reply.Headers["Content-Encoding"] == "gzip");
        using var gzip = new GZipStream(new MemoryStream(reply.Body), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        Check(reader.ReadToEnd() == "AwAUI Web");
        Check(reply.Headers["Content-Security-Policy"].Contains("frame-ancestors 'none'") && reply.Headers["X-Frame-Options"] == "DENY");
        Check(web.Request("/_framework/sample.wasm", get: true).Headers["Content-Type"] == "application/wasm");
        foreach (string path in new[]{"/profile.json","/../profile/ipc.json","/_framework/leak.js","/_framework/alias.wasm",
            "/_framework/packed.wasm","/main.js","/_framework/%2e%2e/ipc.json","/v1/api","/_framework//sample.wasm"})
        {
            reply = web.Request(path, get: true, replace: [("Accept-Encoding", "br, gzip")]);
            Check(reply.Status == 404 && !reply.Text.Contains(web.Ipc.S("token")));
        }
    }

    private static void ControlFiles(Action<string, Action<Browser, Agent>> local)
    {
        local("CLI verifies Unix server identity before sending credentials", (web, node) =>
        {
            var record = web.Ipc;
            var original = Read(node.IpcPath);
            Check(node.Process.Id != Environment.ProcessId);
            record["pid"] = Environment.ProcessId;
            try
            {
                File.WriteAllText(node.IpcPath, record.ToJsonString());
                Check(node.Fails("status") == "agent_unavailable");
            }
            finally { File.WriteAllText(node.IpcPath, original); }
            Check(node.Run("status").S("phase") == "unpaired");
        });
        local("Failed restart clears stale endpoints only while locked", (web, node) =>
        {
            string path = node.FileAt("control.sock");
            Check(node.Fails("run") == "agent_already_running" && node.Status().Id() == node.Id);
            node.Process.Kill();
            Check(node.Process.WaitForExit(5000) && File.Exists(node.IpcPath));
            Run("test", "-S", path);
            var original = Read(node.Profile);
            File.WriteAllText(node.Profile, "invalid");
            Check(node.Fails("run") == "profile_unavailable");
            Check(!File.Exists(node.IpcPath) && !File.Exists(path) && Read(node.Profile) == "invalid");
            File.WriteAllText(node.Profile, original);
            node.Start();
            Check(node.Status().Id() == node.Id && node.Ipc.S("token") != web.Ipc.S("token"));
        });
        local("Unexpected IPC paths are preserved", (_, node) =>
        {
            node.Stop();
            var path = node.FileAt("control.sock");
            File.WriteAllText(path, "unrelated");
            Check(node.Fails("run") == "unsafe_path" && Read(path) == "unrelated");
            File.Delete(path);
            File.CreateSymbolicLink(node.IpcPath, node.FileAt("absent"));
            Check(node.Fails("run") == "unsafe_path" && new FileInfo(node.IpcPath).LinkTarget != null);
        });
        local("Refuse hardlinked identity and metadata", (_, node) =>
        {
            node.Stop();
            foreach (var name in new[] { "identity.pk8", "profile.json", "agent.lock" })
            {
                var other = node.FileAt("linked-" + name);
                Run("ln", node.FileAt(name), other);
                try { Check(node.Fails("run") is "insecure_permissions" or "profile_unavailable"); }
                finally { File.Delete(other); }
            }
        });
        local("Private profile, single instance and diagnostic redaction", (web, node) =>
        {
            foreach (var name in new[] { "profile.json", "identity.pk8", "ipc.json", "agent.lock" })
                Check(!OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(node.FileAt(name)) & 63) == 0);
            Run("test", "-S", node.FileAt("control.sock"));
            Check(node.Fails("run") == "agent_already_running");
            Check(node.Error("publish", new { name = "bad", target = web.Address, protocol = "tcp" }) == "management_target");
            string code = web.Login();
            var state = node.Status();
            Check(!state.ToJsonString().Contains(web.Ipc.S("token")));
            string diagnostic = node.Call("diagnose").ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var log = Read(node.FileAt("agent.log"));
            foreach (string secret in new[] { web.Ipc.S("token"), code, web.Csrf!, state.Id(), state.S("name"), web.Address })
                Check(!diagnostic.Contains(secret) && !log.Contains(secret), "Diagnostics must not contain credentials or identifying details");
            node.Stop();
            Check(!File.Exists(node.FileAt("control.sock")) && !File.Exists(node.IpcPath));
            Check(node.Fails("run", "--web", web.Listen.ToString(), "--web-root", GetDirectoryName(web.Web)!) == "web_root_unsafe");
            Run("chmod", "755", node.Home);
            Check(node.Fails("run") == "insecure_permissions");
        });
    }

    private static void PinIsolation()
    {
        Case("Starting and stopping web keeps peer streams alive", () =>
        {
            using var c = new Cluster();
            using var echo = new Echo();
            string www = MakeDir(c.FileAt("public"));
            File.WriteAllText(Combine(www, "index.html"), "AwAUI");
            var (a, b) = c.Pair("--web-root", www);
            var (_, _, dest) = echo.Link(a, b);
            using var client = Tcp(dest);
            Check(a.Status().B("webAvailable") && a.Status()["web"] == null);
            int port = Port();
            a.Call("publish", new { name = "reserved", target = Address(Host, port), protocol = "tcp" });
            Check(a.Error("webEnable", new { port }) == "management_target");
            string web = a.Call("webEnable").S("address");
            Check(web.StartsWith("127.0.0.1:", StringComparison.Ordinal));
            Check(a.Error("publish", new { name = "self", target = web, protocol = "tcp" }) == "management_target");
            a.Call("webDisable");
            client.RoundTrip("preserved"u8);
            Check(echo.Hits == 1);
        });
        Case("Removing one recipient preserves other streams", () =>
        {
            using var c = new Cluster();
            using var echo = new Echo();
            var (a, b) = c.Pair();
            var third = c.Add("获准的另一台设备");
            c.Trust(third, b);
            var shared = echo.Publish(b, [a, third]);
            string one = a.Attach(shared).S("bound"), two = third.Attach(shared).S("bound");
            using var first = Tcp(one);
            using var second = Tcp(two);
            b.Call("untrust", new { id = a.Id });
            Check(first.Closed() && Rejected(one));
            second.RoundTrip("alive"u8);
            b.Call("trust", new { id = a.Id });
            Check(Rejected(one));
            using var again = Tcp(two);
            Check(echo.Hits == 3);
        });
    }
}
