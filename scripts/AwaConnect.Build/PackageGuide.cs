namespace AwaConnect.Build;

// The complete offline handbook is distributed separately. Keep selected
// chapters and their images local, and pin other links to this release.
internal static partial class PackageGuide
{
    internal static Dictionary<string, string> Files(string category, string rid)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        void Include(string list)
        {
            foreach (var path in File.ReadLines(Combine(Scripts, list))) files.Add(path, path);
        }
        if (category == "openwrt-apk")
        {
            files.Add("docs/platforms.md", "platforms.md");
            foreach (var name in new[] { "Subnet-routing.md", "Subnet-routing-zh-CN.md",
                "images/lan-routes.png", "images/lan-policy.png", "images/lan-lookup.png" })
                files.Add("docs/wiki/" + name, "docs/wiki/" + name);
        }
        else Include("package-docs.txt");
        if (category is "openwrt" or "openwrt-apk") Include("package-openwrt-docs.txt");
        if (category == "server" && rid.StartsWith("linux-", StringComparison.Ordinal))
        {
            foreach (var name in new[] { "Docker.md", "Docker-zh-CN.md", "images/docker-login.png", "images/docker-devices.png" })
                files.Add("docs/wiki/" + name, "docs/wiki/" + name);
        }
        return files;
    }

    // Match repository paths in Markdown and quoted HTML attributes. Do not
    // consume URLs, fragments or the surrounding Markdown.
    [GeneratedRegex("""(?<prefix>\]\(|\b(?:href|src)=")(?<path>[\w./-]+)(?=[#")])""", RegexOptions.CultureInvariant)]
    private static partial Regex LocalLink();

    internal static string Render(string source, IReadOnlyDictionary<string, string> files)
    {
        Regular(Combine(Root, source));
        string sourceDir = GetDirectoryName(Combine(Root, source))!;
        string outputDir = GetDirectoryName(Combine(Root, files[source]))!;
        return LocalLink().Replace(File.ReadAllText(Combine(Root, source)), match =>
        {
            string relative = match.Groups["path"].Value;
            if (relative.StartsWith('/')) return match.Value;
            string path = GetFullPath(relative, sourceDir);
            string target = GetRelativePath(Root, path).Replace('\\', '/');
            Require(!target.StartsWith("../", StringComparison.Ordinal) && target != ".." && !IsPathRooted(target),
                $"Link outside repository in {source}");
            string prefix = match.Groups["prefix"].Value;
            if (files.TryGetValue(target, out var local))
                return prefix + GetRelativePath(outputDir, Combine(Root, local)).Replace('\\', '/');
            Require(GetExtension(target) is not (".png" or ".jpg" or ".webp" or ".svg"),
                $"Missing local image in {source}: {target}");
            bool folder = Directory.Exists(path);
            Require(folder || File.Exists(path), $"Unresolved link in {source}: {target}");
            string kind = folder ? "tree" : "blob";
            return $"{prefix}{Repository}/{kind}/v{VersionName}/{target}";
        });
    }

    internal static void Add(Package package, string prefix, string category, string rid)
    {
        var files = Files(category, rid);
        foreach (var (source, dest) in files)
            if (GetExtension(source) == ".md")
                package.Add(prefix + dest, Utf8.GetBytes(Render(source, files)));
            else package.Add(prefix + dest, Combine(Root, source));
    }
}
