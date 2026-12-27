using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

if (RuntimeFeature.IsDynamicCodeSupported || args.Length != 1) return 2;
ushort port = ushort.Parse(args[0]);
var peer = new IPEndPoint(IPAddress.Parse("10.0.2.15"), port);
using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
socket.Bind(new IPEndPoint(IPAddress.Parse("10.0.2.1"), 0));
var previous = socket.LocalEndPoint!;
socket.ReceiveTimeout = 250;
Console.WriteLine($"HOST_AOT {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} {previous} -> {peer}");
Span<byte> payload = stackalloc byte[64];
for (int n = 0; n < 80; n++)
{
    socket.SendTo("preflight"u8, SocketFlags.None, peer);
    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
    try
    {
        int count = socket.ReceiveFrom(payload, SocketFlags.None, ref from);
        if (!from.Equals(peer) || !payload[..count].SequenceEqual("confirmed"u8)) continue;
        int result = Native.Run(socket.SafeHandle, BinaryPrimitives.ReadUInt32BigEndian(peer.Address.GetAddressBytes()), port, 2);
        if (!previous.Equals(socket.LocalEndPoint)) return 3;
        Console.WriteLine($"HOST_RESULT={result}");
        return result;
    }
    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionRefused) { }
}
return 4;

internal static partial class Native
{
    [LibraryImport("qcheck", EntryPoint = "awa_peer")]
    internal static partial int Run(SafeSocketHandle socket, uint ip, ushort port, uint role);
}
