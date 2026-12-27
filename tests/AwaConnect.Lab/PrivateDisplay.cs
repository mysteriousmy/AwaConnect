namespace AwaConnect.Lab;

internal sealed partial class PrivateDisplay : IDisposable
{
    private const string X11 = "libX11.so.6";
    [LibraryImport(X11)] private static partial nint XOpenDisplay(nint name);
    [LibraryImport(X11)] private static partial int XCloseDisplay(nint display);
    [LibraryImport(X11)] private static partial nuint XDefaultRootWindow(nint display);
    [LibraryImport(X11)] private static partial nint XGetImage(nint display, nuint drawable, int x, int y, uint width, uint height, nuint mask, int format);
    [LibraryImport(X11)] private static partial int XDestroyImage(nint image);
    [StructLayout(LayoutKind.Sequential)]
    private struct XImage
    {
        public int Width, Height, Offset, Format;
        public nint Data;
        public int Order, Unit, BitOrder, Pad, Depth, Stride, Bits;
        public nuint Red, Green, Blue;
    }

    private nint display;
    private readonly nuint root;
    internal readonly string Private;
    internal readonly string App = GetFullPath(Env("AWA_DESKTOP") ?? Combine(Root, "artifacts/linux-x64/desktop/AwaConnect"));
    internal string FileAt(string name) => Combine(Private, name);

    internal PrivateDisplay()
    {
        CheckMapping();
        Private = GetFullPath(Env("AWA_PRIVATE_DISPLAY") ?? throw new LabError("Use the private display wrapper"));
        string? cookie = Env("XAUTHORITY");
        Check(!string.IsNullOrEmpty(cookie) && GetFullPath(cookie).StartsWith(Private + "/", StringComparison.Ordinal));
        Check(Env("XDG_RUNTIME_DIR") == FileAt("run") && Env("DBUS_SESSION_BUS_ADDRESS") == "unix:path=" + FileAt("no-session"));
        Check(Env("WAYLAND_DISPLAY") == null && Env("NIRI_SOCKET") == null && Env("WAYLAND_SOCKET") == null);
        Check(Regex.IsMatch(Env("DISPLAY") ?? "", @"^:\d+(\.0)?$"));
        Check(Command(["pgrep", "-x", "Xvfb"], ok: false).Code == 0);
        display = XOpenDisplay(0);
        Check(display != 0, "Cannot open test Xvfb");
        root = XDefaultRootWindow(display);
    }
    public void Dispose()
    {
        if (display != 0) XCloseDisplay(display);
        display = 0;
    }

    internal uint[] Pixels(int x, int y, int right, int bottom)
    {
        int width = right - x, height = bottom - y;
        Check(x >= 0 && y >= 0 && width > 0 && height > 0 && right <= 1480 && bottom <= 1160);
        var image = XGetImage(display, root, x, y, (uint)width, (uint)height, nuint.MaxValue, 2);
        Check(image != 0, "No image from Xvfb");
        try
        {
            unsafe
            {
                var header = (XImage*)image;
                Check(header->Width == width && header->Height == height && header->Offset == 0 &&
                    header->Depth == 24 && header->Bits == 32 && header->Stride == width * 4 &&
                    header->Red == 0xff0000 && header->Green == 0xff00 && header->Blue == 0xff &&
                    header->Order == 0 && header->Data != 0, "Expected Xvfb 24-bit TrueColor");
                return new ReadOnlySpan<uint>((void*)header->Data, width * height).ToArray();
            }
        }
        finally { XDestroyImage(image); }
    }
    internal void Save(string path, int width = 942, int height = 1010)
    {
        var raw = MemoryMarshal.AsBytes(Pixels(0, 0, width, height).AsSpan()).ToArray();
        var png = Command(["magick", "-size", $"{width}x{height}", "-depth", "8", "bgra:-", "-alpha", "off", "png:-"], binary: raw);
        File.WriteAllBytes(path, png.Bytes);
    }
    internal int Count(int x, int y, int right, int bottom, char channel = 'R', int threshold = 180)
    {
        int shift = channel == 'R' ? 16 : 8, n = 0;
        foreach (uint pixel in Pixels(x, y, right, bottom))
            if (((pixel >> shift) & 255) >= threshold) n++;
        return n;
    }
    internal bool Overview(bool single = false) =>
        Count(87, 7, 395, 70) > 350 && Count(665, 15, 781, 64, 'G', 155) > 1400 &&
        Count(95, 90, 390, 368) > 300 && Count(342, 100, 920, 288, 'G', 150) > 850 &&
        Count(100, 387, 282, 526) > 180 && (single ?
            Count(100, 717, 403, 773) > 130 && Count(829, 728, 896, 763, 'G', 175) > 60 && Count(110, 830, 425, 990) > 500 :
            Count(100, 717, 403, 805) > 200);

    internal static void Visible(Func<bool> test, double seconds, string stage)
    {
        Until(test, 9, stage + " never rendered");
        double end = Now + seconds;
        while (Now < end)
        {
            Check(test(), stage + " disappeared");
            Pause(.04);
        }
    }
    internal static string? Window(Child child, string title = "AwaConnect")
    {
        child.Alive();
        var ids = Command(["xdotool", "search", "--onlyvisible", "--name", "^" + title + "$"], timeout: 3, ok: false)
            .Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Check(ids.Length <= 1, "More than one window matched");
        return ids.FirstOrDefault();
    }
    internal static string X(params object[] args) =>
        Command(["xdotool", .. args.Select(v => v.ToString()!)], timeout: 5).Value;
    internal static void Resize(string window, int width, int height)
    {
        X("windowsize", window, width, height);
        var geometry = X("getwindowgeometry", "--shell", window).Split('\n');
        Check(geometry.Contains("X=0") && geometry.Contains("Y=0"));
        Check(geometry.Contains("WIDTH=" + width) && geometry.Contains("HEIGHT=" + height));
        X("windowfocus", window);
    }
    internal static void Click(string window, int x, int y) =>
        X("mousemove", "--window", window, x, y, "sleep", ".12", "click", 1);
    internal static void Done(Child child, int seconds = 8) =>
        Check(child.Process.WaitForExit(seconds * 1000) && child.Process.ExitCode == 0, "Process did not close normally");
    internal string Wayland(Child compositor, Dictionary<string, string?> env, int width, int height)
    {
        string window = Await(() => Window(compositor, "niri"), 8, "No nested niri window");
        Resize(window, width, height);
        var ipc = Await(() => Directory.GetFiles(FileAt("run"), $"niri.*.{compositor.Pid}.sock").SingleOrDefault());
        var wayland = GetFileName(ipc).Split('.')[1];
        Run("test", "-S", Combine(Private, "run", wayland));
        env["WAYLAND_DISPLAY"] = wayland;
        env["XDG_CURRENT_DESKTOP"] = "niri";
        env["NIRI_SOCKET"] = ipc;
        env["XDG_SESSION_TYPE"] = "wayland";
        env["DISPLAY"] = null;
        return window;
    }
}
