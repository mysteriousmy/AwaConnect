namespace AwaConnect.Build;

internal sealed partial class Handbook
{
    static readonly string Assets = Combine(Root, "docs", "handbook", "site");
    string Home => Say("index.html", "zh-CN.html");

    // Use the project URL as the canonical English home, including when
    // following an offline-compatible link to index.html.
    static string PublicUrl(string? topic, bool zh) =>
        Site + (topic != null ? FileName(topic, zh) : zh ? "zh-CN.html" : "");

    string Description(string slug) => slug switch
    {
        "Home" => Say("Explore the illustrated AwaConnect handbook. Pair two devices, host a center, share an app or connect a remote network.",
            "AwaConnect 图文手册，带你从两台设备配对开始，学习自建中心、共享应用、远程访问和虚拟组网。"),
        "First-connection" => Say("Pair a phone with a computer in AwaConnect without a center. See when to scan a QR code and when to return a response file.",
            "用 AwaConnect 独立配对手机与电脑。图解如何扫码、核对配对码，以及跨网时怎样回传应答二维码或文件。"),
        "Self-hosting" => Say("Install your AwaConnect center on Windows or Linux. Configure storage, sign in to the admin console and add your first device.",
            "在 Windows 或 Linux 部署 AwaConnect 中心，设置数据源、初始化管理后台并添加第一台设备。"),
        "Docker" => Say("Deploy the AwaConnect center with Docker Compose. Configure ports and persistent storage, then check the installation.",
            "使用 Docker Compose 部署 AwaConnect 中心，配置环境变量、开放端口、持久化数据并检查服务状态。"),
        "Personal-mode" => Say("Sign in to AwaConnect on your devices and use a management phone to approve a new computer by scanning its QR code.",
            "在 AwaConnect 个人模式下登录设备账号，将手机设为管理设备，扫码批准新电脑，再按设备共享应用。"),
        "Remote-access" => Say("Connect Moonlight to Sunshine, use Remote Desktop or SSH, and access a home NAS through an AwaConnect local endpoint.",
            "用 AwaConnect 共享 Sunshine 给 Moonlight 串流，配置远程桌面、SSH 和 NAS 访问，并找到客户端对应的本机入口。"),
        "Android" => Say("Set up AwaConnect on Android, scan an invitation, allow background activity and use the system VPN for a virtual network.",
            "在安卓手机上使用 AwaConnect，扫码配对、允许后台运行、连接共享应用，以及用系统 VPN 加入虚拟网络。"),
        "Subnet-routing" => Say("Share several private subnets through one Linux or OpenWrt gateway. Check the return route and limit access by IPv4 protocol.",
            "用 Linux 或 OpenWrt 网关一次共享多个私有网段，核对回程路由，按 IPv4 协议号管理访问。"),

        "Advanced-mode" => Say("Build a virtual network with AwaConnect. Set gateway routes and reach individual hosts even when two LANs use the same subnet.",
            "在 AwaConnect 高级模式设置虚拟组网和网关路由。两端网段重叠时，为远端主机分配独立虚拟 IP。"),
        "Command-line" => Say("Pair devices, share applications and monitor traffic with the AwaConnect CLI. Combine a headless computer with the mobile or desktop UI.",
            "用 AwaConnect CLI 在终端配对设备、共享应用、监测流量。无桌面电脑也可以和手机或桌面图形客户端配合使用。"),
        "OpenWrt" => Say("Install AwaConnect on an OpenWrt router and use LuCI or the standalone web console to manage services and startup.",
            "在 OpenWrt 路由器安装 AwaConnect，通过 LuCI 或独立 Web 控制台管理服务、设置开机启动。"),
        "System-service" => Say("Install AwaConnect as a system service, start the desktop app at sign-in and manage permanent firewall rules.",
            "把 AwaConnect 安装为系统服务，设置开机启动或登录自启，查看和管理永久防火墙规则。"),
        "Updates" => Say("Change the AwaConnect theme, check for updates, verify release signatures and recover a previous installation.",
            "切换 AwaConnect 主题，检查版本更新，校验安装包签名并了解如何恢复之前的安装。"),
        "Troubleshooting" => Say("Diagnose pairing timeouts and unreachable apps in AwaConnect. Check whether the active connection is direct or relayed.",
            "排查 AwaConnect 扫码超时、打洞失败和本机入口无法访问等问题，判断实际连接使用直连还是中继。"),
        "Downloads" => Say("Find the right AwaConnect client, CLI, OpenWrt package or self-hosted server for your platform, with verification instructions.",
            "下载 AwaConnect 桌面端、安卓版、命令行、OpenWrt 路由器包和自托管服务端，按系统和架构选择并校验安装包。"),
        _ => throw new InvalidDataException($"Missing handbook description for {slug}")
    };

