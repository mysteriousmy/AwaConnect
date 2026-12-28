using System.Xml.Linq;

namespace AwaConnect.Build;

// Read the same lock files on a developer machine, a clean CI machine or in
// the offline namespace. Do not run build scripts from dependency archives.
internal sealed class Inventory
{
    private static readonly string Sdk = Directory.Exists(Combine(Root, ".dotnet"))
        ? Combine(Root, ".dotnet") : Env("DOTNET_ROOT") ?? "/usr/share/dotnet";
    private static readonly string Nuget = Env("NUGET_PACKAGES") ?? Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
    private const string PinnedUi = "78be1fc0097afdde847508f731ac90a6a637555c";
    private const string PinnedArc = "7ea57ed2a768c471603a44ec62519c1b2a040cc7";
    private static readonly string[] Legal = ["LICENSE", "LICENCE", "COPYING", "NOTICE", "COPYRIGHT", "UNLICENSE", "THIRD-PARTY-NOTICES"];
    private readonly SortedSet<string> names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> notices = [];
    private readonly SortedDictionary<string, JsonObject> components = new(StringComparer.Ordinal);

    internal static Dictionary<(string Id, string Version), string?> Locked()
    {
        Dictionary<(string, string), string?> packages = [];
        foreach (string top in new[] { "src", "tests", "scripts" })
            foreach (string dir in Directory.GetDirectories(Combine(Root, top)))
                foreach (string path in Directory.GetFiles(dir, "packages*.lock.json"))
                    foreach (var (_, framework) in ReadJson(path)["dependencies"]!.AsObject())
                        foreach (var (id, entry) in framework!.AsObject())
                        {
                            if (entry.Str("type") == "Project") continue;
                            var key = (id.ToLowerInvariant(), entry.Str("resolved"));
                            string hash = entry.Str("contentHash");
                            Require(packages.TryAdd(key, hash) || packages[key] == hash, $"Conflicting content hashes for {key}");
                        }
        foreach (string rid in DesktopRids.Concat(AndroidRids).Concat(["linux-musl-x64", "linux-musl-arm64"]))
        {
            void Add(string prefix) => packages.TryAdd((prefix + "." + rid, "11.0.1"), null);
            Add("microsoft.netcore.app.runtime.nativeaot");
            if (AndroidRids.Contains(rid)) continue;
            Add("microsoft.netcore.app.runtime");
            Add("microsoft.aspnetcore.app.runtime");
            if (rid != "linux-x64") Add("microsoft.netcore.app.host");
        }
        return packages;
    }
    internal static IEnumerable<(string Id, string Version)> Workloads()
    {
        yield return ("Microsoft.NETCore.App.Runtime.Mono.browser-wasm", "11.0.1");
        foreach (string rid in AndroidRids) yield return ("Microsoft.Android.Runtime.NativeAOT.37." + rid, "37.2.65");
    }

