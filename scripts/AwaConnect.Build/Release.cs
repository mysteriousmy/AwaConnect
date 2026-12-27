namespace AwaConnect.Build;

// Offline Linux verification. Use a trusted checkout and a public key digest
// supplied independently. Never load code or choose a command from the bundle.
internal static class Release
{
    internal const string Manifest = "manifest.json";
    const int DocumentLimit = 256 * 1024, Lifetime = 90 * 86400;
    const long PackageLimit = 2L * 1024 * 1024 * 1024;
    const string Part = @"(0|[1-9][0-9]{0,8})";
    static readonly Regex Semver = new(@"\A" + Part + @"\." + Part + @"\." + Part + @"(?:-(alpha|beta|rc)\." + Part + @")?\z");
    static bool Channel(string s) => Regex.IsMatch(s, @"\A[a-z][a-z0-9-]{0,39}\z");
    static bool Hash(string s) => Regex.IsMatch(s, @"\A[0-9a-f]{64}\z");
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static (int, int, int, int, int) VersionKey(string version)
    {
        var match = Semver.Match(version);
        Require(match.Success, "Invalid release version");
        int Number(int i) => match.Groups[i].Success ? int.Parse(match.Groups[i].Value) : 0;
        return (Number(1), Number(2), Number(3), match.Groups[4].Value switch { "alpha" => 0, "beta" => 1, "rc" => 2, _ => 3 }, Number(5));
    }
    internal static string Target(string version, string path)
    {
        VersionKey(version);
        string? target = Downloads.Suffixes.Keys.SingleOrDefault(t => Downloads.Name(t, version) == GetFileName(path));
        Require(target != null, "Package version, platform or format mismatch");
        return target;
    }
    internal static string Signature(string path) => path + ".minisig";

    private static void Fields(JsonObject doc, string keys) =>
        Require(doc.Select(k => k.Key).ToHashSet().SetEquals(keys.Split(' ')), "Unexpected document fields");

