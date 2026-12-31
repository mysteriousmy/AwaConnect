namespace AwaConnect.Build;

// The workflow has read-only repository permissions. This local tool binds
// signed files to the reviewed commit and the digests returned by Actions.
internal sealed class Maintainer(long run, long serial)
{
    private static string Tag => "v" + VersionName;
    private static string PublicKey => Combine(Root, "assets/keys", "awaconnect.pub");
    internal static readonly string[] Extras = ["dependencies.cdx.json", "THIRD-PARTY-NOTICES.txt"];
    internal static readonly string[] Keys = ["awaconnect.pub", "android.sha256", "awaconnect-openwrt.pub"];
    internal static readonly string[] Abis = ["arm64", "x64"];
    private const long Limit = 2L * 1024 * 1024 * 1024;
    internal static readonly Dictionary<string, string[]> Groups = new()
    {
        ["packages"] = [..new[]{"desktop","desktop-lean","cli"}.SelectMany(g=>DesktopRids.Select(r=>g+"-"+r)),
            ..Downloads.Servers.Select(r=>"server-"+r), ..Downloads.Routers.Keys.Select(r=>"openwrt-"+r),
            "web-browser-wasm","source","third-party-source"],
        ["installers-linux"] = [.. new[] { "deb", "appimage", "arch" }.SelectMany(g => Abis.Select(a => $"desktop-linux-{a}-{g}"))],
        ["installers-windows"] = [.. Abis.Select(a => $"desktop-win-{a}-setup")],
        ["installers-macos"] = ["desktop-osx-universal", "desktop-osx-universal-dmg"]
    };
    internal static string Unsigned(string abi) => $"awaconnect-android-{abi}-unsigned.apk";
    internal static HashSet<string> Expected(string group)
    {
        var names = Groups[group].Select(t => Downloads.Name(t)).ToHashSet();
        if (group == "packages") names.UnionWith(Extras.Concat(Abis.Select(Unsigned)));
        return names;
    }
    internal static HashSet<string> Packages() => Groups.Values.SelectMany(g => g).Append("openwrt-apk")
        .Concat(AndroidRids).Select(t => Downloads.Name(t)).ToHashSet();

    internal static JsonNode Api(string path) => JsonNode.Parse(Run("gh", ["api", "repos/" + RepoName + "/" + path], Root))!;
    internal sealed record Artifact(long Id, long Size, string Digest);
    private readonly SortedDictionary<string, Artifact> records = new(StringComparer.Ordinal);
    private string commit = "";
    private void Provenance()
    {
        commit = Run("git", ["rev-parse", "HEAD"], Root).Trim();
        Require(Run("git", ["status", "--porcelain"], Root) == "", "Use a clean checkout");
        var info = Api("actions/runs/" + run);
        Require(info.Str("head_sha") == commit && info.Str("head_branch") == "main" &&
            info.Str("event") == "workflow_dispatch" && info["head_repository"].Str("full_name") == RepoName &&
            info.Str("path") == ".github/workflows/release.yml" && info.Str("conclusion") == "success" &&
            info.Str("status") == "completed", "Build does not match this checkout");
        foreach (var item in Api($"actions/runs/{run}/artifacts?per_page=100")["artifacts"]!.AsArray())
        {
            string group = item.Str("name");
            if (!Groups.ContainsKey(group)) continue;
            var archive = new Artifact((long)item!["id"]!, (long)item["size_in_bytes"]!, item.Str("digest"));
            Require(!(bool)item["expired"]! && archive.Id > 0 && archive.Size is > 0 and <= Limit &&
                Regex.IsMatch(archive.Digest, @"\Asha256:[0-9a-f]{64}\z") && records.TryAdd(group, archive),
                "Invalid artifact record");
        }
        Require(records.Count == Groups.Count, "Build is missing required artifacts");
    }
    internal static void VerifyArchive(string file, Artifact record)
    {
        Regular(file);
        Require(new FileInfo(file).Length == record.Size && "sha256:" + ShaFile(file) == record.Digest, "Artifact digest mismatch");
    }
    private void FetchArchives(string folder)
    {
        if (!Directory.Exists(folder)) Run("mkdir", ["-m", "700", "--", folder]);
        using var locked = LocalFiles.Lock(folder);
        foreach (var (group, item) in records)
        {
            string archive = Combine(folder, group + ".zip");
            if (!File.Exists(archive))
            {
                using var temp = new Scratch(folder);
                string file = temp.In("download");
                using (var output = File.Open(file, FileMode.CreateNew, FileAccess.Write))
                    Run("gh", ["api", "--allow-escape-sequences", $"repos/{RepoName}/actions/artifacts/{item.Id}/zip"],
                        Root, seconds: 1800, output: output);
                VerifyArchive(file, item);
                File.Move(file, archive);
            }
            VerifyArchive(archive, item);
            Console.WriteLine($"Checked {group} against GitHub Actions");
        }
    }
    internal static void Extract(string file, string group, Artifact record, string dest)
    {
        VerifyArchive(file, record);
        using var zip = ZipFile.OpenRead(file);
        var expected = Expected(group);
        Require(zip.Entries.Count == expected.Count && expected.SetEquals(zip.Entries.Select(e => e.FullName)) &&
            zip.Entries.All(e => e.Length > 0) && zip.Entries.Sum(e => e.Length) < Limit, "Unexpected " + group + " contents");
        foreach (string name in expected) zip.Entry(name).ExtractToFile(Combine(dest, name));
    }

