using Microsoft.Win32.SafeHandles;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private const string CenterIp = "203.0.113.1";
    private const int CloneNewNet = 0x40000000;
    [LibraryImport("libc", EntryPoint = "setns", SetLastError = true)]
    private static partial int SetNetwork(SafeFileHandle fd, int type);
    [LibraryImport("libc", EntryPoint = "unshare", SetLastError = true)]
    private static partial int Unshare(int type);

    private static void OnlyLoopback()
    {
        var names = File.ReadLines("/proc/thread-self/net/dev").Skip(2).Select(s => s.Split(':')[0].Trim());
        Check(names.SequenceEqual(["lo"]), "This lab requires an isolated loopback network");
    }

    internal static void CheckMapping()
    {
        var mapping = Read("/proc/self/uid_map").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Check(Euid() == 0 && mapping.Length >= 3 && mapping[0] == "0" && mapping[1] != "0",
            "Run in a fresh network and user namespace as an ordinary user");
        OnlyLoopback();
    }

    [ThreadStatic] private static bool privateNetwork;
    private static void Isolated()
    {
        CheckMapping();
        NewNetwork();
    }

    private static void NewNetwork()
    {
        Check(Euid() == 0 && (privateNetwork || Read("/proc/self/uid_map").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1] != "0"));
        Check(Unshare(CloneNewNet) == 0, "Could not create private network");
        privateNetwork = true;
        Ip(0, "link", "set", "lo", "up");
        Ip(0, "addr", "add", CenterIp + "/32", "dev", "lo");
        File.WriteAllText("/proc/sys/net/ipv4/ip_forward", "1\n");
    }

    // Network namespaces are thread-local. Never cross an await inside this scope.
    private static IDisposable Inside(int pid)
    {
        Check(privateNetwork);
        if (pid == 0) return new Finally(() => { });
        int owner = Environment.CurrentManagedThreadId;
        var original = File.OpenHandle("/proc/thread-self/ns/net");
        try
        {
            using var target = File.OpenHandle($"/proc/{pid}/ns/net");
            Check(SetNetwork(target, CloneNewNet) == 0);
        }
        catch { original.Dispose(); throw; }
        return new Finally(() =>
        {
            using (original)
                Check(owner == Environment.CurrentManagedThreadId && SetNetwork(original, CloneNewNet) == 0);
        });
    }

    private static int Machine(Scope scope)
    {
        Check(privateNetwork);
        var here = new FileInfo("/proc/thread-self/ns/net").LinkTarget;
        var child = scope.Own(new Child(["unshare", "--net", "sleep", "infinity"]));
        Until(() =>
        {
            child.Alive();
            return new FileInfo($"/proc/{child.Pid}/ns/net").LinkTarget is { } there && there != here;
        });
        Ip(child.Pid, "link", "set", "lo", "up");
        return child.Pid;
    }

    private static Result InNet(int pid, string[] command, string? script = null, bool ok = true)
    {
        Check(privateNetwork);
        return Command(pid == 0 ? command : ["nsenter", "-n", "-t", pid.ToString(), .. command], script, ok: ok);
    }
    private static void Ip(int pid, params string[] args) => InNet(pid, ["ip", .. args]);
    private static void Bind(int pid, string name, string ip)
    {
        Ip(pid, "addr", "add", ip + "/24", "dev", name);
        Ip(pid, "link", "set", name, "up");
    }
    private static void Nft(int pid, string rules) => InNet(pid, ["nft", "-f", "-"], rules.TrimEnd() + "\n");
    private static IDisposable Filter(string name, string rule, int pid = 0)
    {
        Nft(pid, $"table inet {name} {{ chain output {{ type filter hook output priority 0; policy accept; {rule}; }}; }}");
        return new Finally(() => InNet(pid, ["nft", "delete", "table", "inet", name]));
    }
    private static IDisposable Blackout() => Filter("silence", "meta l4proto udp drop");
}