    internal static JsonObject Document(ReadOnlySpan<byte> raw, string fields)
    {
        var doc = JsonNode.Parse(raw, null, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 })?.AsObject()
            ?? throw new InvalidDataException("Invalid document");
        Fields(doc, fields);
        return doc;
    }
    static long Number(JsonNode doc, string name) => doc[name]!.GetValue<long>();
    static byte[] Encode(JsonObject doc) => Utf8.GetBytes(doc.ToJsonString() + "\n");

    internal static byte[] Read(string path, int limit = DocumentLimit, bool owner = false)
    {
        using var stream = LocalFiles.Read(path, limit, owner);
        byte[] data = new byte[checked((int)stream.Length)];
        Require(data.Length > 0 && data.Length <= limit, "Invalid file length");
        stream.ReadExactly(data);
        Require(stream.ReadByte() < 0, "Input changed during verification");
        return data;
    }
    internal static void Write(string path, byte[] data)
    {
        using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        output.Write(data);
        output.Flush(true);
    }
    private static JsonObject Stage(string source, string dest, long limit)
    {
        using var input = LocalFiles.Read(source, limit);
        using var output = File.Open(dest, FileMode.CreateNew, FileAccess.Write);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            Require(output.Position + count <= limit, "Input too large");
            output.Write(buffer, 0, count);
            hash.AppendData(buffer, 0, count);
        }
        output.Flush(true);
        Require(output.Length > 0, "Empty package");
        return new() { ["size"] = output.Length, ["sha256"] = Convert.ToHexStringLower(hash.GetHashAndReset()) };
    }
    internal static void VerifySignature(string file, string key)
    {
        try { Run("minisign", ["-V", "-H", "-q", "-p", key, "-m", file, "-x", Signature(file)]); }
        catch (IOException) { throw new InvalidDataException("Minisign operation failed"); }
    }

    internal static void SignOne(string path, string secret, string key, string? password = null)
    {
        string[] args = ["-S", "-s", secret, "-m", path, "-x", Signature(path), "-t", "AwaConnect " + GetFileName(path)];
        if (password == null) Exec("minisign", args);
        else Run("setsid", ["--wait", "minisign", .. args], input: password);
        VerifySignature(path, key);
    }

    internal static void Sign(string output, string key, string secret, string channel, string version,
        long serial, int days, string[] packages, Action<string, string, string>? signer = null)
    {
        VersionKey(version);
        Require(Channel(channel) && serial > 0, "Invalid channel or serial");
        Require(days is >= 1 and <= 90 && packages.Length is >= 1 and <= 64, "Invalid lifetime or package count");
        Require(!Path.Exists(output) && !Linked(output), "Use a new output directory");
        LocalFiles.Read(secret, DocumentLimit, true).Dispose();
        LocalFiles.Read(key, DocumentLimit).Dispose();
        signer ??= (path, sk, pk) => SignOne(path, sk, pk);
        using var tmp = new Scratch(Parent(output));
        string root = MakeDir(tmp.In("bundle"));
        Mode(root, (UnixFileMode)0x1c0);
        var files = new JsonObject();
        foreach (string source in packages.Order(StringComparer.Ordinal))
        {
            string target = Target(version, source);
            Require(!files.ContainsKey(target), "Duplicate release target");
            string path = Combine(root, GetFileName(source));
            files.Add(target, Stage(source, path, PackageLimit));
            signer(path, secret, key);
        }
        long now = Now;
        var manifest = new JsonObject
        {
            ["schema"] = 1,
            ["product"] = "AwaConnect",
            ["channel"] = channel,
            ["serial"] = serial,
            ["version"] = version,
            ["issued"] = now,
            ["expires"] = now + days * 86400,
            ["files"] = files
        };
        string doc = Combine(root, Manifest);
        Write(doc, Encode(manifest));
        signer(doc, secret, key);
        LocalFiles.Sync(root);
        Directory.Move(root, output);
        LocalFiles.Sync(Parent(output));
        Console.WriteLine($"Signed {files.Count} local packages at serial {serial}");
    }

    private static void Save(string root, JsonObject state)
    {
        using var temp = new Scratch(root);
        string path = temp.In("state");
        Write(path, Encode(state));
        Mode(path, Private);
        File.Move(path, Combine(root, "trust.json"), true);
        LocalFiles.Sync(root);
    }
    private static JsonObject Load(string root)
    {
        var state = Document(Read(Combine(root, "trust.json"), owner: true),
            "schema product channel public minimum minimumVersion serial version manifest checked");
        Require(Number(state, "schema") == 1 && state.Str("product") == "AwaConnect" && Channel(state.Str("channel")) &&
            Number(state, "minimum") > 0 && Number(state, "serial") >= 0 && Number(state, "checked") >= 0 &&
            (Number(state, "serial") == 0 || Hash(state.Str("manifest"))), "Invalid trust data");
        VersionKey(state.Str("minimumVersion"));
        if (Number(state, "serial") > 0) VersionKey(state.Str("version"));
        return state;
    }

    internal static void Pin(string root, string key, string checksum, long minimum, string floor,
        string? channel, string? current)
    {
        var raw = Read(key, 65536);
        Require(Hash(checksum) && Sha(raw) == checksum && raw.All(b => b <= 127),
            "Public key file does not match the independently supplied SHA-256");
        Require(minimum > 0, "Invalid minimum serial");
        var min = VersionKey(floor);
        if (channel != null)
        {
            Require(current == null && Channel(channel), "Invalid channel");
            // mkdir is exclusive, unlike Directory.CreateDirectory.
            Run("mkdir", ["-m", "700", "--", root]);
        }
        using var directory = LocalFiles.Lock(root);
        JsonObject state;
        if (channel != null)
            state = new()
            {
                ["schema"] = 1,
                ["product"] = "AwaConnect",
                ["channel"] = channel,
                ["serial"] = 0L,
                ["version"] = "",
                ["manifest"] = "",
                ["checked"] = 0L
            };
        else
        {
            state = Load(root);
            Require(current == Sha(Utf8.GetBytes(state.Str("public"))) && current != checksum,
                "Unexpected current key or unchanged key");
            Require(minimum > Number(state, "serial") && minimum >= Number(state, "minimum")
                && min.CompareTo(VersionKey(state.Str("minimumVersion"))) >= 0, "Rotation cannot lower trust floors");
        }
        state["public"] = Encoding.ASCII.GetString(raw);
        state["minimum"] = minimum;
        state["minimumVersion"] = floor;
        Save(root, state);
        Console.WriteLine($"Trusted {state.Str("channel")} key file SHA-256 {checksum}");
    }

    internal static JsonObject Validate(byte[] raw, JsonObject state, string version, string target, string? rollback, long now)
    {
        var doc = Document(raw, "schema product channel serial version issued expires files");
        Require(Number(doc, "schema") == 1 && doc.Str("product") == "AwaConnect" && doc.Str("channel") == state.Str("channel"),
            "Wrong release channel or manifest type");
        Require(doc.Str("version") == version, "Unexpected version");
        long serial = Number(doc, "serial"), issued = Number(doc, "issued"), expires = Number(doc, "expires");
        Require(issued > 0 && issued <= now && now < expires && expires - issued <= Lifetime, "Release outside its validity window");
        Require(now >= Number(state, "checked"), "System clock moved backwards");
        long last = Number(state, "serial");
        Require(serial >= Math.Max(Number(state, "minimum"), last), "Old release serial");
        Require(serial > last || state.Str("manifest") == Sha(raw), "Conflicting manifest at same serial");
        var current = VersionKey(version);
        Require(current.CompareTo(VersionKey(state.Str("minimumVersion"))) >= 0, "Version below the security floor");
        string previous = state.Str("version");
        if (previous.Length != 0 && current.CompareTo(VersionKey(previous)) < 0)
            Require(rollback == previous && serial > last, "Rollback requires explicit approval and a fresh higher serial");
        else Require(rollback == null, "Unexpected rollback approval");
        var files = doc["files"]!.AsObject();
        Require(files.Count is >= 1 and <= 64 && files.ContainsKey(target), "Requested platform missing");
        foreach (var (id, meta) in files)
        {
            Downloads.Name(id, version);
            Fields(meta!.AsObject(), "size sha256");
            Require(Number(meta, "size") is > 0 and <= PackageLimit && Hash(meta.Str("sha256")), "Invalid package metadata");
        }
        return doc;
    }

    internal static string Verify(string root, string bundle, string version, string target, string? rollback)
    {
        VersionKey(version);
        string name = Downloads.Name(target, version);
        using var locked = LocalFiles.Lock(root);
        using var tmp = new Scratch(root);
        var state = Load(root);
        string key = tmp.In("pinned.pub"), doc = tmp.In(Manifest);
        Write(key, Utf8.GetBytes(state.Str("public")));
        Write(doc, Read(Combine(bundle, Manifest)));
        Write(Signature(doc), Read(Signature(Combine(bundle, Manifest))));
        VerifySignature(doc, key);
        byte[] raw = Read(doc);
        var manifest = Validate(raw, state, version, target, rollback, Now);
        var expected = manifest["files"]![target]!;
        string file = tmp.In(name);
        var actual = Stage(Combine(bundle, name), file, Number(expected, "size"));
        Require(JsonNode.DeepEquals(actual, expected), "Package length or SHA-256 mismatch");
        Write(Signature(file), Read(Signature(Combine(bundle, name))));
        VerifySignature(file, key);
        long now = Now, serial = Number(manifest, "serial");
        Validate(raw, state, version, target, rollback, now);
        // Persist the rollback floor before publishing the private copy.
        // The same manifest can safely be retried after a power failure.
        state["serial"] = serial;
        state["manifest"] = Sha(raw);
        state["version"] = version;
        state["checked"] = now;
        Save(root, state);
        string path = Combine(root, $"{serial}-{name}");
        File.Move(file, path, true);
        LocalFiles.Sync(root);
        return path;
    }

    public static int Execute(string[] argv)
    {
        try
        {
            Require(OperatingSystem.IsLinux() && argv.Length > 0, "Use the Linux verifier");
            LocalFiles.umask(0x3f);
            var args = new Arguments(argv.Skip(1));
            string Need(string key) => args.Need("--" + key);
            if (argv[0] == "sign")
            {
                Sign(Need("out"), Need("public"), Need("secret"), Need("channel"), Need("version"),
                    long.Parse(Need("serial")), int.Parse(args.Option("--days") ?? "21"), args.Rest(1, 64));
                return 0;
            }
            string root = Need("state");
            if (argv[0] is "trust" or "rotate")
            {
                string key = Need("public"), hash = Need("sha256"), floor = Need("minimum-version");
                long min = long.Parse(Need("minimum"));
                string? channel = argv[0] == "trust" ? Need("channel") : null;
                string? current = argv[0] == "rotate" ? Need("current-sha256") : null;
                args.Exactly(0);
                Pin(root, key, hash, min, floor, channel, current);
            }
            else
            {
                Require(argv[0] == "verify", "Expected sign, trust, rotate or verify");
                string bundle = Need("bundle"), version = Need("version"), target = Need("target");
                string? rollback = args.Option("--rollback-from");
                args.Exactly(0);
                Console.WriteLine(Verify(root, bundle, version, target, rollback));
            }
            return 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Do not forward untrusted filenames, JSON or signature comments.
            Console.Error.WriteLine("Release rejected. Check keys, version, platform, validity, permissions and minisign.");
            if (Env("AWA_BUILD_TRACE") == "1") Console.Error.WriteLine(e.GetType().Name + "\n" + e.StackTrace);
            return 1;
        }
    }
}
