namespace AwaConnect.Build;

// Publish standalone Docker and Compose entry points beside the signed catalog.
// BuildKit downloads only the requested architecture and checks the archive
// against the same digest as the offline installer before unpacking it.
internal static class DockerDownloads
{
    internal static void Generate(string site, JsonObject files)
    {
        string dir = MakeDir(Combine(site, "docker"));
        string Template(string file) =>
            File.ReadAllText(Combine(Scripts, "deploy", "compose", file), Utf8).ReplaceLineEndings("\n");
        void Save(string file, string body) => File.WriteAllText(Combine(dir, file), body, Utf8);
        string Hash(string arch)
        {
            string digest = files["server-linux-" + arch].Str("sha256");
            Require(Regex.IsMatch(digest, @"\A[a-f0-9]{64}\z"), "Invalid Linux center digest");
            return digest;
        }

        string download = $"{Repository}/releases/download/v{VersionName}/";
        var docker = new StringBuilder("ARG TARGETARCH\n");
        foreach (string arch in new[] { "x64", "arm64" })
        {
            string image = arch == "x64" ? "amd64" : arch;
            string name = Downloads.Name("server-linux-" + arch);
            docker.Append($"FROM scratch AS payload-{image}\n")
                .Append($"ADD --unpack=true --checksum=sha256:{Hash(arch)} {download}{name} /download/\n");
        }
        const string copy = "COPY --chmod=0555 server/awaconnect-server";
        const string build = "    build: .\n";
        string local = Template("Dockerfile");
        string compose = Template("compose.yaml");
        Require(local.Split(copy).Length == 2 && compose.Split(build).Length == 2 &&
            compose.Contains($"awaconnect-server:{VersionName}}}"), "Review Docker release templates");
        docker.Append("FROM payload-${TARGETARCH} AS payload\n")
            .Append(local[local.IndexOf("FROM scratch AS empty", StringComparison.Ordinal)..].Replace(copy,
                "COPY --from=payload --chmod=0555 /download/AwaConnect-*/server/awaconnect-server"));
        string remote = docker.ToString();
        Save("Dockerfile", remote);
        // Compose must pass the BuildKit architecture variable through unchanged.
        string inline = string.Join("\n", remote.TrimEnd().Split('\n').Select(line => "        " + line.Replace("$", "$$")));
        Save("compose.yaml", compose.Replace(build, $"    build:\n      dockerfile_inline: |\n{inline}\n"));
        foreach (string file in new[] { "example.env", "quic.yaml", "no-quic.yaml", "stun-alt.yaml", "admin.yaml", "headless.yaml", "no-stun.yaml", "secrets.yaml" })
            Save(file, Template(file));
        Save("install.sh", Template("install.sh.in").Replace("@REPOSITORY@", Repository)
            .Replace("@VERSION@", VersionName).Replace("@X64@", Hash("x64")).Replace("@ARM64@", Hash("arm64")));
    }
}
