using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Build;

internal static class Binaries
{
    public const string WintunFile = "wintun-0.14.1.zip";
    public const string WintunUrl = "https://www.wintun.net/builds/" + WintunFile;
    public const string WintunHash = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51";
    public static Dictionary<string, byte[]> Wintun(string rid, bool fetch = false)
    {
        string? archive = Env("AWA_WINTUN_ARCHIVE");
        string path = archive ?? Combine(Vendor, WintunFile);
        Fetch(WintunUrl, path, WintunHash, fetch && archive == null, 2 << 20);
        var (arch, expected) = rid switch
        {
            "win-x64" => ("amd64", "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce"),
            "win-arm64" => ("arm64", "f7ba89005544be9d85231a9e0d5f23b2d15b3311667e2dad0debd344918a3f80"),
            _ => throw new ArgumentException("Unsupported Wintun target")
        };
        using var zip = ZipFile.OpenRead(path);
        byte[] dll = zip.Entry($"wintun/bin/{arch}/wintun.dll").Bytes();
        Require(Sha(dll) == expected, "Wintun binary mismatch");
        return new() { ["wintun.dll"] = dll, ["Wintun-LICENSE.txt"] = zip.Entry("wintun/LICENSE.txt").Bytes() };
    }

    public static JsonNode Pin => ReadJson(Combine(Scripts, "upx.json"));
    static readonly Lazy<string> UpX = new(() => ResolveUpx(Vendor, Env("AWA_UPX"), Env("AWA_UPX_ARCHIVE")));

    internal static string ResolveUpx(string cache, string? configured, string? input, HttpClient? client = null)
    {
        Require(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "The release toolchain requires a Linux x64 host");
        var pin = Pin;
        var url = pin.Str("url");
        var dist = GetFileName(url)[..^".tar.xz".Length];
        var tool = configured ?? Combine(cache, dist, "upx");
        if (configured == null && !File.Exists(tool))
        {
            string path = input ?? Combine(cache, GetFileName(url));
            Fetch(url, path, pin.Str("archiveSha256"), input == null, 4 << 20, client);
            byte[] binary = Capture("tar", ["-xJOf", path, "--", dist + "/upx"]);
            Require(Sha(binary) == pin.Str("binarySha256"), "Unrecognized UPX executable");
            Atomic(tool, binary, Executable);
        }
        Require(ShaFile(tool) == pin.Str("binarySha256"), $"Expected official UPX {pin.Str("version")} at {tool}");
        return GetFullPath(tool);
    }

    internal static void Upx(params string[] args) => RunUpx(UpX.Value, args);
    internal static void RunUpx(string tool, string[] args) =>
        Run(tool, ["-q", "--no-progress", .. args], env: new Dictionary<string, string?> { ["UPX"] = null });

    public static void Unpack(string file, string output)
    {
        Upx("-t", file);
        Upx("-d", "-o", output, file);
    }

    public static void Compress(string file, string? rid)
    {
        Regular(file);
        bool windows = rid is "win-x64" or "win-arm64";
        if (windows) VerifyPe(File.ReadAllBytes(file), rid!, "plain");
        else
        {
            Span<byte> header = stackalloc byte[4096];
            using var stream = File.OpenRead(file);
            stream.ReadExactly(header[..(int)Math.Min(stream.Length, header.Length)]);
            header = header[..(int)Math.Min(stream.Length, header.Length)];
            Require(header.StartsWith("\u007fELF"u8) && (rid == null || rid.StartsWith("linux-", StringComparison.Ordinal)),
                "Expected a Linux executable");
            if (header.IndexOf("UPX!"u8) >= 0) { Upx("-t", file); return; }
        }
        using var temp = new Scratch(Parent(file));
        string packed = temp.In("packed"), restored = temp.In("raw");
        string[] flags = windows ? ["--strip-relocs=0"] : [];
        Upx(["-7", .. flags, "-o", packed, file]);
        Unpack(packed, restored);
        if (windows)
        {
            // The PE header is reconstructed. Inspect each layout separately.
            VerifyPe(File.ReadAllBytes(packed), rid!, "packed");
            VerifyPe(File.ReadAllBytes(restored), rid!, "plain");
        }
        else Require(ShaFile(restored) == ShaFile(file), $"UPX round trip failed for {file}");
        var before = new FileInfo(file).Length;
        var after = new FileInfo(packed).Length;
        Require(after < before, $"UPX did not reduce {file}");
        Console.WriteLine($"UPX {Pin.Str("version")} {file} {before:N0} -> {after:N0} bytes");
        File.Move(packed, file, true);
    }

