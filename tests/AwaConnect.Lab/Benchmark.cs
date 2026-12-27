using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static readonly Lazy<double> ClockTicks = new(() => double.Parse(Run("getconf", "CLK_TCK")));
    private static JsonObject ProcessInfo(int pid)
    {
        string path = "/proc/" + pid;
        if (!Directory.Exists(path)) return [];
        var fields = File.ReadAllLines(Combine(path, "status")).Select(line => line.Split(':', 2))
            .Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim());
        var stats = Read(Combine(path, "stat")).Split(") ", 2)[1].Split(' ');
        return Fields(new
        {
            rssKiB = int.Parse(fields["VmRSS"].Split(' ')[0]),
            peakKiB = int.Parse(fields["VmHWM"].Split(' ')[0]),
            threads = int.Parse(fields["Threads"]),
            fds = Directory.GetFileSystemEntries(Combine(path, "fd")).Length,
            cpuSeconds = Math.Round((long.Parse(stats[11]) + long.Parse(stats[12])) / ClockTicks.Value, 3)
        });
    }

    private static JsonObject Resources(Cluster c) => new()
    {
        ["server"] = ProcessInfo(c.Server!.Pid),
        ["desktop"] = ProcessInfo(c.Agents[0].Process.Id),
        ["router"] = ProcessInfo(c.Agents[1].Process.Id)
    };

    private static double? Percentile(IEnumerable<double> values, double percentile)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? null : Math.Round(sorted[(int)Math.Ceiling(percentile * sorted.Length / 100) - 1], 3);
    }

    private static JsonObject FirstResponse(string dest, int n, int length = 128, double? startup = null)
    {
        Check(startup == null || n == 1);
        List<double> times = [];
        double? first = null, fromStart = null;
        for (int i = 0; i < n; i++)
        {
            byte[] bytes = RandomBytes(length);
            try
            {
                double start = Now;
                using var socket = Connect(dest);
                socket.NoDelay = true;
                socket.RoundTrip(bytes);
                double arrived = Now;
                socket.Shutdown(SocketShutdown.Send);
                Check(socket.ReadBytes(1).Length == 0, "Unexpected trailing bytes");
                times.Add((arrived - start) * 1000);
                if (i == 0) first = Math.Round(times[^1], 3);
                if (startup != null) fromStart = Math.Round((arrived - startup.Value) * 1000, 3);
            }
            // Count availability failures only. Corruption always aborts.
            catch (Exception e) when (e is SocketException or EndOfStreamException) { }
        }
        var result = Fields(new
        {
            attempts = n,
            successes = times.Count,
            errors = n - times.Count,
            firstMs = first,
            p50Ms = Percentile(times, 50),
            p95Ms = Percentile(times, 95),
            p99Ms = Percentile(times, 99),
            maxMs = Percentile(times, 100)
        });
        if (startup != null) result["fromStartupMs"] = fromStart;
        return result;
    }

    private static JsonObject Throughput(string dest, int mib)
    {
        byte[] block = RandomBytes(1024 * 1024);
        long bytes = (long)mib * block.Length;
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < mib; i++)
        {
            WriteInt64BigEndian(block, i);
            expected.AppendData(block);
        }
        using var sock = Connect(dest, 12);
        sock.RoundTrip("warm"u8);
        using var actual = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[256 * 1024];
        long received = 0;
        double start = Now;
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < mib; i++)
            {
                WriteInt64BigEndian(block, i);
                sock.SendAll(block);
            }
            sock.Shutdown(SocketShutdown.Send);
        });
        int count;
        while ((count = sock.Receive(buffer)) > 0)
        {
            received += count;
            actual.AppendData(buffer, 0, count);
        }
        double elapsed = Now - start;
        writer.GetAwaiter().GetResult();
        Check(received == bytes && actual.GetHashAndReset().SequenceEqual(expected.GetHashAndReset()), "Transfer corrupted");
        return Fields(new
        {
            MiB = mib,
            goodputMbps = Math.Round(bytes * 8 / elapsed / 1e6, 2),
            seconds = Math.Round(elapsed, 3),
            sha256Verified = true
        });
    }
    internal static void Print(object obj) => Console.WriteLine(JsonSerializer.Serialize(obj));
    private static double D(this JsonNode? node, string key) => node.At(key).GetValue<double>();
    private static void Benchmark(Options options)
    {
        int count = options.Int("--count", 100), mib = options.Int("--mib", 64);
        Check(count is >= 1 and <= 10000 && mib is >= 1 and <= 1024);
        Print(new
        {
            system = Run("uname", "-s"),
            version = Run("uname", "-r"),
            arch = Run("uname", "-m"),
            cpu = Environment.ProcessorCount,
            native = GetFileName(Native),
            rust = GetFileName(Rust),
            network = "loopback"
        });
        using var c = new Cluster(lease: 120);
        using var echo = new Echo();
        var (a, b) = c.Pair();
        foreach (var path in new[] { "plain", "direct", "relay" })
        {
            var dest = path == "plain" ? echo.Address : echo.Link(a, b, path).Dest;
            var before = Resources(c);
            var latency = FirstResponse(dest, count);
            var bulk = Throughput(dest, mib);
            Idle(a, b);
            var counters = a.Status().At("totals");
            Check(path == "plain" || counters.L(path) == count + 1);
            Print(new { path, latency, bulk, counters, before, after = Resources(c) });
            Check(latency.I("errors") == 0);
        }
    }
}
