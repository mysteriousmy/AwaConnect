using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AwaConnect.Build.Tests;

// The keys below exist only inside the private temporary directory.
public sealed class ReleaseTests : IDisposable
{
    private const string Target = "desktop-linux-x64", First = "0.1.0", Next = "0.1.1";
    private readonly Scratch dir = new();
    private string State => dir.In("trust");
    private int counter;

    private sealed record Key(string PublicKey, string Secret, string Pin);
    private readonly Key owner, successor;

    private Key CreateKey(string name)
    {
        string pub = dir.In(name + ".pub"), secret = dir.In(name + ".key");
        Run("minisign", ["-G", "-W", "-E", "-p", pub, "-s", secret], input: "", seconds: 15);
        return new(pub, secret, ShaFile(pub));
    }

    public ReleaseTests()
    {
        owner = CreateKey("owner");
        successor = CreateKey("next");
        Command(false, "trust", "--public", owner.PublicKey, "--sha256", owner.Pin, "--minimum", "10",
            "--minimum-version", First, "--state", State, "--channel", "home");
    }

    public void Dispose() => dir.Dispose();

    private string Command(bool reject, params string[] args)
    {
        var info = new ProcessStartInfo(Script)
        {
            WorkingDirectory = dir.Folder,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.ArgumentList.Add("release");
        foreach (string value in args) info.ArgumentList.Add(value);
        info.Environment.Remove("AWA_BUILD_TRACE");
        using var proc = Process.Start(info)!;
        proc.StandardInput.Close();
        var output = proc.StandardOutput.ReadToEndAsync();
        var error = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30000))
        {
            proc.Kill(true);
            throw new TimeoutException("Release command did not finish");
        }
        string message = error.GetAwaiter().GetResult(), result = output.GetAwaiter().GetResult();
        Assert.True(proc.ExitCode == (reject ? 1 : 0), $"Exit {proc.ExitCode}: {message[..Math.Min(160, message.Length)]}");
        if (reject)
        {
            Assert.Contains("Release rejected", message);
            Assert.Empty(result);
        }
        return result.Trim();
    }

    private string Sign(int serial, string version = First, Key? key = null, string channel = "home")
    {
        key ??= owner;
        string source = MakeDir(dir.In("src" + ++counter)), name = Downloads.Name(Target, version);
        string file = Combine(source, name), bundle = dir.In("signed" + counter);
        File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(8192));
        Command(false, "sign", "--out", bundle, "--public", key.PublicKey, "--secret", key.Secret,
            "--version", version, "--serial", serial.ToString(), "--channel", channel, file);
        return Combine(bundle, name);
    }

    private string Verify(string package, string version = First, bool reject = false, string target = Target, string? rollback = null)
    {
        string trust = Combine(State, "trust.json");
        byte[] previous = File.ReadAllBytes(trust);
        var old = Directory.GetFileSystemEntries(State).Order().ToArray();
        string[] extra = rollback == null ? [] : ["--rollback-from", rollback];
        string path = Command(reject, ["verify", "--state", State, "--bundle", Parent(package),
            "--target", target, "--version", version, ..extra]);
        if (reject)
        {
            Assert.Equal(previous, File.ReadAllBytes(trust));
            Assert.Equal(old, Directory.GetFileSystemEntries(State).Order());
            return path;
        }
        Assert.Equal(State, Parent(path));
        Assert.Equal(File.ReadAllBytes(package), File.ReadAllBytes(path));
        if (OperatingSystem.IsLinux()) Assert.Equal(0, (int)File.GetUnixFileMode(path) & 0x3f);
        return path;
    }

    [Fact]
    public void VerifiedCopyIsImmutableFromTheDownloadFolder()
    {
        string file = Sign(10), verified = Verify(file);
        Assert.Equal(verified, Verify(file));
        var previous = File.ReadAllBytes(verified);
        File.WriteAllText(file, "changed");
        Assert.Equal(previous, File.ReadAllBytes(verified));
        Verify(file, reject: true);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void RequiresBothFilesAndBothSignatures(bool manifest, bool signature)
    {
        string package = Sign(10);
        string path = manifest ? Combine(Parent(package), Release.Manifest) : package;
        if (signature) path = Release.Signature(path);
        var data = File.ReadAllBytes(path);
        data[data.Length / 2] ^= 1;
        File.WriteAllBytes(path, data);
        Verify(package, reject: true);
    }

    [Fact]
    public void RejectsUnknownKeyChannelPlatformVersionOrSerial()
    {
        Verify(Sign(10, key: successor), reject: true);
        Verify(Sign(10, channel: "other"), reject: true);
        Verify(Sign(9), reject: true);
        string package = Sign(10);
        Verify(package, target: "desktop-linux-arm64", reject: true);
        Verify(package, Next, reject: true);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("unbounded")]
    [InlineData("duplicate")]
    [InlineData("boolean")]
    [InlineData("unknown")]
    [InlineData("unsafe_target")]
    [InlineData("large")]
    [InlineData("product")]
    public void InvalidMetadataIsRejectedEvenWithAnAuthenticSignature(string kind)
    {
        string package = Sign(10), file = Combine(Parent(package), Release.Manifest);
        var doc = ReadJson(file).AsObject();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        switch (kind)
        {
            case "expired": doc["issued"] = now - 200; doc["expires"] = now - 1; break;
            case "future": doc["issued"] = now + 300; break;
            case "unbounded": doc["expires"] = now + 100 * 86400; break;
            case "boolean": doc["serial"] = true; break;
            case "unknown": doc["exec"] = "ignore"; break;
            case "unsafe_target": doc["files"]!["../program"] = doc["files"]![Target]!.DeepClone(); break;
            case "large": doc["files"]![Target]!["size"] = 4L << 30; break;
            case "product": doc["product"] = "AnotherProduct"; break;
            case "duplicate": break;
            default: throw new ArgumentException(nameof(kind));
        }
        string raw = doc.ToJsonString();
        File.WriteAllText(file, kind == "duplicate" ? raw.Insert(1, "\"serial\":10,") : raw);
        Run("minisign", ["-S", "-s", owner.Secret, "-m", file, "-x", Release.Signature(file)]);
        Release.VerifySignature(file, owner.PublicKey);
        Verify(package, reject: true);
    }

    [Fact]
    public void RotationPreservesVersionFloorAndRequiresExplicitDowngrade()
    {
        string first = Sign(10);
        Verify(first);
        Verify(Sign(10), reject: true);
        Verify(Sign(11, Next), Next);
        Verify(first, reject: true);
        void Rotate(string pin, string minimum, bool reject) =>
            Command(reject, "rotate", "--state", State, "--public", successor.PublicKey, "--minimum-version", First,
                "--sha256", pin, "--minimum", minimum, "--current-sha256", owner.Pin);
        Rotate(successor.Pin, "11", true);
        Rotate(owner.Pin, "12", true);
        Rotate(successor.Pin, "12", false);
        Verify(Sign(12, Next), Next, reject: true);
        string replacement = Sign(12, key: successor);
        Verify(replacement, reject: true);
        Verify(replacement, reject: true, rollback: First);
        Verify(replacement, rollback: Next);
        Verify(Sign(13, "0.0.9", successor), "0.0.9", reject: true, rollback: First);
        Verify(Sign(14, Next, successor), Next);
    }

    [Fact]
    public void RejectsLinksOrAnExposedTrustDirectory()
    {
        string package = Sign(10), saved = package + ".old";
        File.Move(package, saved);
        File.CreateSymbolicLink(package, saved);
        Verify(package, reject: true);
        File.Delete(package);
        Run("ln", [saved, package]);
        Verify(package, reject: true);
        File.Delete(saved);
        Mode(State, Executable);
        Verify(package, reject: true);
        Mode(State, (UnixFileMode)0x1c0);
        Verify(package);
    }

    [Fact]
    public void PublishedWalkthroughOnlyUsesTheVerifiedCopy()
    {
        string doc = File.ReadAllText(Combine(Root, "docs/release.md"));
        string[] Snippets(string marker)
        {
            string text = doc.Split($"<!-- begin-verified-{marker} -->")[1].Split($"<!-- end-verified-{marker} -->")[0];
            return [.. Regex.Matches(text, @"^```bash\n(.+?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)
                .Select(m => m.Groups[1].Value)];
        }
        string sign = Assert.Single(Snippets("sign"));
        var verify = Snippets("release");
        Assert.Equal(2, verify.Length);
        string home = MakeDir(dir.In("home")), bundle = dir.In("signed");
        string wrapper = EnsureParent(Combine(home, "scripts/awa"));
        File.WriteAllText(wrapper, "#!/bin/sh\nexec \"$VERIFIED_TOOL\" \"$@\"\n");
        Mode(wrapper, Executable);
        string name = Downloads.Name(Target);
        byte[] data = RandomNumberGenerator.GetBytes(513);
        File.WriteAllBytes(EnsureParent(Combine(home, "artifacts/packages", name)), data);
        string result = Run("bash", ["-eu"], home, new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["VERIFIED_TOOL"] = Script,
            ["RELEASE_PUBLIC"] = owner.PublicKey,
            ["RELEASE_SECRET"] = owner.Secret,
            ["SIGNED_OUT"] = bundle,
            ["RELEASE_BUNDLE"] = bundle,
            ["RELEASE_PIN"] = owner.Pin,
            ["BASH_ENV"] = null
        }, input: sign + "\n" + string.Join("\n", verify), seconds: 40);
        string actual = result.TrimEnd().Split('\n')[^1];
        Assert.Equal(Combine(home, ".local/state/awaconnect-release/home/10-" + name), actual);
        File.WriteAllText(Combine(bundle, name), "changed");
        Assert.Equal(data, File.ReadAllBytes(actual));
    }
}