    public static byte[] Server(string file, string rid)
    {
        var data = File.ReadAllBytes(file);
        if (rid.StartsWith("win-"))
        {
            if (!VerifyPe(data, rid)) return data;
            using var directory = new Scratch();
            var plain = directory.In("server.exe");
            Unpack(file, plain);
            data = File.ReadAllBytes(plain);
            VerifyPe(data, rid, "plain");
            return data;
        }
        if (data.AsSpan(0, Math.Min(4096, data.Length)).IndexOf("UPX!"u8) >= 0)
        {
            VerifyElf(data, rid, packed: true);
            using var temp = new Scratch();
            var output = temp.In("verified");
            Unpack(file, output);
            data = File.ReadAllBytes(output);
        }
        VerifyElf(data, rid);
        return data;
    }
    public static void VerifyElf(ReadOnlySpan<byte> data, string rid, bool packed = false)
    {
        int machine = rid switch { "linux-x64" => 62, "linux-arm64" => 183, _ => throw new ArgumentException("Invalid Linux target") };
        Require(data.Length >= 64 && data.StartsWith("\u007fELF\u0002\u0001"u8) &&
            ReadUInt16LittleEndian(data[16..]) == 3 && ReadUInt16LittleEndian(data[18..]) == machine,
            $"Expected a 64-bit little-endian Linux PIE for {rid}");
        ulong start = ReadUInt64LittleEndian(data[32..]);
        int count = ReadUInt16LittleEndian(data[56..]);
        Require(ReadUInt16LittleEndian(data[54..]) == 56 && count is > 0 and <= 128 &&
            start >= 64 && start <= (ulong)data.Length && (int)start <= data.Length - count * 56,
            "Invalid ELF program headers");
        bool dynamic = false;
        for (int i = 0; i < count; i++)
        {
            var header = data[((int)start + i * 56)..];
            uint kind = ReadUInt32LittleEndian(header);
            Require(kind != 3, "Unexpected ELF interpreter");
            Require(kind != 0x6474e551 || (header[4] & 1) == 0, "Executable stack");
            if (kind != 2) continue;
            dynamic = true;
            ulong pos = ReadUInt64LittleEndian(header[8..]), size = ReadUInt64LittleEndian(header[32..]);
            Require(size > 0 && size % 16 == 0 && pos < (ulong)data.Length && size <= (ulong)data.Length - pos,
                "Malformed ELF dynamic section");
            for (int p = (int)pos; p < (int)(pos + size); p += 16)
                Require(ReadUInt64LittleEndian(data[p..]) != 1, "Unexpected dynamic dependency");
        }
        Require(packed != dynamic, packed ? "Unexpected dynamic section in UPX loader" : "Missing static PIE dynamic section");
    }

