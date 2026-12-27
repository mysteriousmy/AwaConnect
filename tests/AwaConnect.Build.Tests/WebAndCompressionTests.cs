namespace AwaConnect.Build.Tests;

public sealed class WebTests : IDisposable
{
    private readonly Scratch tmp = new();
    private string Web => tmp.In("wwwroot");
    private string Output => tmp.In("compact");
    private readonly Dictionary<string, string> files = new()
    {
        ["index.html"] = "index",
        ["main.js"] = "main",
        ["mark.svg"] = "logo",
        ["fonts/OFL.txt"] = new string('l', 14336),
        ["fonts/Console.otf"] = "font",
        ["fonts/Names.otf"] = "names",
        ["fonts/Mono.otf"] = "mono",
        ["_framework/dotnet.js"] = "dotnet",
        ["_framework/app.wasm"] = new string('w', 7168)
    };
    public WebTests()
    {
        foreach (var (name, body) in files) File.WriteAllText(EnsureParent(Combine(Web, name)), body);
    }
    public void Dispose() => tmp.Dispose();

    [Fact]
    public void CompactRouterFilesAndMobileBundleAgreeDespiteStaleGzip()
    {
        using (var gzip = new GZipStream(File.Create(Combine(Web, "_framework/app.wasm.gz")), CompressionMode.Compress))
            gzip.Write("stale"u8);
        WebAssets.Pack(Web, Output, true);
        WebAssets.Pack(Web, tmp.In("android.zip"), false);
        using var zip = ZipFile.OpenRead(tmp.In("android.zip"));
        Assert.Equal(files.Keys.Order(), zip.Entries.Select(e => e.FullName).Order());
        Assert.Equal(files.Count, Tree(Output).Count());
        foreach (var (name, text) in files)
        {
            Assert.Equal(text, Utf8.GetString(zip.Entry(name).Bytes()));
            string path = Combine(Output, name);
            if (!name.EndsWith(".wasm")) { Assert.Equal(text, File.ReadAllText(path)); continue; }
            Assert.False(File.Exists(path));
            using var data = new GZipStream(File.OpenRead(path + ".gz"), CompressionMode.Decompress);
            using var reader = new StreamReader(data);
            Assert.Equal(text, reader.ReadToEnd());
        }
    }
    [Fact]
    public void ExistingOverlayIsNotMergedOrReplaced()
    {
        string marker = Combine(MakeDir(Output), "marker");
        File.WriteAllText(marker, "keep");
        Reject(() => WebAssets.Pack(Web, Output, true));
        Assert.Equal("keep", File.ReadAllText(marker));
    }
    [Theory]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    [InlineData("profile")]
    [InlineData("missing")]
    public void UntrustedInputsFailBeforeWritingAnything(string kind)
    {
        string file = Combine(Web, "_framework/other.wasm"), secret = tmp.In("private");
        File.WriteAllText(secret, "private");
        switch (kind)
        {
            case "symlink": File.CreateSymbolicLink(file, secret); break;
            case "hardlink": Run("ln", [secret, file]); break;
            case "profile": File.WriteAllText(Combine(Web, "profile.json"), "{}"); break;
            case "missing": File.Delete(Combine(Web, "index.html")); break;
        }
        Reject(() => WebAssets.Pack(Web, Output, true));
        Assert.False(Directory.Exists(Output));
    }
}

public sealed class CompressionTests
{
    private sealed class InvalidArchive : HttpMessageHandler
    {
        public int Calls;
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return new(System.Net.HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("bad archive") };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(Send(request, token));
    }
    [Fact]
    public void OfflineAndNetworkDownloadsUseTheSameUpxRelease()
    {
        var item = Assert.Single(Offline.Inputs(false, false), i => i.Name.StartsWith("upx/"));
        var pin = Binaries.Pin;
        Assert.Equal(pin.Str("url"), item.Url);
        Assert.Equal(pin.Str("archiveSha256"), item.Hash);
        Assert.EndsWith($"/v{pin.Str("version")}/upx-{pin.Str("version")}-amd64_linux.tar.xz", item.Url);
    }
    [Fact]
    public void OfflineInputCannotFallBackToNetwork()
    {
        using var dir = new Scratch();
        var requests = new InvalidArchive();
        using var http = new HttpClient(requests);
        string configured = dir.In("upx.tar.xz");
        Assert.Throws<FileNotFoundException>(() => Binaries.ResolveUpx(dir.Folder, null, configured, http));
        File.WriteAllText(configured, "bad archive");
        Reject(() => Binaries.ResolveUpx(dir.Folder, null, configured, http));
        Assert.Equal(0, requests.Calls);
    }
    [Fact]
    public void BadDownloadNeverReachesCache()
    {
        using var dir = new Scratch();
        var requests = new InvalidArchive();
        using var http = new HttpClient(requests);
        Reject(() => Binaries.ResolveUpx(dir.Folder, null, null, http));
        Assert.Equal(1, requests.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Folder));
    }
    [Fact]
    public void CachedAndExplicitBinariesNeedMatchingDigest()
    {
        using var dir = new Scratch();
        string dist = GetFileName(Binaries.Pin.Str("url"))[..^7];
        string path = EnsureParent(dir.In(dist + "/upx"));
        File.WriteAllText(path, "another build");
        foreach (string? selected in new[] { path, null })
            Assert.Contains("official UPX", Assert.Throws<InvalidDataException>(
                () => Binaries.ResolveUpx(dir.Folder, selected, null)).Message);
    }
    [Fact]
    public void ExternalCompressionOptionsAreNotInherited()
    {
        using var dir = new Scratch();
        string path = dir.In("check"), read = dir.In("passed");
        File.WriteAllText(path, "#!/bin/sh\nset -eu\ntest -z \"${UPX+x}\" && echo passed > \"$3\"\n");
        Mode(path, Executable);
        Binaries.RunUpx(path, [read]);
        Assert.Equal("passed\n", File.ReadAllText(read));
    }
}
