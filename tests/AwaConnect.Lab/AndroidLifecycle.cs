using System.Xml.Linq;

namespace AwaConnect.Lab;

internal static partial class AndroidLab
{
    private static bool UiClosed() => ProcessId() == null;
    private static void CloseUi()
    {
        int ui = Pid();
        Shell("input", "keyevent", "HOME");
        Private("kill", "-TERM", ui.ToString());
        Until(UiClosed);
    }
    private sealed record ServiceInfo(bool Running, bool Bound, bool Foreground);
    private static ServiceInfo ServiceState()
    {
        var state = Adb("shell", "dumpsys", "activity", "services", App);
        return new(state.Contains("startRequested=true"), state.Contains("ConnectionRecord{"), state.Contains("isForeground=true"));
    }
    private static bool Stopped() => NoIpc() && !ServiceState().Running;
    private static bool Denied() => Marker("foreground-denied");
    private static void VerifyDenial()
    {
        var events = Adb("logcat", "-b", "system", "-s", "ActivityManager:W", "-d");
        Check(events.Split('\n').Any(l => l.Contains("Service.startForeground() not allowed") && l.Contains(App)),
            "Expected OS evidence of foreground denial");
        Until(() => !ServiceState().Running);
        Pause(5);
        Check(UiClosed() && ServiceState() == new ServiceInfo(false, false, false) && Denied());
        Check(!Exits().Any(e => e.GetValueOrDefault("reason") is 4 or 5 or 6));
    }
    internal static void Restart(Options options)
    {
        Install(options.Next(), true);
        var phone = Launch();
        using var scope = new Scope();
        var (_, peer, echo) = Pair(scope, phone);
        var listeners = Listeners(scope, phone, peer, echo);
        var streams = listeners.Select(addr => scope.Own(Tcp(addr, "original"))).ToArray();
        static void VerifyPaths(Mobile device)
        {
            var sessions = device.Sessions;
            Check(sessions.Select(s => s.S("path")).Order().SequenceEqual(Modes),
                "Expected one direct and one relay stream. Received " + string.Join(", ",
                    sessions.Select(s => $"{s.Opt("protocol")}/{s.Opt("path")}/{s.Opt("carrier")}")));
        }
        VerifyPaths(phone);
        var old = peer.Sessions.Select(s => s.Id()).ToHashSet();
        Check(old.Count == 2);
        phone.Call("webEnable");
        CloseUi();
        Verify();
        Check(Pid(Service) == phone.AgentPid);
        double start = Now;
        Private("kill", "-KILL", phone.AgentPid.ToString());
        Check(streams.All(s => s.Closed()));
        Mobile? current = null;
        Until(() =>
        {
            if (Denied()) return true;
            var candidate = Current();
            if (candidate == null || candidate.AgentPid == phone.AgentPid || !candidate.Online()) return false;
            current = candidate;
            return true;
        }, 30, "No service restart with UI closed");
        bool automatic = current != null;
        if (current == null)
        {
            VerifyDenial();
            Console.WriteLine("Confirmed OS foreground denial, testing explicit relaunch");
            start = Now;
            current = Launch();
            Until(current.Online);
        }
        double online = Now - start;
        if (!automatic) CloseUi();
        Check(UiClosed() && !Denied() && current.Id == phone.Id);
        Check(current.Token != phone.Token && current.Status()["web"] == null);
        Check(phone.Error("status") == "auth_required", "Service accepted stale IPC token");
        Until(() =>
        {
            var entries = current.Status().A("accesses");
            return entries.Length == 2 && entries.All(a => !string.IsNullOrEmpty(a.Opt("bound")));
        });
        Check(current.Sessions.Length == 0 && echo.Hits == 2, "Unexpected replay");
        double fresh, drained;
        using (var direct = Tcp(listeners[0], "fresh direct"))
        using (var relay = Tcp(listeners[1], "fresh relay"))
        {
            fresh = Now - start;
            VerifyPaths(current);
            Until(() => !peer.Sessions.Any(s => old.Contains(s.Id())), 4, "Old streams still present");
            drained = Now - start;
            Check(peer.Sessions.Length == 2 && UiClosed());
        }
        Check(echo.Hits == 4);
        current.Call("stop");
        Until(NoIpc, 8);
        Pause(6);
        Check(NoIpc() && UiClosed() && Launch().Id == phone.Id);
        Stop();
        Pause(5);
        Check(UiClosed() && ProcessId(Service) == null);
        Print(new
        {
            automatic,
            onlineSeconds = Math.Round(online, 3),
            recoveredSeconds = Math.Round(fresh, 3),
            drainObservedSeconds = Math.Round(drained, 3),
            targetConnections = echo.Hits,
            sameIdentity = true,
            oldStreamsClosed = true,
            credentialsRotated = true,
            stillStopped = true
        });
    }
    internal static void Visibility(Options options)
    {
        Install(options.Next(), true);
        var phone = Launch();
        int ui = Pid(), agent = Pid(Service);
        void Observe(string stage, bool bound)
        {
            Pause(.6);
            var state = ServiceState();
            string oom = Probe("shell", "run-as", App, "cat", $"/proc/{agent}/oom_score_adj");
            Print(new { stage, state, adjustment = int.TryParse(oom, out int n) ? n : (int?)null });
            Check(state == new ServiceInfo(true, bound, true));
        }
        Observe("visible", true);
        Shortcut();
        Observe("after shortcut", true);
        Shell("input", "keyevent", "HOME");
        Until(() => !ServiceState().Bound, 5, "Binding retained while hidden");
        Observe("hidden", false);
        // Let the deferred UI trim run while the app has no visible activity.
        Pause(2);
        Check(Pid(Service) == agent && phone.Status().S("phase") == "unpaired");
        Open();
        Observe("visible again", true);
        Check(Pid() == ui && Pid(Service) == agent && phone.Status().S("phase") == "unpaired");
        phone.Call("stop");
        Until(Stopped, 8, "Could not stop with UI visible");
        Pause(4);
        Check(ui == Pid() && Stopped());
        Shell("input", "keyevent", "HOME");
        Pause(2);
        Open();
        Pause(2);
        Check(ui == Pid() && Stopped(), "A warm resume must not undo a manual stop");
        Stop();
        Console.WriteLine("Bound only while visible, explicit stop respected");
    }

