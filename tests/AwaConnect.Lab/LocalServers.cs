namespace AwaConnect.Lab;

internal static partial class Lab
{
    // The quickstart serves only a constant from memory and accepts requests
    // over loopback. It cannot expose a working directory or an identity.
    private static void DemoHttp(Options options)
    {
        int port = options.Int("--port", 18081);
        options.End();
        Check(port is >= 1024 and <= 65535);
        using var scope = new Scope();
        var stop = StopSignals(scope);
        using var server = Bound(port: port, listen: true);
        while (!stop.IsCancellationRequested)
        {
            if (!server.Poll(100000, SelectMode.SelectRead)) continue;
            using var client = server.Accept();
            client.Timeout(2);
            try
            {
                using var stream = new NetworkStream(client);
                byte[] data = new byte[4096];
                int length = 0;
                while (length < data.Length)
                {
                    int n = stream.Read(data.AsSpan(length));
                    if (n == 0) break;
                    length += n;
                    if (data.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) continue;
                    if (data.AsSpan(0, length).StartsWith("GET / HTTP/1."u8))
                        client.SendAll("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 14\r\nConnection: close\r\n\r\nAwaConnect OK\n"u8);
                    else client.SendAll("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
                    break;
                }
            }
            catch (Exception e) when (e is IOException or SocketException) { }
        }
    }

    private static void DatabaseReady(Options options)
    {
        int port = int.Parse(options.Next());
        string driver = options.Next();
        options.End();
        Check(port is >= 1024 and <= 65535 && driver is "PostgreSQL" or "MariaDB" or "MySQL");
        for (int i = 0; i < 120; i++)
        {
            try
            {
                using var sock = Connect(Address(Host, port), 1);
                if (driver == "PostgreSQL") sock.SendAll(Convert.FromHexString("0000000804d2162f"));
                if (sock.ReadBytes(1).Length == 1) return;
            }
            catch (SocketException) { }
            Pause(.5);
        }
        throw new LabError("Timed out waiting for disposable " + driver);
    }
}
