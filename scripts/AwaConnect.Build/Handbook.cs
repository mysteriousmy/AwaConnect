using static System.Net.WebUtility;

namespace AwaConnect.Build;

// Generate a static tree. Readers can also use the Pages archive on disk,
// including search and annotations, without cookies or third-party services.
internal sealed partial class Handbook(bool chinese, string output, JsonObject? packages)
{
    const string Site = "https://mysteriousmy.github.io/AwaConnect/";
    static readonly string Source = Combine(Root, "docs", "wiki");
    static readonly (string Slug, string English, string Chinese)[] Topics =
    [
        ("Home", "Overview", "使用手册"),
        ("First-connection", "Scan & pair", "扫码配对"),
        ("Self-hosting", "Install the center", "部署中心"),
        ("Docker", "Docker & Compose", "Docker 部署"),
        ("Personal-mode", "Personal mode", "个人模式"),
        ("Remote-access", "Streaming & remote apps", "串流与远程访问"),
        ("Android", "Android walkthrough", "安卓手机实操"),
        ("Advanced-mode", "Advanced networks", "高级模式与组网"),
        ("Subnet-routing", "Subnet routing", "多网段与回程路由"),
        ("Command-line", "Command line", "命令行"),
        ("OpenWrt", "OpenWrt", "OpenWrt"),
        ("System-service", "Startup & firewall", "启动与防火墙"),
        ("Updates", "Themes & updates", "主题与更新"),
        ("Troubleshooting", "Troubleshooting", "常见问题"),
        ("Downloads", "Downloads", "下载与校验")
    ];

    // Keep the published Chinese handbook URL and every chapter permalink.
    static string FileName(string slug, bool zh) =>
        slug == "Home" ? (zh ? "index-zh-CN.html" : "guide.html") :
        slug.ToLowerInvariant() + (zh ? "-zh-CN" : "") + ".html";
    string Page(string slug) => FileName(slug, chinese);
    string Say(string english, string simplified) => chinese ? simplified : english;
    static string Plain(string html) =>
        Regex.Replace(HtmlDecode(Regex.Replace(html, "<[^>]*>", " ")), @"\s+", " ").Trim();

    internal static void Generate(Arguments args)
    {
        var target = GetFullPath(args.Need("--out"));
        string? manifest = args.Option("--manifest");
        args.Exactly(0);
        Require(!Directory.Exists(target) && !File.Exists(target) && !Linked(target),
            "Choose a new output directory for the handbook");
        using var temp = new Scratch(MakeDir(Parent(target)));
        string tree = MakeDir(temp.In("site"));
        File.WriteAllText(Combine(tree, ".nojekyll"), "");
        foreach (var asset in new[] { "LICENSE", "assets/awaconnect.svg", "docs/handbook/manual.css", "docs/handbook/manual.js" })
            File.Copy(Combine(Root, asset), Combine(tree, GetFileName(asset)));
        var files = manifest == null ? null : LoadCatalog(manifest, tree, Combine(Root, "assets/keys", "awaconnect.pub"));
        if (files != null) DockerDownloads.Generate(tree, files);
        CopySiteAssets(tree);
        foreach (bool zh in new[] { false, true })
        {
            var book = new Handbook(zh, tree, files);
            book.Render();
            book.RenderHome();
        }
        Sitemap(tree);
        Directory.Move(tree, target);
        Console.WriteLine($"Generated {(Topics.Length + 1) * 2} pages with {files?.Count ?? 0} verified downloads in {target}");
    }

    void Render()
    {
        var entries = new List<object>();
        for (int i = 0; i < Topics.Length; i++)
        {
            string slug = Topics[i].Slug;
            var doc = slug == "Downloads" ? Catalog() : Markdown(slug);
            string file = Page(slug);
            File.WriteAllText(Combine(output, file), Layout(i, doc), Utf8);
            entries.Add(new { name = file, title = doc.Title, body = Plain(doc.Html) });
        }
        string search = Combine(output, Say("search", "search-zh-CN"));
        string json = JsonSerializer.Serialize(entries);
        File.WriteAllText(search + ".json", json, Utf8);
        File.WriteAllText(search + ".js", "window.awaTopics=" + json + "\n", Utf8);
    }