    static string Digest512(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA512.HashData(file));
    }
    private void Component(string source, string name, string version, string? license, string digest, bool test = false)
    {
        string url = $"pkg:{source}/{Uri.EscapeDataString(name)}@{Uri.EscapeDataString(version)}";
        var row = new JsonObject
        {
            ["type"] = "library",
            ["name"] = name,
            ["version"] = version,
            ["purl"] = url,
            ["bom-ref"] = url,
            ["hashes"] = new JsonArray(new JsonObject { ["alg"] = "SHA-" + digest.Length * 4, ["content"] = digest })
        };
        if (test) row["scope"] = "excluded";
        if (!string.IsNullOrEmpty(license))
        {
            row["licenses"] = new JsonArray(license.StartsWith("LicenseRef-", StringComparison.Ordinal)
                ? new JsonObject { ["license"] = new JsonObject { ["name"] = license[11..] } }
                : new JsonObject { ["expression"] = license.Replace("MIT/Apache-2.0", "MIT OR Apache-2.0") });
        }
        Require(components.TryAdd(url, row), "Duplicate component " + url);
    }
    static bool IsLicense(string name) => Legal.Any(s => name.StartsWith(s, StringComparison.OrdinalIgnoreCase));
    private void Notice(string label, string path)
    {
        Require(File.Exists(path) && !Linked(path) && new FileInfo(path).Length <= 2 << 20, "Invalid license file " + path);
        string body = File.ReadAllText(path, Utf8).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (!notices.TryGetValue(body, out var set)) notices.Add(body, set = new(StringComparer.Ordinal));
        set.Add(label);
    }
    private void Collect(string label, string dir)
    {
        foreach (string file in Directory.GetFiles(dir))
            if (IsLicense(GetFileName(file))) Notice(label + " / " + GetFileName(file), file);
    }
    private void Nuspec(string spec, string hash)
    {
        var xml = XDocument.Load(spec);
        XElement? Find(string tag) => xml.Descendants().FirstOrDefault(e => e.Name.LocalName == tag);
        string id = Find("id")!.Value, version = Find("version")!.Value;
        string? value = Find("license")?.Value;
        string dir = Parent(spec);
        if (id.StartsWith("AwAUI", StringComparison.Ordinal))
        {
            Require((string?)Find("repository")?.Attribute("commit") ==
                (id.StartsWith("AwAUI.Arc.") ? PinnedArc : PinnedUi), "Review license at new upstream revision of " + id);
            value = "MIT";
        }
        if (id == "xunit.abstractions") value = "Apache-2.0";
        if (id == "SQLite" && value == "LICENSE.txt") value = "LicenseRef-Public-Domain-SQLite";
        if (id.StartsWith("Microsoft.Android.Runtime.NativeAOT.37.") && value == "LICENSE.TXT" &&
            File.ReadAllText(Combine(dir, value)).StartsWith("The MIT License (MIT)")) value = "MIT";
        Require(!string.IsNullOrEmpty(value) && !Regex.IsMatch(value, @"\.(md|txt)$", RegexOptions.IgnoreCase),
            $"Review license metadata for {id} {version}");
        string label = $"NuGet {id} {version}";
        Collect(label, dir);
        names.Add($"{label}  {value}  {Find("copyright")?.Value.Trim()}".TrimEnd());
        string[] tests = ["xunit", "microsoft.codecoverage", "microsoft.testplatform", "microsoft.net.test.sdk"];
        Component("nuget", id, version, value, hash, tests.Any(s => id.StartsWith(s, StringComparison.OrdinalIgnoreCase)));
    }
    private void Dotnet(string? copy, string? feed)
    {
        if (feed != null)
        {
            foreach (var (name, version) in Locked().Keys.Concat(Workloads()))
            {
                string path = Combine(feed, $"{name.ToLowerInvariant()}.{version}.nupkg");
                using var stage = new Scratch();
                using var zip = ZipFile.OpenRead(path);
                string? spec = null;
                foreach (var item in zip.Entries)
                {
                    string file = item.FullName;
                    if (string.IsNullOrEmpty(file) || file.Contains('/') || file.Contains('\\')) continue;
                    if (file.Equals(name + ".nuspec", StringComparison.OrdinalIgnoreCase)) spec = stage.In(file);
                    else if (!IsLicense(file)) continue;
                    Require(item.Length <= 2 << 20, "Oversize metadata in " + path);
                    item.ExtractToFile(stage.In(file));
                }
                Require(spec != null, "Missing metadata in " + path);
                Nuspec(spec, Digest512(path));
            }
            return;
        }
        foreach (var ((name, version), hash) in Locked())
        {
            string dir = Combine(Nuget, name, version), file = $"{name}.{version}.nupkg";
            string package = Combine(dir, file);
            Require(File.Exists(package), "Restore the full release matrix first. Missing " + file);
            if (hash != null) Require(ReadJson(Combine(dir, ".nupkg.metadata")).Str("contentHash") == hash,
                "Restore metadata differs from lock for " + file);
            string digest = Digest512(package);
            Require(digest == Convert.ToHexStringLower(Convert.FromBase64String(File.ReadAllText(package + ".sha512"))),
                "Bad cache digest for " + file);
            if (copy != null) File.Copy(package, Combine(copy, file));
            Nuspec(Combine(dir, name + ".nuspec"), digest);
        }
        foreach (var (name, version) in Workloads())
        {
            string path = Combine(Sdk, "packs", name, version, name);
            Nuspec(path + ".nuspec", Digest512(path + ".nupkg"));
        }
    }

    private void Rust()
    {
        // Cargo validates the lock file itself. Only consume the package
        // records of the canonical, generated v4 format, never arbitrary TOML.
        Dictionary<(string, string), string> checksums = [];
        foreach (string row in File.ReadAllText(Combine(Root, "Cargo.lock")).Split("[[package]]").Skip(1))
        {
            string? Field(string key) => Regex.Match(row, "^" + key + " = \"([^\"]+)\"\\r?$", RegexOptions.Multiline)
                is { Success: true } match ? match.Groups[1].Value : null;
            if (Field("checksum") is { } hash)
            {
                Require(Regex.IsMatch(hash, "^[0-9a-f]{64}$"), "Invalid crate checksum");
                checksums.Add((Field("name")!, Field("version")!), hash);
            }
        }
        var metadata = JsonNode.Parse(Run("cargo", ["metadata", "--format-version", "1", "--offline", "--locked"], Root))!;
        foreach (var crate in metadata["packages"]!.AsArray())
        {
            if (crate!["source"] == null) continue;
            string name = crate.Str("name"), version = crate.Str("version"), dir = Parent(crate.Str("manifest_path"));
            string label = $"Cargo {name} {version}";
            Collect(label, dir);
            string? license = (string?)crate["license"];
            names.Add($"{label}  {license ?? "None"}");
            if (name == "aws-lc-sys")
                foreach (string file in new[] { "aws-lc/LICENSE", "aws-lc/third_party/fiat/LICENSE" })
                    Notice($"{label} / {file}", Combine(dir, file));
            Require(checksums.Remove((name, version), out var digest), "Missing Cargo.lock checksum for " + label);
            Component("cargo", name, version, license, digest);
        }
        Require(checksums.Count == 0, "Incomplete Cargo metadata");
    }

    private void Npm()
    {
        foreach (var (folder, pkg) in ReadJson(Combine(Root, "tests/ui/package-lock.json"))["packages"]!.AsObject())
        {
            if (folder == "") continue;
            string name = folder.StartsWith("node_modules/") ? folder[13..] : folder;
            string version = pkg.Str("version"), license = pkg.Str("license"), value = pkg.Str("integrity");
            Require(value.StartsWith("sha512-"), "Expected SHA-512 in npm lock");
            names.Add($"npm {name} {version}  {license}  (tests)");
            Component("npm", name, version, license, Convert.ToHexStringLower(Convert.FromBase64String(value[7..])), true);
        }
    }
    internal static string TreeDigest(string dir, Action<string>? check = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Visit names in ordinal order within each directory. The digest pins
        // path components, so a sibling a.b must follow all children of a/.
        foreach (string path in Tree(dir))
        {
            check?.Invoke(path);
            hash.AppendData(Utf8.GetBytes(GetRelativePath(dir, path) + "\0"));
            hash.AppendData(Convert.FromHexString(ShaFile(path)));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private void Center()
    {
        foreach (string file in new[]{"Center-Web.txt","jsQR-1.4.0.txt","OpenSSL-3.5.10.txt","musl-1.2.6.txt",
            "compiler-rt-23.1.6.txt","libunwind-23.1.6.txt"})
            Notice("AwaConnect Server / " + file, Combine(Root, "licenses", file));
        string arc = Combine(Root, "src/Admin/src/components/arc"), digest = TreeDigest(arc);
        Notice("Arc UI / uiarc.dev", Combine(arc, "LICENSE"));
        Component("generic", "uiarc.dev", "registry-" + digest[..12], "MIT", digest);
        HashSet<string> runtime = ["framer-motion","lucide-react","motion","motion-dom","motion-utils","react",
            "react-dom","scheduler","zustand","qrcode.react","jsqr"];
        foreach (string line in File.ReadLines(Combine(Scripts, "admin-archives.txt")))
        {
            string[] row = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            names.Add($"npm {row[1]} {row[2]}  {row[3]}  (center)");
            Component("npm", row[1], row[2], row[3], row[0], !runtime.Contains(row[1]));
        }
        var licenses = new Dictionary<string, string>
        {
            ["musl-dev"] = "MIT",
            ["compiler-rt"] = "Apache-2.0 WITH LLVM-exception",
            ["llvm-libunwind-static"] = "Apache-2.0 WITH LLVM-exception",
            ["sqlite-static"] = "LicenseRef-Public-Domain-SQLite",
            ["openssl-dev"] = "Apache-2.0",
            ["openssl-libs-static"] = "Apache-2.0"
        };
        foreach (string line in File.ReadLines(Combine(Scripts, "server-native.sha256")))
        {
            var row = Regex.Match(line, @"^([0-9a-f]+) +(\w+)/(.+)-([^-]+-r\d+)\.apk$").Groups;
            string package = row[3].Value, version = row[4].Value, license = licenses[package];
            string name = $"alpine-{package}-{row[2].Value}";
            names.Add($"{name} {version}  {license}");
            Component("generic", name, version, license, row[1].Value, package == "openssl-dev");
        }
        var pin = File.ReadAllText(Combine(Scripts, "windows-sqlite.sha256")).Trim();
        Require(Regex.IsMatch(pin, @"^[0-9a-f]{64}  sqlite-amalgamation-3550000\.zip$"),
            "Check Windows SQLite source and version");
        names.Add("Windows SQLite 3.55.0  LicenseRef-Public-Domain-SQLite");
        Component("generic", "windows-sqlite-amalgamation", "3.55.0", "LicenseRef-Public-Domain-SQLite", pin[..64], false);
    }

    public void Generate(Arguments args)
    {
        string? copy = args.Option("--copy-feed"), feed = args.Option("--archive-feed");
        args.Exactly(0);
        if (copy != null)
        {
            Require(feed == null && !Directory.Exists(copy), "Expected a new feed directory");
            MakeDir(copy);
            Mode(copy, (UnixFileMode)0x1c0);
        }
        string legal = Combine(Root, "licenses");
        foreach (string name in new[]{"AppImage-20251108","libfuse-LGPL2","squashfuse-0.5.2","AwAUI","AwA.Arc",
            "FreeSql-3.5.312","MySqlConnector-3.0.0","Npgsql-11.0.0","VC-LTL5-5.3.1","YY-Thunks-1.2.3"})
            Notice(name, Combine(legal, name + ".txt"));
        foreach (string file in new[] { "AwA.Arc.Core-NOTICES.md", "Lucide-1.59.0.txt", "Ant-Design-Colors.txt" })
            Notice("AwAUI.Arc.Core / " + file, Combine(legal, file));
        Notice("Noto Sans CJK SC and Noto Sans Mono CJK SC, modified subsets", Combine(Root, "src/Browser/wwwroot/fonts/OFL.txt"));
        Notice(".NET SDK", Combine(Sdk, "LICENSE.txt"));
        Notice(".NET SDK dependencies", Combine(Sdk, "ThirdPartyNotices.txt"));
        Rust();
        Npm();
        Center();
        Dotnet(copy, feed);
        foreach (var rid in Downloads.Linux)
        {
            var (machine, _, hash) = LinuxPackages.Runtime(rid);
            Component("generic", "appimage-runtime-" + machine, "20251108", "MIT AND LGPL-2.0-or-later", hash);
        }
        var upx = Binaries.Pin;
        Notice("UPX " + upx.Str("version"), Combine(legal, "UPX-" + upx.Str("version") + ".txt"));
        Component("generic", "upx", upx.Str("version"), "LicenseRef-UPX with special exception", upx.Str("archiveSha256"));
        Notice("Wintun 0.14.1 / Windows", Combine(legal, "Wintun-0.14.1.txt"));
        names.Add("Wintun 0.14.1  Prebuilt Binaries License  WireGuard LLC");
        Component("generic", "wintun", "0.14.1", "LicenseRef-Wintun Prebuilt Binaries License", Binaries.WintunHash);
        var bom = new JsonObject
        {
            ["$schema"] = "http://cyclonedx.org/schema/bom-1.6.schema.json",
            ["bomFormat"] = "CycloneDX",
            ["specVersion"] = "1.6",
            ["version"] = 1,
            ["metadata"] = new JsonObject
            {
                ["component"] = new JsonObject
                {
                    ["type"] = "application",
                    ["name"] = "AwaConnect",
                    ["version"] = VersionName,
                    ["description"] = "Dependency inventory across supported builds and tests"
                }
            },
            ["components"] = new JsonArray([.. components.Values])
        };
        string dest = Combine(Artifacts, "inventory");
        Atomic(Combine(dest, "dependencies.cdx.json"), Utf8.GetBytes(bom.ToJsonString(new() { WriteIndented = true }) + "\n"));
        var labels = new StringBuilder($"AwaConnect {VersionName} · third-party attributions\n")
            .AppendLine("Includes development dependencies and target-specific alternatives.");
        foreach (var name in names) labels.AppendLine(name);
        foreach (var (body, refs) in notices.OrderBy(kv => string.Join('\n', kv.Value), StringComparer.Ordinal))
            labels.Append("\n----\n").AppendJoin('\n', refs).Append("\n\n").AppendLine(body);
        Atomic(Combine(dest, "THIRD-PARTY-NOTICES.txt"), Utf8.GetBytes(labels.ToString()));
        Console.WriteLine($"{components.Count} components and {notices.Count} distinct notice texts");
    }
}
