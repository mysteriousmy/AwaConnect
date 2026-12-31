using System.Buffers.Binary;

namespace AwaConnect.Lab;

internal sealed partial class RouterVm
{
    private const string Gateway = "10.42.0.1";
    private const string Original = "10.42.0.15";
    private static readonly string[] Modes = ["direct", "relay"];
    private sealed record Machine(string Abi, string Arch, string Cpu, string Board, string Nic);
    private static readonly Dictionary<string, Machine> Models = new()
    {
        ["malta/be"] = new("mips_24kc", "mips", "24Kc", "malta", "pcnet"),
        ["malta/le"] = new("mipsel_24kc", "mipsel", "24Kc", "malta", "pcnet"),
        ["x86/generic"] = new("i386_pentium4", "i386", "qemu32", "pc", "virtio-net-pci"),
        ["x86/64"] = new("x86_64", "x86_64", "max", "pc", "virtio-net-pci"),
        ["armsr/armv7"] = new("arm_cortex-a15_neon-vfpv4", "arm", "cortex-a15", "virt", "virtio-net-device"),
        ["armsr/armv8"] = new("aarch64_generic", "aarch64", "cortex-a53", "virt", "virtio-net-device")
    };

    private readonly string target, source, binary, work, log;
    private readonly Machine model;
    private readonly int ram, kib;
    private readonly bool package, web, luci, upgrade, unplug, gateway;
    private readonly byte[] sample;

    private RouterVm(Options options, string dir)
    {
        target = options.Next();
        Check(Models.TryGetValue(target, out var machine), "Unknown OpenWrt target");
        model = machine;
        ram = model.Board == "malta" ? 64 : 128;
        kib = options.Int("--kib", 128);
        Check(kib is 128 or 1024);
        package = options.Flag("--package");
        web = options.Flag("--web");
        luci = options.Flag("--luci");
        upgrade = options.Flag("--upgrade");
        unplug = options.Flag("--unplug");
        gateway = options.Flag("--gateway");
        Check(!gateway || (target=="x86/64" && luci && upgrade), "--gateway requires x86/64 --luci --upgrade");
        Check(package || !web && !luci && !upgrade, "Package checks require --package");
        Check(!unplug || upgrade, "--unplug requires --upgrade");
        work = dir;
        log = Combine(dir, "serial");
        sample = RandomBytes(kib * 1024);
        binary = Combine(Root, "artifacts/openwrt", model.Abi, "awaconnect");
        string name = target.Replace('/', '-');
        source = Combine(GetFullPath(options.Required("--archives")), name);
        options.End();
        var entries = File.ReadLines(Combine(Root, "docs/experiments/quic/router/SHA256SUMS"))
            .Where(l => l.Contains(" *openwrt-25.12.7-" + name + "-")).ToArray();
        Check(entries.Length == 2, "Missing firmware digests");
        Command(["sha256sum", "-c", "--quiet", "-"], string.Join('\n', entries) + "\n", cwd: source);
    }

    private void Packages(string app)
    {
        // The single-use test key stays in the private temporary directory.
        // Put just the public key into the VM. apk enforces signatures there.
        string key = Combine(work, "temporary.pem"), keys = MakeDir(Combine(app, "keys"));
        void Pack(string stage, int revision)
        {
            string folder = Combine(work, stage);
            List<string> args = [Combine(Root, "scripts/pack-openwrt.sh"), model.Abi];
            if (web) args.Add("--web");
            if (luci) args.Add("--luci");
            Command([.. args], cwd: Root, timeout: 100, env: new Dictionary<string, string?>
            {
                ["AWA_APK_OUT"] = folder,
                ["APK_SIGN_KEY"] = key,
                ["AWA_APK_REVISION"] = revision.ToString()
            });
            void Rename(string pattern, string name) => File.Move(Directory.GetFiles(folder, pattern).Single(), Combine(folder, name + ".apk"));
            if (luci) Rename("luci-app-awaconnect-*.apk", "luci");
            if (web) Rename("awaconnect-web-*.apk", "web");
            Rename("awaconnect-*.apk", "core");
        }
        try
        {
            Command(["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:3072", "-out", key]);
            Command(["openssl", "pkey", "-in", key, "-pubout", "-out", Combine(keys, "temporary.pem")]);
            Pack("install", 1);
            if (web) File.WriteAllText(Combine(app, "with-web"), "");
            if (luci) File.WriteAllText(Combine(app, "with-luci"), "");
            if (upgrade)
            {
                Pack("update", 2);
                MakeDir(Combine(app, "update"));
            }
        }
        finally { File.Delete(key); }
    }