    internal sealed record Article(string Title, string Html, string Link);
    static string Link(string path)
    {
        if (path.StartsWith(Site, StringComparison.Ordinal)) return path[Site.Length..];
        if (path.StartsWith("../", StringComparison.Ordinal))
            return Repository + "/blob/main/docs/" + path[3..];
        var parts = path.Split('#', 2);
        if (parts[0].EndsWith(".md", StringComparison.Ordinal) && !parts[0].Contains('/'))
        {
            string name = parts[0][..^3];
            bool zh = name.EndsWith("-zh-CN", StringComparison.Ordinal);
            string slug = zh ? name[..^6] : name;
            Require(Topics.Any(p => p.Slug == slug), $"Unknown page link {path}");
            return FileName(slug, zh) + (parts.Length == 2 ? "#" + parts[1] : "");
        }
        return path;
    }

    Article Markdown(string slug)
    {
        string file = slug + Say("", "-zh-CN") + ".md";
        string[] parts = File.ReadAllText(Combine(Source, file), Utf8).ReplaceLineEndings("\n")
            .Split("\n\n", 3, StringSplitOptions.None);
        Require(parts.Length == 3 && parts[0].StartsWith("# ") && parts[1].StartsWith('['),
            $"Missing title or language link in {file}");
        string body = parts[2].Split("\n---\n", 2)[0];
        // cmark-gfm defaults to suppressing raw HTML and unsafe URL schemes.
        string html = Run("cmark-gfm", ["--extension", "table"], input: body + "\n");
        html = Regex.Replace(html, "<a href=\"([^\"]*)\"", m =>
            "<a href=\"" + HtmlEncode(Link(HtmlDecode(m.Groups[1].Value))) + "\"");
        html = Regex.Replace(html, "<img src=\"([^\"]*)\"", m =>
        {
            var image = m.Groups[1].Value;
            Require(Regex.IsMatch(image, @"\Aimages/[\w-]+\.png\z"), $"Unexpected screenshot {image}");
            var path = Combine(output, image);
            if (!File.Exists(path))
            {
                string src = Combine(Source, image);
                Regular(src);
                File.Copy(src, EnsureParent(path));
            }
            return m.Value + " loading=\"lazy\"";
        });
        html = Regex.Replace(html, @"<p>(<img [^>]+>)</p>", "<figure>$1</figure>")
            .Replace("<table>", "<div class=\"matrix\"><table>").Replace("</table>", "</table></div>");
        if (slug is "Android" or "System-service" or "Command-line") html = Annotate(html, slug);
        if (slug is "First-connection" or "Remote-access" or "Command-line" or "Troubleshooting" or "Home")
            html = $"<p><a href=\"{Page("Android")}\">{Say("Android walkthrough", "安卓手机实操")} →</a></p>" + html;
        if (slug == "Home")
        {
            string link = Say("Save the handbook offline", "下载离线图文手册");
            html += $"""
                <h2 id="offline">{link}</h2>
                <p><a href="{Repository}/archive/refs/heads/gh-pages.zip">AwaConnect · {link} (.zip) ↓</a></p>
                <p>{Say("Unzip it and open <code>guide.html</code>. Search and screenshot zoom work offline. Downloads and external links need a connection.",
                        "解压后打开 <code>index-zh-CN.html</code>。搜索和放大截图无需联网，下载安装包和访问外部链接需要联网。")}</p>
                """;
        }
        return new(parts[0][2..].Trim(), html, Repository + "/blob/main/docs/wiki/" + file);
    }

