namespace AwaConnect.Lab;

// Emit only counts, numeric OS metrics and fixed tags. Never persist arbitrary
// logcat data, Intent extras, shell command lines or the original service dump.
internal static partial class AndroidLab
{
    private static Dictionary<string, int> Memory()
    {
        Dictionary<string, int> values = [];
        var guest = Probe("shell", "cat", "/proc/meminfo");
        foreach (Match m in Regex.Matches(guest, @"(?m)^(MemTotal|MemAvailable|SwapTotal|SwapFree):\s+(\d+) kB"))
            values[m.Groups[1].Value] = int.Parse(m.Groups[2].Value);
        foreach (var suffix in new[] { "", Service })
        {
            if (ProcessId(suffix) is not { } pid) continue;
            var sample = Probe("shell", "dumpsys", "meminfo", pid.ToString());
            foreach (Match m in Regex.Matches(sample, @"TOTAL (PSS|RSS):\s+(\d+)"))
                values[(suffix == "" ? "ui" : "agent") + m.Groups[1].Value] = int.Parse(m.Groups[2].Value);
        }
        return values;
    }
    private static Dictionary<string, int>[] Exits()
    {
        var history = Probe("shell", "dumpsys", "activity", "exit-info", App);
        return [..history.Split("ApplicationExitInfo").Skip(1).Where(row=>row.Contains("reason=")).Take(6).Select(row=>
        {
            Dictionary<string,int> values=[];
            foreach(Match m in Regex.Matches(row,@"\b(pid|reason|subreason|status|importance|pss|rss)=(-?\d+)"))
                if(int.TryParse(m.Groups[2].Value,out int number))values[m.Groups[1].Value]=number;
            return values;
        })];
    }
    private static object Health()
    {
        var details = Probe("shell", "dumpsys", "package", App);
        string[] categories = ["permission","app op","package replaced","user request","stop app","force-stop",
            "force stopping","force stop","low memory","cached","crash","anr","signal","excessive","background check",
            "freezer","uninstall","package changed","fgs","foreground service","disabled","killed","kill uid","isolated","idle","dependency","removed"];
        var events = Probe("logcat", "-d", "-v", "tag", "-b", "events", "-b", "system", "-s",
            "am_kill", "am_proc_died", "am_crash", "am_anr", "ActivityManager:I");
        List<object> related = [];
        foreach (var row in events.ToLowerInvariant().Split('\n').Where(l => l.Contains(App)))
        {
            var label = Regex.Match(row, @"am_(?:kill|proc_died|crash|anr)|killing|force stopping|has died");
            if (!label.Success) continue;
            var id = Regex.Match(row, @"(?:\[\d+,|killing |\(pid )(\d+)\b");
            related.Add(new
            {
                label = label.Value,
                pid = int.TryParse(id.Groups[1].Value, out var value) ? value : (int?)null,
                tags = categories.Where(row.Contains).ToArray()
            });
        }
        return new
        {
            ui = ProcessId(),
            service = ProcessId(Service),
            exits = Exits(),
            debuggable = details.Contains("DEBUGGABLE"),
            localAccess = details.Contains("android.permission.ACCESS_LOCAL_NETWORK: granted=true"),
            stopped = details.Contains("stopped=true"),
            ageSeconds = (int)double.Parse(Shell("cat", "/proc/uptime").Split(' ')[0]),
            memoryKiB = Memory(),
            gateway = Routed(),
            recent = related.TakeLast(8).ToArray()
        };
    }
}
