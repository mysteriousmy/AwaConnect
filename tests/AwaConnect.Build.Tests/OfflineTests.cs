namespace AwaConnect.Build.Tests;

public sealed class OfflineTests : IDisposable
{
    private readonly Scratch dir = new();
    private readonly Offline.Input[] inputs;
    private readonly string vendorHash;
    private string Cache => dir.In("inputs");
    private string Source => dir.In("inputs/vendor/sample/src/lib.rs");
    private string Archive => dir.In("inputs/nuget/demo.nupkg");

    public OfflineTests()
    {
        File.WriteAllText(EnsureParent(Source), "ok");
        File.WriteAllText(EnsureParent(Archive), "valid");
        inputs = [new("nuget/demo.nupkg", ShaFile(Archive), "https://invalid.test")];
        vendorHash = Inventory.TreeDigest(dir.In("inputs/vendor"));
    }

    public void Dispose() => dir.Dispose();
    private void Validate() => Offline.Validate(Cache, inputs, vendorHash);

    [Fact]
    public void OriginalInputsMatchTheFeed() => Validate();

    [Fact]
    public void MissingArchiveIsRejected()
    {
        File.Delete(Archive);
        Reject(Validate);
    }

    [Fact]
    public void AnExtraPackageCannotSteerRestore()
    {
        File.WriteAllText(dir.In("inputs/nuget/demo.2.0.nupkg"), "other");
        Assert.Contains("Unexpected file", Assert.Throws<InvalidDataException>(Validate).Message);
    }

    [Fact]
    public void ModifiedArchiveIsRejectedBeforeStaging()
    {
        File.WriteAllText(Archive, "edited");
        Assert.Contains("Archive checksum mismatch", Assert.Throws<InvalidDataException>(Validate).Message);
        Assert.False(Directory.Exists(dir.In("output")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RustSourceIdentityIncludesContentsAndName(bool move)
    {
        if (move) File.Move(Source, Combine(Parent(Source), "build.rs"));
        else File.WriteAllText(Source, "different");
        Assert.Contains("source tree checksum mismatch", Assert.Throws<InvalidDataException>(Validate).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinksToIdenticalBytesAreRefused(bool source)
    {
        string path = source ? Source : Archive;
        File.Move(path, dir.In("escaped"));
        File.CreateSymbolicLink(path, dir.In("escaped"));
        Reject(Validate);
    }

    [Theory]
    [InlineData("desktop")]
    [InlineData("linux-x64")]
    [InlineData("openwrt")]
    [InlineData("all")]
    [InlineData("android")]
    public void NoImplicitMobileSdkOrExternalTools(string profile)
    {
        string output = dir.In("out");
        var error = Assert.Throws<InvalidDataException>(() =>
            Offline.Sandbox(Cache, output, profile, dir, dir.In("sdk"), profile == "android" ? null : dir.In("jdk")));
        Assert.Contains(profile == "android" ? "Provide both" : "Only --profile", error.Message);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void MobileBuildExcludesSigningKeysAndUnpinnedSdkVersions()
    {
        string sdk = dir.In("sdk"), jdk = MakeDir(dir.In("jdk"));
        foreach (var name in new[] { "platforms/android-37.0/android.jar", "build-tools/37.0.0/apksigner",
            "platform-tools/adb", "ndk/28.2.13676358/toolchains/llvm/prebuilt/linux-x86_64/bin/clang",
            "signing/private.keystore", "platforms/android-36/android.jar" })
            File.WriteAllText(EnsureParent(Combine(sdk, name)), "");
        Reject(() => Offline.MobileTools(sdk, jdk));
        foreach (var tool in new[] { "java", "keytool", "javac" })
            File.WriteAllText(EnsureParent(Combine(jdk, "bin", tool)), "");
        Assert.Equal([(Combine(sdk, "platforms/android-37.0"), "/sdk/platforms/android-37.0"),
            (Combine(sdk, "build-tools/37.0.0"), "/sdk/build-tools/37.0.0"),
            (Combine(sdk, "platform-tools"), "/sdk/platform-tools"),
            (Combine(sdk, "ndk/28.2.13676358"), "/sdk/ndk/28.2.13676358"),
            (jdk, "/jdk")], Offline.MobileTools(sdk, jdk));
        File.Delete(Combine(sdk, "build-tools/37.0.0/apksigner"));
        Reject(() => Offline.MobileTools(sdk, jdk));
    }

    [Fact]
    public void DebianAlternativesAreScopedAndResolveInsideUsr()
    {
        string alternatives = MakeDir(dir.In("etc/alternatives"));
        foreach ((string name, string compiler) in new[] { ("cc", "gcc"), ("c++", "g++"), ("awk", "mawk"), ("editor", "nano") })
        {
            string path = EnsureParent(dir.In("usr/bin/" + compiler));
            File.WriteAllText(path, "");
            File.CreateSymbolicLink(Combine(alternatives, name), path);
        }
        var links = Offline.ToolLinks(dir.Folder);
        Assert.Equal(3, links.Count);
        Assert.Equal("/usr/bin/gcc", links["cc"]);
        Assert.Equal("/usr/bin/g++", links["c++"]);
        Assert.Equal("/usr/bin/mawk", links["awk"]);
        File.CreateSymbolicLink(Combine(alternatives, "which"), Source);
        Reject(() => Offline.ToolLinks(dir.Folder));
    }

    [Fact]
    public void BuildHasOnlyLocalHostNamesAndNeverBindsHostEtc()
    {
        var args = Offline.Sandbox(Cache, dir.In("out"), "linux-x64", dir, null, null);
        Assert.Contains("--unshare-all", args);
        Assert.Contains("--clearenv", args);
        Assert.DoesNotContain("/etc", args);
        Assert.DoesNotContain("/etc/resolv.conf", args);
        string hostname = args[args.IndexOf("--hostname") + 1];
        string[] hosts = File.ReadAllLines(args[args.IndexOf("/etc/hosts") - 1]);
        Assert.Equal(["127.0.0.1 localhost " + hostname, "::1 localhost"], hosts);
        string nss = File.ReadAllText(args[args.IndexOf("/etc/nsswitch.conf") - 1]);
        Assert.Contains("hosts: files", nss);
        Assert.DoesNotContain("dns", nss);
    }

    [Fact]
    public void SourceManifestCannotEscapeReviewedTree()
    {
        using var temporary = new Scratch(Combine(Root, "artifacts"));
        string linked = temporary.In("link");
        File.CreateSymbolicLink(linked, Source);
        int index = 0;
        foreach (string name in new[] { "scripts/../secret", Source, GetRelativePath(Root, linked) })
        {
            string path = dir.In("out-" + index++);
            Reject(() => Offline.Stage(path, [name]));
            Assert.Empty(Directory.GetFileSystemEntries(path));
        }
    }
}
