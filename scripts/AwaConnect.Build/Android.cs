using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Build;

internal static class Android
{
    static string Tools => Combine(Env("ANDROID_HOME") ?? throw new ArgumentException("Set ANDROID_HOME"),
        "build-tools", Env("AWA_ANDROID_BUILD_TOOLS") ?? "37.0.0");
    static string Tool(string command, params string[] args)
    {
        string java = Env("JAVA_HOME") ?? throw new ArgumentException("Set JAVA_HOME");
        return Run(Combine(Tools, command), args, env: new Dictionary<string, string?>
        {
            ["PATH"] = Combine(java, "bin") + PathSeparator + Env("PATH")
        });
    }

    internal static void Manifest(string text, string abi, bool production)
    {
        string id = production ? "client" : "mobile";
        string code = production ? XmlValue(Combine(Root, "src", "Android", "AwaConnect.Android.csproj"),
            "ApplicationVersion") : "[1-9][0-9]*";
        Require(!text.Contains("application-debuggable"), "Debuggable APK");
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        void Row(string key, string pattern)
        {
            string[] actual = [.. lines.Where(l => l.StartsWith(key, StringComparison.Ordinal))];
            Require(actual.Length == 1 && Regex.IsMatch(actual[0], @"\A" + pattern + @"\z"), "Missing or unexpected APK " + key);
        }
        Row("package:", $@"package: name='org\.awaconnect\.{id}' versionCode='{code}' versionName='{Regex.Escape(VersionName)}'(?: .*)?");
        Row("native-code:", $"native-code: '{abi}'");
        Row("sdkVersion:", "sdkVersion:'26'");
        Row("targetSdkVersion:", "targetSdkVersion:'37'");
    }

    internal static void Providers(string dex)
    {
        foreach (string suffix in new[] { "", "_1" })
            Require(Regex.IsMatch(dex, @"Class descriptor\s*:\s*'Lnet/dot/jni/nativeaot/NativeAotRuntimeProvider" + suffix + ";'"),
                "Missing NativeAOT bootstrap class for the UI or :agent process");
    }

    internal static void Library(ReadOnlySpan<byte> data, string abi)
    {
        int machine = abi switch { "arm64-v8a" => 183, "x86_64" => 62, _ => throw new ArgumentException("Bad ABI") };
        Require(data.Length >= 64 && data.StartsWith("\u007fELF\u0002\u0001\u0001"u8) &&
            ReadUInt16LittleEndian(data[16..]) == 3 && ReadUInt16LittleEndian(data[18..]) == machine,
            "Unexpected Android shared library format");
        ulong start = ReadUInt64LittleEndian(data[32..]);
        int size = ReadUInt16LittleEndian(data[54..]), count = ReadUInt16LittleEndian(data[56..]);
        Require(size == 56 && start >= 64 && start <= (ulong)data.Length && start + (ulong)(size * count) <= (ulong)data.Length,
            "Invalid ELF64 program headers");
        bool loaded = false;
        for (int i = 0; i < count; i++)
        {
            var row = data.Slice((int)start + i * size, size);
            if (ReadUInt32LittleEndian(row) != 1) continue;
            loaded = true;
            ulong offset = ReadUInt64LittleEndian(row[8..]), address = ReadUInt64LittleEndian(row[16..]);
            ulong align = ReadUInt64LittleEndian(row[48..]);
            Require(align >= 16384 && (align & (align - 1)) == 0 && address % align == offset % align,
                "Invalid or insufficient ELF segment alignment");
        }
        Require(loaded, "No ELF load segments");
    }

