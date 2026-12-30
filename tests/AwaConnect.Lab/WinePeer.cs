using static AwaConnect.Lab.PrivateDisplay;

namespace AwaConnect.Lab;

// Exercise the PE's actual named pipe and DPAPI stack inside the disposable prefix.
internal sealed class WineAgent(string home, string exe, string[] args) : Agent(MakeDir(home), exe, args)
{
    internal string ProtectedIpc => FileAt("ipc.dpapi");
    internal static string WinPath(string file) => "Z:" + GetFullPath(file).Replace('/', '\\');
    private string[] Arguments(string[] command) =>
        ["wine", Exe, "--data", WinPath(Home), .. command.Select(v => IsPathFullyQualified(v) ? WinPath(v) : v)];

    internal override JsonNode Cli(bool success, params string[] command)
    {
        // Wine may leave duplicates of stdout/stderr in its helpers. Use files so we
        // wait only for the actual CLI to exit, never for those pipes to close.
        using var temp = new Temp();
        var output = temp.In("output");
        var error = temp.In("error");
        string[] start = ["sh", "-c", "out=$1; err=$2; shift 2; exec \"$@\" >\"$out\" 2>\"$err\"",
            "capture", output, error, ..Arguments(command)];
        var result = Command(start, ok: false);
        return Reply(new(result.Code, File.ReadAllBytes(output), Read(error)), success, command[0]);
    }

    internal override JsonNode Send(string op, object? fields = null)
    {
        var args = new List<string> { op };
        foreach (var (key, value) in Fields(fields))
        {
            args.Add("--" + key);
            args.Add(value is JsonArray arr ? string.Join(',', arr.Select(n => n!.ToString())) : value!.ToString());
        }
        return new JsonObject { ["ok"] = true, ["data"] = Run([.. args]).DeepClone() };
    }

    internal static Child Launch(string log, params string[] args) =>
        new(["sh", "-c", "out=$1; shift; exec \"$@\" >>\"$out\" 2>&1", "wine-log", log, .. args]);

    internal override void Start()
    {
        Service = Launch(FileAt("agent.log"), Arguments(["run", .. Args]));
        Until(() => { Service.Alive(); return File.Exists(ProtectedIpc); }, 15, "No Windows IPC file");
        foreach (var file in new[] { "identity.pk8", "profile.json", "ipc.json" })
            Check(!File.Exists(FileAt(file)), "An unprotected file was created");
        foreach (var name in new[] { "identity", "profile", "ipc" })
        {
            var content = File.ReadAllBytes(FileAt(name + ".dpapi")).AsSpan();
            Check(!content.IsEmpty && content.IndexOf(Encoding.UTF8.GetBytes(Id)) < 0 &&
                content.IndexOf("\"token\""u8) < 0 && !content.StartsWith("{"u8));
        }
        Check(Status().Id() == Id);
    }

    internal override void Stop()
    {
        try
        {
            if (Service != null && !Process.HasExited && File.Exists(ProtectedIpc))
            {
                Call("stop");
                Process.WaitForExit(3000);
            }
        }
        finally { base.Stop(); }
    }
}

