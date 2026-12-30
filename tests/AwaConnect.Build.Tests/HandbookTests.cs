using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AwaConnect.Build.Tests;

public sealed class HandbookTests : IDisposable
{
    readonly Scratch dir = new();
    readonly JsonObject manifest;
    readonly JsonObject files = [];
    string PublicKey => dir.In("test.pub");
    string Secret => dir.In("test.key");
    string Input => dir.In("manifest.json");

    public HandbookTests()
    {
        Run("minisign", ["-G", "-W", "-E", "-p", PublicKey, "-s", Secret], input: "", seconds: 15);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (string target in Downloads.Suffixes.Keys)
            files.Add(target, new JsonObject { ["size"] = 1048576L, ["sha256"] = Sha(Utf8.GetBytes(target)) });
        manifest = new JsonObject
        {
            ["schema"] = 1,
            ["product"] = "AwaConnect",
            ["serial"] = 101L,
            ["version"] = VersionName,
            ["channel"] = "stable",
            ["issued"] = now - 60,
            ["expires"] = now + 3600,
            ["files"] = files
        };
    }

    public void Dispose() => dir.Dispose();

    void Sign()
    {
        File.WriteAllText(Input, manifest.ToJsonString());
        Run("minisign", ["-S", "-s", Secret, "-m", Input, "-x", Release.Signature(Input)], input: "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EverySignedPackageHasOneMatchingDownloadProofAndGuide(bool chinese)
    {
        Sign();
        string site = MakeDir(dir.In("site"));
        var verified = Handbook.LoadCatalog(Input, site, PublicKey);
        Assert.Equal(File.ReadAllBytes(Input), File.ReadAllBytes(Combine(site, "manifest.json")));
        Assert.Equal(File.ReadAllBytes(Release.Signature(Input)), File.ReadAllBytes(Combine(site, "manifest.json.minisig")));
        var page = new Handbook(chinese, site, verified).Catalog();
        Assert.Equal($"{Repository}/releases/tag/v{VersionName}", page.Link);
        Assert.Contains(chinese ? "openwrt-zh-CN.html" : "openwrt.html", page.Html);
        var rows = Regex.Matches(page.Html, """<div class="choice">.*?</details></div>""", RegexOptions.Singleline);
        Assert.Equal(44, rows.Count);
        var links = rows.Select(m => m.Value).ToArray();
        foreach (string target in Downloads.Suffixes.Keys)
        {
            string url = $"{Repository}/releases/download/v{VersionName}/{Downloads.Name(target)}";
            string row = Assert.Single(links, r => r.Contains($"href=\"{url}\""));
            Assert.Contains($"href=\"{url}.minisig\"", row);
            Assert.Contains(Sha(Utf8.GetBytes(target)), row);
            Assert.Contains("1.0 MiB", row);
        }
        foreach (string name in new[] { $"awaconnect-bin-{VersionName}-1-aarch64.pkg.tar.zst",
            $"awaconnect-bin-{VersionName}-1-x86_64.pkg.tar.zst", $"{Product}-linux-x64.AppImage",
            $"{Product}-linux-arm64.deb", $"{Product}-win-x64-setup.exe", $"{Product}-linux-x64-cli.tar.gz",
            $"{Product}-win-x64-server.zip", $"{Product}-win-arm64-server.zip",
            $"{Product}-openwrt-apk.tar.gz", $"{Product}-android-arm64.apk" })
            Assert.Contains($"title=\"{name}\"", page.Html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WebsiteAndHandbookShareLanguageLinksAndSignedCatalog(bool signed)
    {
        const string root = "https://mysteriousmy.github.io/AwaConnect/";
        string site = MakeDir(dir.In("site"));
        if (signed) Sign();
        var packages = signed ? Handbook.LoadCatalog(Input, site, PublicKey) : null;
        Handbook.Sitemap(site);
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var urls = XDocument.Load(Combine(site, "sitemap.xml"))
            .Descendants(ns + "loc").Select(x => x.Value).ToArray();
        Assert.Distinct(urls);
        Assert.DoesNotContain(root + "index.html", urls);
        foreach (bool zh in new[] { false, true })
        {
            new Handbook(zh, site, packages).RenderHome();
            string url = root + (zh ? "zh-CN.html" : "");
            string guide = zh ? "index-zh-CN.html" : "guide.html";
            string downloads = zh ? "downloads-zh-CN.html" : "downloads.html";
            string html = File.ReadAllText(Combine(site, zh ? "zh-CN.html" : "index.html"));
            Assert.Contains(url, urls);
            Assert.Contains(root + guide, urls);
            Assert.Contains(root + downloads, urls);
            Assert.Contains($"rel=\"canonical\" href=\"{url}\"", html);
            Assert.Contains($"hreflang=\"en\" href=\"{root}\"", html);
            Assert.Contains($"hreflang=\"zh-CN\" href=\"{root}zh-CN.html\"", html);
            Assert.Contains($"href=\"{guide}\"", html);
            Assert.Equal(signed, html.Contains($"href=\"{downloads}#windows\"", StringComparison.Ordinal));
            Assert.Contains($"href=\"{downloads}\"", html);
            var data = JsonNode.Parse(Regex.Match(html, @"application/ld\+json"">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value)!;
            Assert.Equal(url, data["url"]!.GetValue<string>());
            Assert.Equal(root + downloads, data["mainEntity"]!["downloadUrl"]!.GetValue<string>());
            Assert.Equal(Repository, data["mainEntity"]!["subjectOf"]!["codeRepository"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("channel")]
    [InlineData("version")]
    [InlineData("tamper")]
    public void RejectsWrongOrIncompleteSignedCatalog(string mode)
    {
        if (mode == "incomplete") files.Remove("android-arm64");
        if (mode == "channel") manifest["channel"] = "internal";
        if (mode == "version") manifest["version"] = "1.2.999999";
        Sign();
        if (mode == "tamper") File.AppendAllText(Input, " ");
        string site = MakeDir(dir.In("site"));
        Reject(() => Handbook.LoadCatalog(Input, site, PublicKey));
    }

    [Fact]
    public void DockerSetupPinsBothSignedServerArchivesWithoutBundlingSecrets()
    {
        Sign();
        string site = MakeDir(dir.In("site"));
        DockerDownloads.Generate(site, Handbook.LoadCatalog(Input, site, PublicKey));
        string Local(string name) => File.ReadAllText(Combine(site, "docker", name));
        string online = Local("compose.yaml");
        string docker = Local("Dockerfile");
        Assert.Contains("FROM payload-$${TARGETARCH} AS payload", online);
        Assert.Contains("FROM payload-${TARGETARCH} AS payload", docker);
        Assert.Contains("127.0.0.1:${AWA_ADMIN_PORT:-7450}", online);
        Assert.Contains("USER 1654:1654", docker);
        Assert.DoesNotContain("COPY . ", docker);
        foreach (string arch in new[] { "x64", "arm64" })
        {
            string key = "server-linux-" + arch;
            string digest = Sha(Utf8.GetBytes(key));
            string url = $"{Repository}/releases/download/v{VersionName}/{Downloads.Name(key)}";
            Assert.Contains($"--checksum=sha256:{digest} {url}", online);
            Assert.Contains($"--checksum=sha256:{digest} {url}", docker);
            Assert.Contains($"digest={digest}", Local("install.sh"));
        }
        Assert.DoesNotContain("@VERSION@", Local("install.sh"));
        files["server-linux-arm64"]!["sha256"] = "untrusted";
        Reject(() => DockerDownloads.Generate(site, files));
    }

    [Fact]
    public void ReleaseDownloadTableUsesTheExactPublishedFilenames()
    {
        string body = File.ReadAllText(Combine(Root, "docs", "releases", $"v{VersionName}.md"));
        string url = Repository + "/releases/download/";
        var links = Regex.Matches(body, Regex.Escape(url) + @"([^)]+)\)").Select(m => m.Groups[1].Value);
        var files = Maintainer.Packages().Concat(["SHA256SUMS", "SHA256SUMS.minisig", "awaconnect.pub"]);
        Assert.Equal(files.Select(file => $"v{VersionName}/{file}").Order(), links.Order());
    }

    [Fact]
    public void ExistingOutputDirectoryIsNeverModified()
    {
        var target = MakeDir(dir.In("site"));
        string keep = Combine(target, "index.html");
        File.WriteAllText(keep, "published");
        Reject(() => Handbook.Generate(new Arguments(["--out", target])));
        Assert.Equal("published", File.ReadAllText(keep));
        Assert.Equal(keep, Assert.Single(Directory.GetFiles(target)));
    }
}
