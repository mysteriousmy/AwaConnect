using System.Formats.Tar;

namespace AwaConnect.Build;

internal static class LinuxPackages
{
    private const string Url = "https://github.com/AppImage/type2-runtime/releases/download/20251108/";
    private const string Client = "opt/awaconnect/client";

    // Only ordinary files with relative names. No archive-created links,
    // absolute paths or extension entries may escape the staging directory.
    internal static void Extract(string archive, string dest)
    {
        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            Require(entry.EntryType == TarEntryType.RegularFile && !IsPathRooted(entry.Name) && !entry.Name.Contains('\\')
                && !entry.Name.Split('/').Any(p => p is "" or ".." or "."), "Unexpected desktop archive entry");
            string path = Combine(dest, entry.Name);
            using var output = File.Open(EnsureParent(path), FileMode.CreateNew, FileAccess.Write);
            entry.DataStream?.CopyTo(output);
            Mode(path, entry.Mode == Executable ? Executable : Public);
        }
    }

    internal static (string Machine, string DebArch, string Hash) Runtime(string rid) => rid switch
    {
        "linux-x64" => ("x86_64", "amd64", "2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d"),
        "linux-arm64" => ("aarch64", "arm64", "00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444"),
        _ => throw new ArgumentException("Expected x64 or arm64")
    };

    public static void Assemble(Arguments args)
    {
        string packages = args.Option("--packages") ?? Combine(Artifacts, "packages");
        string dest = MakeDir(args.Option("--out") ?? Combine(Artifacts, "extra"));
        string cache = args.Option("--runtime-dir") ?? Vendor;
        string rid = "linux-" + args.Exactly(1)[0];
        var (machine, debArch, hash) = Runtime(rid);
        string target = "desktop-" + rid;
        string name = Downloads.Name(target), package = Combine(packages, name);
        using var work = new Scratch(dest);
        string tree = work.In("AppDir"), app = Combine(tree, Client);
        Extract(package, app);
        foreach (var binary in new[] { "agent/awaconnect", "AwaConnect" }) Mode(Combine(app, binary), Executable);
        string entry = Combine(tree, "usr/share/applications/org.awaconnect.Desktop.desktop");
        string unit = Combine(tree, "usr/lib/systemd/user/awaconnect-agent.service");
        foreach (string path in new[] { entry, unit }) File.Copy(Combine(app, "integration", GetFileName(path)), EnsureParent(path));
        string legal = Combine(tree, "usr/share/doc/awaconnect/copyright");
        File.WriteAllBytes(EnsureParent(legal), [..File.ReadAllBytes(Combine(app,"help","LICENSE")),10,
            ..File.ReadAllBytes(Combine(app,"help","THIRD-PARTY-NOTICES.txt"))]);
        long size = Tree(tree).Sum(f => (new FileInfo(f).Length + 1023) / 1024);
        void Link(string command, string file)
        {
            string path = Combine(tree, "usr/bin", command);
            File.CreateSymbolicLink(EnsureParent(path), "../../" + Client + "/" + file);
            Require(File.Exists(path), "Broken launcher");
        }
        Link("awaconnect", "agent/awaconnect");
        Link("awaconnect-ui", "AwaConnect");
        // Earlier versions wrote this absolute location to per-user login
        // entries. A package upgrade must keep those entries working.
        File.CreateSymbolicLink(EnsureParent(Combine(app, "desktop/AwaConnect")), "../AwaConnect");
        string control = MakeDir(Combine(tree, "DEBIAN"));
        File.WriteAllText(Combine(control, "control"), $"""
            Package: awaconnect
            Version: {VersionName}
            Architecture: {debArch}
            Section: net
            Priority: optional
            Maintainer: AwaConnect contributors <95456790+mysteriousmy@users.noreply.github.com>
            Homepage: {Repository}
            Installed-Size: {size}
            Depends: libc6 (>= 2.27), libgcc-s1 | libgcc1, libstdc++6, zlib1g, libssl3t64 | libssl3 | libssl1.1,
             libfontconfig1, libx11-6, libx11-xcb1, libxcb1, libxcb-render0, libxcb-shm0, libxcb-randr0,
             libxcb-xfixes0, libxcb-shape0, libxcb-cursor0, libxcb-xinput0, libxcb-xkb1, libxkbcommon-x11-0
            Recommends: libwayland-client0, libvulkan1, libegl1, libgles2
            Suggests: policykit-1 | pkexec
            Description: Share private services between trusted devices
             Desktop control panel, independent background service, CLI and optional
             loopback Web console. No service is enabled during installation.

            """, Utf8);
        string deb = work.In(Downloads.Name(target + "-deb"));
        Exec("dpkg-deb", ["-Zxz", "--root-owner-group", "--build", tree, deb]);
        Require(Run("dpkg-deb", ["--field", deb, "Architecture"]).Trim() == debArch, "Unexpected Debian architecture");
        Package.DurableReplace(deb, Combine(dest, GetFileName(deb)));
        Directory.Delete(control, true);

        string runtime = Combine(cache, "runtime-" + machine);
        Fetch(Url + GetFileName(runtime), runtime, hash, true, 8 << 20);
        byte[] data = File.ReadAllBytes(runtime);
        Require(data.AsSpan(8, 3).SequenceEqual("AI\x02"u8), "Wrong AppImage runtime");
        const string icon = "awaconnect.svg";
        File.Copy(Combine(app, "integration", icon), Combine(tree, icon));
        File.CreateSymbolicLink(Combine(tree, ".DirIcon"), icon);
        File.WriteAllText(Combine(tree, GetFileName(entry)), File.ReadAllText(entry)
            .Replace("/" + Client + "/AwaConnect", "awaconnect-ui").Replace("/" + Client + "/integration/" + icon, "awaconnect"), Utf8);
        string identity = VersionName + "-" + ShaFile(package)[..24];
        string start = Combine(tree, "AppRun");
        File.WriteAllText(start, File.ReadAllText(Combine(Root, "scripts/deploy/linux/AppRun")).Replace("@IDENTITY@", identity), Utf8);
        Mode(start, Executable);
        string squash = work.In("payload");
        Run("mksquashfs", [tree, squash, "-noappend", "-all-root", "-no-xattrs", "-no-progress", "-comp", "zstd", "-processors", "2"]);
        string image = work.In(Downloads.Name(target + "-appimage"));
        using (var file = File.Create(image))
        using (var content = File.OpenRead(squash))
        {
            file.Write(data);
            content.CopyTo(file);
        }
        Mode(image, Executable);
        Run("unsquashfs", ["-o", data.Length.ToString(), "-s", image]);
        if (rid == "linux-x64")
        {
            var test = new Dictionary<string, string?> { ["XDG_DATA_HOME"] = work.In("user") };
            Exec(image, ["--appimage-extract-and-run", "--version"], env: test, seconds: 45);
            Exec(image, ["--appimage-extract-and-run", "cli", "--version"], env: test, seconds: 45);
        }
        Package.DurableReplace(image, Combine(dest, GetFileName(image)));
    }
}