    private string[] Image(Cluster c, Agent desktop)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string root = MakeDir(Combine(work, "root"));
        var kernel = Directory.GetFiles(source, model.Board == "malta" ? "*vmlinux.elf" : "*-generic-kernel.bin").Single();
        var archive = Directory.GetFiles(source, "*-rootfs.tar.gz").Single();
        Command(["tar", "-xf", archive, "--no-same-owner", "-C", root]);
        string app = MakeDir(Combine(root, "app")), site = MakeDir(Combine(app, "site"));
        if (gateway)
        {
            // Only copy the pinned TUN module, ip-full and its two dependencies
            // into this disposable VM, never a supplied boot image or script.
            string checks = Combine(Root, "tests/openwrt/gateway.sha256");
            foreach (string line in File.ReadLines(checks))
            {
                string file = line.Split('*')[1];
                File.Copy(Combine(source, "route-root", file), Combine(root, file));
            }
            Command(["sha256sum", "-c", "--quiet", checks], cwd: root);
            File.WriteAllText(Combine(app, "with-gateway"), "");
        }
        if (unplug) File.WriteAllText(Combine(app, "unplug"), "");
        if (package) Packages(app);
        else File.Copy(binary, Combine(app, "awaconnect"));
        File.Copy(Combine(Root, "tests/openwrt/init.sh"), Combine(root, "qi"));
        Run("chmod", "755", Combine(root, "qi"));
        File.Copy(Combine(Root, "tests/openwrt/guest.sh"), Combine(app, "run.sh"));
        File.WriteAllBytes(Combine(site, "sample.bin"), sample);
        File.WriteAllText(Combine(app, "fingerprint"), c.Fingerprint);
        File.WriteAllText(Combine(app, "peer"), desktop.Id);
        File.WriteAllText(Combine(app, "time"), DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));
        c.Admin("invite", "--out", Combine(app, "invite"));
        string init;
        string[] disk;
        if (model.Board == "malta")
        {
            string image = Combine(work, "router.img");
            Run("truncate", "-s", "56M", image);
            Run("mkfs.ext4", "-F", "-q", "-m", "0", "-d", root, image);
            disk = ["-drive", $"file={image},if=ide,index=0,format=raw,snapshot=on"];
            init = "root=/dev/sda rootwait rootfstype=ext4 rw init=/qi";
        }
        else
        {
            string image = Combine(work, "initramfs.cpio");
            Command(["bash","-euc","set -o pipefail; find . -print0 | cpio --null --quiet -o --format=newc --owner=0:0 >\"$1\"",
                "cpio",image], cwd: root);
            disk = ["-initrd", image];
            init = "rdinit=/qi";
        }
        string tty = model.Board == "virt" ? "ttyAMA0" : "ttyS0";
        string nic = Env("AWA_GUEST_NIC") ?? model.Nic;
        Check(Regex.IsMatch(nic, @"^[a-z0-9_-]+$"));
        return ["qemu-system-"+model.Arch,"-machine",model.Board,"-cpu",model.Cpu,"-accel","tcg","-smp","1","-m",ram.ToString(),
            "-nodefaults","-netdev","tap,id=lab,ifname=awavm,script=no,downscript=no","-device",nic+",netdev=lab",
            "-display","none","-monitor","none","-serial","stdio","-no-reboot","-kernel",kernel,..disk,
            "-append",$"console={tty},115200 {init} panic=1"];
    }

    private string Entry(Child vm, string key, int timeout = 65)
    {
        // A partial line may contain a truncated share code. Require a newline.
        var pattern = new Regex($@"^{Regex.Escape(key)}=([a-zA-Z0-9._-]+)\r*\n", RegexOptions.Multiline);
        return Await(() =>
        {
            var match = pattern.Match(Read(log));
            if (match.Success) return match.Groups[1].Value;
            vm.Alive();
            return null;
        }, timeout, "Guest did not report " + key);
    }

    private static void Reply(Socket fixture, string signal, byte[]? bytes = null, string address = Original)
    {
        Check(fixture.Poll(TimeSpan.FromSeconds(30), SelectMode.SelectRead), "Guest gate timed out");
        using var stream = fixture.Accept();
        stream.Timeout(15);
        var request = Encoding.ASCII.GetBytes(signal + "\n");
        Check(((IPEndPoint)stream.RemoteEndPoint!).Address.ToString() == address && stream.Exact(request.Length).SequenceEqual(request));
        stream.SendAll(bytes ?? "ready\n"u8.ToArray());
    }
    private void Stage(Socket fixture, string name)
    {
        foreach (string component in new[] { "core", "luci", "web" })
        {
            string path = Combine(work, name, component + ".apk");
            if (File.Exists(path)) Reply(fixture, name + "-" + component, File.ReadAllBytes(path));
        }
    }

    internal static void Verify(Options options)
    {
        CheckMapping();
        using var temp = new Temp();
        var test = new RouterVm(options, temp.Folder);
        Run("ip", "link", "set", "lo", "up");
        Run("ip", "tuntap", "add", "dev", "awavm", "mode", "tap");
        try
        {
            Run("ip", "addr", "add", Gateway + "/24", "dev", "awavm");
            Run("ip", "link", "set", "awavm", "up");
            test.Verify();
        }
        finally { Run("ip", "tuntap", "del", "dev", "awavm", "mode", "tap"); }
    }

    private void Verify()
    {
        using var c = new Cluster(120, Gateway);
        var pc = c.Add("workstation", exe: Native);
        var args = Image(c, pc);
        using var fixture = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        fixture.Bind(IPEndPoint.Parse(Gateway + ":18650"));
        fixture.Listen(1);
        using var vm = new Child(args, log);
        try
        {
            if (package) Stage(fixture, "install");
            string key = Entry(vm, "AWA-ID");
            Check(key.Length == 64 && c.AdminJson("devices").AsArray().Any(d => d.Id() == key && d.S("state") == "pending"));
            c.Admin("approve", "--id", key);
            bool Online() => pc.Status().A("devices").Any(d => d.Id() == key && d.B("online"));
            Until(Online, 30);
            pc.Call("trust", new { id = key });
            var result = Traffic(vm, pc, key, fixture, Online);
            c.Admin("revoke", "--id", key);
            Check(Entry(vm, "AWA-REVOKED", 45) == "1");
            Until(() => pc.Sessions.Length == 0);
            Check(Entry(vm, "GUEST-RESULT") == "0" && vm.Process.WaitForExit(15000));
            string output = Read(log).Replace("\r", "");
            Check(output.Contains("DISTRIB_TARGET='" + target + "'"));
            Check(!output.Contains("panicked at "), "A packaged command panicked");
            var user = Regex.Match(output, @"(?m)^Uid:\s+(\d+)\s+(\d+)");
            Check(user.Success && user.Groups[1].Value == user.Groups[2].Value && int.Parse(user.Groups[1].Value) > 0);
            if (package) Check(output.Contains("APK-LIFECYCLE=ok"));
            if (web) Check(output.Contains("APK-WEB=ok"));
            if (luci) Check(output.Contains("APK-LUCI=ok"));
            if (luci && upgrade) Check(output.Contains("APK-LAN-REVIEW=ok"));
            if (gateway) Check(output.Contains("APK-LAN-TRAFFIC=ok"));
            var files = package ? Directory.GetFiles(Combine(work, "install"), "*.apk") : [];
            Print(new
            {
                target,
                abi = model.Abi,
                ramMiB = ram,
                gateway,
                elfBytes = new FileInfo(binary).Length,
                apkBytes = files.ToDictionary(f => GetFileNameWithoutExtension(f), f => new FileInfo(f).Length),
                rootFreeKiB = Regex.Matches(output, @"(?m)^FREE-([a-z]+)=(\d+)$").ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value)),
                peakKiB = Regex.Matches(output, @"VmHWM:\s+(\d+) kB").Max(m => int.Parse(m.Groups[1].Value)),
                result.procdOnlineSeconds,
                result.packageUpgradeSeconds,
                result.newAddressOnlineSeconds,
                payloadKiB = kib,
                result.httpMs,
                revocation = true,
                uid = int.Parse(user.Groups[1].Value),
                apk = package,
                web,
                luci,
                tcpBothWays = true,
                udpBothWays = true
            });
        }
        catch
        {
            var safe = File.ReadLines(log).Where(line => Regex.IsMatch(line, @"^(?:AWA-[A-Z-]+|GUEST-RESULT|APK-[A-Z-]+|FREE-[a-z]+)=(?:ok|online|[0-9]{1,9})$"));
            Console.Error.WriteLine("Last guest stages: " + string.Join(", ", safe.TakeLast(8)));
            Console.Error.WriteLine("Peer events: " + string.Join(", ", pc.Status().A("events").Take(8).Select(e => e.S("code"))));
            throw;
        }
    }
}
