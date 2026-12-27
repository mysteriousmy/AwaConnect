using static AwaConnect.Lab.PrivateDisplay;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static int Pss(int pid) => int.Parse(File.ReadLines($"/proc/{pid}/smaps_rollup")
        .Single(l => l.StartsWith("Pss:", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);

    private static void Observe(PrivateDisplay display, Child ui, string screen, int duration, Action healthy, Action exchange)
    {
        Resize(screen, 942, 1010);
        Visible(() => display.Overview(true), 1, "overview after restart");
        double start = Now;
        int sample = 0;
        while (Now - start < duration)
        {
            var before = ProcessInfo(ui.Pid);
            double tick = Now, deadline = Math.Min(start + duration, tick + 60);
            bool active = sample % 2 == 0, changed = false;
            int writes = 0;
            var original = display.Pixels(184, 518, 878, 600);
            while (Now < deadline)
            {
                if (active) { exchange(); writes++; }
                Pause(Math.Min(2, deadline - Now));
                if (!changed) changed = !display.Pixels(184, 518, 878, 600).SequenceEqual(original);
            }
            double elapsed = Now - tick;
            var after = ProcessInfo(ui.Pid);
            Check(Window(ui) == screen && display.Overview(true), "Window or dashboard disappeared");
            if (active && elapsed >= 10) Check(changed, "Live graph stopped updating");
            healthy();
            after["sample"] = ++sample;
            after["elapsed"] = Math.Round(Now - start, 3);
            after["duration"] = Math.Round(elapsed, 3);
            after["active"] = active;
            after["writes"] = writes;
            after["graphChanged"] = changed;
            after["corePercent"] = Math.Round(100 * (after.D("cpuSeconds") - before.D("cpuSeconds")) / elapsed, 3);
            after["pssKiB"] = Pss(ui.Pid);
            Print(after);
        }
    }

    private static void DesktopPeer(Options options)
    {
        int idle = Math.Max(2, options.Int("--idle", 6)), duration = options.Int("--observe", 0);
        Check(duration is >= 0 and <= 86400);
        using var display = new PrivateDisplay();
        using var center = new Cluster(20);
        using var echo = new Echo();
        using var scope = new Scope();
        string data = center.FileAt(".local/state/awaconnect"), work = MakeDir(center.FileAt("launch directory"));
        using var peer = new Agent(data, Native);
        Dictionary<string, string?> env = new() { ["HOME"] = center.Folder, ["XDG_STATE_HOME"] = "" };
        (Child, string) Show(string cwd, params string[] args)
        {
            var child = scope.Own(new Child([display.App, .. args], center.FileAt("desktop.log"), cwd, env));
            return (child, Await(() => Window(child), 15, "No desktop window"));
        }
        void Close(Child child, string window)
        {
            Run(display.FileAt("close"), window);
            Done(child);
        }
        double start = Now;
        var (ui, screen) = Show(work);
        scope.Defer(() =>
        {
            if (!File.Exists(peer.IpcPath)) return;
            peer.Call("stop");
            Until(() => !File.Exists(peer.IpcPath), message: "IPC still present");
        });
        Until(() => File.Exists(peer.IpcPath) || File.Exists(Combine(work, "awaconnect/ipc.json")), 12, "Missing IPC");
        Check(!Directory.Exists(Combine(work, "awaconnect")), "Empty XDG_STATE_HOME chose startup directory");
        var state = peer.Status();
        Check(state.S("phase") == "unpaired" && state.A("sessions").Length == 0 && state["web"] == null);
        int agent = peer.Ipc.I("pid");
        Check(agent != ui.Pid);
        Run("test", $"/proc/{agent}/exe", "-ef", Native);
        double first = Now - start;
        peer.Id = state.Id();
        string ticket = center.FileAt("desktop.invite");
        center.Admin("invite", "--out", ticket);
        peer.Run("join", "--file", ticket, "--fingerprint", center.Fingerprint);
        File.Delete(ticket);
        center.Approve(peer);
        var provider = center.Add("办公室");
        center.Trust(peer, provider);
        var flows = TrafficPaths.Select(mode => scope.Own(Connect(echo.Link(peer, provider, mode).Dest, 6))).ToArray();
        void Exchange() { foreach (var conn in flows) conn.RoundTrip(RandomBytes(32768)); }
        Exchange();
        var expected = Applications(peer).ToDictionary(s => s.Id(), s => s.S("path"));
        Check(expected.Values.Order().SequenceEqual(TrafficPaths));
        void Healthy()
        {
            Check(peer.Ipc.I("pid") == agent);
            Exchange();
            var actual = Applications(peer);
            Check(actual.Length == expected.Count && actual.All(s => expected.GetValueOrDefault(s.Id()) == s.S("path")));
            Check(echo.Hits == 2);
        }
        foreach (var (width, height) in new[] { (390, 760), (825, 600), (1240, 824) })
        {
            X("windowsize", screen, width, height);
            Pause(.18);
            Check(Window(ui) == screen);
        }
        foreach (var y in new[] { 181, 237, 286, 339, 699, 132 })
        {
            X("mousemove", "--window", screen, 84, y, "click", 1);
            Pause(.13);
        }
        Pause(2.4);
        double before = ProcessInfo(ui.Pid).D("cpuSeconds"), tick = Now;
        Pause(idle);
        var after = ProcessInfo(ui.Pid);
        double cpu = Math.Round((after.D("cpuSeconds") - before) * 100 / (Now - tick), 2);
        Healthy();
        Close(ui, screen);
        Healthy();
        env["XDG_STATE_HOME"] = "ignored";
        var (ui2, screen2) = Show(center.Folder);
        Pause(1.4);
        Check(ui2.Pid != ui.Pid && !Directory.Exists(center.FileAt("ignored")), "Relative XDG_STATE_HOME was used");
        Healthy();
        if (duration > 0) Observe(display, ui2, screen2, duration, Healthy, Exchange);
        Close(ui2, screen2);
        Healthy();
        env["XDG_STATE_HOME"] = center.FileAt("unused");
        var (ui3, screen3) = Show(work, "--data=" + data, "--agent", Native);
        Pause(.8);
        Check(!Directory.Exists(center.FileAt("unused")), "Explicit profile was ignored");
        Close(ui3, screen3);
        Healthy();
        string[][] invalid = [["--data"],["--agent","--software"],["--data",data,"--data",work],
            ["--data=","--software"],["--agent",Native,"--agent",Native]];
        foreach (var args in invalid)
        {
            var result = Command([display.App, .. args], timeout: 5, ok: false, cwd: work, env: env);
            Check(result.Code == 2 && result.Error.Contains("--data"));
        }
        Check(!Directory.Exists(center.FileAt("unused")));
        Healthy();
        Print(new
        {
            sessions = expected.Count,
            sameAgent = true,
            targets = echo.Hits,
            agentsReadyMs = Math.Round(first * 1000, 2),
            idleSeconds = idle,
            uiCpuPercentOfCore = cpu,
            uiRssKiB = after.I("rssKiB"),
            agentRssKiB = ProcessInfo(agent).I("rssKiB")
        });
    }
}
