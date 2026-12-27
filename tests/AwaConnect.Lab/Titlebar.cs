using static AwaConnect.Lab.PrivateDisplay;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    private sealed record Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    private static Bounds? Painted(PrivateDisplay display, int width, int height)
    {
        var buffer = display.Pixels(0, 0, width, height);
        int x1 = width, y1 = height, x2 = -1, y2 = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((buffer[y * width + x] & 0xffffff) == 0) continue;
                x1 = Math.Min(x, x1); x2 = Math.Max(x, x2);
                y1 = Math.Min(y, y1); y2 = Math.Max(y, y2);
            }
        }
        return x2 < 0 ? null : new(x1, y1, x2 + 1, y2 + 1);
    }

    private static void Titlebar(Options options)
    {
        string backend = options.Required("--backend");
        Check(backend is "x11" or "wayland");
        bool wayland = backend == "wayland";
        var screen = new Bounds(0, 0, 1480, 1160);
        using var d = new PrivateDisplay();
        using var scope = new Scope();
        Dictionary<string, string?> env = new() { ["AWAUI_LINUX_LOG"] = d.FileAt("host.log") };
        Child Spawn(params string[] args) => scope.Own(new Child(args, d.FileAt("window.log"), env: env));
        if (wayland)
        {
            string config = d.FileAt("test.kdl");
            File.WriteAllText(config, """
                animations { off; }
                hotkey-overlay { skip-at-startup; }
                xwayland-satellite { off; }
                layout { gaps 0; focus-ring { off; }; border { off; }; }
                window-rule { open-floating true; }
                """);
            d.Wayland(Spawn("niri", "-c", config), env, screen.Width, screen.Height);
        }
        else
        {
            var session = Spawn("dbus-run-session", "--", "xfwm4", "--compositor=off");
            // Both the disposable bus and window manager inherit the same
            // log handles. Stop their whole process tree before draining it.
            scope.Defer(() => { if (!session.Process.HasExited) session.Process.Kill(entireProcessTree: true); });
            Until(() => Run("xprop", "-root", "_NET_SUPPORTING_WM_CHECK").Contains("window id"));
        }
        string[] args = [d.App, "--software", "--data", d.FileAt("profile"), "--agent", d.FileAt("absent")];
        var app = Spawn(args);
        string? xid = null;
        if (!wayland)
        {
            xid = Await(() => Window(app), 8, "No X11 client");
            string hints = Run("xprop", "-id", xid, "_MOTIF_WM_HINTS", "_NET_FRAME_EXTENTS");
            Check(hints.Contains("0x2, 0x0, 0x0") && hints.Contains("0, 0, 0, 0"), "Unexpected system frame");
        }

        Bounds? Area()
        {
            app.Alive();
            if (!wayland) return Painted(d, screen.Width, screen.Height);
            var views = Command(["niri", "msg", "-j", "windows"], env: env).Json.AsArray();
            if (views.Count == 0) return null;
            Check(views.Count == 1 && views[0].S("app_id") == "org.awaconnect.desktop" && views[0].I("pid") == app.Pid);
            var layout = views[0].At("layout");
            var pos = layout["tile_pos_in_workspace_view"];
            var size = layout.At("window_size");
            double x = pos?[0]?.GetValue<double>() ?? 0, y = pos?[1]?.GetValue<double>() ?? 0;
            return new((int)x, (int)y, (int)(x + size[0]!.GetValue<double>()), (int)(y + size[1]!.GetValue<double>()));
        }
        void Expect(Bounds? wanted, string label)
        {
            try { Until(() => Area() == wanted, 4, label); }
            catch (LabError) { Console.Error.WriteLine($"{label} expected {wanted}, saw {Area()}"); throw; }
        }
        static void Tap(int x, int y, int repeats = 1) =>
            X("mousemove", x, y, "sleep", ".08", "click", "--repeat", repeats, "--delay", 100, 1);
        static void Drag(int x, int y, int dx, int dy)
        {
            X("mousemove", x, y, "sleep", ".06", "mousedown", 1, "sleep", ".06");
            for (int i = 1; i <= 4; i++) X("mousemove", x + dx * i / 4, y + dy * i / 4, "sleep", ".05");
            X("mouseup", 1);
        }
        var before = Await(Area, 8, "No window");
        Check(Read(d.FileAt("host.log")).Contains(wayland ? "backend: Wayland" : "backend: X11"));
        int bx = before.Left, by = before.Top;
        Until(() => d.Count(bx + 235, by + 5, bx + 480, by + 78) > 300, 6, "First title paint");
        Pause(.2);
        Drag(bx + 140, by + 42, 44, 36);
        Until(() => Area() != before, 3, "Drag by wordmark");
        Pause(.1);
        var normal = Area()!;
        var (left, top, right, bottom) = normal;
        Check(left > bx && top > by && normal.Width == 1240 && normal.Height == 824);
        Console.WriteLine($"{backend} no system frame, dragged by wordmark {normal}");
        Tap(left + 45, bottom - 43);
        Pause(.3);
        Tap(right - 72, top + 42);
        Expect(screen, "Maximize above dialog");
        X("mousemove", screen.Right - 1, 0);
        Until(() =>
        {
            uint pixel = d.Pixels(1454, 30, 1455, 31)[0];
            return ((pixel >> 16) & 255) > 160 && ((pixel >> 8) & 255) < 95 && (pixel & 255) < 120;
        }, 3, "Top-right corner is outside close button");
        Tap(screen.Right - 72, 42);
        Expect(normal, "Restore above dialog");
        X("key", "Escape");
        Pause(.3);
        Tap(left + 430, top + 40, 2);
        Expect(screen, "Double-click maximize");
        Tap(430, 40, 2);
        Expect(normal, "Double-click restore");
        Console.WriteLine($"{backend} buttons, maximized corner and double-click passed");
        foreach (var edge in new[] { "nw", "n", "ne", "e", "se", "s", "sw", "w" })
        {
            int x = edge.Contains('w') ? left + 2 : edge.Contains('e') ? right - 2 : (left + right) / 2;
            int y = edge.Contains('n') ? top + 2 : edge.Contains('s') ? bottom - 2 : (top + bottom) / 2;
            int dx = edge.Contains('w') ? -8 : edge.Contains('e') ? 8 : 0;
            int dy = edge.Contains('n') ? -8 : edge.Contains('s') ? 8 : 0;
            Drag(x, y, dx, dy);
            left += Math.Min(dx, 0); top += Math.Min(dy, 0);
            right += Math.Max(dx, 0); bottom += Math.Max(dy, 0);
            Expect(new(left, top, right, bottom), "Resize " + edge);
        }
        Console.WriteLine($"{backend} all eight resize directions passed");
        Tap(right - 112, top + 42);
        Expect(null, "Minimize");
        if (wayland) Command(args, timeout: 5, env: env);
        else X("windowactivate", xid!);
        var area = Await(() =>
        {
            var current = Area();
            return current != null && current.Width == right - left && current.Height == bottom - top ? current : null;
        }, 5, "Restore original size from minimized");
        Drag(area.Right - 2, area.Bottom - 2, 370 - area.Width, 510 - area.Height);
        Expect(new(area.Left, area.Top, area.Left + 390, area.Top + 530), "Minimum window");
        Tap(area.Left + 367, area.Top + 33);
        Done(app, 5);
        Console.WriteLine($"{backend} minimize, restore original process and close at 390 x 530 passed");
    }
}
