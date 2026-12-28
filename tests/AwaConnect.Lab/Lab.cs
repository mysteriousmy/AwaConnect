global using System.Diagnostics;
global using System.Diagnostics.CodeAnalysis;
global using System.Globalization;
global using System.Net;
global using System.Net.Sockets;
global using System.Runtime.CompilerServices;
global using System.Runtime.InteropServices;
global using System.Security.Cryptography;
global using System.Text;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Text.RegularExpressions;
global using static System.IO.Path;
global using static AwaConnect.Lab.Lab;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static readonly Dictionary<string, Action<Options>> Suites = new(StringComparer.Ordinal)
    {
        ["carriers"] = Carriers,
        ["quickstart"] = Quickstart,
        ["openwrt"] = RouterVm.Verify,
        ["quic_probe"] = QuicProbe,
        ["roundtrip"] = Deployment.Roundtrip,
        ["upgrade"] = Deployment.Upgrade,
        ["android_sandbox"] = AndroidLab.Sandbox,
        ["android_peer"] = AndroidLab.Peer,
        ["android_package"] = AndroidLab.Package,
        ["android_restart"] = AndroidLab.Restart,
        ["android_network"] = AndroidLab.Network,
        ["android_visibility"] = AndroidLab.Visibility,
        ["android_notification"] = AndroidLab.Notification,
        ["android_keystore"] = AndroidLab.Keystore,
        ["wine_peer"] = WinePeer,
        ["render"] = Render,
        ["titlebar"] = Titlebar,
        ["desktop_peer"] = DesktopPeer,
        ["demo_http"] = DemoHttp,
        ["database_ready"] = DatabaseReady,
        ["demo"] = Demo,
        ["ui_fixture"] = UiFixture,
        ["udp_quality"] = UdpQuality,
        ["stream_quality"] = StreamQuality,
        ["session_recovery"] = SessionRecovery,
        ["relay_catalog"] = RelayCatalog,
        ["competing"] = Competing,
        ["gigabit"] = Gigabit,
        ["latency"] = Latency,
        ["soak"] = Soak,
        ["gateway"] = GatewayTest,
        ["dualstack"] = DualStack,
        ["outage"] = Outage,
        ["no_udp"] = NoUdp,
        ["overlap"] = Overlap,
        ["handshake"] = Handshake,
        ["retry"] = Backoff,
        ["continuity"] = Continuity,
        ["churn"] = Churn,
        ["restarts"] = Restarts,
        ["topology"] = Topology,
        ["traversal"] = Traversal,
        ["traversal_stats"] = TraversalStats,
        ["mapping_replay"] = MappingReplay.Run,
        ["pair_traversal"] = PairTraversal,
        ["test_control"] = ControlChecks,
        ["test_lifecycle"] = Lifecycle,
        ["test_network"] = NetworkChecks,
        ["benchmark"] = Benchmark,
        ["test_relocation"] = Relocation,
        ["test_backup"] = Backup,
        ["test_recovery"] = Recovery,
        ["test_routes"] = Routes,
        ["test_ports"] = Ports,
        ["test_attempts"] = Attempts,
        ["test_preflight"] = Preflight,
        ["test_limits"] = Limits,
        ["test_prefix"] = Prefix,
        ["test_paths"] = Paths,
        ["test_presence"] = Presence,
        ["test_conflict"] = Conflict,
        ["test_personal"] = Personal,
        ["personal_outage"] = PersonalOutage,
        ["test_transport"] = Transport,
        ["household"] = Household,
        ["mesh"] = Mesh,
        ["virtual_links"] = VirtualLinks,
        ["withdrawal"] = _ => { Isolated(); IndependentWithdrawal(); },
        ["assistant_node"] = AssistantNode,
        ["ipv4_discovery"] = Ipv4Discovery,
        ["rediscovery"] = Rediscovery,
        ["connection_health"] = ConnectionHealth,
        ["peer_updates"] = PeerUpdates,
        ["console"] = ConsoleChecks,
    };

    private static string? filter;
    private static int selected;
    public static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args[0] is "--help" or "--list")
        {
            foreach (var name in Suites.Keys.Order(StringComparer.Ordinal)) Console.WriteLine(name);
            return 0;
        }
        if (!Suites.TryGetValue(args[0], out var suite))
        {
            Console.Error.WriteLine("Unknown lab. Run scripts/lab --list");
            return 2;
        }
        try
        {
            var options = new Options(args[1..]);
            if (args[0].StartsWith("test_", StringComparison.Ordinal) || args[0] == "ipv4_discovery") filter = options.Get("--case");
            suite(options);
            Check(filter == null || selected != 0, "Unknown test case");
            options.End();
            return 0;
        }
        catch (Exception e)
        {
            // Never print child output, CLI arguments, or test credentials.
            Console.Error.WriteLine($"{args[0]} failed: {(e is LabError ? e.Message : e.GetType().Name)}");
            Console.Error.WriteLine(e.StackTrace);
            if (e is AggregateException group)
                foreach (var error in group.Flatten().InnerExceptions)
                    Console.Error.WriteLine(error is LabError ? error.Message : error.GetType().Name);
            return 1;
        }
    }

    internal const string Host = "127.0.0.1";
    internal static string? Env(string key) => Environment.GetEnvironmentVariable(key);
    internal static readonly string Root = Env("AWA_LAB_ROOT") ?? Directory.GetCurrentDirectory();
    internal static readonly string Native = Env("AWA_AGENT") ?? Combine(Root, "artifacts/linux-x64/agent/awaconnect");
    internal static readonly string Rust = Env("AWA_RUST_AGENT") ?? Combine(Root, "target/release/awaconnect");
    internal static readonly string[] ServerCommand = Env("AWA_SERVER_EXE") is { } exe
        ? [exe] : [Env("DOTNET_HOST_PATH") ?? "dotnet", Env("AWA_SERVER") ??
            Combine(Root, "src/Server/bin/Release/net11.0/awaconnect-server.dll")];
    internal static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    internal static long Epoch => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static void Pause(double seconds) => Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0, seconds)));
    internal static byte[] RandomBytes(int size) => RandomNumberGenerator.GetBytes(size);
    internal static string MakeDir(string path) => Directory.CreateDirectory(path).FullName;
    internal static string Read(string path) => File.ReadAllText(path);
    internal static JsonNode Parse(string text) => JsonNode.Parse(text) ?? throw new LabError("Expected JSON");
    internal static JsonNode ReadJson(string path) => Parse(Read(path));
    internal static JsonObject Fields(object? values) => values == null ? [] : JsonSerializer.SerializeToNode(values)!.AsObject();
    internal static string Input(string op, object? fields)
    {
        var body = Fields(fields);
        body.Add("op", op);
        return body.ToJsonString();
    }

    internal static void Check([DoesNotReturnIf(false)] bool ok, string? reason = null,
        [CallerArgumentExpression(nameof(ok))] string? condition = null)
    {
        if (!ok) throw new LabError(reason ?? condition ?? "Check failed");
    }

    internal static void Until(Func<bool> predicate, double timeout = 7, string? message = null,
        [CallerArgumentExpression(nameof(predicate))] string? condition = null)
    {
        var end = Now + timeout;
        do
        {
            if (predicate()) return;
            Pause(.025);
        } while (Now < end);
        throw new LabError(message ?? $"Timed out waiting for {condition}");
    }

    internal static T Await<T>(Func<T?> next, double timeout = 7, string? message = null) where T : class
    {
        T? value = null;
        Until(() => (value = next()) != null, timeout, message ?? "Expected a result before timeout");
        return value!;
    }

    internal static void Case(string title, Action body)
    {
        if (filter != null && !title.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
        selected++;
        double start = Now;
        Console.WriteLine($"Testing {title}");
        body();
        Console.WriteLine($"Passed {title} ({Now - start:F2}s)");
    }
}

