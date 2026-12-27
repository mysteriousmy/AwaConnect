using System.Runtime.InteropServices;

namespace AwaConnect.Build;

internal sealed class Offline
{
    private const string Sdk = "dotnet-sdk-11.0.101-linux-x64.tar.gz";
    private const string SdkSha = "1cd08a89c9ec94222d3f2fdcc20afa744e1350c3d1f05f491eb294b3a6ccaef4";
    // cargo vendor --versioned-dirs, including the standard library sources.
    internal const string VendorSha = "d961b3ba0b72869313ad5ab660f0ff10b3ca719fa48bc7e22013a8e093060acf";
    private static readonly string[] Routers = ["armsr/armv7", "armsr/armv8", "malta/be", "malta/le", "x86/generic", "x86/64"];
    internal sealed record Input(string Name, string Hash, string Url)
    {
        public void Verify(string root)
        {
            string path = Combine(root, Name);
            LocalFiles.RegularFile(path);
            Require(ShaFile(path) == Hash, "Archive checksum mismatch: " + Name);
        }
        public void Download(string root)
        {
            Require(!IsPathRooted(Name) && !Name.Split('/').Any(p => p is "" or "." or ".."), "Bad archive path");
            string folder = root;
            foreach (var part in Name.Split('/').SkipLast(1))
            {
                folder = Combine(folder, part);
                if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
                DirectoryCheck(folder);
            }
            string dest = Combine(root, Name);
            if (File.Exists(dest) || Linked(dest)) { Verify(root); return; }
            using var temp = new Scratch(folder);
            string data = temp.In("download");
            Run("curl", ["--disable","--fail","--silent","--show-error","--http1.1","--location",
                "--proto","=https","--retry","3","--retry-all-errors","--max-time","1200",
                "--output",data,Url], seconds: 4900);
            Require(ShaFile(data) == Hash, "Download checksum mismatch: " + Name);
            File.Move(data, dest);
            Console.WriteLine("Fetched " + Name);
        }
    }
    static void DirectoryCheck(string path) =>
        Require(Directory.Exists(path) && !Linked(path), "Expected real directory " + path);
    static IEnumerable<string[]> Rows(string file) =>
        File.ReadLines(Combine(Scripts, file)).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    internal static IEnumerable<Input> Inputs(bool routers, bool android)
    {
        var upx = Binaries.Pin;
        yield return new("upx/upx.tar.xz", upx.Str("archiveSha256"), upx.Str("url"));
        yield return new("wintun/" + Binaries.WintunFile, Binaries.WintunHash, Binaries.WintunUrl);
        yield return new("dotnet/" + Sdk, SdkSha, "https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/" + Sdk);
        foreach (var row in Rows("rust-dist.sha256"))
            yield return new("rust/" + row[1], row[0], "https://static.rust-lang.org/dist/2026-12-23/" + row[1]);
        foreach (var row in Rows("server-native.sha256"))
            yield return new("server/" + row[1], row[0], "https://dl-cdn.alpinelinux.org/alpine/v3.25/main/" + row[1]);
        foreach (var row in Rows("windows-sqlite.sha256"))
            yield return new("server/" + row[1], row[0], "https://sqlite.org/2026/" + row[1]);
        foreach (var row in Rows("admin-archives.txt"))
        {
            string file = $"{GetFileName(row[1])}-{row[2]}.tgz";
            yield return new("admin/" + file, row[0], $"https://registry.npmjs.org/{row[1]}/-/{file}");
        }
        foreach (var feed in android ? new[] { "nuget", "nuget-android" } : ["nuget"])
            foreach (var row in Rows(feed == "nuget" ? "nuget-archives.txt" : "nuget-android.txt"))
            {
                string file = $"{row[1]}.{row[2]}.nupkg";
                yield return new(feed + "/" + file, row[0], $"https://api.nuget.org/v3-flatcontainer/{row[1]}/{row[2]}/{file}");
            }
        if (!routers) yield break;
        string[] sums = File.ReadAllLines(Combine(Root, "docs/experiments/quic/router/SHA256SUMS"));
        foreach (string target in Routers)
        {
            string spec = target.Replace('/', '-');
            string[] parts = sums.Single(s => s.Contains("*openwrt-toolchain-25.12.7-" + spec + "_")).Split(" *");
            yield return new($"openwrt/{spec}/{parts[1]}", parts[0],
                $"https://downloads.openwrt.org/releases/25.12.7/targets/{target}/{parts[1]}");
        }
    }

