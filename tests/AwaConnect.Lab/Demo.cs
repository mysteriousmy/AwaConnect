namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static CancellationTokenSource StopSignals(Scope scope)
    {
        var stop = scope.Own(new CancellationTokenSource());
        foreach (var sig in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT })
            scope.Own(PosixSignalRegistration.Create(sig, ctx => { ctx.Cancel = true; stop.Cancel(); }));
        return stop;
    }

    private static void Demo(Options options)
    {
        bool check = options.Flag("--check");
        options.End();
        Check(Environment.ProcessId == 1, "请使用 scripts/demo.sh 创建独立的临时网络。");
        CheckMapping();
        Run("ip", "link", "set", "lo", "up");
        Console.WriteLine("已启用独立网络，只有回环接口。");
        if (check) DemoCheck();
        else
        {
            Check(Env("DISPLAY") != null || Env("WAYLAND_DISPLAY") != null, "没有图形显示器。使用 scripts/demo.sh --check 运行无界面验证。");
            using var temp = new Temp();
            RunFixture(temp.In("ready.json"), null, false, 7200, true);
        }
        Console.WriteLine("临时服务和数据已清理。");
    }

    private static void DemoCheck()
    {
        using var c = new Cluster(30);
        using var scope = new Scope();
        var (a, b) = c.Pair();
        var other = c.Add("未授权终端");
        c.Trust(other, b);
        using var echo = new Echo();
        using var datagram = new Echo("udp");
        Console.WriteLine("两端均已登记并完成指纹核对。");
        var (service, _, dest) = echo.Link(a, b, "direct");
        Check(Rejected(other.Attach(service).S("bound")) && echo.Hits == 0);
        Console.WriteLine("第三台设备即使已互信并获得共享码，仍无法越过服务允许列表。");
        List<Socket> active = [];
        foreach (string path in TrafficPaths)
        {
            var address = path == "direct" ? dest : echo.Link(a, b, path).Dest;
            double began = Now;
            active.Add(scope.Own(Tcp(address, RandomBytes(32768))));
            double elapsed = (Now - began) * 1000;
            var client = scope.Own(Udp(datagram.Link(a, b, path).Dest, 8));
            client.RoundTrip(RandomBytes(1100));
            Check(Applications(a).Count(s => s.S("path") == path) == 2);
            string name = path == "direct" ? "QUIC 直连" : "自建中继";
            Console.WriteLine($"{name}的 TCP 和 UDP 均已逐字节核对，32 KiB TCP 首次往返 {elapsed:F1} ms。");
        }
        double start = Now;
        c.Admin("revoke", "--id", a.Id);
        Until(() => b.Sessions.Length == 0, 5);
        Check(active.All(s => s.Closed()) && Rejected(dest) && echo.Hits == 2);
        Console.WriteLine($"撤销后 4 条连接全部关闭，再次访问被拒，耗时 {1000 * (Now - start):F1} ms。");
    }

    private static void UiFixture(Options options)
    {
        string ready = GetFullPath(options.Required("--ready"));
        string? webRoot = options.Get("--web-root");
        bool onboarding = options.Flag("--onboarding");
        int seconds = options.Int("--seconds", 3600);
        options.End();
        RunFixture(ready, webRoot, onboarding, seconds, false);
    }

    private static byte[] DoubleBytes(byte[] src)
    {
        byte[] dst = new byte[src.Length * 2];
        for (int i = 0; i < src.Length; i++) dst[2 * i] = dst[2 * i + 1] = src[i];
        return dst;
    }

    // Generate an actual asymmetric stream, keeping the result independent
    // of how the OS splits client writes into TCP reads.
    private static void RunFixture(string ready, string? webRoot, bool onboarding, int seconds, bool desktop)
    {
        using var scope = new Scope();
        var stop = StopSignals(scope);
        int web = Port();
        string[] root = webRoot == null ? [] : ["--web-root", GetFullPath(webRoot)];
        var c = scope.Own(new Cluster(120));
        var a = c.Add("工作站", ["--web", web.ToString(), .. root], Native);
        var b = c.Add("家庭服务器");
        var d = c.Add("书房主机");
        var e = c.Add("实验节点");
        c.Trust(a, b);
        c.Trust(a, d);
        e.Stop();
        List<string> destinations = [];
        foreach (var (name, peer, mode) in new[] { ("开发环境", b, "direct"), ("远程终端", d, "relay"), ("文件服务", b, "auto") })
        {
            var server = scope.Own(new Echo(response: mode == "direct" ? DoubleBytes : null));
            var service = server.Publish(peer, a, name);
            var local = a.Attach(service, mode);
            if (mode != "auto") destinations.Add(local.S("bound"));
        }
        scope.Own(new Echo("udp")).Publish(a, b, "局域网服务");
        string ticket = c.FileAt("ui-invite");
        c.Admin("invite", "--out", ticket, "--ttl", "3600");
        var info = Fields(new { data = a.Home, web, ticket, server = c.Home });
        if (onboarding)
        {
            using var probe = new Echo("udp");
            var (service, local, dest) = probe.Link(a, b);
            using var sender = Udp(dest);
            sender.SendAll(RandomBytes(16385));
            Until(() => a.Status()["totals"].L("dropped") == 1);
            Check(probe.Hits == 0);
            a.Call("remove", new { id = local.Id() });
            b.Call("remove", new { id = service.Id() });
            scope.Own(new Echo()).Publish(b, a, "导入测试");
            int extra = Port();
            var mobile = c.Add("移动设备", ["--web", extra.ToString(), .. root], Native, enroll: false);
            info["extra"] = extra;
            info["unpaired"] = mobile.Home;
            info["fingerprint"] = c.Fingerprint;
            info["publisher"] = b.Home;
        }
        // Finish the initial catalog synchronization before the UI takes its
        // first snapshot. Later additions still open the review sheet.
        Until(() => a.Status().A("devices").Count(p => p["contact"]?["catalog"] != null) == 2, 10, "Initial share notices missing");
        string tmp = ready + "." + Guid.NewGuid().ToString("N");
        using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) JsonSerializer.Serialize(file, info);
        try { File.Move(tmp, ready); }
        finally { File.Delete(tmp); }
        scope.Defer(() => File.Delete(ready));
        var clients = destinations.Select((dest, i) => (Socket: scope.Own(Connect(dest, 8)), Index: i)).ToList();
        Child? window = null;
        if (desktop)
        {
            window = scope.Own(new Child([Env("AWA_DESKTOP")!, "--agent", Native, "--data", a.Home]));
            Console.WriteLine("本次演示使用临时身份和本机回显流量。关闭窗口将结束演示并清理数据。");
        }
        double start = Now;
        byte[] packet = RandomBytes(65536);
        while (!stop.IsCancellationRequested && File.Exists(ready) && Now - start < seconds)
        {
            if (window?.Process.HasExited == true)
            {
                Check(window.Process.ExitCode == 0, "桌面窗口启动失败，请检查图形环境和依赖。");
                break;
            }
            double t = Now - start;
            foreach (var (client, index) in clients.ToArray())
            {
                try
                {
                    int size = index == 0 ? (int)(12400 + 6800 * Math.Sin(1.3 * t) + 4600 * Math.Sin(.57 * t)) : (int)(5400 + 3000 * Math.Cos(.8 * t));
                    client.SendAll(packet.AsSpan(0, size));
                    var expected = index == 0 ? DoubleBytes(packet[..size]) : packet[..size];
                    Check(client.Exact(expected.Length).SequenceEqual(expected));
                }
                catch (Exception ex) when (ex is SocketException or EndOfStreamException) { clients.Remove((client, index)); }
            }
            Pause(.085);
        }
    }
}
