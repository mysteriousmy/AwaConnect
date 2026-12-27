namespace AwaConnect.Lab;

internal static partial class AndroidLab
{
    private static void Install(string apk, bool clean = false)
    {
        Verify();
        Check(apk is "/apk/new.apk" or "/apk/normal.apk" or "/apk/legacy.apk");
        if (clean && Shell("pm", "list", "packages", App) == "package:" + App)
            Check(Adb("uninstall", App).Contains("Success"));
        Check(Adb("install", "-g", "-r", apk).Contains("Success"));
    }
    private static void Open() => Check(Shell("am", "start", "-W", "-n", Activity).Contains("Status: ok"));
    private static Mobile? Current()
    {
        try { return new Mobile(); }
        catch (Exception ex) when (ex is LabError or JsonException or IOException) { return null; }
    }
    private static Mobile Launch()
    {
        Open();
        try { return Await(Current, 15, "Agent did not open emulator profile"); }
        catch (LabError)
        {
            string[] entries = Probe("shell", "-T", "run-as", App, "ls", "-a", State).Split('\n');
            Print(new
            {
                hasProfile = entries.Contains("profile.json"),
                ipc = entries.Contains("ipc.json"),
                socket = entries.Contains("control.sock"),
                oldKey = entries.Contains("identity.pk8"),
                processes = Health()
            });
            throw;
        }
    }
    private static void Stop()
    {
        Shell("am", "force-stop", App);
        Until(() => ProcessId(Service) == null);
    }
    private static bool Marker(string name) => Private("ls", "-a", "no_backup").Split('\n').Contains(name);
    private static bool LegacyKey() => Private("ls", "-a", State).Split('\n').Contains("identity.pk8");
    private static bool NoIpc()
    {
        var entries = Private("ls", "-a", State).Split('\n');
        return !entries.Contains("ipc.json") && !entries.Contains("control.sock");
    }
    private static void ExpectClosed()
    {
        Open();
        Until(() => Marker("identity-unavailable"), 12, "Missing key failure marker");
        Check(NoIpc());
    }
    private static void Write(string name, byte[] bytes)
    {
        Check(name is "profile.json" or "identity.pk8");
        Command([.. AdbStart, "shell", "-T", "run-as", App, $"sh -c 'umask 077; cat > {State}/{name}'"], binary: bytes);
    }
    internal static void Keystore(Options options)
    {
        string apk = options.Next();
        string? old = options.Get("--legacy");
        Link();
        Install(apk, true);
        var device = Launch();
        Check(device.Status().S("phase") == "unpaired" && !LegacyKey());
        Stop();
        Check(Launch().Id == device.Id && !LegacyKey());
        Stop();
        Console.WriteLine("Key persisted through restart without a key file");
        // Only the fresh unpaired profile is copied, never its private key.
        byte[] ReadProfile() => Command([.. AdbStart, "shell", "-T", "run-as", App, "cat", State + "/profile.json"]).Bytes;
        byte[] profile = ReadProfile();
        Check(JsonNode.Parse(profile)!["center"] == null);
        Install(apk, true);
        Private("mkdir", "-m", "700", "-p", State);
        Write("profile.json", profile);
        Check(profile.SequenceEqual(ReadProfile()));
        ExpectClosed();
        Pause(.4);
        Check(profile.SequenceEqual(ReadProfile()) && !LegacyKey());
        Console.WriteLine("Restoring an incomplete profile does not replace its identity");
        if (old != null) Upgrade(old, apk);
        Install(apk, true);
        Check(Launch().Status().S("phase") == "unpaired");
    }
    private static void Upgrade(string old, string apk)
    {
        Link();
        Install(old, true);
        var phone = Launch();
        Check(LegacyKey());
        using var scope = new Scope();
        var (_, peer, echo) = Pair(scope, phone);
        Stop();
        const string saved = "no_backup/test-import", key = State + "/identity.pk8";
        Private("mv", key, saved);
        Write("identity.pk8", "invalid"u8.ToArray());
        Install(apk);
        ExpectClosed();
        Check(Private("cat", key) == "invalid");
        Stop();
        Private("cp", saved, key);
        Private("chmod", "600", key);
        for (int i = 0; i < 3; i++)
        {
            var updated = Launch();
            Check(updated.Id == phone.Id && !LegacyKey() && !Marker("identity-unavailable"));
            Until(updated.Online, 15);
            Link();
            foreach (var mode in Modes)
            {
                using (var row = new Scope())
                {
                    string dest = Forward(row, echo.Link(updated, peer, mode).Dest);
                    using var client = Connect(dest, 10);
                    client.RoundTrip(RandomBytes(8192));
                    Check(updated.Sessions.Single().S("path") == mode);
                }
                Until(() => updated.Sessions.Length == 0);
            }
            Stop();
            if (i == 0) Private("mv", saved, key);
        }
        Check(echo.Hits == 6);
        Console.WriteLine("Interrupted migration retained identity, trust, QUIC and relay");
    }
    internal static void Package(Options options)
    {
        Link();
        Install(options.Next(), true);
        var result = Probe("shell", "run-as", App, "id", "2>&1");
        Check(!result.Contains("uid=") && result.Contains("not debuggable"));
        Open();
        Until(() => ProcessId(Service) != null);
        int ui = Pid(), agent = Pid(Service);
        Check(ui != agent);
        for (int i = 0; i < 5; i++)
        {
            Shortcut();
            Check(ui == Pid() && agent == Pid(Service));
        }
        Pause(1);
        Check(ui == Pid() && agent == Pid(Service));
        Console.WriteLine("Normal APK denied run-as, UI and service PIDs survived 15 launches");
    }
}
