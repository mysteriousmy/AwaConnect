namespace AwaConnect.Build.Tests;

public sealed class NativeImageTests
{
    [Theory]
    [InlineData("desktop-win-x64", ".exe")]
    [InlineData("desktop-lean-win-arm64", ".exe")]
    [InlineData("desktop-linux-x64", "")]
    [InlineData("desktop-lean-linux-arm64", "")]
    public void PortableDesktopHasOneRootLauncherAndAnAdjacentAgent(string target, string ext)
    {
        using var tmp = new Scratch();
        var package = new Package();
        string sample = Combine(Root, "LICENSE");
        package.Add("AwaConnect" + ext, sample, executable: true);
        package.Add("fonts/Console.otf", [1]);
        Assert.Throws<InvalidDataException>(() => package.Write(tmp.Folder, target, portable: true));
        package.Add("agent/awaconnect" + ext, sample, executable: true);
        var archive = package.Write(tmp.Folder, target, portable: true);
        if (ext == ".exe")
        {
            using var zip = ZipFile.OpenRead(archive);
            Assert.Equal(["AwaConnect.exe", "agent/awaconnect.exe", "fonts/Console.otf"],
                zip.Entries.Select(entry => entry.FullName).ToArray());
        }
        else
        {
            LinuxPackages.Extract(archive, tmp.In("client"));
            foreach (var relative in new[] { "AwaConnect", "agent/awaconnect" })
            {
                string path = tmp.In("client/" + relative);
                Assert.True(File.Exists(path));
                if (!OperatingSystem.IsWindows()) Assert.Equal(Executable, File.GetUnixFileMode(path));
            }
        }
        package.Add("desktop/AwaConnect" + ext, sample, executable: true);
        Assert.Throws<InvalidDataException>(() => package.Write(tmp.Folder, target, portable: true));
    }

    [Fact]
    public void WindowsSetupUsesTheDesktopIconFromTheSourceArchive()
    {
        string installer = Combine(Root, "scripts/deploy/windows/setup.iss");
        string desktop = Combine(Root, "src/Desktop/AwaConnect.Desktop.csproj");
        const string key = "SetupIconFile=";
        string line = Assert.Single(File.ReadLines(installer), row => row.StartsWith(key, StringComparison.OrdinalIgnoreCase));
        // Inno Setup resolves Windows paths relative to the script, even when CI checks them on Linux.
        string icon = Path.GetFullPath(line[key.Length..].Replace('\\', '/'), Path.GetDirectoryName(installer)!);
        string expected = Path.GetFullPath(XmlValue(desktop, "ApplicationIcon"), Path.GetDirectoryName(desktop)!);
        Assert.Equal(expected, icon);
        Assert.True(File.Exists(icon), icon);
        Assert.Contains(Path.GetRelativePath(Root, icon).Replace('\\', '/'),
            File.ReadLines(Combine(Root, "scripts/source-files.txt")));
    }

    private static byte[] Elf(int machine = 62, ulong needed = 0, uint extra = 0x6474e551, uint flags = 6)
    {
        var data = new byte[192];
        "\u007fELF\u0002\u0001\u0001"u8.CopyTo(data);
        U16(data, 16, 3); U16(data, 18, machine);
        U64(data, 32, 64); U16(data, 54, 56); U16(data, 56, 2);
        Words(data, 64, 2, 6, 176); Words(data, 96, 16, 0, 16, 0, 8);
        Words(data, 120, extra, flags); U64(data, 176, needed);
        return data;
    }
    [Fact]
    public void StaticCenterRequiresCorrectArchitectureNoInterpreterAndNoLibraries()
    {
        using var tmp = new Scratch();
        string path = tmp.In("server");
        foreach (var (machine, rid) in new[] { (62, "linux-x64"), (183, "linux-arm64") })
        {
            var valid = Elf(machine);
            File.WriteAllBytes(path, valid);
            Assert.Equal(valid, Binaries.Server(path, rid));
        }
        foreach (var data in new[]{Elf(extra:3),Elf(needed:1),Elf(flags:7),Elf(machine:183),
                Elf()[..18],Elf()[..126],Elf()[..^1]})
        {
            File.WriteAllBytes(path, data);
            Reject(() => Binaries.Server(path, "linux-x64"));
        }
    }