    // Only an output gate for our toolchains. No assertion of authenticity.
    public static bool VerifyPe(byte[] data, string rid, string profile = "release")
    {
        void Check(bool ok, string what) => Require(ok, $"{rid} unexpected PE {what}");
        ReadOnlySpan<byte> At(int offset, int size)
        {
            Check(offset >= 0 && offset <= data.Length - size, "field bounds");
            return data.AsSpan(offset, size);
        }
        ushort U16(int i) => ReadUInt16LittleEndian(At(i, 2));
        uint U32(int i) => ReadUInt32LittleEndian(At(i, 4));
        ulong U64(int i) => ReadUInt64LittleEndian(At(i, 8));
        Check(At(0, 2).SequenceEqual("MZ"u8), "DOS header");
        int pe = checked((int)U32(60));
        Check(U32(pe) == 0x4550 && U16(pe + 4) == (rid switch { "win-x64" => 0x8664, "win-arm64" => 0xaa64, _ => -1 }), "machine");
        int opt = pe + 24, count = U16(pe + 6), size = U16(pe + 20);
        Check(size >= 240 && U16(opt) == 0x20b && U32(opt + 108) >= 11, "PE32+ optional header");
        ulong image = U64(opt + 24);
        int flags = U16(opt + 70);
        Check((flags & 0x160) == 0x160, "mitigation flags");
        bool cfg = (flags & 0x4000) != 0;
        Check(count is > 0 and <= 96 && (long)opt + size + 40 * count <= data.Length, "section table");
        int sections = opt + size;
        string Name(int index) => Encoding.ASCII.GetString(At(sections + index * 40, 8)).TrimEnd('\0');
        bool packed = count >= 2 && Name(0) == "UPX0" && Name(1) == "UPX1";
        Check(packed || !Enumerable.Range(0, count).Any(i => Name(i).StartsWith("UPX", StringComparison.Ordinal)), "UPX sections");
        Check(profile switch { "release" => cfg != packed, "plain" => !cfg && !packed, "packed" => !cfg && packed, _ => false }, "UPX profile");
        int Resolve(ulong rva, ulong length)
        {
            for (int i = sections; i < sections + 40 * count; i += 40)
            {
                uint start = U32(i + 12), usable = Math.Min(U32(i + 8), U32(i + 16));
                if (rva < start || rva - start > usable || length > usable - (rva - start)) continue;
                ulong offset = U32(i + 20) + (rva - start);
                Check(offset + length <= (ulong)data.Length, "section bounds");
                return (int)offset;
            }
            throw new InvalidDataException("Missing data in PE section");
        }
        int dirs = opt + 112;
        // Detect accidental redirection of OLE functions to Windows 8's
        // combase.dll before packing, even in a single-project publish.
        if (rid == "win-x64" && !packed)
        {
            uint bytes = U32(dirs + 12);
            Check(bytes is >= 20 and <= 65536, "import directory");
            int start = Resolve(U32(dirs + 8), bytes);
            for (int i = start; i <= start + bytes - 20 && U32(i + 12) != 0; i += 20)
            {
                int dll = Resolve(U32(i + 12), 1);
                int lengthName = Array.IndexOf(data, (byte)0, dll, Math.Min(data.Length - dll, 260)) - dll;
                Check(lengthName > 0, "import name");
                Check(!Encoding.ASCII.GetString(data, dll, lengthName).Equals("combase.dll", StringComparison.OrdinalIgnoreCase),
                    "combase.dll dependency, link ole32.lib first for Windows 7");
            }
        }
        uint configSize = U32(dirs + 84);
        int load = Resolve(U32(dirs + 80), configSize);
        Check(U32(load) >= 148 && U32(load) <= configSize, "load config size");
        ulong table = U64(load + 128), entries = U64(load + 136);
        uint guard = U32(load + 144);
        if (cfg)
        {
            Check(entries > 0 && table > image && (guard & 0x500) == 0x500, "CFG function table");
            Resolve(table - image, checked(entries * (4 + (guard >> 28))));
        }
        else
        {
            Check(table == 0 && entries == 0 && (guard & 0x400) == 0, "CFG function table");
            Check(U64(dirs + 32) == 0, "signed UPX input");
            Check(U32(dirs + 40) > 0 && U32(dirs + 44) >= 8, "missing relocations");
            Resolve(U32(dirs + 40), U32(dirs + 44));
        }
        uint length = U32(dirs + 52);
        Check(length % 28 == 0 && length <= 28 * 16, "debug directory size");
        bool cet = false;
        if (length != 0)
        {
            int debug = Resolve(U32(dirs + 48), length);
            for (int i = debug; i < debug + length; i += 28)
            {
                uint kind = U32(i + 12);
                Check(kind != 2, "CodeView record in a stripped executable");
                if (kind != 20) continue;
                Check(U32(i + 16) == 4 && U32(i + 24) == Resolve(U32(i + 20), 4), "extended characteristics");
                cet = (U32((int)U32(i + 24)) & 1) != 0;
            }
        }
        if (rid == "win-x64") Check(cet && (!cfg || (guard & 0x400000) != 0), "CET or EH continuation flags");
        return packed;
    }

