global using System.Diagnostics;
global using System.Diagnostics.CodeAnalysis;
global using System.Globalization;
global using System.IO.Compression;
global using System.Security.Cryptography;
global using System.Text;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Text.RegularExpressions;
global using static AwaConnect.Build.BuildIO;
global using static System.IO.Path;
using System.Runtime.CompilerServices;

namespace AwaConnect.Build;

internal static class BuildIO
{
    public static readonly string Root = GetFullPath(Env("AWA_SOURCE_ROOT") ?? Directory.GetCurrentDirectory());
    public static string Scripts => Combine(Root, "scripts");
    public static string Artifacts => Combine(Root, "artifacts");
    public static string Vendor => Combine(Artifacts, "vendor");
    public static string XmlValue(string path, string name) =>
        System.Xml.Linq.XDocument.Load(path).Descendants(name).First().Value;
    public static readonly string VersionName = XmlValue(Combine(Root, "Directory.Build.props"), "Version");
    public static string Product => $"AwaConnect-{VersionName}";
    public const string RepoName = "mysteriousmy/AwaConnect";
    public const string Repository = "https://github.com/" + RepoName;
    public static readonly string[] AndroidRids = ["android-x64", "android-arm64"];
    public static string? Env(string key) => Environment.GetEnvironmentVariable(key);
    public static readonly string[] DesktopRids = ["linux-x64", "linux-arm64", "win-x64", "win-arm64", "osx-x64", "osx-arm64"];
    public static readonly UTF8Encoding Utf8 = new(false, true);
    public const UnixFileMode Public = (UnixFileMode)0x1a4, Executable = (UnixFileMode)0x1ed, Private = (UnixFileMode)0x180;
    public static void Require([DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
    public static string Sha(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static string ShaFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
    public static string Parent(string path) => GetDirectoryName(GetFullPath(path)) ?? throw new IOException("Expected a child path");
    public static string MakeDir(string path) => Directory.CreateDirectory(path).FullName;
    public static string EnsureParent(string file)
    {
        Directory.CreateDirectory(Parent(file));
        return file;
    }
    public static bool Linked(string path) => new FileInfo(path).LinkTarget is not null;
    public static void Mode(string path, UnixFileMode permissions)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, permissions);
    }
    public static void Regular(string path)
    {
        Require(File.Exists(path) && !Linked(path), $"Expected a regular file at {path}");
        if (OperatingSystem.IsLinux()) LocalFiles.RegularFile(path, single: true);
    }
    public static IEnumerable<string> Tree(string root)
    {
        Require(Directory.Exists(root) && !Linked(root), $"Unexpected directory at {root}");
        foreach (string path in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            Require(!Linked(path), $"Unexpected symbolic link at {path}");
            if (Directory.Exists(path))
            {
                foreach (var item in Tree(path)) yield return item;
            }
            else yield return path;
        }
    }
    public static void CopyTree(string root, string output)
    {
        Directory.CreateDirectory(output);
        foreach (string path in Tree(root))
            File.Copy(path, EnsureParent(Combine(output, GetRelativePath(root, path))));
    }
    public static void Atomic(string path, ReadOnlySpan<byte> bytes, UnixFileMode mode = Public)
    {
        using var temp = new Scratch(MakeDir(Parent(path)));
        var file = temp.In("file");
        File.WriteAllBytes(file, bytes);
        Mode(file, mode);
        File.Move(file, path, true);
    }
    public static JsonNode ReadJson(string path) =>
        JsonNode.Parse(File.ReadAllBytes(path)) ?? throw new InvalidDataException($"Missing JSON value in {path}");
    public static string Str(this JsonNode? node, string key) =>
        node?[key]?.GetValue<string>() ?? throw new InvalidDataException($"Missing {key}");

    // No shell interpolation. Pipes are drained concurrently, including when
    // feeding a child on stdin. Never print argv or stdin on failure.
    public static string Run(string command, IEnumerable<string> args, string? cwd = null,
        IReadOnlyDictionary<string, string?>? env = null, string? input = null, int seconds = 600,
        bool echo = false, bool allowFail = false, Stream? output = null)
    {
        var info = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            WorkingDirectory = cwd ?? Directory.GetCurrentDirectory(),
            RedirectStandardOutput = !echo || output is not null,
            RedirectStandardError = !echo,
            RedirectStandardInput = input != null
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        if (env != null)
            foreach (var (key, value) in env)
                if (value is null) info.Environment.Remove(key);
                else info.Environment[key] = value;
        using var child = Process.Start(info) ?? throw new IOException($"Cannot start {command}");
        var stdout = echo || output != null ? null : child.StandardOutput.ReadToEndAsync();
        var stderr = echo ? null : child.StandardError.ReadToEndAsync();
        var binary = output != null ? child.StandardOutput.BaseStream.CopyToAsync(output) : null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            if (input != null)
            {
                using var writer = child.StandardInput;
                writer.WriteAsync(input.AsMemory(), timeout.Token).GetAwaiter().GetResult();
            }
            child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            binary?.GetAwaiter().GetResult();
            var error = stderr?.GetAwaiter().GetResult();
            var text = stdout?.GetAwaiter().GetResult() ?? "";
            if (!allowFail && child.ExitCode != 0)
                throw new IOException($"{GetFileName(command)} exited with {child.ExitCode}. {error?.Trim()}");
            return text;
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }
    public static byte[] Capture(string command, IEnumerable<string> args, string? cwd = null)
    {
        using var buffer = new MemoryStream();
        Run(command, args, cwd, output: buffer);
        return buffer.ToArray();
    }
    public static void Exec(string command, IEnumerable<string> args, string? cwd = null,
        IReadOnlyDictionary<string, string?>? env = null, int seconds = 1800) =>
        Run(command, args, cwd, env, seconds: seconds, echo: true);

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    public static void Fetch(string url, string path, string digest, bool fetch, long limit = 1L << 30, HttpClient? client = null)
    {
        if (!File.Exists(path) && fetch)
        {
            Require(new Uri(url).Scheme == "https", "Only HTTPS downloads are supported");
            using var temp = new Scratch(MakeDir(Parent(path)));
            var tmp = temp.In("download");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("AwaConnect-Build/1");
            using var response = (client ?? Http).Send(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            Require(response.RequestMessage?.RequestUri?.Scheme == "https", "Invalid redirect");
            using var input = response.Content.ReadAsStream();
            using (var output = File.Create(tmp))
            {
                byte[] buffer = new byte[65536];
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    Require(output.Position + count <= limit, $"Oversized {GetFileName(path)}");
                    output.Write(buffer, 0, count);
                }
            }
            Require(ShaFile(tmp) == digest, $"Archive checksum mismatch for {path}");
            File.Move(tmp, path, true);
        }
        Require(!Linked(path) && ShaFile(path) == digest, $"Archive checksum mismatch for {path}");
    }
    public static byte[] Bytes(this ZipArchiveEntry item)
    {
        using var input = item.Open();
        using var memory = new MemoryStream();
        input.CopyTo(memory);
        return memory.ToArray();
    }
    public static ZipArchiveEntry Entry(this ZipArchive zip, string path) =>
        zip.GetEntry(path) ?? throw new InvalidDataException($"Missing ZIP entry {path}");
}

internal sealed class Scratch : IDisposable
{
    public string Folder { get; }
    public Scratch(string? parent = null)
    {
        if (parent == null) Folder = Directory.CreateTempSubdirectory("awaconnect-").FullName;
        else
        {
            Folder = Combine(parent, ".awa-" + Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Folder);
            else Directory.CreateDirectory(Folder, (UnixFileMode)0x1c0);
        }
    }
    public string In(string name) => Combine(Folder, name);
    public void Dispose() { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); }
}

internal sealed class Arguments(IEnumerable<string> args)
{
    readonly List<string> values = [.. args];
    public bool Flag(string key) => values.Remove(key);
    public string? Option(string key)
    {
        int index = values.IndexOf(key);
        if (index < 0) return null;
        Require(index + 1 < values.Count, $"Missing value for {key}");
        string result = values[index + 1];
        values.RemoveRange(index, 2);
        return result;
    }
    public string Need(string key) => Option(key) ?? throw new ArgumentException($"Expected {key}");
    public string[] Rest(int min, int? max = null)
    {
        Require(values.Count >= min && (max == null || values.Count <= max) &&
            !values.Any(v => v.StartsWith("--", StringComparison.Ordinal)), "Invalid arguments");
        return [.. values];
    }
    public string[] Exactly(int n) => Rest(n, n);
}
