using System.Text.RegularExpressions;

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
        Assert.Equal(42, rows.Count);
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
            $"{Product}-openwrt-apk.tar.gz", $"{Product}-android-arm64.apk" })
            Assert.Contains($"title=\"{name}\"", page.Html);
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