    public static void Compatibility(string rid)
    {
        Require(rid is "win-x64" or "win-arm64" or "linux-x64" or "linux-arm64", "Unsupported RID");
        foreach (var name in new[] { "agent/awaconnect", "desktop/AwaConnect" })
        {
            using var temp = new Scratch();
            bool windows = rid.StartsWith("win-", StringComparison.Ordinal);
            var file = Combine(Artifacts, rid, name + (windows ? ".exe" : ""));
            var raw = temp.In("program");
            Unpack(file, raw);
            if (!windows)
            {
                string report = Run("readelf", ["--version-info", "-W", raw]);
                var versions = Regex.Matches(report, @"Name: GLIBC_([^\s]+)").Select(m => m.Groups[1].Value).ToArray();
                Require(versions.Length > 0 && versions.All(v => Regex.IsMatch(v, @"^\d+\.\d+(?:\.\d+)?$")),
                    $"Missing glibc or unexpected private imports for {rid}");
                var highest = versions.Select(Version.Parse).Max();
                Require(highest <= new Version(2, 27), $"{rid} requires glibc newer than 2.27");
                Console.WriteLine($"{name} highest GLIBC {highest}");
                continue;
            }
            VerifyPe(File.ReadAllBytes(file), rid, "packed");
            VerifyPe(File.ReadAllBytes(raw), rid, "plain");
            if (rid != "win-x64") continue;
            var pe = Run("objdump", ["-p", raw]);
            int Part(string key) => int.Parse(Regex.Match(pe, key + @"SubsystemVersion\s+(\d+)").Groups[1].Value);
            var subsystem = new Version(Part("Major"), Part("Minor"));
            string[] allowed = ["kernel32.dll", "user32.dll", "advapi32.dll", "bcrypt.dll", "crypt32.dll", "iphlpapi.dll",
                "msvcrt.dll", "ncrypt.dll", "ntdll.dll", "ole32.dll", "oleaut32.dll", "ws2_32.dll",
                "gdi32.dll", "shell32.dll", "credui.dll", "secur32.dll", "userenv.dll", "version.dll"];
            var imports = Regex.Matches(pe, @"DLL Name:\s+(\S+)").Select(m => m.Groups[1].Value.ToLowerInvariant()).ToHashSet();
            Require(subsystem <= new Version(6, 1) && imports.Contains("msvcrt.dll") && imports.IsSubsetOf(allowed),
                $"Review Win7 imports or subsystem {subsystem} {string.Join(", ", imports.Except(allowed))}");
            Require(!Regex.IsMatch(pe, @"\b(?:WaitOnAddress|WakeByAddress\w*|GetSystemTimePreciseAsFileTime|GetOverlappedResultEx|GetTempPath2W|SetThreadDescription|CreateFile2|GetCurrentThreadStackLimits|GetProcessInformation)\b"),
                "Unexpected post-Win7 load-time API");
            Console.WriteLine($"{name} subsystem {subsystem}, legacy CRT, no unexpected static dependencies");
        }
    }
}