    string PageMetadata(string? topic)
    {
        string en = PublicUrl(topic, false), zh = PublicUrl(topic, true);
        string url = Say(en, zh);
        return $"""
            <link rel="canonical" href="{url}">
            <link rel="alternate" hreflang="en" href="{en}">
            <link rel="alternate" hreflang="zh-CN" href="{zh}">
            <link rel="alternate" hreflang="x-default" href="{en}">
            <meta property="og:url" content="{url}">
            <meta property="og:image" content="{Site}site/{Say("social", "social-zh")}.jpg">
            <meta property="og:image:width" content="1200">
            <meta property="og:image:height" content="630">
            """;
    }

    internal static void Sitemap(string tree)
    {
        var xml = new StringBuilder("""
            <?xml version="1.0" encoding="UTF-8"?>
            <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
            """);
        foreach (string? slug in Topics.Select(t => t.Slug).Prepend<string?>(null))
            foreach (bool zh in new[] { false, true })
                xml.Append($"\n  <url><loc>{PublicUrl(slug, zh)}</loc></url>");
        xml.Append("\n</urlset>\n");
        File.WriteAllText(Combine(tree, "sitemap.xml"), xml.ToString(), Utf8);
    }

    const string ThemeIcons = """
        <svg aria-hidden="true" width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round">
        <path class="moon" d="M20.8 13A9 9 0 0 1 11 3.2 9 9 0 1 0 20.8 13Z"/>
        <g class="sun"><circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.5 1.5m11 11L19 19M5 19l1.5-1.5m11-11L19 5"/></g></svg>
        """;

    static void CopySiteAssets(string tree)
    {
        var site = MakeDir(Combine(tree, "site"));
        // Deliberately exclude the HTML template, source files and local previews.
        foreach (string name in new[] { "home.css", "home.js", "theme.js", "link.webp", "day.webp",
                                         "night.webp", "geist.woff2", "Geist-OFL.txt", "social.jpg", "social-zh.jpg" })
        {
            string path = Combine(Assets, name);
            Regular(path);
            File.Copy(path, Combine(site, name));
        }
        foreach (string image in new[] { "dashboard.png", "center-hero.png" })
        {
            string path = Combine(Source, "images", image);
            Regular(path);
            File.Copy(path, EnsureParent(Combine(tree, "images", image)));
        }
    }

    internal void RenderHome()
    {
        // All markup and translations are local. No JS or remote service is
        // needed to read the landing page, follow a guide or find a package.
        string html = File.ReadAllText(Combine(Assets, "home.html"), Utf8);
        html = Regex.Replace(html, @"\{\{([^|{}]+)\|([^|{}]+)\}\}",
            m => Say(m.Groups[1].Value, m.Groups[2].Value));
        html = Regex.Replace(html, "@page:([A-Za-z-]+)@", m =>
        {
            string name = m.Groups[1].Value;
            Require(Topics.Any(t => t.Slug == name), $"Unknown handbook chapter {name}");
            return Page(name);
        });
        html = Regex.Replace(html, "@get:([a-z]+)@", m =>
            Page("Downloads") + (packages == null ? "" : "#" + m.Groups[1].Value));
        html = Regex.Replace(html, "@icon:([a-z-]+)@", m =>
        {
            var id = "i-" + m.Groups[1].Value;
            Require(html.Contains($"id=\"{id}\"", StringComparison.Ordinal), $"Missing icon {id}");
            return $"<svg aria-hidden=\"true\" class=\"icon\" viewBox=\"0 0 24 24\"><use href=\"#{id}\"/></svg>";
        });
        html = html.Replace("@theme@", ThemeIcons).Replace("@metadata@", PageMetadata(null))
            .Replace("@repo@", Repository).Replace("@site@", Site)
            .Replace("@version@", VersionName)
            .Replace("@url@", PublicUrl(null, chinese)).Replace("@lang@", Say("en", "zh-CN"));
        Require(!html.Contains("{{", StringComparison.Ordinal) &&
            !Regex.IsMatch(html, @"@[a-zA-Z:-]+@"), "Unresolved landing page token");
        File.WriteAllText(Combine(output, Home), html, Utf8);
    }
}