    [Fact]
    public void AndroidNeedsBothRuntimeProviders()
    {
        const string ui = "Class descriptor  : 'Lnet/dot/jni/nativeaot/NativeAotRuntimeProvider;'";
        string agent = ui.Replace("Provider;", "Provider_1;");
        Android.Providers(ui + "\n" + agent);
        foreach (string bad in new[] { ui, agent, ui + "\n" + agent.Replace("Class descriptor", "Reference") })
            Reject(() => Android.Providers(bad));
    }

    [Fact]
    public void AndroidReleaseUsesOnlyTheApprovedPackageVersionAndAbi()
    {
        string app = $"package: name='org.awaconnect.mobile' versionCode='1' versionName='{VersionName}'\n" +
            "sdkVersion:'26'\ntargetSdkVersion:'37'\nnative-code: 'x86_64'\n";
        Android.Manifest(app, "x86_64", false);
        string code = XmlValue(Combine(Root, "src/Android/AwaConnect.Android.csproj"), "ApplicationVersion");
        string signed = app.Replace(".mobile", ".client").Replace("versionCode='1'", $"versionCode='{code}'");
        Android.Manifest(signed, "x86_64", true);
        Reject(() => Android.Manifest(app, "x86_64", true));
        Reject(() => Android.Manifest(signed.Replace($"'{code}'", "'0'"), "x86_64", true));
        Reject(() => Android.Manifest(signed + "application-debuggable", "x86_64", true));
        foreach (string bad in new[]{app+"application-debuggable\n",app.Replace("mobile","lab"),app.Replace(VersionName,"0.0.1"),
            app.Replace("'x86_64'","'x86_64' 'arm64-v8a'"),app.Replace("'37'","'30'"),app.Replace("org.awaconnect","com.example"),
            "",app+app})
            Reject(() => Android.Manifest(bad, "x86_64", false));
        Reject(() => Android.Manifest(app, "arm64-v8a", false));
    }

    [Fact]
    public void EveryAndroidLoadSegmentRequiresSixteenKiBAlignment()
    {
        var so = Elf(183)[..176];
        Array.Clear(so, 64, 112);
        foreach (int at in new[] { 64, 120 }) { U32(so, at, 1); U64(so, at + 48, 16384); }
        Android.Library(so, "arm64-v8a");
        foreach (byte[] bad in new byte[][] { so[..^1], [], new byte[so.Length] })
            Reject(() => Android.Library(bad, "arm64-v8a"));
        Reject(() => Android.Library(so, "x86_64"));
        U64(so, 168, 4096);
        Reject(() => Android.Library(so, "arm64-v8a"));
    }

    const ulong Image = 0x140000000;
    const int Coff = 0x80, Optional = Coff + 24, Sections = Optional + 240, Dirs = Optional + 112;
    const int Load = 0x200, Debug = 0x380, Extra = 0x3a0;

    static byte[] Pe(bool x64 = true)
    {
        var data = new byte[0x500];
        "MZ"u8.CopyTo(data);
        U32(data, 60, Coff); U32(data, Coff, 0x4550);
        U16(data, Coff + 4, x64 ? 0x8664 : 0xaa64); U16(data, Coff + 6, 1);
        U16(data, Coff + 20, 240); U16(data, Coff + 22, 0x22);
        U16(data, Optional, 0x20b); U64(data, Optional + 24, Image);
        U16(data, Optional + 70, 0xc160); U32(data, Optional + 108, 16);
        Words(data, Sections + 8, 0x300, 0x1000, 0x300, Load);
        Words(data, Dirs + 80, 0x1000, 320);
        U32(data, Load, 320); U64(data, Load + 128, Image + 0x1200);
        U64(data, Load + 136, 1); U32(data, Load + 144, x64 ? 0x400500u : 0x10500u);
        if (x64)
        {
            Words(data, Dirs + 8, 0x11b0, 40);
            U32(data, 0x3b0 + 12, 0x11e0);
            "ole32.dll\0"u8.CopyTo(data.AsSpan(0x3e0));
            Words(data, Dirs + 48, 0x1180, 28);
            Words(data, Debug + 12, 20, 4, 0x11a0, Extra); U32(data, Extra, 1);
        }
        return data;
    }
    [Fact]
    public void WindowsSevenRejectsStaticCombaseDependencyBeforeCompression()
    {
        var data = Pe();
        Assert.False(Binaries.VerifyPe(data, "win-x64"));
        "COMBASE.DLL\0"u8.CopyTo(data.AsSpan(0x3e0));
        var error = Assert.Throws<InvalidDataException>(() => Binaries.VerifyPe(data, "win-x64"));
        Assert.Contains("combase.dll", error.Message);
    }