    private static Dictionary<string, string[]>? Controls()
    {
        // Process only the test app's notification. Never persist UI XML.
        string raw = Probe("exec-out", "uiautomator", "dump", "/dev/tty");
        int from = raw.IndexOf("<?xml", StringComparison.Ordinal), end = raw.IndexOf("</hierarchy>", StringComparison.Ordinal);
        if (from < 0 || end < from) return null;
        var nodes = XDocument.Parse(raw[from..(end + "</hierarchy>".Length)]).Descendants("node").ToArray();
        static string Resource(XElement node) => node.Attribute("resource-id")?.Value ?? "";
        foreach (var row in nodes.Where(n => Resource(n).EndsWith(":id/expandableNotificationRow")))
        {
            var all = row.DescendantsAndSelf("node").ToArray();
            if (!all.Any(n => (string?)n.Attribute("text") == "AwaConnect")) continue;
            Dictionary<string, string[]> found = new() { ["visible"] = [] };
            foreach (var node in all)
            {
                string key = Resource(node).Split('/')[^1];
                string? text = (string?)node.Attribute("text");
                if (!(key == "text" && text == "设备服务运行中 · 点按管理连接" || key == "action0" && text == "停止服务" ||
                    key == "expand_button" && (string?)node.Attribute("content-desc") == "Expand")) continue;
                if (Regex.Matches((string?)node.Attribute("bounds") ?? "", @"-?\d+").Select(m => int.Parse(m.Value)).ToArray()
                    is [var left, var top, var right, var bottom] && left >= 0 && left < right && right <= 1080 && top >= 0 && top < bottom && bottom <= 2400)
                    found[key] = [((left + right) / 2).ToString(), ((top + bottom) / 2).ToString()];
            }
            return found;
        }
        return nodes.Any(n => Resource(n).EndsWith(":id/notification_stack_scroller")) ? [] : null;
    }
    private static void Shade()
    {
        Shell("cmd", "statusbar", "expand-notifications");
        Pause(.9);
    }
    private static void Tap(string key)
    {
        Shade();
        Until(() =>
        {
            var visible = Controls();
            if (visible == null || visible.Count == 0) { Shade(); return false; }
            if (visible.TryGetValue(key, out var pos))
            {
                Shell(["input", "tap", .. pos]);
                return true;
            }
            if (visible.TryGetValue("expand_button", out var expand))
            {
                Shell(["input", "tap", .. expand]);
                Pause(.65);
            }
            return false;
        }, 23, "Missing notification control " + key);
    }
    internal static void Notification(Options options)
    {
        Install(options.Next(), true);
        var phone = Launch();
        int original = Pid(Service);
        CloseUi();
        Tap("text");
        Until(() => !UiClosed() && ServiceState().Bound, 8, "Tap failed to restore UI");
        Check(Pid(Service) == original && phone.Status().Id() == phone.Id);
        Pause(1.8);
        CloseUi();
        Pause(1);
        Tap("action0");
        Until(Stopped, 8, "Notification failed to stop service");
        Shell("cmd", "statusbar", "collapse");
        Pause(5);
        Check(Stopped() && UiClosed());
        Stop();
        Console.WriteLine("Reopened UI from notification and stopped service without restarting");
        const string permission = "android.permission.POST_NOTIFICATIONS";
        Shell("pm", "revoke", App, permission);
        Shell("pm", "set-permission-flags", App, permission, "user-set");
        var resumed = Launch();
        Check(resumed.Id == phone.Id && ServiceState().Foreground);
        Check(Adb("shell", "dumpsys", "package", App).Contains(permission + ": granted=false"));
        Shell("input", "keyevent", "HOME");
        Pause(12);
        Shade();
        Until(() => Controls() is { Count: 0 }, 12, "No system shade or notification still present");
        Shell("cmd", "statusbar", "collapse");
        Check(ServiceState().Foreground && resumed.Status().S("phase") == "unpaired");
        resumed.Call("stop");
        Until(Stopped, 8);
        Stop();
        Console.WriteLine("Foreground service controllable with notification permission denied");
    }
}
