using static System.Net.WebUtility;

namespace AwaConnect.Build;

internal sealed partial class Handbook
{
    // Verify the exact bytes that will be distributed. The download paths
    // come from our release model, never from URLs supplied by a manifest.
    internal static JsonObject LoadCatalog(string path, string tree, string key)
    {
        string snapshot = Combine(tree, Release.Manifest);
        File.WriteAllBytes(snapshot, Release.Read(path));
        File.WriteAllBytes(Release.Signature(snapshot), Release.Read(Release.Signature(path)));
        Release.VerifySignature(snapshot, key);
        var state = new JsonObject
        {
            ["minimum"] = 1L,
            ["serial"] = 0L,
            ["channel"] = "stable",
            ["minimumVersion"] = VersionName,
            ["checked"] = 0L,
            ["version"] = ""
        };
        var manifest = Release.Validate(Release.Read(snapshot), state, VersionName,
            "source", null, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var files = manifest["files"]!.AsObject();
        Require(files.Count == Downloads.Suffixes.Count, "Incomplete platform list");
        return files;
    }

    internal Article Catalog()
    {
        string title = Say("Download AwaConnect", "下载 AwaConnect");
        if (packages == null)
            return new(title, $"<p><a href=\"{Repository}/releases/latest\">{Say("Latest release", "最新正式版")} ↗</a></p>",
                Repository + "/releases");

        string download = $"{Repository}/releases/download/v{VersionName}/";
        var remaining = new HashSet<string>(Downloads.Suffixes.Keys, StringComparer.Ordinal);
        var sections = new StringBuilder();
        var shortcuts = new StringBuilder();
        string Entry((string Target, string Caption) item)
        {
            Require(remaining.Remove(item.Target), "Duplicate download " + item.Target);
            var file = packages[item.Target]!;
            var name = Downloads.Name(item.Target);
            var size = file["size"]!.GetValue<long>() / 1048576.0;
            return $"""
                <div class="choice">
                <a class="download" href="{download}{name}" title="{name}"><span>{HtmlEncode(item.Caption)}</span>
                <small>{size:F1} MiB</small><svg aria-hidden="true" width="19" height="19" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4"/></svg></a>
                <details><summary>{Say("Verify", "校验")}</summary>
                <div class="proof"><strong>{name}</strong><a href="{download}{name}.minisig">{Say("Minisign signature", "Minisign 签名")} ↓</a>
                <small>SHA-256</small><code>{file.Str("sha256")}</code></div></details></div>
                """;
        }

        void Section(string anchor, string heading, string description, (string, string)[] first,
            (string, string)[]? other = null, string? label = null)
        {
            shortcuts.Append($"<a href=\"#{anchor}\">{HtmlEncode(heading)}</a>");
            sections.Append($"<section><h2 id=\"{anchor}\">{HtmlEncode(heading)}</h2><p>{description}</p>")
                .Append("<div class=\"choices\">").AppendJoin("", first.Select(Entry)).Append("</div>");
            if (other is { Length: > 0 })
            {
                var more = label ?? Say("Other formats", "更多格式");
                sections.Append($"<details class=\"extras\"><summary>{HtmlEncode(more)}</summary><div class=\"choices\">")
                    .AppendJoin("", other.Select(Entry)).Append("</div></details>");
            }
            sections.Append("</section>\n");
        }
        string Guide(string page, string en, string zh) => $" <a href=\"{Page(page)}\">{Say(en, zh)} →</a>";
        static (string, string)[] Pair(string prefix, string label, string suffix = "") =>
            [(prefix + "-x64" + suffix, label + " · x64"), (prefix + "-arm64" + suffix, label + " · arm64")];
        (string, string)[] Portable(string os) =>
        [
            .. Pair("desktop-" + os, Say("Portable", "便携版")),
            .. Pair("desktop-lean-" + os, Say("Without Web console", "不含 Web 控制台"))
        ];

        Section("windows", "Windows",
            Say("Choose x64 for Intel and AMD PCs, or arm64 for Windows on Arm. Tested on Windows 7 SP1 x64 in a VM. The installers have no Authenticode signature.",
                "常见 Intel 和 AMD 电脑选 x64，Windows on Arm 选 arm64。已在 Windows 7 SP1 x64 虚拟机验证。安装程序未附 Authenticode 签名。"),
            Pair("desktop-win", Say("Installer", "安装版"), "-setup"), Portable("win"));
        Section("android", "Android",
            Say("Android 8 or later. Most phones use arm64. Verify the signing certificate before installation.",
                "要求 Android 8 或更高版本。大部分手机选 arm64，安装前请核对签名证书。") +
            Guide("Android", "Android walkthrough", "安卓手机实操"),
            [("android-arm64", Say("Phone APK · arm64", "手机 APK · arm64"))],
            [("android-x64", Say("Emulator APK · x64", "模拟器 APK · x64"))], Say("Emulator", "模拟器"));
        Section("macos", "macOS",
            Say("For Apple silicon and Intel Macs with macOS 15 or later. The app is ad hoc signed and has no Apple notarization.",
                "通用版兼容 Apple 芯片和 Intel，要求 macOS 15 或更高版本。采用 ad hoc 签名，未经过 Apple 公证。"),
            [("desktop-osx-universal-dmg", Say("Universal DMG", "通用版 DMG"))],
            [("desktop-osx-universal", Say("Universal ZIP", "通用版 ZIP")), .. Portable("osx")]);
        Section("linux", "Linux",
            Say("The desktop requires glibc 2.27 or later. Pick a package for your distribution or use the AppImage.",
                "桌面客户端要求 glibc 2.27 或更高版本。按发行版选择安装包，也可以直接运行 AppImage。") +
            Guide("System-service", "Installation and startup", "安装与启动"),
            [.. Pair("desktop-linux", "Debian / Ubuntu", "-deb"), .. Pair("desktop-linux", "AppImage", "-appimage"),
                .. Pair("desktop-linux", "Arch · pacman", "-arch")],
            Portable("linux"), Say("Portable archives", "便携版"));
        Section("cli", Say("Command line", "纯命令行"),
            Say("Desktop builds already include the CLI. Use these smaller archives on headless systems.",
                "桌面包已经包含命令行工具。无桌面系统可以单独下载下面的包。") + Guide("Command-line", "CLI guide", "命令行教程"),
            [.. Pair("cli-linux", "Linux"), .. Pair("cli-win", "Windows"), .. Pair("cli-osx", "macOS")]);
        Section("center", Say("Self-hosted center", "自建中心"),
            Say("Linux archives include Docker Compose. Windows requires Windows 11 or Server 2022 or later. Both include the admin console.",
                "Linux 包含 Docker Compose。Windows 要求 Windows 11 或 Server 2022 及以上。两者均内置管理界面。") +
            Guide("Self-hosting", "Installation guide", "部署说明") +
            Guide("Docker", "Docker & Compose", "Docker 部署"), [.. Pair("server-linux", "Linux"), .. Pair("server-win", "Windows")]);
        Section("openwrt", "OpenWrt",
            Say("The signed bundle contains six router architectures, a LuCI app and a local Web console. Check your ABI before installing.",
                "签名合集包含 6 种路由器架构、LuCI 应用和本地 Web 控制台。请在安装前核对 ABI。") +
            Guide("OpenWrt", "Router guide", "路由器图文教程"),
            [("openwrt-apk", Say("OpenWrt 25.12 · apk bundle", "OpenWrt 25.12 · apk 合集"))],
            [.. Downloads.Routers.Keys.Select(abi => ("openwrt-" + abi, abi))],
            Say("Individual agent archives", "各架构独立程序"));
        Section("source", Say("Web console and source", "Web 控制台与源码"),
            Say("Use the local Web console with an agent. The center includes its own administration site.",
                "本地 Web 控制台由设备后台提供服务。中心管理界面已内嵌在中心程序里。"),
            [("web-browser-wasm", Say("Local Web console", "本地 Web 控制台")),
                ("source", Say("Project source", "项目源码")), ("third-party-source", Say("Third-party sources", "第三方源码"))]);
        Require(remaining.Count == 0, "Unlisted targets " + string.Join(", ", remaining));
        string html = $"""
            <p>{Say("Select your device. Downloads come directly from GitHub.", "选择要安装的设备。下方安装包均直接从 GitHub 下载。")}</p>
            <div class="platforms">{shortcuts}</div>
            <div class="checks"><a href="{download}SHA256SUMS">SHA256SUMS</a> ·
            <a href="{download}SHA256SUMS.minisig">{Say("Signature", "签名")}</a> ·
            <a href="{download}awaconnect.pub">{Say("Public key", "公钥")}</a> · {Guide("Updates", "Check signatures", "签名校验教程")}</div>
            {sections}
            """;
        return new(title, html, $"{Repository}/releases/tag/v{VersionName}");
    }
}