    internal static void Validate(string root, IReadOnlyCollection<Input> inputs, string vendorSha)
    {
        DirectoryCheck(root);
        var allowed = inputs.Select(x => x.Name).ToHashSet();
        Require(allowed.Count == inputs.Count, "Duplicate build input");
        foreach (var group in allowed.Select(n => n.Split('/')[0]).Distinct())
            foreach (var item in Tree(Combine(root, group)))
                Require(allowed.Contains(GetRelativePath(root, item)), "Unexpected file in build feed: " + item);
        foreach (var input in inputs) input.Verify(root);
        var digest = Inventory.TreeDigest(Combine(root, "vendor"), p => LocalFiles.RegularFile(p));
        Require(digest == vendorSha, "Cargo source tree checksum mismatch: " + digest);
        Console.WriteLine($"Verified {inputs.Count} archives and the vendored Rust sources.");
    }

    internal static void Bom()
    {
        string cache = MakeDir(Combine(Artifacts, "feeds"));
        var needed = Inventory.Locked().Keys.Concat(Inventory.Workloads())
            .Select(p => $"nuget/{p.Id.ToLowerInvariant()}.{p.Version}.nupkg").ToHashSet();
        var items = Inputs(false, false).Where(i => needed.Contains(i.Name)).ToArray();
        Require(items.Length == needed.Count, "Missing NuGet archive pin. Review scripts/nuget-archives.txt");
        Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = 5 }, i => i.Download(cache));
        Exec("cargo", ["fetch", "--locked"], Root);
        new Inventory().Generate(new Arguments(["--archive-feed", Combine(cache, "nuget")]));
    }

    static void FetchAll(string cache, Input[] inputs)
    {
        DirectoryCheck(MakeDir(cache));
        Parallel.ForEach(inputs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => i.Download(cache));
        string vendor = Combine(cache, "vendor");
        if (!Directory.Exists(vendor) && !Linked(vendor))
        {
            using var setup = new Scratch(cache);
            string bin = MakeDir(setup.In("scripts"));
            foreach (string name in new[] { "rust-dist.sha256", "setup-rust.sh" })
                File.Copy(Combine(Scripts, name), Combine(bin, name));
            Dictionary<string, string?> env = new() { ["AWA_RUST_ARCHIVES"] = Combine(cache, "rust") };
            Exec(Combine(bin, "setup-rust.sh"), [], setup.Folder, env);
            string rust = setup.In(".rust-nightly"), cargo = Combine(rust, "bin", "cargo");
            env["PATH"] = Combine(rust, "bin") + ":" + Env("PATH");
            env["CARGO_HOME"] = setup.In("cargo");
            env["RUSTC"] = null;
            Run(cargo, ["vendor","--quiet","--locked","--versioned-dirs","--sync",
                Combine(rust,"lib/rustlib/src/rust/library/Cargo.toml"),setup.In("vendor")], Root, env, seconds: 3600);
            Require(Inventory.TreeDigest(setup.In("vendor"), p => LocalFiles.RegularFile(p)) == VendorSha,
                "Unexpected cargo vendor output");
            Directory.Move(setup.In("vendor"), vendor);
        }
        Validate(cache, inputs, VendorSha);
    }

    internal static void Stage(string output, IEnumerable<string> manifest)
    {
        Require(Directory.Exists(Parent(output)) && !Path.Exists(output) && !Linked(output), "Use a fresh build directory");
        MakeDir(output);
        Mode(output, (UnixFileMode)0x1c0);
        foreach (string name in manifest)
        {
            Require(!IsPathRooted(name) && !name.Split('/').Any(p => p is "" or "." or ".."), "Invalid source path");
            string path = Combine(Root, name);
            Package.Guard(path);
            File.Copy(path, EnsureParent(Combine(output, name)));
        }
    }

    internal static List<(string From, string To)> MobileTools(string? sdk, string? java)
    {
        Require(sdk != null && java != null, "Provide both --android-sdk and --jdk for the Android build");
        var dirs = new Dictionary<string, string>
        {
            ["platforms/android-37.0"] = "android.jar",
            ["build-tools/37.0.0"] = "apksigner",
            ["platform-tools"] = "adb",
            ["ndk/28.2.13676358"] = "toolchains/llvm/prebuilt/linux-x86_64/bin/clang"
        };
        List<(string, string)> tools = [];
        foreach (var (path, sample) in dirs)
        {
            string resolved = LocalFiles.Real(Combine(sdk, path));
            Require(File.Exists(Combine(resolved, sample)), "Missing Android component " + path);
            tools.Add((resolved, "/sdk/" + path));
        }
        var jdk = LocalFiles.Real(java);
        foreach (var bin in new[] { "java", "javac", "keytool" }) Require(File.Exists(Combine(jdk, "bin", bin)), "Expected complete JDK");
        tools.Add((jdk, "/jdk"));
        return tools;
    }
    internal static Dictionary<string, string> ToolLinks(string root = "/")
    {
        var links = new Dictionary<string, string>();
        foreach (var name in new[] { "cc", "c++", "cpp", "awk", "nawk", "which" })
        {
            var file = Combine(root, "etc/alternatives", name);
            if (!Linked(file) || !File.Exists(file)) continue;
            string target = LocalFiles.Real(file);
            Require(LocalFiles.Inside(target, Combine(root, "usr")), "Tool link outside /usr: " + name);
            links.Add(name, "/" + GetRelativePath(root, target));
        }
        return links;
    }

    internal static List<string> Sandbox(string cache, string output, string profile, Scratch work,
        string? sdk, string? jdk)
    {
        bool android = profile == "android";
        Require(android || sdk == null && jdk == null, "Only --profile android accepts external SDK directories");
        List<(string From, string To)> extra = android ? MobileTools(sdk, jdk) : [];
        if (android) extra.Add((Combine(cache, "nuget-android"), "/inputs/nuget-android"));
        List<string> args = ["--unshare-all","--die-with-parent","--new-session","--clearenv","--hostname","awaconnect-builder",
            "--uid","1000","--gid","1000","--cap-drop","ALL","--ro-bind","/usr","/usr"];
        void Etc(string name, string content)
        {
            File.WriteAllText(work.In(name), content);
            args.AddRange(["--ro-bind", work.In(name), "/etc/" + name]);
        }
        Etc("passwd", "builder:x:1000:1000:Builder:/work/.home:/bin/bash\n");
        Etc("group", "builder:x:1000:\n");
        Etc("hosts", "127.0.0.1 localhost awaconnect-builder\n::1 localhost\n");
        Etc("nsswitch.conf", "passwd: files\ngroup: files\nhosts: files\n");
        args.AddRange(["--ro-bind-try","/etc/ld.so.cache","/etc/ld.so.cache",
            "--ro-bind-try","/etc/os-release","/etc/os-release","--dev","/dev","--proc","/proc",
            "--tmpfs","/tmp","--tmpfs","/run","--bind",output,"/work","--chdir","/work"]);
        foreach (string path in new[] { "/bin", "/sbin", "/lib", "/lib64" })
            if (Directory.Exists(path)) args.AddRange(["--ro-bind", path, path]);
        foreach (var (name, path) in ToolLinks()) args.AddRange(["--symlink", path, "/etc/alternatives/" + name]);
        foreach (var (from, to) in extra) args.AddRange(["--ro-bind", from, to]);
        List<string> folders = ["dotnet", "nuget", "rust", "vendor", "wintun", "upx", "admin", "server"];
        if (profile is "openwrt" or "all") folders.Add("openwrt");
        foreach (string name in folders) args.AddRange(["--ro-bind", Combine(cache, name), "/inputs/" + name]);
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["HOME"] = "/work/.home",
            ["PATH"] = "/usr/bin:/bin",
            ["LANG"] = "C.UTF-8",
            ["TZ"] = "UTC",
            ["DOTNET_PROCESSOR_COUNT"] = "5",
            ["CARGO_BUILD_JOBS"] = "6"
        })
            args.AddRange(["--setenv", key, value]);
        args.AddRange(["/bin/bash", "scripts/offline-stage.sh", profile]);
        return args;
    }
    public static void Execute(Arguments args)
    {
        Require(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "Use a Linux x64 build host");
        LocalFiles.umask(0x3f);
        string? sdk = args.Option("--android-sdk"), jdk = args.Option("--jdk"), profile = args.Option("--profile");
        bool routers = args.Flag("--openwrt"), android = args.Flag("--android");
        var values = args.Rest(2, 3);
        string cache = LocalFiles.Real(values[1], false);
        Require(!Linked(values[1]), "Use a regular directory for inputs");
        if (values[0] != "build")
        {
            Require(values[0] is "check" or "fetch" && values.Length == 2 && sdk == null && jdk == null && profile == null,
                "Use offline check or fetch CACHE [--android] [--openwrt]");
            Input[] inputs = [.. Inputs(routers, android)];
            if (values[0] == "fetch") FetchAll(cache, inputs);
            else Validate(cache, inputs, VendorSha);
            return;
        }
        profile ??= "linux-x64";
        Require(!routers && !android && values.Length == 3 && profile is "linux-x64" or "server" or "desktop" or "openwrt" or "all" or "android",
            "Use offline build CACHE OUTPUT --profile PROFILE");
        Require(LocalFiles.geteuid() != 0, "Run as an ordinary user");
        string output = LocalFiles.Real(values[2], false);
        Require(!Linked(values[2]) && !LocalFiles.Inside(output, cache) && !LocalFiles.Inside(cache, output),
            "Keep the build and the input cache separate");
        using var temp = new Scratch();
        var invocation = Sandbox(cache, output, profile, temp, sdk, jdk);
        Validate(cache, [.. Inputs(profile is "openwrt" or "all", profile == "android")], VendorSha);
        Stage(output, File.ReadLines(Combine(Scripts, "source-files.txt")));
        Run("bwrap", invocation, input: "", echo: true, seconds: 36000);
        Console.WriteLine("Built " + Combine(output, "artifacts"));
    }
}
