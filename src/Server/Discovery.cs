using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AwaConnect.Server;

// Single-attribute RFC 8489 binding. Only transaction IDs issued over mTLS are served.
internal sealed class Discovery(Registry registry, Broker broker) : BackgroundService
{
    private UdpClient? listener;

    // Bind before ApplicationStarted so the firewall view only lists ports
    // the center actually acquired. A bind error fails startup synchronously.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = registry.Config;
        if (settings.StunPort == 0) return base.StartAsync(cancellationToken);
        var bind = IPAddress.Parse(settings.Listen);
        var udp = listener = new UdpClient(bind.AddressFamily);
        // Only the explicit IPv6 wildcard requests both families, matching
        // Kestrel's TCP listener. A specific bind never widens its scope.
        if (bind.Equals(IPAddress.IPv6Any) && Socket.OSSupportsIPv4)
            udp.Client.DualMode = true;
        udp.Client.Bind(new IPEndPoint(bind, settings.StunPort));
        return base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        base.Dispose();
        listener?.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (listener is not { } udp) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var request = await udp.ReceiveAsync(stoppingToken);
            var data = request.Buffer;
            if (data.Length != 20 || BinaryPrimitives.ReadUInt32BigEndian(data) != 0x00010000 ||
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)) != 0x2112A442) continue;
            var key = Convert.ToHexStringLower(data.AsSpan(8));
            var remote = request.RemoteEndPoint;
            var observed = remote.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(remote.Address.MapToIPv4(),remote.Port) : remote;
            if (!broker.Observe(key, observed)) continue;
            try { await udp.SendAsync(Binding(data, observed), remote, stoppingToken); }
            catch (SocketException) { /* UDP errors do not affect established data paths. */ }
        }
    }

    internal static byte[] Binding(byte[] request, IPEndPoint remote)
    {
        var ip = remote.Address.GetAddressBytes();
        byte[] result = new byte[28 + ip.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result, 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)(8 + ip.Length));
        request.AsSpan(4, 16).CopyTo(result.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(20), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(22), (ushort)(4 + ip.Length));
        result[25] = (byte)(ip.Length == 4 ? 1 : 2);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(26), (ushort)(remote.Port ^ 0x2112));
        for (int i = 0; i < ip.Length; i++) result[28 + i] = (byte)(ip[i] ^ request[4 + i]);
        return result;
    }
}
