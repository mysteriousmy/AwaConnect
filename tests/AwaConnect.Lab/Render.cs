using static AwaConnect.Lab.PrivateDisplay;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Render(Options options)
    {
        string backend = options.Get("--backend", "wayland")!;
        bool wayland = backend == "wayland", software = options.Flag("--software"), gles = options.Flag("--gles"), profile = options.Flag("--profile");
        string? driver = options.Get("--lavapipe"), save = options.Get("--save");
        Check(wayland || backend == "x11");
        Check(new[] { software, gles, driver != null }.Count(b => b) <= 1);
        if (driver != null) Check(ReadJson(driver)["ICD"].S("library_path").Contains("libvulkan_lvp.so"));
        using var d = new PrivateDisplay();
        using var scope = new Scope();
        var env = new Dictionary<string, string?>();
        Child Spawn(params string[] args) => scope.Own(new Child(args, d.FileAt("runtime.log"), env: env));
        var ready = d.FileAt("ready.json");
        var demo = Spawn(Combine(Root, "scripts/lab"), "ui_fixture", "--ready", ready, "--seconds", "150");
        string? window = null;
        if (wayland)
        {
            var config = d.FileAt("niri.kdl");
            File.WriteAllText(config, """
                layout {
                  gaps 0
                  default-column-width { proportion 1.0; }
                  focus-ring { off; }
                  border { off; }
                }
                animations { off; }
                hotkey-overlay { skip-at-startup; }
                """);
            var compositor = Spawn("niri", "-c", config);
            window = d.Wayland(compositor, env, 942, 1010);
        }
        Until(() => { demo.Alive(); return File.Exists(ready); }, 40);
        var data = ReadJson(ready).S("data");
        var trace = d.FileAt("linux.log");
        string icd = driver != null ? GetFullPath(driver) : d.FileAt("no-vulkan.json");
        env["AWAUI_LINUX_BACKEND"] = backend;
        env["AWAUI_LINUX_LOG"] = trace;
        env["VK_DRIVER_FILES"] = env["VK_ICD_FILENAMES"] = icd;
        if (gles) env["AWAUI_RENDERER"] = "gles";
        string[] flags = software ? ["--software"] : [];
        double launched = Now;
        var ui = Spawn([d.App, "--data", data, "--agent", Native, .. flags]);
        window ??= Await(() => Window(ui), 8);
        string platform = wayland ? "Wayland" : "X11";
        bool Overview() => d.Overview();
        try
        {
            if (profile)
                Until(() => d.Count(91, 7, 532, 70) > 350 && d.Count(405, 96, 933, 277, 'G', 150) > 450, 9, "First visible content");
            double first = Math.Round(1000 * (Now - launched), 2);
            if (!wayland)
            {
                Visible(() => d.Count(240, 5, 530, 77) > 300, .45, "X11 first frame");
                Resize(window, 942, 1010);
            }
            Visible(Overview, 1, "Overview");
            string diagnostics = Read(trace);
            Check(diagnostics.Contains("backend: " + platform));
            if (software) Check(diagnostics.Contains("renderer: Software"));
            else if (gles) Check(diagnostics.Contains("OpenGL ES device") && !diagnostics.Contains("renderer degraded"));
            else if (driver != null) Check(diagnostics.Contains("Vulkan device") && !diagnostics.Contains("renderer degraded"));
            else Check(diagnostics.Contains("renderer: Vulkan") && diagnostics.Contains("renderer degraded"));
            if (save != null) d.Save(save);
            if (profile) ProfileMotion(d, ui, window, first);

            // Keep the pointer above the opener while closing with Escape.
            // In the regression only a thin strip of the chart stayed visible.
            for (int i = 0; i < 2; i++)
            {
                Click(window, 720, 39);
                Visible(() => d.Count(86, 5, 390, 70) < 60 && d.Count(271, 346, 653, 655) > 240, .3, "Mapping dialog");
                X("key", "Escape");
                Pause(.32);
                Visible(Overview, 1.1, "Focus after dialog");
            }
            Click(window, 38, 230);
            Visible(() => d.Count(87, 7, 395, 70) > 350 && d.Count(342, 100, 920, 288, 'G', 150) < 840, .45, "Mappings");
            Click(window, 37, 124);
            Visible(Overview, .5, "Return to overview");
            Resize(window, 1240, 824);
            Visible(() => d.Count(240, 5, 530, 77) > 300 && d.Count(600, 89, 1215, 302, 'G', 150) > 800, .5, "Expanded overview");
            Resize(window, 942, 1010);
            Visible(Overview, .75, "Restored overview");
            CheckForm(d, window, data);
            Visible(Overview, .5, "Return from private service form");
            string expected = software ? "Software" : driver != null ? "GPU (Vulkan)" : gles ? "GPU (OpenGL ES" : "Software (Vulkan fallback)";
            CheckVersions(d, window, env, platform, expected);
            if (wayland) Command(["niri", "msg", "action", "close-window"], env: env);
            else Run(d.FileAt("close"), window);
            Done(ui);
            File.Delete(ready);
            Done(demo, 12);
            Console.WriteLine($"{backend} {expected} first frame, dialogs, focus, navigation and resize passed");
        }
        catch
        {
            if (save != null) d.Save(save + ".failure.png");
            if (File.Exists(trace))
                foreach (var line in File.ReadLines(trace).Where(l => l.Contains("renderer:") || l.Contains("backend:") || l.Contains("renderer degraded")))
                    Console.Error.WriteLine(line[..Math.Min(250, line.Length)]);
            throw;
        }
    }

    private static void CheckForm(PrivateDisplay d, string window, string data)
    {
        using var node = new Agent(data, Native);
        var sessions = Applications(node).Select(s => s.Id()).ToHashSet();
        Check(sessions.Count == 2);
        Click(window, 720, 39);
        Visible(() => d.Count(271, 346, 653, 655) > 240, .4, "Choose mapping");
        Click(window, 470, 235);
        Visible(() => d.Count(582, 769, 677, 805, 'G', 165) > 1400, .5, "New service");
        void Enter(int y, string value)
        {
            Click(window, 410, y);
            X("key", "ctrl+a");
            X("type", "--delay", 28, value);
        }
        Enter(315, "EditorEdge");
        Enter(458, "127.0.0.1:8123");
        Click(window, 627, 785);
        JsonNode? Published() => node.Status().A("services").FirstOrDefault(s => s.S("name") == "EditorEdge");
        var entry = Await(Published, 6, "Click inside field inset did not edit the service");
        Check(entry.S("target") == "127.0.0.1:8123" && entry.S("protocol") == "tcp" && entry.A("allow").Length == 0);
        Check(sessions.SetEquals(Applications(node).Select(s => s.Id())));
        node.Call("remove", new { id = entry.Id() });
        Check(Published() == null);
        Console.WriteLine("Edited both insets, verified private service and unchanged sessions");
    }

    private static void CheckVersions(PrivateDisplay d, string window, Dictionary<string, string?> env, string platform, string expected)
    {
        var packages = ReadJson(Combine(Root, "src/UI/packages.lock.json"))["dependencies"].At("net11.0");
        string release = System.Xml.Linq.XDocument.Load(Combine(Root, "Directory.Build.props")).Descendants("Version").Single().Value;
        string[] cli = ["AwaConnect "+release,"AwAUI "+packages["AwAUI.UI"].S("resolved"),
            "AwAUI.Arc.Primitives "+packages["AwAUI.Arc.Primitives"].S("resolved")];
        Check(Run(d.App, "--version").Split('\n').SequenceEqual(cli));
        Click(window, 38, 905);
        Visible(() => d.Count(802, 97, 897, 140, 'G', 155) > 68, .45, "Version link");
        Click(window, 851, 120);
        Visible(() => d.Count(548, 650, 672, 689, 'G', 155) > 1800, .55, "Version dialog");
        Click(window, 610, 668);
        string[] reader = platform == "Wayland" ? ["wl-paste", "--no-newline"] : ["xclip", "-selection", "clipboard", "-o"];
        var lines = Await(() =>
        {
            var r = Command(reader, timeout: 3, env: env, ok: false);
            return r.Code == 0 && r.Value.Length > 0 ? r.Value.Split('\n') : null;
        }, 4, "Copy to private clipboard failed");
        Check(lines.Length == 5 && lines[..4].SequenceEqual([.. cli, "Agent " + release]));
        Check(lines[4].StartsWith(platform + " · " + expected, StringComparison.Ordinal), "Incorrect live renderer");
        Console.WriteLine("Checked CLI and window versions against lock " + lines[4]);
        X("key", "Escape");
    }

    private static void ProfileMotion(PrivateDisplay d, Child ui, string window, double firstContentMs)
    {
        void Pointer(int x, int y) => X("mousemove", "--window", window, x, y);
        int Sample(string stage, double seconds, bool watch = false)
        {
            var before = ProcessInfo(ui.Pid);
            double start = Now;
            uint[]? previous = null;
            List<double> changes = [];
            int samples = 0;
            if (watch)
            {
                // Sample the globe alone to exclude clock and traffic updates.
                while (Now - start < seconds)
                {
                    var current = d.Pixels(472, 108, 902, 283);
                    if (previous != null && !current.SequenceEqual(previous)) changes.Add(Now);
                    previous = current;
                    samples++;
                    Pause(.002);
                }
            }
            else Pause(seconds);
            var after = ProcessInfo(ui.Pid);
            double duration = Now - start;
            var result = Fields(new
            {
                stage,
                seconds = Math.Round(duration, 3),
                corePercent = Math.Round(100 * (after.D("cpuSeconds") - before.D("cpuSeconds")) / duration, 2),
                pssKiB = Pss(ui.Pid),
                rssKiB = after["rssKiB"],
                fds = after["fds"],
                threads = after["threads"]
            });
            if (watch)
            {
                var gaps = changes.Zip(changes.Skip(1), (a, b) => 1000 * (b - a)).ToArray();
                result["samples"] = samples; result["changes"] = changes.Count;
                result["changesPerSecond"] = Math.Round(changes.Count / duration, 2);
                result["p50Ms"] = Percentile(gaps, 50); result["p95Ms"] = Percentile(gaps, 95);
            }
            Print(result);
            return changes.Count;
        }
        void Settings()
        {
            Click(window, 38, 905);
            Visible(() => d.Count(802, 97, 897, 140, 'G', 155) > 68, .65, "Settings");
            // Scroll down to the appearance group below local controls.
            X("mousemove", "--window", window, 730, 804, "click", "--repeat", 7, "--delay", 95, 5);
            Pause(.6);
            Visible(() => d.Count(120, 384, 880, 600, 'G', 155) > 1500, .3, "Accent swatches");
        }
        void Toggle()
        {
            Click(window, 860, 640);
            Pause(.6);
            Click(window, 36, 128);
            Visible(() => d.Overview(), .8, "Overview after toggling motion");
        }
        Print(new { firstContentMs });
        Pointer(26, 24);
        Pause(2.8);
        var original = d.Pixels(630, 511, 886, 600);
        Sample("traffic", 6);
        Check(!d.Pixels(630, 511, 886, 600).SequenceEqual(original), "Live graph stopped refreshing");
        Check(Sample("still", 1.1, true) == 0, "Animation did not settle");
        Pointer(816, 222);
        Check(Sample("motion", 2.25, true) >= 3, "No visible animation on hover");
        Settings();
        Sample("settings", 5);
        Toggle();
        Pointer(794, 148);
        Pause(.2);
        Check(Sample("reduced", 1.45, true) == 0, "Reduced motion still animates");
        Settings();
        Toggle();
    }
}