    // Run all Android SDK checks against a private snapshot of the same bytes.
    internal static byte[] Verify(string path, string rid, string? build, bool web, string mode)
    {
        string abi = rid switch { "android-arm64" => "arm64-v8a", "android-x64" => "x86_64", _ => throw new ArgumentException("Bad Android target") };
        Require(mode is "local" or "unsigned" or "release", "Expected local, unsigned or release");
        byte[] data = File.ReadAllBytes(path);
        using var temp = new Scratch();
        string apk = temp.In("candidate.apk");
        File.WriteAllBytes(apk, data);
        if (mode == "unsigned")
            Require(data.AsSpan().IndexOf("APK Sig Block 42"u8) < 0, "Unexpected APK signing block");
        else
        {
            string report = Tool("apksigner", "verify", "--print-certs", apk);
            if (mode == "release")
            {
                string expected = File.ReadAllText(Combine(Root, "assets/keys", "android.sha256")).Trim();
                var actual = Regex.Matches(report, @"^(?:V[0-9.]+ Signer:|Signer #\d+) certificate SHA-256 digest: (\w+)$", RegexOptions.Multiline);
                Require(actual.Count == 1 && actual[0].Groups[1].Value == expected, "Wrong APK signer");
            }
        }
        Tool("zipalign", "-c", "-P", "16", "4", apk);
        Manifest(Tool("aapt", "dump", "badging", apk), abi, mode != "local");
        string shortcuts = Tool("aapt", "dump", "xmltree", apk, "res/xml/shortcuts.xml");
        string package = mode == "local" ? "mobile" : "client";
        Require(Regex.IsMatch(shortcuts, @"android:targetPackage.*=""org\.awaconnect\." + package + "\""),
            "Shortcut targets a different application");
        Providers(Tool("dexdump", apk));
        using var zip = new ZipArchive(new MemoryStream(data, false));
        string core = $"lib/{abi}/libawaconnect_core.so";
        HashSet<string> libs = [core, $"lib/{abi}/libAwaConnect.Mobile.so"];
        var entries = zip.Entries.Select(x => x.FullName).ToHashSet();
        Require(entries.Count == zip.Entries.Count && libs.SetEquals(entries.Where(n => n.StartsWith("lib/", StringComparison.Ordinal))),
            "Duplicate APK entries or unexpected native libraries");
        if (mode == "unsigned")
            Require(!entries.Any(n => Regex.IsMatch(n, @"^META-INF/.*\.(?:RSA|DSA|EC|SF)$", RegexOptions.IgnoreCase)),
                "Unexpected JAR signature");
        foreach (string name in libs)
        {
            byte[] raw = zip.Entry(name).Bytes();
            Library(raw, abi);
            if (build != null && name == core)
                Require(raw.AsSpan().SequenceEqual(File.ReadAllBytes(Combine(build, "android", "libs", abi, "libawaconnect_core.so"))),
                    "Rebuild the APK with the current transport library");
        }
        const string assets = "assets/wwwroot.zip";
        Require(web == entries.Contains(assets) && (!web || build == null ||
            zip.Entry(assets).Bytes().AsSpan().SequenceEqual(File.ReadAllBytes(Combine(build, "web", "wwwroot.zip")))),
            "Rebuild the APK with the current Web configuration and assets");
        return data;
    }

    public static void Check(Arguments options)
    {
        string mode = options.Option("--mode") ?? "local";
        bool web = bool.Parse(options.Need("--web"));
        var args = options.Exactly(2);
        byte[] data = Verify(args[0], args[1], Artifacts, web, mode);
        Console.WriteLine($"{mode} APK {Sha(data)} {args[0]}");
    }

    // Supply the one-line password to apksigner on stdin.
    // No password in arguments, environment variables or intermediate files.
    public static void Sign(string source, string rid, string keystore, string directory, string? password = null)
    {
        Regular(keystore);
        string key = Run("realpath", ["-e", "--", keystore]).TrimEnd('\n');
        string root = Run("realpath", ["-e", "--", Root]).TrimEnd('\n');
        Require(!key.StartsWith(root + "/", StringComparison.Ordinal) && OperatingSystem.IsLinux() &&
            ((int)File.GetUnixFileMode(key) & 0x3f) == 0, "Use a private keystore outside the source tree (mode 0600)");
        string output = Combine(MakeDir(directory), $"{Product}-{rid}.apk");
        Require(!File.Exists(output) && !Linked(output), "Signed package already exists");
        using var temp = new Scratch(directory);
        string raw = temp.In("unsigned.apk"), signed = temp.In("release.apk");
        File.WriteAllBytes(raw, Verify(source, rid, null, true, "unsigned"));
        string[] options = ["sign","--ks",key,"--ks-key-alias","awaconnect-release","--ks-pass","stdin",
            "--v4-signing-enabled","false","--out",signed,raw];
        if (password == null) Tool("apksigner", options);
        else Run(Combine(Tools, "apksigner"), options, input: password);
        byte[] data = Verify(signed, rid, null, true, "release");
        using var before = ZipFile.OpenRead(raw);
        using var after = new ZipArchive(new MemoryStream(data, false));
        foreach (var entry in before.Entries)
            Require(entry.Bytes().AsSpan().SequenceEqual(after.Entry(entry.FullName).Bytes()), "Signing altered the APK payload");
        File.Move(signed, output, false);
        Console.WriteLine($"{Sha(data)} {GetFileName(output)}");
    }
}