internal sealed class LabError(string message) : Exception(message);

internal sealed class Options(string[] args)
{
    private readonly List<string> values = [.. args];
    internal bool Flag(string name) => values.Remove(name);
    internal string? Get(string key, string? fallback = null)
    {
        int i = values.IndexOf(key);
        if (i < 0) return fallback;
        Check(i + 1 < values.Count, "Missing value for " + key);
        string value = values[i + 1];
        values.RemoveRange(i, 2);
        return value;
    }
    internal string Required(string key) => Get(key) ?? throw new LabError("Missing " + key);
    internal int Int(string key, int fallback) => int.Parse(Get(key, fallback.ToString())!);
    internal double Number(string key, double fallback) => double.Parse(Get(key, fallback.ToString())!);
    internal string Next()
    {
        Check(values.Count > 0, "Missing positional argument");
        var value = values[0];
        values.RemoveAt(0);
        return value;
    }
    internal int Count => values.Count;
    internal void End() => Check(values.Count == 0, "Unexpected argument");
}

internal static class Nodes
{
    internal static JsonNode At(this JsonNode? obj, string name) => obj?[name] ?? throw new LabError("Missing field " + name);
    internal static string S(this JsonNode? obj, string name) => obj.At(name).GetValue<string>();
    internal static string? Opt(this JsonNode? obj, string name) => obj?[name]?.GetValue<string>();
    internal static int I(this JsonNode? obj, string name) => obj.At(name).GetValue<int>();
    internal static long L(this JsonNode? obj, string name) => obj.At(name).GetValue<long>();
    internal static bool B(this JsonNode? obj, string name) => obj.At(name).GetValue<bool>();
    internal static bool On(this JsonNode? obj, string name) => obj?[name]?.GetValue<bool>() == true;
    internal static bool Has(this JsonNode? obj, string name) => obj?.AsObject().ContainsKey(name) == true;
    internal static JsonNode[] A(this JsonNode? obj, string name) => [.. obj.At(name).AsArray().Select(n => n!)];
    internal static bool Same(this JsonNode? obj, object? values) => JsonNode.DeepEquals(obj, JsonSerializer.SerializeToNode(values));
    internal static string Id(this JsonNode? obj) => obj.S("id");
}

internal sealed class Scope : IDisposable
{
    private readonly Stack<Action> cleanup = [];
    internal T Own<T>(T item) where T : IDisposable
    {
        cleanup.Push(item.Dispose);
        return item;
    }
    internal void Defer(Action action) => cleanup.Push(action);
    public void Dispose()
    {
        List<Exception> failures = [];
        while (cleanup.TryPop(out var action))
            try { action(); } catch (Exception e) { failures.Add(e); }
        if (failures.Count != 0) throw new AggregateException(failures);
    }
}

internal sealed class Finally(Action cleanup) : IDisposable
{
    private Action? action = cleanup;
    public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
}

internal sealed class Temp : IDisposable
{
    internal string Folder { get; } = Directory.CreateTempSubdirectory("awa-lab-").FullName;
    internal string In(string file) => Combine(Folder, file);
    public void Dispose()
    {
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }
}
