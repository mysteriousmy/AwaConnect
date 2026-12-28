namespace AwaConnect.Build;

internal static class Distribution
{
    private static void Web(Package pkg, string prefix, string directory)
    {
        var reference = Combine(Artifacts, "web", "wwwroot");
        using var zip = ZipFile.OpenRead(reference + ".zip");
        foreach (var name in new[] { "index.html", "_framework/dotnet.js", "fonts/OFL.txt" }) zip.Entry(name);
        foreach (var entry in zip.Entries)
        {
            var path = Combine(directory, entry.FullName);
            pkg.Add(prefix + entry.FullName, path);
            Require(entry.Bytes().AsSpan().SequenceEqual(File.ReadAllBytes(path)),
                "Republish the desktop, the web assets have changed");
            foreach (string suffix in new[] { ".br", ".gz" })
            {
                if (!File.Exists(path + suffix)) continue;
                pkg.Add(prefix + entry.FullName + suffix, path + suffix);
                Require(ShaFile(path + suffix) == ShaFile(Combine(reference, entry.FullName + suffix)), "Compressed assets out of date");
            }
        }
    }

    private static void Center(Package pkg, string rid)
    {
        bool windows = rid.StartsWith("win-");
        string program = windows ? "awaconnect-server.exe" : "awaconnect-server";
        string exe = Combine(Artifacts, rid, "server", program);
        pkg.Program("server/" + program, exe, rid);
        var bytes = Binaries.Server(exe, rid).AsSpan();
        Require(bytes.IndexOf(Utf8.GetBytes(VersionName)) >= 0 && bytes.IndexOf("Admin.index.html.br"u8) >= 0,
            "Wrong server version or missing embedded admin console");
        if (windows) return;
        foreach (string name in new[] { "Docker.md", "Docker-zh-CN.md", "images/docker-login.png", "images/docker-devices.png" })
            pkg.Add("docs/wiki/" + name, Combine(Root, "docs/wiki", name));
        foreach (string name in new[] { "Dockerfile", ".dockerignore", "compose.yaml", "admin.yaml",
            "quic.yaml", "no-quic.yaml", "stun-alt.yaml", "headless.yaml", "no-stun.yaml", "secrets.yaml", "example.env", "start.sh" })
            pkg.Add(name, Combine(Root, "scripts/deploy", "compose", name), executable: name == "start.sh");
        pkg.Add("awaconnect-server.service", Combine(Root, "scripts/deploy", "systemd", "awaconnect-server.service"));
    }

