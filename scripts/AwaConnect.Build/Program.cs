using AwaConnect.Build;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
try
{
    if (args is [] or ["--help"] or ["help"])
    {
        Console.WriteLine("""
            Usage: scripts/awa COMMAND [OPTIONS]

            Build        upx, wintun, pack-web, stage-web, server-native, apple, subset-font
            Inspect      check-compat, server-elf, check-apk, inventory
            Distribute   package, offline, sign-android, release, maintain-release, handbook
            CI           bom, corresponding, linux
            """);
        return 0;
    }
    var options = new Arguments(args[1..]);
    switch (args[0])
    {
        case "upx":
            string? rid = options.Option("--rid");
            foreach (string file in options.Rest(1)) Binaries.Compress(file, rid);
            break;
        case "wintun":
            string target = options.Exactly(1)[0];
            foreach (var (name, data) in Binaries.Wintun(target, fetch: true))
                Atomic(Combine(Artifacts, target, "agent", name), data);
            break;
        case "handbook": Handbook.Generate(options); break;
        case "maintain-release": Maintainer.Execute(options); break;
        case "release": return Release.Execute(args[1..]);
        case "offline": Offline.Execute(options); break;
        case "bom": options.Exactly(0); Offline.Bom(); break;
        case "inventory": new Inventory().Generate(options); break;
        case "corresponding": Corresponding.Bundle(options); break;
        case "linux": LinuxPackages.Assemble(options); break;
        case "package": Distribution.RunCommand(options); break;
        case "check-apk": Android.Check(options); break;
        case "sign-android":
            var key = options.Need("--keystore");
            var directory = options.Need("--out");
            var apk = options.Exactly(2);
            Android.Sign(apk[0], apk[1], key, directory);
            break;
        case "subset-font": FontSubset.Generate(options.Rest(0, 1).FirstOrDefault()); break;
        case "apple": Apple.Prepare(options.Exactly(1)[0]); break;
        case "server-native": Console.WriteLine(ServerSdk.Prepare(options.Exactly(1)[0])); break;
        case "server-elf":
            var image = options.Exactly(2);
            Binaries.Server(image[0], image[1]);
            break;
        case "check-compat": Binaries.Compatibility(options.Exactly(1)[0]); break;
        case "stage-web":
            var web = options.Exactly(2);
            WebAssets.Stage(web[0], web[1]);
            break;
        case "pack-web":
            bool compact = options.Flag("--compact");
            var paths = options.Exactly(2);
            WebAssets.Pack(paths[0], paths[1], compact);
            break;
        default: throw new ArgumentException("Unknown command. See scripts/awa --help.");
    }
    return 0;
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    Console.Error.WriteLine($"awa {args.FirstOrDefault()}: {ex.Message}");
    if (Env("AWA_BUILD_TRACE") == "1") Console.Error.WriteLine(ex.StackTrace);
    return 1;
}
