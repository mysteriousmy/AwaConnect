namespace AwaConnect.Build;

internal static class WebAssets
{
    static readonly HashSet<string> Required = ["index.html","main.js","mark.svg","fonts/OFL.txt","fonts/Console.otf",
        "fonts/Names.otf","fonts/Mono.otf","_framework/dotnet.js"];
    static readonly HashSet<string> Extensions = [".js", ".wasm", ".otf", ".woff", ".woff2", ".svg", ".css", ".html"];
    public static string[] List(string folder)
    {
        Require(Required.All(path => File.Exists(Combine(folder, path))), "Incomplete WebAssembly publish");
        var names = new List<string>();
        foreach (string path in Tree(folder))
        {
            string ext = GetExtension(path);
            if (ext is ".br" or ".gz") continue;
            string name = GetRelativePath(folder, path).Replace('\\', '/');
            Require(Required.Contains(name) || Extensions.Contains(ext) &&
                Regex.IsMatch(name, @"\A(?:_framework|_content|fonts)/[a-zA-Z0-9_@+./-]+\z"), $"Unexpected resource {name}");
            names.Add(name);
        }
        // One stat walk, even for a large WASM publish.
        if (OperatingSystem.IsLinux())
            Require(Run("find", [GetFullPath(folder), "!", "-type", "d", "(", "!", "-type", "f", "-o", "-links", "+1", ")", "-print", "-quit"]).Length == 0,
                "Expected a regular file with one link");
        return [.. names.Order(StringComparer.Ordinal)];
    }
    public static void Pack(string folder, string target, bool compact)
    {
        var files = List(folder);
        if (!compact)
        {
            using (var zip = new ZipArchive(File.Create(target), ZipArchiveMode.Create))
            {
                foreach (string name in files)
                {
                    var item = zip.CreateEntry(name, CompressionLevel.SmallestSize);
                    item.ExternalAttributes = unchecked((int)0x81800000);
                    item.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var input = File.OpenRead(Combine(folder, name));
                    using var output = item.Open();
                    input.CopyTo(output);
                }
            }
            Console.WriteLine($"{ShaFile(target)}  {GetFileName(target)}");
            return;
        }
        Require(!Path.Exists(target) && !Linked(target), "Expected a new web overlay directory");
        Directory.CreateDirectory(target);
        long total = 0;
        foreach (string name in files)
        {
            string path = EnsureParent(Combine(target, name));
            byte[] data = File.ReadAllBytes(Combine(folder, name));
            if (data.Length > 2048 && name is not ("index.html" or "fonts/OFL.txt"))
            {
                using var memory = new MemoryStream();
                using (var gzip = new GZipStream(memory, CompressionLevel.SmallestSize, true)) gzip.Write(data);
                if (memory.Length < data.Length)
                {
                    path += ".gz";
                    data = memory.ToArray();
                }
            }
            File.WriteAllBytes(path, data);
            total += data.Length;
        }
        Console.WriteLine($"{files.Length} web assets, {total} bytes installed before filesystem overhead");
    }
    public static void Stage(string rid, string wanted)
    {
        Require(DesktopRids.Contains(rid) && wanted is "0" or "1", "Invalid desktop target");
        string parent = Combine(Artifacts, rid, "web"), web = Combine(parent, "wwwroot");
        Require(!Linked(parent) && !Linked(web) && !Linked(Parent(parent)), "Unexpected symlink in output directory");
        using var tmp = new Scratch(MakeDir(parent));
        string old = tmp.In("old"), ready = tmp.In("new");
        if (wanted == "1") CopyTree(Combine(Artifacts, "web", "wwwroot"), ready);
        if (Directory.Exists(web)) Directory.Move(web, old);
        try { if (Directory.Exists(ready)) Directory.Move(ready, web); }
        catch
        {
            if (Directory.Exists(old)) Directory.Move(old, web);
            throw;
        }
    }
}