    internal static void ExtractRouter(string folder, string target, string relative, string output)
    {
        string name = Downloads.Name(target);
        using var archive = ZipFile.OpenRead(Combine(folder, name));
        string prefix = name[..^4] + "/" + relative;
        long remaining = 256 << 20;
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string path = entry.FullName[prefix.Length..];
            Require(Regex.IsMatch(path, @"\A[\w@+./-]+\z") && !path.Split('/').Any(s => s is "" or ".." or ".") &&
                entry.Length <= remaining && (entry.ExternalAttributes >> 16 & 0xf000) == 0x8000,
                "Invalid Web console file");
            remaining -= entry.Length;
            entry.ExtractToFile(EnsureParent(Combine(output, path)));
        }
    }

    private static string Lookup(string purpose)
    {
        string value = Run("secret-tool", ["lookup", "application", "awaconnect-release", "purpose", purpose]).TrimEnd('\n');
        Require(!string.IsNullOrWhiteSpace(value) && !value.Contains('\n'), "Expected one keyring entry");
        return value + "\n";
    }

    private static void Routers(string folder, string keydir)
    {
        using var work = new Scratch(folder);
        string output = work.In("output"), keys = MakeDir(work.In("keys"));
        string pub = Combine(Root, "assets/keys/awaconnect-openwrt.pub");
        File.Copy(pub, Combine(keys, GetFileName(pub)));
        foreach (string file in new[] { "scripts/pack-openwrt.sh", "Directory.Build.props" })
            File.Copy(Combine(Root, file), EnsureParent(work.In(file)));
        CopyTree(Combine(Root, "scripts/deploy/openwrt"), work.In("scripts/deploy/openwrt"));
        ExtractRouter(folder, "web-browser-wasm", "wwwroot/", work.In("artifacts/web/wwwroot"));
        string apk = Env("APK") ?? "apk";
        string runtime = Env("XDG_RUNTIME_DIR") ?? throw new ArgumentException("Missing private runtime tmpfs");
        Require(!Linked(runtime) && Run("stat", ["-f", "-c", "%T", "--", runtime]).Trim() == "tmpfs" &&
            Run("stat", ["-c", "%u:%a", "--", runtime]).Trim() == LocalFiles.geteuid() + ":700", "A private runtime tmpfs is required");
        using (var ram = new Scratch(runtime))
        {
            string pem = ram.In("sign.pem");
            using (var data = File.Open(pem, FileMode.CreateNew, FileAccess.Write))
                Run("openssl", ["pkey", "-in", Combine(keydir, "openwrt.pem"), "-passin", "stdin"],
                    input: Lookup("openwrt"), output: data);
            Mode(pem, Private);
            Require(Capture("openssl", ["pkey", "-in", pem, "-pubout"]).AsSpan().SequenceEqual(File.ReadAllBytes(pub)),
                "Unexpected OpenWrt key");
            BuildRouters(folder, work.Folder, output, pem);
        }
        var files = Tree(output).ToArray();
        Require(files.Length == Downloads.Routers.Count + 2, "Missing OpenWrt package");
        var pkg = new Package();
        foreach (string file in files)
        {
            Exec(apk, ["--keys-dir", keys, "--no-network", "verify", file]);
            pkg.Add(GetRelativePath(output, file), File.ReadAllBytes(file));
        }
        PackageGuide.Add(pkg, "", "openwrt-apk", "");
        foreach (string file in new[] { "assets/keys/awaconnect-openwrt.pub", "LICENSE" })
            pkg.Add(GetFileName(file), Combine(Root, file));
        pkg.Add("THIRD-PARTY-NOTICES.txt", File.ReadAllBytes(Combine(folder, "THIRD-PARTY-NOTICES.txt")));
        pkg.Write(folder, "openwrt-apk");
    }

    internal static void BuildRouters(string folder, string work, string output, string pem)
    {
        string noarch = MakeDir(Combine(output, "noarch"));
        bool addons = true;
        foreach (string abi in Downloads.Routers.Keys)
        {
            string name = Downloads.Name("openwrt-" + abi), path = Combine(work, "artifacts", "openwrt", abi, "awaconnect");
            string entryName = name[..^7] + "/awaconnect";
            using (var archive = new GZipStream(File.OpenRead(Combine(folder, name)), CompressionMode.Decompress))
            using (var tar = new System.Formats.Tar.TarReader(archive))
            {
                while (tar.GetNextEntry() is { } entry)
                {
                    if (entry.Name != entryName) continue;
                    Require(entry.EntryType == System.Formats.Tar.TarEntryType.RegularFile && entry.Length is > 0 and < (256 << 20),
                        "Invalid router executable");
                    entry.ExtractToFile(EnsureParent(path), false);
                }
            }
            Package.CheckMachine(File.ReadAllBytes(path), abi);
            string dest = Combine(output, abi);
            List<string> args = ["scripts/pack-openwrt.sh", abi];
            if (addons) args.AddRange(["--web", "--luci"]);
            Exec("bash", args, work, new Dictionary<string, string?>
            {
                ["APK_SIGN_KEY"] = pem,
                ["AWA_APK_OUT"] = dest,
                ["AWA_APK_REVISION"] = "1",
                ["AWA_PACK_TOOL"] = Combine(Scripts, "awa")
            });
            Require(File.Exists(Combine(dest, $"awaconnect-{VersionName}-r1.apk")), "Missing router binary package");
            if (!addons) continue;
            foreach (string addon in new[] { "awaconnect-web", "luci-app-awaconnect" })
            {
                string file = $"{addon}-{VersionName}-r1.apk";
                File.Move(Combine(dest, file), Combine(noarch, file));
            }
            addons = false;
        }
    }
    private static void SignFile(string path, string secret, string key)
    {
        Console.WriteLine("Signing " + GetFileName(path));
        Release.SignOne(path, secret, key, Lookup("minisign"));
    }
    private string BuildRecord() =>
        $"{RepoName} {Tag}\ncommit {commit}\nchannel stable\nserial {serial}\nbuild {Repository}/actions/runs/{run}\n" +
        string.Concat(records.Select(x => $"{x.Key} {x.Value.Digest}\n"));

    private static string Checksums(IEnumerable<string> paths) =>
        string.Concat(paths.Order(StringComparer.Ordinal).Select(path => $"{ShaFile(path)}  {GetFileName(path)}\n"));
    private void MakeBundle(string folder, string keydir)
    {
        string bundle = Combine(folder, "signed");
        Require(!Path.Exists(bundle) && !Linked(bundle), "Use a new staging directory");
        Require(!LocalFiles.Inside(keydir, LocalFiles.Real(Root)) && !OperatingSystem.IsWindows() &&
            ((int)File.GetUnixFileMode(keydir) & 0x3f) == 0, "Use private external keys");
        foreach (string path in new[] { "android.p12", "openwrt.pem", "release.sec" })
            LocalFiles.Read(Combine(keydir, path), 1 << 20, true).Dispose();
        using var temp = new Scratch(folder);
        foreach (var (group, item) in records)
            Extract(Combine(folder, group + ".zip"), group, item, temp.Folder);
        foreach (string abi in Abis)
        {
            string path = temp.In(Unsigned(abi));
            Android.Sign(path, "android-" + abi, Combine(keydir, "android.p12"), temp.Folder, Lookup("android-keystore"));
            File.Delete(path);
        }
        Routers(temp.Folder, keydir);
        var paths = Directory.GetFiles(temp.Folder).Where(p => !Extras.Contains(GetFileName(p))).ToArray();
        Require(Packages().SetEquals(paths.Select(p => GetFileName(p))), "Final package set mismatch");
        string target = temp.In("ready"), secret = Combine(keydir, "release.sec");
        Release.Sign(target, PublicKey, secret, "stable", VersionName, serial, 90, paths, SignFile);
        foreach (string key in Keys) File.Copy(Combine(Root, "assets/keys", key), Combine(target, key));
        foreach (string name in Extras) File.Copy(temp.In(name), Combine(target, name));
        Release.Write(Combine(target, "BUILD.txt"), Utf8.GetBytes(BuildRecord()));
        string sums = Combine(target, "SHA256SUMS");
        Release.Write(sums, Utf8.GetBytes(Checksums(Directory.GetFiles(target))));
        SignFile(sums, secret, PublicKey);
        LocalFiles.Sync(target);
        Directory.Move(target, bundle);
        LocalFiles.Sync(folder);
    }

    private void Check(string bundle)
    {
        var signed = Packages().Append(Release.Manifest).ToArray();
        var expected = signed.Concat(signed.Select(Release.Signature)).Concat(Keys).Concat(Extras)
            .Concat(["BUILD.txt", "SHA256SUMS", "SHA256SUMS.minisig"]).ToHashSet();
        Require(!Linked(bundle) && expected.SetEquals(Directory.GetFileSystemEntries(bundle).Select(s => GetFileName(s))),
            "Incorrect release contents");
        foreach (string file in Directory.GetFiles(bundle))
        {
            Regular(file);
            Require(new FileInfo(file).Length > 0, "Empty release file");
        }
        string sums = Combine(bundle, "SHA256SUMS");
        Release.VerifySignature(sums, PublicKey);
        var others = expected.Except(["SHA256SUMS", "SHA256SUMS.minisig"]).Select(name => Combine(bundle, name));
        Require(File.ReadAllText(sums) == Checksums(others), "Modified file");
        Require(File.ReadAllText(Combine(bundle, "BUILD.txt")) == BuildRecord(), "Build provenance mismatch");
        foreach (string key in Keys) Require(ShaFile(Combine(bundle, key)) == ShaFile(Combine(Root, "assets/keys", key)), "Key mismatch");
        foreach (string file in signed) Release.VerifySignature(Combine(bundle, file), PublicKey);
        byte[] raw = Release.Read(Combine(bundle, Release.Manifest));
        var state = new JsonObject
        {
            ["minimum"] = serial,
            ["serial"] = 0L,
            ["channel"] = "stable",
            ["minimumVersion"] = VersionName,
            ["checked"] = 0L,
            ["version"] = ""
        };
        var manifest = Release.Validate(raw, state, VersionName, "source", null, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var files = manifest["files"]!.AsObject();
        Require((long)manifest["serial"]! == serial && files.Count == signed.Length - 1, "Wrong release serial or package count");
        foreach (var (target, meta) in files)
        {
            string file = Combine(bundle, Downloads.Name(target));
            Require(meta.Str("sha256") == ShaFile(file) && (long)meta!["size"]! == new FileInfo(file).Length, "Package mismatch");
        }
        Console.WriteLine($"Verified {files.Count} packages, {expected.Count} assets");
    }

    public static void Execute(Arguments options)
    {
        Require(OperatingSystem.IsLinux() && string.IsNullOrEmpty(Env("GITHUB_ACTIONS")), "Local Linux maintainer command only");
        LocalFiles.umask(0x3f);
        long run = long.Parse(options.Need("--run")), serial = long.Parse(options.Need("--serial"));
        string folder = LocalFiles.Real(options.Need("--work"), false);
        string keydir = options.Option("--keys") ?? Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local/share/awaconnect-release");
        string phase = options.Exactly(1)[0];
        Require(phase is "fetch" or "sign" or "check" or "draft" or "publish", "Invalid release phase");
        Require(run > 0 && serial > 0 && !LocalFiles.Inside(folder, LocalFiles.Real(Root)), "Invalid run, serial or staging location");
        var job = new Maintainer(run, serial);
        job.Provenance();
        if (phase == "fetch") { job.FetchArchives(folder); return; }
        using var locked = LocalFiles.Lock(folder);
        if (phase == "sign") job.MakeBundle(folder, LocalFiles.Real(keydir));
        string bundle = Combine(folder, "signed");
        job.Check(bundle);
        if (phase is "draft" or "publish") new Publication(Tag, job.commit, bundle).Publish(phase);
    }
}
