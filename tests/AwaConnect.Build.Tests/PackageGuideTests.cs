using System.Text.RegularExpressions;

namespace AwaConnect.Build.Tests;

public sealed class PackageGuideTests
{
    [Theory]
    [InlineData("desktop", "win-x64")]
    [InlineData("cli", "linux-arm64")]
    [InlineData("server", "linux-x64")]
    [InlineData("openwrt", "x86_64")]
    [InlineData("openwrt-apk", "")]
    public void PackagedChaptersHaveNoDanglingLocalLinks(string category, string rid)
    {
        var files = PackageGuide.Files(category, rid);
        var included = files.Values.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(files.Count, included.Count);
        foreach (var (source, dest) in files)
        {
            Assert.True(File.Exists(Combine(Root, source)), source);
            if (!source.EndsWith(".md", StringComparison.Ordinal)) continue;
            string text = PackageGuide.Render(source, files);
            string folder = GetDirectoryName(Combine(Root, dest))!;
            foreach (Match link in Regex.Matches(text, """(?:\]\(|(?:src|href)=")([^"\s)#]+)"""))
            {
                string value = link.Groups[1].Value;
                if (value.Contains(':') || value.StartsWith('/')) continue;
                string target = GetRelativePath(Root, GetFullPath(value, folder)).Replace('\\', '/');
                Assert.True(included.Contains(target), $"{dest} -> {value}");
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("-zh-CN")]
    public void RouterChaptersStayLocalAndOmittedChaptersUseTheReleaseTag(string suffix)
    {
        string chapter = $"docs/wiki/Subnet-routing{suffix}.md";
        string router = $"OpenWrt{suffix}.md";
        var cli = PackageGuide.Files("cli", "linux-x64");
        var bundle = PackageGuide.Files("openwrt-apk", "");
        Assert.Contains($"{Repository}/blob/v{VersionName}/docs/wiki/{router}", PackageGuide.Render(chapter, cli));
        Assert.Contains($"({router})", PackageGuide.Render(chapter, bundle));
        Assert.Contains($"(images/luci-subnets{(suffix == "" ? "" : "-zh")}.png)", PackageGuide.Render("docs/wiki/" + router, bundle));
        Assert.Contains("(images/lan-lookup.png)", PackageGuide.Render(chapter, bundle));
        Assert.Contains("href=\"docs/wiki/Command-line.md\"", PackageGuide.Render("README.md", cli));
    }
}
