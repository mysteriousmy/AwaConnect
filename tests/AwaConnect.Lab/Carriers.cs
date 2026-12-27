namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Carriers(Options args)
    {
        bool quic = args.Flag("--quic");
        List<(string, string)> pairs = [("tcp", "tcp"), ("wss", "h2"), ("h2", "wss"), ("auto", "auto")];
        if (quic) pairs.AddRange([("quic", "quic"), ("quic", "h2")]);
        using var center = new Cluster(serveArgs: quic ? ["--quic-port", Port().ToString()] : []);
        using var echo = new Echo();
        var (a, b) = center.Pair();
        var (_, _, dest) = echo.Link(a, b, "relay");
        foreach (var (left, right) in pairs)
        {
            a.Call("paths", new { carrier = left });
            b.Call("paths", new { carrier = right });
            using var stream = Tcp(dest, "relay");
            stream.RoundTrip(RandomBytes(300000));
            foreach (var (node, expected) in new[] { (a, left), (b, right) })
            {
                string actual = expected == "auto" ? (quic ? "quic" : "h2") : expected;
                Check(node.Sessions.Any(s => s.S("path") == "relay" && s.S("carrier") == actual));
            }
            stream.Shutdown(SocketShutdown.Send);
            Check(stream.ReadBytes(1).Length == 0);
            Console.WriteLine($"Authenticated relay {left} + {right} passed");
        }
    }

    // Only run the marked tour from a trusted checkout, in an isolated loopback lab.
    private static void Quickstart(Options options)
    {
        Check(Euid() != 0, "Run the tour as an ordinary Linux user");
        string doc = Read(Combine(Root, "docs/quickstart.md"));
        string body = doc.Split("<!-- begin-verified-tour -->")[1].Split("<!-- end-verified-tour -->")[0];
        var blocks = Regex.Matches(body, @"^```bash\n(.+?)^```$", RegexOptions.Multiline | RegexOptions.Singleline);
        Check(blocks.Count == 3);
        var before = Run("ip", "-o", "link");
        string script = string.Join("\n", blocks.Select(m => m.Groups[1].Value));
        var proc = Command(["unshare", "--user", "--map-root-user", "--net", "--pid", "--fork",
            "--kill-child", "--mount-proc", "bash", "-ec", "ip link set lo up; exec bash -s"],
            script, timeout: 90, cwd: Root);
        Check(before == Run("ip", "-o", "link"));
        var lines = proc.Value.Split('\n');
        Check(lines.Count(s => s == "AwaConnect OK") == 2);
        Check(lines.Count(s => s == "approved") == 2 && lines.Count(s => s == "revoked") == 1);
        Check(lines[^1].Replace(" ", "").Contains("\"state\":\"revoked\""));
        Console.WriteLine("Passed two approvals, fixed port, HTTP echo over auto + relay, disable and revoke");
    }
}
