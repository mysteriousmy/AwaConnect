using System.IO.Compression;

namespace AwaConnect.Lab;

// Send exact path bytes. Some cases deliberately pause in the middle of a body
// so the agent's decision before and after logout can be checked separately.
internal sealed class Browser
{
    internal sealed record Response(int Status, Dictionary<string, string> Headers, byte[] Body)
    {
        internal string Text => Encoding.UTF8.GetString(Body);
        internal JsonNode Json => Parse(Text);
    }
    internal readonly string Web;
    internal readonly string Address;
    internal readonly int Listen = Port();
    internal readonly Agent Node;
    internal readonly JsonNode Ipc;
    internal string? Token, Csrf;
    internal Browser(Scope scope)
    {
        var temp = scope.Own(new Temp());
        Web = MakeDir(temp.In("wwwroot"));
        File.WriteAllText(Combine(Web, "index.html"), "AwAUI Web");
        using (var gzip = new GZipStream(File.Create(Combine(Web, "index.html.gz")), CompressionMode.Compress))
            gzip.Write("AwAUI Web"u8);
        File.WriteAllText(Combine(Web, "profile.json"), "private");
        Address = $"{Host}:{Listen}";
        Node = scope.Own(new Agent(temp.In("profile"), Native, "--web", Listen.ToString(), "--web-root", Web));
        Node.Init("本机");
        Node.Start();
        Ipc = Node.Ipc;
    }

    internal Socket Open(bool ipc = false)
    {
        if (!ipc) return Connect(Address, 5);
        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            sock.Timeout(5);
            sock.Connect(new UnixDomainSocketEndPoint(Node.FileAt("control.sock")));
            return sock;
        }
        catch { sock.Dispose(); throw; }
    }

    internal byte[] Head(int size, string path = "/v1/api", bool get = false, bool ipc = false,
        params (string Key, string? Value)[] replace)
    {
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Host"] = ipc ? "localhost" : Address,
            ["Origin"] = "http://" + Address,
            ["Connection"] = "close",
            ["Content-Type"] = "application/json",
            ["X-Awa-Request"] = "1",
            ["Authorization"] = Token,
            ["X-Awa-Csrf"] = Csrf,
            ["Content-Length"] = get ? null : size.ToString()
        };
        foreach (var (k, v) in replace) headers[k] = v;
        var text = new StringBuilder(get ? "GET " : "POST ").Append(path).Append(" HTTP/1.1\r\n");
        foreach (var (key, value) in headers)
            if (value != null) text.Append(key).Append(": ").Append(value).Append("\r\n");
        return Encoding.ASCII.GetBytes(text.Append("\r\n").ToString());
    }

    internal static Response Reply(Socket socket)
    {
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = socket.Receive(buffer);
            if (read == 0) break;
            memory.Write(buffer, 0, read);
            Check(memory.Length <= 1048576);
        }
        byte[] all = memory.ToArray();
        int separator = all.AsSpan().IndexOf("\r\n\r\n"u8);
        Check(separator >= 12, "Expected complete HTTP headers");
        var lines = Encoding.ASCII.GetString(all, 0, separator).Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var pair = line.Split(':', 2);
            headers[pair[0]] = pair[1].Trim();
        }
        byte[] body = all[(separator + 4)..];
        if (headers.TryGetValue("Content-Length", out var length)) Check(int.Parse(length) == body.Length);
        return new(int.Parse(lines[0].Split(' ')[1]), headers, body);
    }

    internal Response Request(string path = "/v1/api", object? data = null, bool get = false, bool ipc = false,
        params (string Key, string? Value)[] replace)
    {
        using var socket = Open(ipc);
        byte[] body = get ? [] : JsonSerializer.SerializeToUtf8Bytes(data ?? new { op = "status" });
        socket.SendAll([.. Head(body.Length, path, get, ipc, replace), .. body]);
        return Reply(socket);
    }
    internal int Post(object data) => Request(data: data).Status;
    internal Response Redeem(string code) => Request("/v1/login", new { code });
    internal string Login()
    {
        string code = Node.Call("webCode").S("code");
        var reply = Redeem(code);
        Check(reply.Status == 200 && reply.Headers["Cache-Control"] == "no-store");
        var auth = reply.Json.At("data");
        Token = "Bearer " + auth.S("token");
        Csrf = auth.S("csrf");
        return code;
    }
}
