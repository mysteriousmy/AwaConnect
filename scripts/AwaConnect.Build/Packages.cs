using System.Formats.Tar;
using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Build;

// Stable manifest identifiers are independent of the public download names.
internal static class Downloads
{
    internal static readonly string[] Linux = ["linux-x64", "linux-arm64"];
    internal static readonly string[] Servers = [.. Linux, "win-x64", "win-arm64"];
    internal static readonly Dictionary<string, (byte Bits, byte Order, int Machine)> Routers = new()
    {
        ["mips_24kc"] = (1, 2, 8),
        ["mipsel_24kc"] = (1, 1, 8),
        ["i386_pentium4"] = (1, 1, 3),
        ["x86_64"] = (2, 1, 62),
        ["arm_cortex-a15_neon-vfpv4"] = (1, 1, 40),
        ["aarch64_generic"] = (2, 1, 183)
    };
    internal static readonly Dictionary<string, string> Suffixes = Targets();

    static Dictionary<string, string> Targets()
    {
        Dictionary<string, string> items = new()
        {
            ["web-browser-wasm"] = "web.zip",
            ["source"] = "source.tar.gz",
            ["third-party-source"] = "third-party-source.tar.gz",
            ["openwrt-apk"] = "openwrt-apk.tar.gz",
            ["desktop-osx-universal"] = "osx-universal.zip",
            ["desktop-osx-universal-dmg"] = "osx-universal.dmg"
        };
        foreach (var rid in DesktopRids)
        {
            bool linux = Linux.Contains(rid);
            string ext = linux ? ".tar.gz" : ".zip";
            items.Add("desktop-" + rid, rid + ext);
            items.Add("desktop-lean-" + rid, rid + "-lean" + ext);
            items.Add("cli-" + rid, rid + "-cli" + ext);
            if (Servers.Contains(rid)) items.Add("server-" + rid, rid + "-server" + ext);
            if (linux)
            {
                items.Add("desktop-" + rid + "-deb", rid + ".deb");
                items.Add("desktop-" + rid + "-appimage", rid + ".AppImage");
                items.Add("desktop-" + rid + "-arch", rid.EndsWith("x64") ? "x86_64" : "aarch64");
            }
            if (rid.StartsWith("win-")) items.Add("desktop-" + rid + "-setup", rid + "-setup.exe");
        }
        foreach (var rid in AndroidRids) items.Add(rid, rid + ".apk");
        foreach (var abi in Routers.Keys) items.Add("openwrt-" + abi, "openwrt-" + abi + ".tar.gz");
        return items;
    }

    internal static string Name(string target, string? version = null)
    {
        version ??= VersionName;
        Require(Suffixes.TryGetValue(target, out string? suffix), "Unsupported target " + target);
        return target.EndsWith("-arch", StringComparison.Ordinal)
            ? $"awaconnect-bin-{version}-1-{suffix}.pkg.tar.zst"
            : $"AwaConnect-{version}-{suffix}";
    }
}

// A bounded allowlist of regular files. Reopen and verify each archive before
// replacing the previous output. Deliberately omit local ownership and times.
internal sealed class Package
{
    record Payload(string? Path, byte[]? Bytes, UnixFileMode Mode)
    {
        public byte[] Data => Bytes ?? File.ReadAllBytes(Path!);
    }
    readonly SortedDictionary<string, Payload> entries = new(StringComparer.Ordinal);
    readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
    bool? windowsPacked;

    internal static void Guard(string path)
    {
        string relative = GetRelativePath(Root, path), current = Root;
        foreach (string part in relative.Split('/'))
        {
            Require(part is not ("." or ".." or ""), "Unexpected input path");
            current = Combine(current, part);
            Require(!Linked(current), "Refusing linked input " + current);
        }
        Regular(path);
    }

