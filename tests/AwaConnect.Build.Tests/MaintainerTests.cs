namespace AwaConnect.Build.Tests;

public sealed class MaintainerTests
{
    [Fact]
    public void ReleaseHasEveryCanonicalDownloadExactlyOnce()
    {
        var files = Maintainer.Packages();
        Assert.Equal(42, files.Count);
        Assert.Equal(2, files.Count(name => name.EndsWith(".apk")));
        Assert.Equal(2, files.Count(name => name.EndsWith(".pkg.tar.zst")));
        var targets = files.Select(name => Release.Target(VersionName, name));
        Assert.Equal(Downloads.Suffixes.Keys.Order(), targets.Order());
        Assert.DoesNotContain(files, name => name.Contains("unsigned") || name.Contains("development"));
    }

    [Fact]
    public void ArchiveDigestRejectsSameLengthReplacement()
    {
        using var dir = new Scratch();
        string path = dir.In("build.zip");
        File.WriteAllText(path, "build");
        var record = new Maintainer.Artifact(1, 5, "sha256:" + ShaFile(path));
        Maintainer.VerifyArchive(path, record);
        File.WriteAllText(path, "other");
        Reject(() => Maintainer.VerifyArchive(path, record));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("extra")]
    [InlineData(null)]
    public void ExtractionRejectsUnexpectedOrDuplicateFilesBeforeAnyWrite(string? extra)
    {
        using var dir = new Scratch();
        const string group = "installers-linux";
        var expected = Maintainer.Expected(group);
        string path = dir.In(group + ".zip"), output = MakeDir(dir.In("out"));
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (string name in expected.Append(extra ?? expected.First()))
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.WriteByte(1);
            }
        var record = new Maintainer.Artifact(1, new FileInfo(path).Length, "sha256:" + ShaFile(path));
        Reject(() => Maintainer.Extract(path, group, record, output));
        Assert.Empty(Directory.GetFileSystemEntries(output));
        Assert.False(File.Exists(dir.In("outside")));
    }

    [Fact]
    public void BatchingAccountsForSizesAndCountsWithoutDroppingFiles()
    {
        using var dir = new Scratch();
        string[] files = [.. Enumerable.Range(0, 22).Select(i => dir.In(i.ToString()))];
        foreach (string path in files) File.WriteAllText(path, "");
        using (var large = File.OpenWrite(files[19])) large.SetLength(112 * 1024 * 1024);
        var groups = Publication.Batches(files).ToArray();
        Assert.Equal([18, 1, 1, 2], groups.Select(g => g.Length));
        Assert.Equal(files, groups.SelectMany(g => g));
    }
}

public sealed class PublicationTests : IDisposable
{
    private readonly Scratch scratch = new();
    private readonly Publication publication;
    private readonly Queue<object> reads = [];
    private readonly List<string> writes = [];
    private readonly List<int> delays = [];
    private readonly string bundle;
    private readonly JsonObject draft, ready;
    private static JsonArray Page(JsonObject? doc = null) => doc == null ? [] : [doc.DeepClone()];

    public PublicationTests()
    {
        bundle = MakeDir(scratch.In("bundle"));
        string app = scratch.In("bundle/a"), notes = scratch.In("notes");
        File.WriteAllText(notes, "release");
        File.WriteAllText(app, "app");
        draft = new()
        {
            ["tag_name"] = "v1",
            ["id"] = 15L,
            ["draft"] = true,
            ["prerelease"] = false,
            ["target_commitish"] = "abc",
            ["body"] = "release",
            ["assets"] = new JsonArray()
        };
        ready = draft.DeepClone().AsObject();
        ready["assets"] = Page(new() { ["state"] = "uploaded", ["name"] = "a", ["digest"] = "sha256:" + ShaFile(app) });
        publication = new("v1", "abc", bundle)
        {
            Notes = notes,
            Read = _ => reads.Dequeue() switch { IOException e => throw e, JsonNode result => result, _ => throw new InvalidOperationException() },
            Write = args => writes.Add(args[0]),
            Delay = delays.Add
        };
    }
    public void Dispose() => scratch.Dispose();
    private void Responses(params object[] values)
    {
        foreach (object value in values) reads.Enqueue(value);
    }

    [Theory]
    [InlineData("state", "starter")]
    [InlineData("name", "other")]
    [InlineData("digest", null)]
    [InlineData("digest", "sha256:other")]
    public void RemoteAssetsCanNeverBeOverwritten(string field, string? value)
    {
        Assert.Empty(Publication.Pending(ready, bundle));
        ready["assets"]![0]![field] = value;
        Reject(() => Publication.Pending(ready, bundle));
    }

    [Fact]
    public void StaleReadsNeverRepeatWrites()
    {
        Responses(Page(), Page(), Page(), Page(draft), Page(draft), Page(ready));
        publication.Publish("draft");
        Assert.Equal(["create", "upload"], writes);
        Assert.Equal([1, 1], delays);
    }

    [Fact]
    public void ExistingAssetsAreNotSentTwice()
    {
        Responses(Page(), Page(ready), Page(ready));
        publication.Publish("draft");
        Assert.Empty(writes);
    }

    [Fact]
    public void MissingAssetsPreventPublishing()
    {
        Responses(Page(), Page(draft));
        Reject(() => publication.Publish("publish"));
        Assert.Empty(writes);
    }

    [Fact]
    public void ExistingTagPreventsAllWrites()
    {
        Responses(Page(new() { ["ref"] = "refs/tags/v1" }));
        Reject(() => publication.Publish("draft"));
        Assert.Empty(writes);
    }

    [Fact]
    public void MismatchedCommitIsNotRetried()
    {
        ready["target_commitish"] = "unrelated";
        Responses(Page(), Page(ready));
        Reject(() => publication.Publish("publish"));
        Assert.Empty(writes);
        Assert.Empty(delays);
    }

    [Fact]
    public void DraftChangeWhileUploadingAborts()
    {
        ready["id"] = 99L;
        Responses(Page(), Page(draft), Page(draft), Page(ready));
        var error = Assert.Throws<InvalidDataException>(() => publication.Publish("draft"));
        Assert.Contains("Draft changed", error.Message);
        Assert.Equal(["upload"], writes);
        Assert.Empty(delays);
    }

    [Fact]
    public void SlowTagAndLatestOnlyCauseOneEdit()
    {
        Responses(Page(), Page(ready), new IOException("not visible"));
        ready["draft"] = false;
        ready["html_url"] = "https://example.test/release";
        foreach (long id in new[] { 2L, 15L })
            Responses(ready, new JsonObject { ["sha"] = "abc" }, new JsonObject { ["id"] = id });
        publication.Publish("publish");
        Assert.Equal(["edit"], writes);
        Assert.Equal([1, 2], delays);
    }

    [Fact]
    public void ReadRetriesAreBounded()
    {
        Responses(Page(), Page(), Page(), Page(), Page(), Page());
        var error = Assert.Throws<InvalidDataException>(() => publication.Publish("publish"));
        Assert.Contains("not visible", error.Message);
        Assert.Empty(writes);
        Assert.Equal([1, 2, 4, 8], delays);
    }
}