    private static byte[] MacInfo() => Utf8.GetBytes($"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>CFBundleDisplayName</key><string>AwaConnect</string>
          <key>CFBundleName</key><string>AwaConnect</string>
          <key>CFBundleExecutable</key><string>AwaConnect</string>
          <key>CFBundleIdentifier</key><string>org.awaconnect.desktop</string>
          <key>CFBundleVersion</key><string>{VersionName.Split('-')[0]}</string>
          <key>CFBundleShortVersionString</key><string>{VersionName.Split('-')[0]}</string>
          <key>CFBundleIconFile</key><string>awaconnect.icns</string>
          <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>LSMinimumSystemVersion</key><string>15.0</string>
          <key>NSHighResolutionCapable</key><true/>
          <key>NSLocalNetworkUsageDescription</key><string>连接你选择的设备和共享服务，发现可用的局域网路径。</string>
        </dict>
        </plist>

        """);

    private static void Agent(Package pkg, string rid, string prefix)
    {
        bool win = rid.StartsWith("win-");
        string program = win ? "awaconnect.exe" : "awaconnect", src = Combine(Artifacts, rid, "agent");
        pkg.Program(prefix + program, Combine(src, program), rid);
        if (!win) return;
        foreach (var (name, bytes) in Binaries.Wintun(rid))
        {
            Require(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Combine(src, name))), "Wintun files changed since build");
            pkg.Add(prefix + name, bytes);
        }
    }

    private static void Desktop(Package pkg, string rid, bool web)
    {
        var src = Combine(Artifacts, rid);
        bool mac = rid.StartsWith("osx-"), win = rid.StartsWith("win-");
        const string app = "AwaConnect.app/Contents/";
        string control = win ? "AwaConnect.exe" : "AwaConnect";
        string ui = mac ? app + "MacOS/" : "";
        string assets = mac ? app + "Resources/" : "";
        pkg.Program(ui + control, Combine(src, "desktop", control), rid);
        Agent(pkg, rid, mac ? app + "Helpers/" : "agent/");
        foreach (string name in new[] { "Console.otf", "Mono.otf", "Names.otf", "OFL.txt" })
            pkg.Add(assets + "fonts/" + name, Combine(src, "desktop", "fonts", name));
        if (mac)
        {
            pkg.Add(app + "Info.plist", MacInfo());
            pkg.Add(assets + "awaconnect.icns", Combine(Root, "assets/awaconnect.icns"));
            pkg.Add("org.awaconnect.agent.plist", Combine(Root, "scripts/deploy/launchd/org.awaconnect.agent.plist"));
        }
        else if (win) pkg.Add("integration/StartAtSignIn.ps1", Combine(Root, "scripts/deploy/windows/StartAtSignIn.ps1"));
        else
        {
            pkg.Add("integration/awaconnect-agent.service", Combine(Root, "scripts/deploy/systemd/awaconnect-agent.service"));
            pkg.Add("integration/org.awaconnect.Desktop.desktop", Combine(Root, "scripts/deploy/linux/org.awaconnect.Desktop.desktop"));
            pkg.Add("integration/awaconnect.svg", Combine(Root, "assets/awaconnect.svg"));
        }
        if (web) Web(pkg, (mac ? assets : "web/") + "wwwroot/", Combine(src, "web", "wwwroot"));
    }

    private static void Router(Package pkg, string abi)
    {
        pkg.Program("awaconnect", Combine(Artifacts, "openwrt", abi, "awaconnect"), abi);
        foreach (string name in new[]{"awaconnect.init","awaconnect-net.init","awa-network","awa-firewall",
            "awactl","awaconnect-cli","post-install","pre-deinstall"})
            pkg.Add("deploy/" + name, Combine(Root, "scripts/deploy", "openwrt", name), true);
    }

    private static void Sources(Package pkg)
    {
        foreach (string name in File.ReadLines(Combine(Scripts, "source-files.txt")))
        {
            var path = Combine(Root, name);
            bool exe = !OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(path) & 0x49) != 0;
            pkg.Add(name, path, exe);
        }
    }

    private static string Pack(string category, string rid, string directory, bool lean)
    {
        var pkg = new Package();
        bool portable = category == "desktop" && !rid.StartsWith("osx-");
        if (category == "source") Sources(pkg);
        else
        {
            // Keep the README, its relative links and the license inventory
            // together. The launcher is the only loose file at the top level.
            string guide = portable ? "help/" : "";
            foreach (string file in new[] { "THIRD-PARTY-NOTICES.txt", "dependencies.cdx.json" })
                pkg.Add(guide + file, Combine(Artifacts, "inventory", file));
            switch (category)
            {
                case "web": Web(pkg, "wwwroot/", Combine(Artifacts, "web", "wwwroot")); break;
                case "desktop": Desktop(pkg, rid, !lean); break;
                case "cli": Agent(pkg, rid, ""); break;
                case "server": Center(pkg, rid); break;
                case "openwrt": Router(pkg, rid); break;
                default: throw new ArgumentException("Unknown package category");
            }
            foreach (string doc in File.ReadLines(Combine(Scripts, "package-docs.txt")))
                pkg.Add(guide + doc, Combine(Root, doc));
        }
        return pkg.Write(directory, category == "source" ? "source" : category + (lean ? "-lean-" : "-") + rid, portable);
    }

    public static void RunCommand(Arguments args)
    {
        string directory = args.Option("--out") ?? Combine(Artifacts, "packages");
        bool lean = args.Flag("--no-web");
        var values = args.Rest(1, 2);
        Dictionary<string, string[]> groups = new()
        {
            ["desktop"] = DesktopRids,
            ["cli"] = DesktopRids,
            ["server"] = Downloads.Servers,
            ["openwrt"] = [.. Downloads.Routers.Keys],
            ["web"] = ["browser-wasm"],
            ["source"] = ["src"]
        };
        Require(!lean || values[0] == "desktop", "Use --no-web only with desktop");
        Require(values[0] == "all" && values.Length == 1 || groups.TryGetValue(values[0], out var options)
            && (values.Length == 1 || options.Contains(values[1])), "Invalid category or target. Sign Android separately.");
        Require(!Linked(directory), "Use a regular package directory");
        foreach (var (group, targets) in groups)
        {
            if (values[0] != "all" && values[0] != group) continue;
            foreach (var target in targets)
            {
                if (values.Length == 2 && target != values[1]) continue;
                string output = Pack(group, target, directory, lean);
                Console.WriteLine($"{ShaFile(output)}  {GetFileName(output)}");
            }
        }
    }
}
