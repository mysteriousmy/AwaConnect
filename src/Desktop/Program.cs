using AwaConnect.Desktop;
using AwaConnect.UI;
using AwAUI.Desktop;

const string Usage = "AwaConnect [--data <目录>] [--agent <程序路径>] [--software] | --version";

if (args is ["--version"])
{
    Console.WriteLine(ConnectApplication.VersionSummary);
    return 0;
}

if (args is ["--help" or "-h"])
{
    Console.WriteLine(Usage);
    return 0;
}

bool ReadPath(string key, out string? path)
{
    path = null;
    var prefix = key + "=";
    for (var i = 0; i < args.Length; i++)
    {
        string value;
        if (args[i] == key)
        {
            if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return false;
            value = args[i];
        }
        else if (args[i].StartsWith(prefix, StringComparison.Ordinal)) value = args[i][prefix.Length..];
        else continue;
        if (path != null || string.IsNullOrWhiteSpace(value)) return false;
        try { path = Path.GetFullPath(value); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        { return false; }
    }
    return true;
}

if (!ReadPath("--data", out var data) || !ReadPath("--agent", out var path) ||
    args.Any(a => a is "--version" or "--help" or "-h"))
{
    Console.Error.WriteLine(Usage);
    return 2;
}
var root = data ?? DesktopClient.DefaultDirectory();
if (root == null)
{
    Console.Error.WriteLine("找不到有效的用户目录，请用 --data 指定数据目录的绝对路径。");
    return 2;
}
var activation = OperatingSystem.IsLinux() ? NiriActivation.ForProfile(root) : null;
if (activation?.TryRestore() == true) return 0;
var binary = path ?? DesktopClient.FindAgent();
using var client = new DesktopClient(root, binary);
// Keep the tested Vulkan path and AwAUI's software fallback on Linux.
if (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWAUI_RENDERER")))
    Environment.SetEnvironmentVariable("AWAUI_RENDERER", "vulkan");
var builder = AwAppBuilder.Create();
if (OperatingSystem.IsLinux())
    builder.UseClientSideWindowDecorations().UseAppId("org.awaconnect.desktop");
return builder
    .ConfigureFonts(fonts =>
    {
        // A minimal system image may have no Chinese fonts. These OFL
        // subsets are local files, also included in the console-free bundle.
        foreach (var file in new[] { "Console.otf", "Mono.otf", "Names.otf" })
        {
            var font = Path.Combine(DesktopClient.FontDirectory, file);
            if (File.Exists(font)) fonts.RegisterFile(font);
        }
    })
    .RunApplication(new ConnectApplication(client, new DesktopTitleBar(client, activation)), args);
