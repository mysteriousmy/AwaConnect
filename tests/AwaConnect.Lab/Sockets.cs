namespace AwaConnect.Lab;

internal static partial class Lab
{
    internal static string Address(string host, int port) => new IPEndPoint(IPAddress.Parse(host), port).ToString();
    internal static int Port(string host = Host)
    {
        IPAddress ip = IPAddress.Parse(host);
        for (int attempt = 0; ; attempt++)
        {
            using var tcp = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var udp = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            tcp.Bind(new IPEndPoint(ip, 0));
            try
            {
                udp.Bind(tcp.LocalEndPoint!);
                return ((IPEndPoint)tcp.LocalEndPoint!).Port;
            }
            catch (SocketException e) when (attempt < 15 && e.SocketErrorCode == SocketError.AddressAlreadyInUse) { }
        }
    }

    internal static Socket Connect(string address, double timeout = 10, bool udp = false)
    {
        var ep = IPEndPoint.Parse(address);
        var sock = new Socket(ep.AddressFamily, udp ? SocketType.Dgram : SocketType.Stream,
            udp ? ProtocolType.Udp : ProtocolType.Tcp);
        try
        {
            sock.Timeout(timeout);
            using var token = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
            try { sock.ConnectAsync(ep, token.Token).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { throw new SocketException((int)SocketError.TimedOut); }
            return sock;
        }
        catch { sock.Dispose(); throw; }
    }

    internal static Socket Udp(string dest, double timeout = 5) => Connect(dest, timeout, true);
    internal static Socket Tcp(string dest, string data = "ping") => Tcp(dest, Encoding.UTF8.GetBytes(data));
    internal static Socket Tcp(string dest, byte[] data)
    {
        var stream = Connect(dest);
        try { stream.RoundTrip(data); return stream; }
        catch { stream.Dispose(); throw; }
    }

    internal static bool Rejected(string dest) => Rejected(dest, 4);
    internal static bool Rejected(string dest, double timeout)
    {
        try
        {
            using var sock = Connect(dest, 3);
            sock.SendAll("request"u8);
            return sock.Closed(timeout);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset
            or SocketError.ConnectionAborted or SocketError.Shutdown)
        { return true; }
    }
}

internal static class SocketOperations
{
    internal static void Timeout(this Socket s, double seconds)
    {
        s.SendTimeout = s.ReceiveTimeout = (int)Math.Ceiling(seconds * 1000);
    }
    internal static void SendAll(this Socket s, ReadOnlySpan<byte> data)
    {
        if (s.SocketType == SocketType.Dgram && data.IsEmpty)
        {
            Check(s.Send(data) == 0);
            return;
        }
        while (!data.IsEmpty)
        {
            int count = s.Send(data);
            Check(count > 0 && (s.SocketType != SocketType.Dgram || count == data.Length), "Short send");
            data = data[count..];
        }
    }
    internal static byte[] ReadBytes(this Socket s, int max = 65535)
    {
        byte[] data = new byte[max];
        return data[..s.Receive(data)];
    }
    internal static byte[] Exact(this Socket s, int size)
    {
        byte[] data = new byte[size];
        int pos = 0;
        while (pos < size)
        {
            int n = s.Receive(data.AsSpan(pos, Math.Min(256 * 1024, size - pos)));
            if (n == 0) throw new EndOfStreamException();
            pos += n;
        }
        return data;
    }
    internal static void RoundTrip(this Socket s, ReadOnlySpan<byte> data)
    {
        s.SendAll(data);
        var got = s.SocketType == SocketType.Dgram ? s.ReadBytes() : s.Exact(data.Length);
        Check(data.SequenceEqual(got), "Echo mismatch");
    }
    internal static bool Closed(this Socket s, double timeout = 4)
    {
        s.Timeout(timeout);
        try { return s.Receive(stackalloc byte[1]) == 0; }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset
            or SocketError.Shutdown)
        { return true; }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { return false; }
    }
}

// Bind synchronously on the calling thread so execution inside a network
// namespace never binds the echo listener on the parent network by accident.
internal sealed class Echo : IDisposable
{
    private readonly Socket listener;
    private readonly Func<byte[], byte[]>? response;
    private readonly byte[]? trailer;
    private readonly int chunk;
    private readonly double pause;
    private readonly Thread worker;
    private readonly HashSet<Socket> clients = [];
    private long count, hits;
    private volatile bool stopped;
    internal long Hits => Interlocked.Read(ref hits);
    internal long Count => Interlocked.Read(ref count);
    internal string Protocol { get; }
    internal string Address { get; }

    internal Echo(string protocol = "tcp", string host = Host, byte[]? trailer = null, int chunk = 65536,
        double pause = 0, Func<byte[], byte[]>? response = null, int port = 0)
    {
        Check(protocol is "tcp" or "udp");
        Protocol = protocol;
        this.trailer = trailer;
        this.response = response;
        this.chunk = chunk;
        this.pause = pause;
        var ip = IPAddress.Parse(host);
        listener = protocol == "udp" ? new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
            : new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(ip, port));
        if (protocol == "tcp") listener.Listen(128);
        Address = listener.LocalEndPoint!.ToString()!;
        worker = new Thread(Serve) { IsBackground = true };
        worker.Start();
    }

    private void Reply(Socket client)
    {
        try
        {
            Interlocked.Increment(ref hits);
            client.NoDelay = true;
            byte[] buffer = new byte[chunk];
            int length;
            while ((length = client.Receive(buffer)) > 0)
            {
                if (pause > 0) Pause(pause);
                Interlocked.Add(ref count, length);
                if (response == null) client.SendAll(buffer.AsSpan(0, length));
                else client.SendAll(response(buffer[..length]));
            }
            if (trailer != null) client.SendAll(trailer);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        finally
        {
            client.Dispose();
            lock (clients) clients.Remove(client);
        }
    }

    private void Serve()
    {
        try
        {
            EndPoint peer = listener.LocalEndPoint!;
            byte[] buffer = new byte[65535];
            while (!stopped)
            {
                if (Protocol == "tcp")
                {
                    var client = listener.Accept();
                    lock (clients) clients.Add(client);
                    ThreadPool.QueueUserWorkItem(_ => Reply(client));
                    continue;
                }
                int size = listener.ReceiveFrom(buffer, ref peer);
                Interlocked.Increment(ref hits);
                Interlocked.Add(ref count, size);
                if (response == null) listener.SendTo(buffer.AsSpan(0, size), peer);
                else listener.SendTo(response(buffer[..size]), peer);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    internal JsonNode Publish(Agent b, Agent a, string name = "内网服务", long expires = 0) =>
        Publish(b, [a], name, expires);
    internal JsonNode Publish(Agent b, Agent[] allowed, string name = "内网服务", long expires = 0) =>
        b.Call("publish", new { name, protocol = Protocol, target = Address, allow = allowed.Select(n => n.Id), expires });
    internal (JsonNode Service, JsonNode Route, string Dest) Link(Agent a, Agent b, string mode = "auto",
        string listen = "127.0.0.1:0")
    {
        var service = Publish(b, a);
        var local = a.Call("attach", new { code = service["code"], listen, mode });
        return (service, local, local.S("bound"));
    }

    public void Dispose()
    {
        stopped = true;
        listener.Dispose();
        Check(worker.Join(2500), "Echo server did not stop");
        lock (clients)
            foreach (var s in clients) s.Dispose();
    }
}