    static byte[] Unguarded(bool x64, bool packed)
    {
        var data = Pe(x64);
        U16(data, Optional + 70, 0x8160); U64(data, Load + 128, 0); U64(data, Load + 136, 0);
        U32(data, Load + 144, 0x100); Words(data, Dirs + 40, 0x1240, 24);
        if (packed)
        {
            U16(data, Coff + 6, 2);
            data.AsSpan(Sections, 40).CopyTo(data.AsSpan(Sections + 40));
            "UPX0"u8.CopyTo(data.AsSpan(Sections));
            "UPX1"u8.CopyTo(data.AsSpan(Sections + 40));
        }
        return data;
    }
    [Theory]
    [InlineData("win-x64", true)]
    [InlineData("win-arm64", false)]
    public void OnlyGuardedOrVerifiedPackedWindowsImagesCanShip(string rid, bool x64)
    {
        byte[] raw = Unguarded(x64, false), packed = Unguarded(x64, true);
        Assert.False(Binaries.VerifyPe(raw, rid, "plain"));
        Assert.True(Binaries.VerifyPe(packed, rid, "packed"));
        Assert.True(Binaries.VerifyPe(packed, rid));
        Assert.False(Binaries.VerifyPe(Pe(x64), rid));
        Reject(() => Binaries.VerifyPe(raw, rid));
        Reject(() => Binaries.VerifyPe(raw, rid, "packed"));
        Reject(() => Binaries.VerifyPe(packed, rid, "plain"));
        Reject(() => Binaries.VerifyPe(Pe(x64), rid, "plain"));
        Reject(() => Binaries.VerifyPe(Pe(!x64), rid));
    }

    private static void Mutate(bool packed, params (int Offset, int Width, ulong Value)[] changes)
    {
        foreach (var (pos, width, value) in changes)
        {
            byte[] data = packed ? Unguarded(true, true) : Pe();
            if (width == 2) U16(data, pos, (int)value);
            else if (width == 4) U32(data, pos, (uint)value);
            else U64(data, pos, value);
            Reject(() => Binaries.VerifyPe(data, "win-x64"));
        }
    }

    [Fact]
    public void CompressionPreservesOtherMitigationsAndLeavesSignedFilesAlone() =>
        Mutate(true, (Sections + 40, 4, 0), (Optional + 70, 2, 0xc160), (Optional + 70, 2, 0x8060),
            (Optional + 70, 2, 0x8120), (Optional + 70, 2, 0x8140), (Load + 136, 8, 1), (Load + 144, 4, 0x500),
            (Dirs + 32, 4, 0x1234), (Dirs + 40, 4, 0), (Dirs + 44, 4, 0), (Extra, 4, 0));

    [Fact]
    public void GuardedPeRequiresDeclaredProtectionsAndPopulatedTables() =>
        Mutate(false, (Optional + 70, 2, 0x8160), (Optional + 70, 2, 0xc060), (Optional + 70, 2, 0xc100),
            (Load + 128, 8, Image + 0x1300), (Load + 136, 8, 0), (Load + 144, 4, 0x100), (Debug + 12, 4, 2), (Extra, 4, 0));

    [Fact]
    public void TruncatedWindowsImagesAndContradictoryTableSizesFail()
    {
        foreach (var length in new[] { 0, 63, Coff, Optional + 112, Sections + 39, Load + 130, Debug + 6, Extra, 0x402 })
            Reject(() => Binaries.VerifyPe(Pe()[..length], "win-x64"));
        Mutate(false, (Dirs + 52, 4, 29), (Dirs + 84, 4, 140));
    }
}
