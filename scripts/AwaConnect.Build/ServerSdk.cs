using System.Formats.Tar;

namespace AwaConnect.Build;

// Extract only the headers and static objects used by the musl linker.
// Never install the Alpine packages or execute their maintainer scripts.
internal static class ServerSdk
{
    private const string Mirror = "https://dl-cdn.alpinelinux.org/alpine/v3.25/main/";
    private static readonly HashSet<string> Libraries = [
        "libc.a", "libdl.a", "libpthread.a", "librt.a", "libm.a", "libssl.a", "libcrypto.a",
        "libsqlite3.a", "libunwind.a", "libssp_nonshared.a", "crt1.o", "rcrt1.o", "crti.o", "crtn.o"
    ];

    public static string Prepare(string rid)
    {
        string arch = rid switch
        {
            "linux-x64" => "x86_64",
            "linux-arm64" => "aarch64",
            _ => throw new ArgumentException("Expected linux-x64 or linux-arm64")
        };
        var compiler = new Dictionary<string, string>
        {
            [$"clang_rt.crtbegin-{arch}.o"] = "crtbegin.o",
            [$"clang_rt.crtend-{arch}.o"] = "crtend.o",
            [$"libclang_rt.builtins-{arch}.a"] = "libbuiltins.a"
        };
        string manifest = Combine(Scripts, "server-native.sha256");
        string? mirror = Env("AWA_SERVER_ARCHIVES");
        string cache = mirror ?? Combine(Vendor, "server");
        // A different sysroot path also invalidates CMake's toolchain cache.
        string stamp = Sha([..File.ReadAllBytes(manifest),
            ..File.ReadAllBytes(Combine(Root,"scripts","AwaConnect.Build","ServerSdk.cs"))])[..16];
        string root = Combine(Artifacts, "sysroots", $"{rid}-{stamp}");
        using var stage = new Scratch(MakeDir(Parent(root)));
        string dest = stage.In("root");
        bool reuse = Directory.Exists(root);
        foreach (string line in File.ReadLines(manifest))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Require(fields is [_, _] && Regex.IsMatch(fields[1], @"^[a-z0-9_]+/[a-z0-9.-]+\.apk$"), "Invalid sysroot manifest");
            string name = fields[1];
            if (!name.StartsWith(arch + "/", StringComparison.Ordinal)) continue;
            string path = Combine(cache, name);
            Fetch(Mirror + name, path, fields[0], mirror == null, 32 << 20);
            if (reuse) continue;
            using var file = File.OpenRead(path);
            using var data = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new TarReader(data);
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                    entry.Name.Split('/').Contains("..")) continue;
                string leaf = GetFileName(entry.Name);
                string output;
                if (entry.Name.StartsWith("usr/include/", StringComparison.Ordinal) ||
                    entry.Name == "usr/lib/" + leaf && Libraries.Contains(leaf))
                    output = Combine(dest, entry.Name);
                else if (compiler.TryGetValue(leaf, out var renamed))
                    output = Combine(dest, "usr", "lib", renamed);
                else continue;
                using var target = File.Open(EnsureParent(output), FileMode.CreateNew, FileAccess.Write);
                entry.DataStream?.CopyTo(target);
            }
        }
        foreach (string name in Libraries.Concat(compiler.Values))
            Require(File.Exists(Combine(reuse ? root : dest, "usr", "lib", name)), $"Incomplete server sysroot: {name}");
        if (!reuse) Directory.Move(dest, root);
        return root;
    }
}