    // Each pin is a percentage of the original capture. Keep the same
    // coordinates on mobile, in the offline archive and in the zoom view.
    static string Annotate(string html, string slug)
    {
        bool mobile = slug == "Android";
        Dictionary<string, (int Number, double X, double Y, double W, double H)[]> pins = new()
        {
            ["nearby"] = [(1, 11, 56.4, 78, 5.8)],
            ["start"] = [(2, 53, 6.2, 14, 5.7)],
            ["album"] = [(3, 6, 51.9, 88, 8.3)],
            ["new"] = [(4, 62, 62.1, 29, 5.4)],
            ["connected"] = [(5, 6, 80.7, 88, 7.3)],
            ["stream"] = [(6, 59, 23.8, 34, 4.6), (7, 61, 44.6, 30, 5.7)],
            ["power"] = [(8, 70, 59, 19, 5.8)],
            ["ports"] = [(9, 6, 45, 88, 36.9)],
            ["revoked"] = [(10, 4, 73.6, 92, 14.5)],
            ["subnets"] = [(11, 8.5, 55.4, 83, 12.1), (12, 6.3, 78.9, 87.4, 5.3)]
        };
        if (slug == "System-service")
            pins = new()
            {
                ["settings"] = [(1, 89, 22.8, 6, 6.3), (2, 89, 32.5, 6, 6.3), (3, 89, 42.2, 6, 6.3)],
                ["service"] = [(4, 32.8, 61, 34.4, 6.5), (5, 32.8, 68, 34.4, 6.5)],
                ["login"] = [(6, 32.8, 45.5, 34.4, 6.2), (7, 32.8, 52.2, 34.4, 6.2)],
                ["review"] = [(8, 32.8, 41.2, 34.4, 6.9), (9, 59, 56.7, 8.6, 4.6), (10, 59.3, 67.2, 8, 6.3)],
                ["management"] = [(11, 32.8, 70.5, 34.4, 6.3)]
            };
        if (slug == "Command-line")
            pins = new()
            {
                ["menu"] = [(1, 4.5, 39.7, 42.5, 5.5)],
                ["pair"] = [(2, 2.4, 55.1, 38.3, 9.7)],
                ["reply"] = [(3, 2.2, 73.1, 74.8, 5.7)],
                ["moonlight"] = [(4, 2.4, 83.4, 62, 6.3)],
                ["watch"] = [(5, 4.2, 67.2, 91.7, 13.6)],
                ["network"] = [(6, 2.3, 46.4, 71.5, 8.1)],
                ["subnets"] = [(7, 11.7, 32.2, 43.4, 18.2), (8, 2.3, 22.5, 31.1, 9.4)]
            };
        string prefix = slug == "Command-line" ? "cli" : mobile ? "android" : "startup";
        string pattern = """<figure>(<img src="images/DEVICE-([a-z]+)\.png"[^>]+>)</figure>""".Replace("DEVICE", prefix);
        string ratio = slug == "Command-line" ? "screen wide terminal" : mobile ? "screen" : "screen wide";
        string result = Regex.Replace(html, "(?:" + pattern + @"\s*)+", group =>
            (mobile ? "<div class=\"phone-list\">" : "<div>") + Regex.Replace(group.Value, pattern, image =>
            {
                Require(pins.Remove(image.Groups[2].Value, out var markers), "Missing or duplicate screen capture");
                var labels = markers.Select(p => FormattableString.Invariant(
                    $"<i class=\"pin\" aria-hidden=\"true\" style=\"left:{p.X}%;top:{p.Y}%;width:{p.W}%;height:{p.H}%\"><b>{p.Number}</b></i>"));
                string shape = mobile && image.Groups[2].Value == "subnets" ? "screen compact" : ratio;
                return $"<figure><div class=\"{shape}\">" + image.Groups[1].Value + string.Concat(labels) + "</div></figure>";
            }) + "</div>\n");
        Require(pins.Count == 0, "Screenshot annotation is out of date");
        return result;
    }

