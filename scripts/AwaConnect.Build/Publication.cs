namespace AwaConnect.Build;

// GitHub reads can lag a successful write. Retry only reads, compare every
// existing asset with the signed bundle, and never replace or overwrite one.
internal sealed class Publication(string tag, string commit, string bundle)
{
    internal Func<string, JsonNode> Read { get; init; } = Maintainer.Api;
    internal Action<string[]> Write { get; init; } = args => Exec("gh", ["release", .. args], Root, seconds: 3600);
    internal Action<int> Delay { get; init; } = seconds => Thread.Sleep(TimeSpan.FromSeconds(seconds));
    internal string Notes { get; init; } = Combine(Root, "docs/releases", tag + ".md");

    private JsonObject Visible(Func<JsonObject?> check, string failure)
    {
        foreach (int seconds in new[] { 0, 1, 2, 4, 8 })
        {
            if (seconds > 0) Delay(seconds);
            if (check() is { } result) return result;
        }
        throw new InvalidDataException(failure);
    }
    private JsonObject? Draft()
    {
        var items = Read("releases?per_page=100").AsArray().Where(r => r.Str("tag_name") == tag).ToArray();
        if (items.Length == 0) return null;
        Require(items.Length == 1, "Expected one draft");
        var draft = items[0]!.AsObject();
        Require((bool)draft["draft"]! && !(bool)draft["prerelease"]! && draft.Str("target_commitish") == commit &&
            draft.Str("body").Replace("\r\n", "\n").Trim() == File.ReadAllText(Notes).Trim(),
            "Draft is not for this build");
        return draft;
    }

    internal static string[] Pending(JsonObject info, string dir)
    {
        var local = Directory.GetFiles(dir).ToDictionary(path => GetFileName(path), path => "sha256:" + ShaFile(path));
        foreach (var item in info["assets"]!.AsArray())
        {
            Require(item.Str("state") == "uploaded" && local.Remove(item.Str("name"), out var hash) &&
                item.Str("digest") == hash, "Unknown or modified release asset");
        }
        return [.. local.Keys.Order(StringComparer.Ordinal).Select(name => Combine(dir, name))];
    }
    internal static IEnumerable<string[]> Batches(IEnumerable<string> paths)
    {
        List<string> batch = [];
        long size = 0;
        foreach (string path in paths)
        {
            long length = new FileInfo(path).Length;
            if (batch.Count > 0 && (batch.Count >= 18 || size + length > 110L << 20))
            {
                yield return [.. batch];
                batch.Clear();
                size = 0;
            }
            batch.Add(path);
            size += length;
        }
        if (batch.Count != 0) yield return [.. batch];
    }

    private JsonObject? Live(long draftId)
    {
        try
        {
            var live = Read("releases/tags/" + tag).AsObject();
            Require((long)live["id"]! == draftId && live.Str("tag_name") == tag && !(bool)live["prerelease"]!,
                "Unexpected published release");
            if ((bool)live["draft"]! || Pending(live, bundle).Length > 0) return null;
            Require(Read("commits/" + tag).Str("sha") == commit, "The published commit differs");
            return (long)Read("releases/latest")["id"]! == draftId ? live : null;
        }
        catch (IOException) { return null; }
    }
    public void Publish(string phase)
    {
        Require(phase is "draft" or "publish", "Unknown release operation");
        Require(!Read("git/matching-refs/tags/" + tag).AsArray().Any(o => o.Str("ref") == "refs/tags/" + tag),
            "A published tag must never be overwritten");
        if (phase == "draft" && Draft() == null)
            Write(["create", tag, "-R", RepoName, "--draft", "--target", commit, "--title", "AwaConnect " + tag, "--notes-file", Notes]);
        var draft = Visible(Draft, "Draft not visible yet. Check Releases before retrying.");
        long draftId = (long)draft["id"]!;
        var missing = Pending(draft, bundle);
        if (phase == "draft" && missing.Length != 0)
        {
            int group = 0;
            foreach (string[] batch in Batches(missing))
            {
                Console.WriteLine($"Uploading group {++group} ({batch.Length} files)");
                Write(["upload", tag, "-R", RepoName, .. batch]);
            }
            Visible(() =>
            {
                var current = Draft();
                if (current == null) return null;
                Require((long)current["id"]! == draftId, "Draft changed during upload");
                return Pending(current, bundle).Length == 0 ? current : null;
            }, "Missing release files");
        }
        else Require(missing.Length == 0, "Missing release files");
        Console.WriteLine("Draft matches signed local files");
        if (phase == "publish")
        {
            Write(["edit", tag, "-R", RepoName, "--draft=false", "--latest"]);
            var live = Visible(() => Live(draftId), "Verify the release on GitHub before taking any further action");
            Console.WriteLine(live.Str("html_url"));
        }
    }
}
