using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AwaConnect.Server;

internal sealed record ListenerInfo(int Pid, string Started, string Address, int Device, int Stun, int Quic, int StunAlt = 0);
internal sealed record FirewallStatus(string Manager, string Zone, bool Active, bool Owned, bool Matches,
    bool Covers, string Scope, string[] Ports, string AllowId, string RemoveId);

// Only the local administrator can approve a change. The web application has
// no command to start an elevated process, nor any access to approval IDs.
internal sealed class ServerFirewall(string home) : IDisposable
{
    private readonly string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
    private string PathName => Path.Combine(directory, "listener-ports.json");
    private string Key => Digest("AwaConnect.Server\n" + (OperatingSystem.IsWindows() ? directory.ToUpperInvariant() : directory))[..16];
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static readonly Lazy<string> Rules = new(() =>
    {
        var name = OperatingSystem.IsWindows() ? "Windows.Firewall" : "Linux.Firewall";
        using var stream = typeof(ServerFirewall).Assembly.GetManifestResourceStream(name)
            ?? throw new CommandError("未找到系统防火墙组件");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });
    private bool published;
    private static bool Interactive => !Console.IsInputRedirected && !Console.IsErrorRedirected && !Console.IsOutputRedirected;

    // Linux field 22 is in ticks since boot, independent of wall-clock changes.
    private static string Started(int pid)
    {
        if (pid < 1) throw new CommandError("监听信息无效");
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请使用正在运行的同一程序管理防火墙");
                return process.StartTime.ToUniversalTime().Ticks.ToString();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                throw new IOException("中心进程已退出或不可访问", e);
            }
        }
        string proc = File.ReadAllText($"/proc/{pid}/stat");
        return proc[(proc.LastIndexOf(')') + 2)..].Split(' ')[19];
    }

    internal static string[] Ports(ListenerInfo info)
    {
        if (!IPAddress.TryParse(info.Address, out var address) || info.Address.Contains('%') ||
            info.Device is < 1024 or > 65535 || info.Stun is not (0 or >= 1024 and <= 65535) ||
            info.Quic is not (0 or >= 1024 and <= 65535) || info.Quic != 0 && info.Quic == info.Stun ||
            info.StunAlt is not (0 or >= 1024 and <= 65535) ||
            info.StunAlt != 0 && (info.Stun == 0 || info.StunAlt == info.Stun || info.StunAlt == info.Quic))
            throw new CommandError("设备监听地址或端口无效，不会自动修改防火墙。");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return [];
        bool both = address.Equals(IPAddress.IPv6Any) && Socket.OSSupportsIPv4;
        bool ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
        var target = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            ? "" : ":to:" + address.ToString().Replace(':', '_');
        List<string> list = [];
        void Add(string protocol, int port)
        {
            if (port == 0) return;
            if (ipv4 || both) list.Add($"{protocol}4:{port}{target}");
            if (!ipv4) list.Add($"{protocol}6:{port}{target}");
        }
        Add("tcp", info.Device);
        Add("udp", info.Stun);
        Add("udp", info.Quic);
        Add("udp", info.StunAlt);
        return [.. list];
    }

    private ListenerInfo? Current()
    {
        if (!File.Exists(PathName)) return null;
        PrivateFiles.CheckListenerFile(directory, PathName);
        using var stream = File.OpenRead(PathName);
        if (stream.Length is < 2 or > 512) throw new CommandError("监听信息无效");
        var info = JsonSerializer.Deserialize(stream, Wire.Context.ListenerInfo);
        if (info is null) return null;
        try { return info.Started == Started(info.Pid) ? info : null; }
        catch (IOException) { return null; }
    }

    private ProcessStartInfo WindowsCommand(string op, string[] tokens, string scope)
    {
        string system = Environment.SystemDirectory;
        var launch = new ProcessStartInfo(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = system,
            InheritedHandles = [],
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        launch.Environment.Clear();
        foreach (string name in new[] { "SystemRoot", "windir", "SystemDrive", "USERPROFILE", "TEMP", "TMP",
                                        "ProgramData", "ProgramFiles", "LOCALAPPDATA", "APPDATA", "ComSpec" })
            if (Environment.GetEnvironmentVariable(name) is { } value) launch.Environment[name] = value;
        launch.Environment["PATH"] = system;
        launch.Environment["PSModulePath"] = Path.Combine(system, "WindowsPowerShell", "v1.0", "Modules");
        launch.Environment["AWA_FIREWALL_TAG"] = Key;
        launch.Environment["AWA_FIREWALL_OP"] = op;
        launch.Environment["AWA_FIREWALL_EXE"] = Environment.ProcessPath;
        launch.Environment["AWA_FIREWALL_SCOPE"] = scope;
        launch.Environment["AWA_FIREWALL_PORTS"] = string.Join(' ', tokens);
        foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Rules.Value })
            launch.ArgumentList.Add(arg);
        return launch;
    }

    private ProcessStartInfo LinuxCommand(string op, string[] tokens, string scope, string manager, string zone)
    {
        bool elevate = op != "probe" && PrivateFiles.EffectiveUserId() != 0;
        if (elevate && !File.Exists("/usr/bin/sudo"))
            throw new CommandError("请使用系统管理员身份执行防火墙命令。");
        var launch = new ProcessStartInfo(elevate ? "/usr/bin/sudo" : "/bin/sh")
        {
            WorkingDirectory = "/",
            InheritedHandles = [],
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!elevate) launch.Environment.Clear();
        if (elevate)
        {
            foreach (string name in launch.Environment.Keys.Where(k => k.StartsWith("AWA_", StringComparison.Ordinal)).ToArray())
                launch.Environment.Remove(name);
            if (!Interactive) launch.ArgumentList.Add("-n");
            launch.ArgumentList.Add("--");
            launch.ArgumentList.Add("/bin/sh");
        }
        foreach (var arg in new[] { "-c", Rules.Value, "AwaConnect", op, Key, manager, zone, scope })
            launch.ArgumentList.Add(arg);
        foreach (var arg in tokens) launch.ArgumentList.Add(arg);
        return launch;
    }

    private async Task<string> RunAsync(string op, string[] tokens, string scope, string manager = "", string zone = "")
    {
        var launch = OperatingSystem.IsWindows() ? WindowsCommand(op, tokens, scope)
            : LinuxCommand(op, tokens, scope, manager, zone);
        using var timeout = new CancellationTokenSource();
        if (op == "probe") timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var output = await Process.RunAndCaptureTextAsync(launch, timeout.Token);
            if (output.ExitStatus.Canceled || output.ExitStatus.ExitCode != 0)
                throw new CommandError("防火墙操作未完成，请检查管理员权限、现有规则和系统服务。");
            return output.StandardOutput.Trim();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new CommandError("检查系统防火墙超时，请稍后重试或手动检查入站规则。");
        }
    }

    private async Task<FirewallStatus> InspectAsync(string scope)
    {
        string[] tokens = Current() is { } live ? Ports(live) : [];
        string[] read = (await RunAsync("probe", tokens, scope)).Split('|');
        if (read.Length != 5 || read[0] is not ("ufw" or "firewalld" or "nftables" or "windows" or "off" or "unsupported") ||
            read[1].Length > 48 || !read[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            throw new CommandError("无法识别系统防火墙");
        string start = $"{Key}|{read[0]}|{read[1]}|";
        return new(read[0], read[1], read[2] == "1", read[3] == "1", read[4] == "1", read[4] is "1" or "2", scope, tokens,
            Digest(start + scope + "|" + string.Join(' ', tokens))[..24], Digest(start + "remove")[..24]);
    }
    private static void Show(FirewallStatus status)
    {
        Console.Error.WriteLine($"防火墙 {status.Manager} {status.Zone} · {(status.Active ? "运行中" : "未运行")} · " +
            (status.Owned ? status.Covers ? "已有匹配的永久规则" : "已保存规则，监听有变化" : "尚无本实例规则"));
        if (status.Ports.Length > 0)
            Console.Error.WriteLine("设备入站端口  " + string.Join("  ", status.Ports.Select(Readable)));
        else Console.Error.WriteLine("未检测到正在运行的非回环设备监听。");
        Console.Error.WriteLine("管理后台不在放行范围内。");
        static string Readable(string entry)
        {
            var parts = entry.Split(':');
            var target = parts.Length == 4 ? " → " + parts[3].Replace('_', ':') : "";
            return $"{parts[0][..3].ToUpperInvariant()} {parts[1]} (IPv{parts[0][3]}){target}";
        }
    }
    private async Task ApplyAsync(string op, FirewallStatus plan, string approval)
    {
        var current = await InspectAsync(plan.Scope);
        if (current.Manager is "unsupported" or "off" || !current.Active)
            throw new CommandError("当前防火墙未启用或不支持自动管理。");
        if (op == "allow" && current.Ports.Length == 0 || op == "remove" && !current.Owned)
            throw new CommandError("没有可处理的监听端口或永久规则。");
        if (approval != (op == "remove" ? current.RemoveId : current.AllowId))
            throw new CommandError("监听或规则范围已变化，请重新检查。");
        if (await RunAsync(op, op == "remove" ? [] : current.Ports, current.Scope, current.Manager, current.Zone) != "ok")
            throw new CommandError("无法确认规则是否生效，请在系统防火墙中检查。");
        Console.Error.WriteLine(op == "remove" ? "已移除本实例的永久规则。" : "已永久放行，重启后仍生效。");
    }
    internal async Task CommandAsync(string op, bool internet, string? approval, bool json)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) throw new CommandError("此命令适用于 Linux 或 Windows 中心服务。");
        if (op is not ("status" or "allow" or "remove") || op == "status" && approval != null)
            throw new CommandError("请使用 firewall status、allow 或 remove。");
        string scope = internet ? "public" : "lan";
        var status = await InspectAsync(scope);
        if (!json) Show(status);
        if (op != "status")
        {
            if (approval == null)
            {
                if (json || !Interactive) throw new CommandError("请先获取 firewall status --json，再用 --approve 确认对应的规则编号。");
                Console.Error.Write(op == "remove" ? "仅移除此实例保存的规则？" :
                    internet ? "永久允许公网访问以上设备端口并替换本实例原规则？" : "仅为私网永久放行以上设备端口并替换本实例原规则？");
                Console.Error.Write(" 输入 yes 确认，默认取消  ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    throw new CommandError("已取消。");
                approval = op == "allow" ? status.AllowId : status.RemoveId;
            }
            await ApplyAsync(op, status, approval);
            status = await InspectAsync(scope);
        }
        if (json) Console.WriteLine(JsonSerializer.Serialize(status, Wire.Context.FirewallStatus));
    }

    internal void Publish(Instance instance, int quicPort, int stunAltPort = 0, bool suggest = true)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        try
        {
            var info = new ListenerInfo(Environment.ProcessId, Started(Environment.ProcessId), instance.Listen,
                instance.Address.Port, instance.StunPort, quicPort, stunAltPort);
            var source = Path.Combine(directory, ".ports-" + Guid.NewGuid().ToString("N"));
            try
            {
                PrivateFiles.WriteJson(source, info, Wire.Context.ListenerInfo);
                File.Move(source, PathName, true);
                published = true;
            }
            finally { File.Delete(source); }
            if (suggest && Ports(info).Length > 0) _ = Task.Run(SuggestAsync);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine("未能生成入站端口清单，请手动检查系统防火墙。");
        }
    }

    private async Task SuggestAsync()
    {
        try
        {
            var plan = await InspectAsync("lan");
            if (!plan.Active || plan.Covers || plan.Ports.Length == 0) return;
            Show(plan);
            if (plan.Manager == "unsupported")
            {
                Console.Error.WriteLine("请在系统防火墙中核对入站规则。");
                return;
            }
            if (!Interactive)
            {
                Console.Error.WriteLine("请在服务器上运行 awaconnect-server firewall status 并指定本实例的 --data 目录。");
                return;
            }
            Console.Error.Write("永久放行以上端口并替换本实例原规则？输入 yes 仅允许私网，public 包含公网，直接回车跳过  ");
            string choice = Console.ReadLine()?.Trim().ToLowerInvariant() ?? "";
            if (choice is not ("yes" or "public")) return;
            if (choice == "public")
            {
                var expanded = await InspectAsync("public");
                if (expanded.Manager != plan.Manager || expanded.Zone != plan.Zone || !expanded.Ports.SequenceEqual(plan.Ports))
                    throw new CommandError("监听已变化，请重新检查。");
                plan = expanded;
            }
            await ApplyAsync("allow", plan, plan.AllowId);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine("防火墙操作未完成。中心继续运行，请在本机检查入站规则。");
        }
    }

    public void Dispose()
    {
        if (!published) return;
        try { File.Delete(PathName); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