    string Layout(int position, Article doc)
    {
        string slug = Topics[position].Slug;
        string language = Say("en", "zh-CN");
        string other = Say("zh-CN", "en");
        string title = HtmlEncode(doc.Title);
        string search = Say("Search topics", "搜索手册");
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        var rail = new StringBuilder();
        string content = Regex.Replace(doc.Html, @"<h([2-6])([^>]*)>(.*?)</h\1>", match =>
        {
            string level = match.Groups[1].Value;
            string heading = match.Groups[3].Value;
            string caption = Plain(heading);
            string key = Regex.Match(match.Groups[2].Value, "id=\"([^\"]+)\"").Groups[1].Value;
            if (key.Length == 0)
                key = Regex.Replace(caption.ToLowerInvariant(), @"[^\w\s-]", "").Replace(' ', '-');
            string id = key;
            for (int i = 1; !anchors.Add(id); i++) id = key + "-" + i;
            if (level == "2") rail.Append($"<a href=\"#{id}\">{HtmlEncode(caption)}</a>");
            return $"<h{level} id=\"{id}\">{heading}</h{level}>";
        }, RegexOptions.Singleline);

        string Topic(int index, bool group = false)
        {
            var row = Topics[index];
            string section = row.Slug switch
            {
                "Home" => Say("Guide", "使用指南"),
                "First-connection" => Say("Connect", "连接设备"),
                "Remote-access" => Say("Workflows", "实际使用"),
                "System-service" => Say("Maintain", "日常维护"),
                _ => ""
            };
            string header = group && section != "" ? $"<div class=\"nav-label\">{section}</div>" : "";
            string current = position == index ? " aria-current=\"page\"" : "";
            return $"{header}<a href=\"{Page(row.Slug)}\"{current}><span>{index:D2}</span>{HtmlEncode(Say(row.English, row.Chinese))}</a>";
        }
        string description = HtmlEncode(Description(slug));
        string sidebar = string.Concat(Enumerable.Range(0, Topics.Length).Select(i => Topic(i, true)));
        string previous = position == 0 ? "" : $"<small>{Say("Previous", "上一篇")}</small>{Topic(position - 1)}";
        string source = slug == "Downloads" ? Say("Release on GitHub", "GitHub 发布页") : Say("Read the source", "查看原文");
        string hero = position != 0 ? "" : $"""
            <div class="quick">
              <a href="{Page("First-connection")}"><b>{Say("Pair directly", "直接扫码配对")}</b><small>{Say("Two devices, no center", "两台设备，无需中心")}</small></a>
              <a href="{Page("Self-hosting")}"><b>{Say("Self-host", "自建中心")}</b><small>{Say("Manage more devices", "管理更多个人设备")}</small></a>
              <a href="{Page("Command-line")}"><b>{Say("Open a terminal", "使用命令行")}</b><small>{Say("Headless & mixed setups", "无桌面或混合使用")}</small></a>
            </div>
            """;
        return $"""
            <!doctype html>
            <html lang="{language}"><head>
            <meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <meta name="description" content="{description}">
            <meta property="og:type" content="article">
            <meta property="og:title" content="{title} · AwaConnect">
            <meta property="og:description" content="{description}">
            <meta property="og:site_name" content="AwaConnect">
            <meta name="twitter:card" content="summary_large_image">
            <meta name="color-scheme" content="light dark">
            {PageMetadata(slug)}
            <title>{title} · AwaConnect</title><link rel="icon" href="awaconnect.svg">
            <script src="site/theme.js"></script><link rel="stylesheet" href="manual.css">
            <script src="manual.js" defer></script></head>
            <body><a class="skip" href="#chapter">{Say("Skip to chapter", "跳到正文")}</a>
            <header><div><button id="menu" aria-controls="topics" aria-expanded="false" aria-label="{Say("Menu", "菜单")}">☰</button>
            <a class="logo" href="{Home}"><img alt="" src="awaconnect.svg" width="34" height="34">AwaConnect</a>
            <a class="crumb" href="{Page("Home")}">{Say("Handbook", "使用手册")}</a><a class="lang" lang="{other}" href="{FileName(slug, !chinese)}">{Say("简体中文", "English")}</a>
            <button type="button" id="theme" aria-label="{Say("Switch theme", "切换主题")}">{ThemeIcons}</button>
            <a class="repo" href="{Repository}">GitHub ↗</a><a class="get" href="{Page("Downloads")}">{Say("Download", "下载")}</a>
            </div></header>
            <div class="shell"><nav id="topics" aria-label="{Say("Chapters", "手册章节")}"><input type="search" aria-label="{search}" placeholder="{search}">
            <div id="links">{sidebar}</div><div class="results" hidden></div></nav>
            <main id="chapter" tabindex="-1"><article><div class="eyebrow"><i></i> AwaConnect <span>/</span> v{VersionName} <span>/</span> {position:D2}</div>
            <h1>{title}</h1>{hero}{content}</article><div class="pager"><div>{previous}</div>
            <div><small>{Say("Next", "下一篇")} →</small>{Topic((position + 1) % Topics.Length)}</div></div>
            <footer><a href="{doc.Link}">{source} ↗</a><a href="#">{Say("Back to top", "回到顶部")} ↑</a></footer></main>
            <aside aria-labelledby="contents"><div class="nav-label" id="contents">{Say("On this page", "本页目录")}</div>{rail}<a class="source" href="{doc.Link}">{(slug == "Downloads" ? Say("Release", "发布说明") : "Markdown")} ↗</a></aside></div>
            <dialog aria-label="{Say("Screenshot", "截图")}"><button id="close" aria-label="{Say("Close", "关闭")}">×</button><img alt=""></dialog></body></html>
            """;
    }
}