internal static partial class Lab
{
    private static void WinePeer(Options options)
    {
        CheckMapping();
        Check(Env("WINEPREFIX") == "/work/test-prefix" && Env("AWA_PRIVATE_DISPLAY") == "/work");
        string exe = Env("AWA_WINDOWS_AGENT")!;
        Check(exe == "/win/agent/awaconnect.exe");
        if (Env("AWA_WINDOWS_DESKTOP") is { } desktop)
        {
            Check(desktop == "/win/AwaConnect.exe");
            WineWindow(exe, desktop);
        }
        using var c = new Cluster(20);
        using var echo = new Echo();
        using var udp = new Echo("udp");
        var windows = c.Add("Desktop", ["--udp-port", "36919"], exe, factory: (path, app, args) => new WineAgent(path, app, args));
        var linux = c.Add("Laptop", exe: Native);
        c.Trust(windows, linux);
        var status = windows.Status();
        Check(status.B("directIpv4"));
        Print(new { status = status["directIpv4"], ipv6 = status["directIpv6"], portable = status["portableUdp"] });
        foreach (var (a, b) in new[] { (windows, linux), (linux, windows) })
            foreach (var mode in new[] { "relay", "direct" })
            {
                using (var socket = Tcp(echo.Link(a, b, mode).Dest, RandomBytes(170103)))
                {
                    Check(a.Sessions.Any(s => s.S("path") == mode));
                    socket.Shutdown(SocketShutdown.Send);
                    Check(socket.Closed());
                }
                using (var socket = Udp(udp.Link(a, b, mode).Dest)) socket.RoundTrip(RandomBytes(1061));
                Oversized(a, b, mode);
                Console.WriteLine($"{a.Status().S("name")} {mode}: TCP, UDP and oversized packets passed");
            }
        Check(echo.Hits == 4);
        foreach (var (a, b) in new[] { (windows, linux), (linux, windows) })
        {
            foreach (var protocol in new[] { "tcp", "udp" })
            {
                int port = Port();
                using var app = new Echo(protocol, "127.0.0.2", port: port);
                var route = b.Run("publish", "--name", "SamePort", "--target", app.Address,
                    "--protocol", protocol, "--allow", a.Id, "--same-port");
                var offer = a.Discover(b).Single(v => v.S("mapping") == route.Id());
                Check(offer.I("preferredPort") == port);
                foreach (bool occupied in new[] { false, true })
                {
                    using var busy = occupied ? new Echo(protocol, port: port) : null;
                    var entry = a.Call("connect", new { code = offer.S("code") });
                    string destination = entry.A("addresses").Single().ToString();
                    Check((destination == Address(Host, port)) == !occupied);
                    using (var socket = Connect(destination, udp: protocol == "udp"))
                        socket.RoundTrip("same-port"u8);
                    Check(busy == null || busy.Hits == 0);
                    a.Call("remove", new { id = entry.Id() });
                }
                b.Call("remove", new { id = route.Id() });
            }
            Console.WriteLine($"{a.Status().S("name")} received TCP and UDP on matching and fallback ports");
        }
        using var active = Tcp(echo.Link(linux, windows).Dest);
        double start = Now;
        c.Admin("revoke", "--id", windows.Id);
        Until(() => windows.Status().S("phase") == "revoked", 5);
        Check(linux.Sessions.Length == 0 && active.Closed());
        Console.WriteLine($"Revocation {(Now - start) * 1000:F1} ms");
    }

    private static void WineWindow(string exe, string desktop)
    {
        using var center = new Cluster(60);
        using var echo = new Echo();
        using var scope = new Scope();
        using var peer = new WineAgent(center.FileAt("fresh"), exe, []);
        string ipc = peer.ProtectedIpc;
        (Child Ui, string Screen) Show()
        {
            var ui = scope.Own(WineAgent.Launch(center.FileAt("ui.log"), "wine", desktop, "--software", "--data", WineAgent.WinPath(peer.Home)));
            return (ui, Await(() => Window(ui), 20, "No Windows desktop window"));
        }
        var first = Show();
        scope.Defer(() =>
        {
            if (!File.Exists(ipc)) return;
            peer.Call("stop");
            Until(() => !File.Exists(ipc), message: "IPC survived desktop and agent shutdown");
        });
        Until(() => File.Exists(ipc), 15, "Packaged agent did not start");
        var initial = peer.Status();
        Check(initial.S("phase") == "unpaired" && initial["web"] == null);
        peer.Id = initial.Id();
        var generation = File.ReadAllBytes(ipc);
        var ticket = center.FileAt("desktop.invite");
        center.Admin("invite", "--out", ticket);
        peer.Run("join", "--file", ticket, "--fingerprint", center.Fingerprint);
        File.Delete(ticket);
        center.Approve(peer);
        var remote = center.Add("Publisher", exe: Native);
        center.Trust(peer, remote);
        var flows = DirectRelay.Select(mode => scope.Own(Tcp(echo.Link(peer, remote, mode).Dest))).ToArray();
        var sessions = peer.Sessions.Select(s => s.Id()).ToHashSet();
        Check(sessions.Count == 2);
        void Exchange()
        {
            foreach (var stream in flows) stream.RoundTrip(RandomBytes(7017));
            Check(File.ReadAllBytes(ipc).SequenceEqual(generation));
            Check(sessions.SetEquals(peer.Sessions.Select(s => s.Id())) && echo.Hits == 2);
        }
        var width = X("getwindowgeometry", "--shell", first.Screen).Split('\n').Single(l => l.StartsWith("WIDTH="));
        Click(first.Screen, int.Parse(width[6..]) - 32, 42);
        Done(first.Ui, 10);
        Exchange();
        var next = Show();
        Exchange();
        Run("/work/close", next.Screen);
        Done(next.Ui, 10);
        Exchange();
        Console.WriteLine("Packaged desktop closed twice, same agent, same direct and relay streams");
    }
}