    void Add(string name, Payload data)
    {
        Require(Regex.IsMatch(name, @"\A[\w@+./ -]+\z") && !name.Split('/').Any(n => n is "." or ".." or "")
            && names.Add(name), "Unsafe or duplicate package path " + name);
        entries.Add(name, data);
    }
    internal void Add(string name, string path, bool executable = false)
    {
        Guard(path);
        Add(name, new Payload(path, null, executable ? Executable : Public));
    }
    internal void Add(string name, byte[] bytes) => Add(name, new Payload(null, bytes, Public));
    internal void Program(string name, string path, string target)
    {
        Add(name, path, true);
        byte[] raw = File.ReadAllBytes(path);
        if (target.StartsWith("osx-")) Apple.Verify(raw, target);
        else if (target.StartsWith("win-"))
        {
            bool packed = Binaries.VerifyPe(raw, target);
            Require(windowsPacked == null || windowsPacked == packed, "Cannot mix guarded and UPX executables");
            windowsPacked = packed;
            if (packed) Binaries.Upx("-t", path);
        }
        else CheckMachine(raw, target);
    }
    internal static void CheckMachine(ReadOnlySpan<byte> data, string target)
    {
        if (!Downloads.Routers.TryGetValue(target, out var cpu))
        {
            Require(Downloads.Linux.Contains(target) || AndroidRids.Contains(target), "Unexpected ELF target");
            cpu = ((byte)2, (byte)1, target.EndsWith("x64") ? 62 : 183);
        }
        Require(data.Length >= 20 && data.StartsWith("\u007fELF"u8) && data[4] == cpu.Bits && data[5] == cpu.Order &&
            (data[5] == 1 ? ReadUInt16LittleEndian(data[18..]) : ReadUInt16BigEndian(data[18..])) == cpu.Machine,
            $"Wrong binary format for {target}");
    }

    internal static void DurableReplace(string path, string output)
    {
        using (var file = File.Open(path, FileMode.Open, FileAccess.Write)) file.Flush(flushToDisk: true);
        File.Move(path, output, true);
        if (OperatingSystem.IsLinux()) LocalFiles.Sync(Parent(output));
    }

    internal string Write(string dest, string target, bool portable = false)
    {
        string filename = Downloads.Name(target);
        bool useZip = filename.EndsWith(".zip", StringComparison.Ordinal);
        Require(useZip || filename.EndsWith(".tar.gz", StringComparison.Ordinal), "Invalid archive");
        // Explorer and file managers already create an extraction folder.
        // The first thing users should see inside it is the desktop executable.
        string prefix = portable ? "" : filename[..(useZip ? ^4 : ^7)] + "/";
        if (portable)
        {
            string ext = useZip ? ".exe" : "";
            Require(entries.GetValueOrDefault("AwaConnect" + ext)?.Mode == Executable
                && entries.GetValueOrDefault("agent/awaconnect" + ext)?.Mode == Executable
                && entries.ContainsKey("fonts/Console.otf")
                && entries.Keys.All(n => n == "AwaConnect" + ext || n.Contains('/') && !n.StartsWith("desktop/")),
                "Portable packages need a root launcher, fonts and the bundled agent");
        }
        using var temp = new Scratch(MakeDir(dest));
        string output = Combine(dest, filename), file = temp.In("archive");
        Dictionary<string, (UnixFileMode, string)> expected = [];
        using (var stream = File.Create(file))
        {
            using var gzip = useZip ? null : new GZipStream(stream, CompressionLevel.Optimal, true);
            using var tar = useZip ? null : new TarWriter(gzip!, TarEntryFormat.Ustar, true);
            using var zip = useZip ? new ZipArchive(stream, ZipArchiveMode.Create, true) : null;
            foreach (var (name, entry) in entries)
            {
                string full = prefix + name;
                var bytes = entry.Data;
                expected.Add(full, (entry.Mode, Sha(bytes)));
                if (zip != null)
                {
                    var item = zip.CreateEntry(full, CompressionLevel.Optimal);
                    item.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    item.ExternalAttributes = (0x8000 | (int)entry.Mode) << 16;
                    using var sink = item.Open();
                    sink.Write(bytes);
                }
                else
                {
                    using var input = new MemoryStream(bytes, false);
                    tar!.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, full)
                    {
                        ModificationTime = DateTimeOffset.UnixEpoch,
                        Mode = entry.Mode,
                        DataStream = input
                    });
                }
            }
        }
        void Check(string name, UnixFileMode mode, Stream? source)
        {
            var hash = source == null ? Sha([]) : Convert.ToHexStringLower(SHA256.HashData(source));
            Require(expected.Remove(name, out var record) && record == (mode, hash), "Package check failed for " + name);
        }
        if (useZip)
        {
            using var zip = ZipFile.OpenRead(file);
            foreach (var item in zip.Entries)
            {
                int mode = (int)((uint)item.ExternalAttributes >> 16);
                Require((mode & 0xf000) == 0x8000, "Unexpected ZIP type");
                using var data = item.Open();
                Check(item.FullName, (UnixFileMode)(mode & 0xfff), data);
            }
        }
        else
        {
            using var data = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
            using var tar = new TarReader(data);
            while (tar.GetNextEntry() is { } item)
            {
                Require(item.EntryType == TarEntryType.RegularFile, "Unexpected TAR type");
                Check(item.Name, item.Mode, item.DataStream);
            }
        }
        Require(expected.Count == 0, "Incomplete package");
        DurableReplace(file, output);
        return output;
    }
}
