namespace AwaConnect.Lab;

internal static partial class AndroidLab
{
    private static void Airplane(Action offline)
    {
        Verify();
        Check(Routed());
        try
        {
            Shell("cmd", "connectivity", "airplane-mode", "enable");
            Shell("svc", "wifi", "disable");
            Until(() => !Routed(), 8, "Gateway remained available");
            offline();
        }
        finally
        {
            Shell("cmd", "connectivity", "airplane-mode", "disable");
            Shell("svc", "wifi", "enable");
        }
    }
    private static void RestoreRoute()
    {
        double deadline = Now + 8;
        while (!Routed() && Now < deadline) Pause(.10);
        Link();
    }
    private static double Idle()
    {
        Verify();
        double start;
        try
        {
            Shell("dumpsys", "battery", "unplug");
            Shell("input", "keyevent", "KEYCODE_SLEEP");
            Shell("dumpsys", "deviceidle", "force-idle");
            static bool Deep() => Shell("cmd", "deviceidle", "get", "deep") == "IDLE";
            Until(Deep);
            // Longer than a lease, without any test polling or app interaction.
            Pause(42);
            Check(Deep());
        }
        finally
        {
            start = Now;
            Shell("dumpsys", "deviceidle", "unforce");
            Shell("dumpsys", "battery", "reset");
            Shell("input", "keyevent", "KEYCODE_WAKEUP");
            Shell("wm", "dismiss-keyguard");
        }
        return start;
    }
    private static bool Survived(Socket client)
    {
        client.Timeout(3);
        try { client.RoundTrip(RandomBytes(193)); return true; }
        catch (Exception ex) when (ex is SocketException or EndOfStreamException) { return false; }
    }
    private static void Recover(string mode, Mobile phone, Agent peer, Echo echo, string[] listeners)
    {
        Until(() => phone.Sessions.Length == 0 && peer.Sessions.Length == 0, 35);
        long before = echo.Hits;
        using var row = new Scope();
        var clients = listeners.Select(addr => row.Own(Tcp(addr, RandomBytes(90)))).ToArray();
        var original = peer.Sessions.ToDictionary(s => s.Id(), s => s.S("path"));
        Check(original.Values.Order().SequenceEqual(Modes) && echo.Hits == before + 2);
        double start = 0;
        if (mode == "idle") start = Idle();
        else Airplane(() =>
        {
            double offline = Now;
            Until(() => !phone.Online(), 10);
            Check(listeners.All(Rejected));
            Pause(12 - (Now - offline));
            Check(!Routed() && !phone.Online());
            start = Now;
        });
        RestoreRoute();
        double route = Now;
        Until(() => phone.Online() && peer.Status().A("devices").Single(s => s.Id() == phone.Id).B("online"),
            35, "No control traffic after route restoration");
        double ready = Now;
        var status = phone.Status();
        Check(Pid(Service) == phone.AgentPid && UiClosed());
        Check(status.A("accesses").Select(a => a.S("bound")).Order().SequenceEqual(["127.0.0.1:24021", "127.0.0.1:24022"]));
        Check(echo.Hits == before + 2, "Automatic replay during recovery");
        using var direct = Tcp(listeners[0], RandomBytes(123));
        using var relay = Tcp(listeners[1], RandomBytes(543));
        double reply = Now;
        var fresh = peer.Sessions.Where(s => !original.ContainsKey(s.Id())).Select(s => s.S("path"));
        Check(fresh.Order().SequenceEqual(Modes) && echo.Hits == before + 4);
        var continued = clients.Select(Survived).ToArray();
        var live = peer.Sessions.Select(s => s.Id()).ToHashSet();
        for (int i = 0; i < Modes.Length; i++)
            if (continued[i]) Check(original.Any(kv => live.Contains(kv.Key) && kv.Value == Modes[i]));
        Check(UiClosed());
        static double Ms(double seconds) => Math.Round(1000 * seconds, 1);
        Print(new
        {
            mode,
            routeMs = Ms(route - start),
            fromRouteToOnlineMs = Ms(ready - route),
            fromRouteToBothMs = Ms(reply - route),
            totalMs = Ms(reply - start),
            oldDirect = continued[0],
            oldRelay = continued[1],
            firstPair = true,
            networkHints = status.A("events").Count(e => e.S("code") == "network_available")
        });
        if (mode == "airplane") Check(reply - route <= 5, "Recovery took over five seconds after the gateway returned");
    }

    internal static void Network(Options options)
    {
        int rounds = options.Int("--rounds", 2);
        Check(rounds is >= 1 and <= 10);
        Install(options.Next(), true);
        var phone = Launch();
        using var scope = new Scope();
        var (center, peer, echo) = Pair(scope, phone, true);
        var listeners = Listeners(scope, phone, peer, echo);
        CloseUi();
        Recover("idle", phone, peer, echo, listeners);
        for (int i = 0; i < rounds; i++) Recover("airplane", phone, peer, echo, listeners);
        using var direct = Tcp(listeners[0]);
        using var relay = Tcp(listeners[1]);
        long hits = echo.Hits;
        Airplane(() =>
        {
            center.Admin("revoke", "--id", phone.Id);
            Until(() => peer.Sessions.Length == 0);
        });
        RestoreRoute();
        Until(() => phone.Status().S("phase") == "revoked", 35);
        Check(direct.Closed() && relay.Closed() && phone.Sessions.Length == 0);
        Check(listeners.All(Rejected) && echo.Hits == hits && UiClosed());
        Console.WriteLine("Revoked while offline, both new flows denied on return, no replay");
        Stop();
    }
}
