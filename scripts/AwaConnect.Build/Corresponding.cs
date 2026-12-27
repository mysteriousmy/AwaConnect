namespace AwaConnect.Build;

internal static class Corresponding
{
    private static readonly (string Name, string Url, string Digest)[] Sources = [
        ("type2-runtime-20251108.tar.gz",
            "https://codeload.github.com/AppImage/type2-runtime/tar.gz/refs/tags/20251108",
            "4c4f6df4647c9f01f871d7edd3716d8aeeffda9d22ffbebe3fccd95a6ab52c95"),
        ("fuse-3.15.0.tar.xz",
            "https://github.com/libfuse/libfuse/releases/download/fuse-3.15.0/fuse-3.15.0.tar.xz",
            "70589cfd5e1cff7ccd6ac91c86c01be340b227285c5e200baa284e401eea2ca0"),
        ("squashfuse-0.5.2.tar.gz",
            "https://codeload.github.com/vasi/squashfuse/tar.gz/refs/tags/0.5.2",
            "db0238c5981dabbd80ee09ae15387f390091668ca060a7bc38047912491443d3"),
        ("VC-LTL5-v5.3.1.tar.gz",
            "https://codeload.github.com/Chuyu-Team/VC-LTL5/tar.gz/refs/tags/v5.3.1",
            "b8d4094b2492e0b84d83a0799575d4366ab8b95b2e4846100a1902aef10ed911"),
    ];

    private const string Notes = """
        These are upstream source archives, each under its own license.
        They are independent of AwaConnect's license.

        AppImage: the type2-runtime release contains BUILD.md, the dependency recipe
        (scripts/common/install-dependencies.sh) and the upstream runtime author's
        libfuse patch (patches/libfuse/mount.c.diff). Use those with the corresponding
        libfuse and squashfuse sources included here to rebuild or modify the runtime.
        The application is a separate payload. To substitute your runtime, retain the
        SquashFS image and concatenate it after the replacement type 2 runtime, as
        shown in AwaConnect's scripts/AwaConnect.Build/LinuxPackages.cs. Run with --appimage-extract to
        access the payload independently. You may modify the LGPL components and
        reverse engineer for debugging these modifications under their LGPL terms.

        Windows: see VC-LTL5's upstream source, build instructions and EPL-2.0 license
        in the included v5.3.1 archive. See AwaConnect's WindowsCompatibility.targets
        for the integration. See THIRD-PARTY-NOTICES.txt for additional notices.

        """;

    internal static void Bundle(Arguments args)
    {
        string dest = args.Option("--out") ?? Combine(Artifacts, "packages");
        string cache = args.Option("--cache") ?? Vendor;
        args.Exactly(0);
        var pkg = new Package();
        var text = new StringBuilder(Notes);
        foreach (var (name, url, digest) in Sources)
        {
            string file = Combine(cache, name);
            Fetch(url, file, digest, true);
            pkg.Add(name, File.ReadAllBytes(file));
            text.Append($"\n{name}\n{url}\n{digest}\n");
        }
        pkg.Add("README.txt", Utf8.GetBytes(text.ToString()));
        string archive = pkg.Write(dest, "third-party-source");
        Console.WriteLine($"{ShaFile(archive)}  {GetFileName(archive)}");
    }
}
