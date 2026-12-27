using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

if (args.Length != 1 || args[0] is not ("1" or "2") || RuntimeFeature.IsDynamicCodeSupported)
    return 2;
uint role = uint.Parse(args[0]);
using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
sock.Bind(new IPEndPoint(IPAddress.Parse($"10.{role}.0.2"), 41000 + (int)role));
var local = sock.LocalEndPoint!;
var stun = IPEndPoint.Parse("203.0.113.1:3478");
sock.ReceiveTimeout = 6000;
// The local reflector sends just one IPv4 XOR-MAPPED-ADDRESS attribute.
// This fixed-size test exchange is not a general-purpose STUN parser.
Span<byte> req = stackalloc byte[20];
Convert.FromHexString("000100002112A442").CopyTo(req);
RandomNumberGenerator.Fill(req[8..]);
sock.SendTo(req, SocketFlags.None, stun);
Span<byte> data = stackalloc byte[256];
EndPoint from = new IPEndPoint(IPAddress.Any, 0);
int count = sock.ReceiveFrom(data, SocketFlags.None, ref from);
if (count != 32 || !from.Equals(stun) || !data[..4].SequenceEqual(Convert.FromHexString("0101000C"))
    || !data[4..20].SequenceEqual(req[4..]) || !data[20..26].SequenceEqual(Convert.FromHexString("002000080001")))
    throw new IOException("Unexpected Binding response");
uint mapped = BinaryPrimitives.ReadUInt32BigEndian(data[28..]) ^ 0x2112A442;
int mappedPort = BinaryPrimitives.ReadUInt16BigEndian(data[26..]) ^ 0x2112;
Span<byte> bytes = stackalloc byte[4];
BinaryPrimitives.WriteUInt32BigEndian(bytes, mapped);
var observed = new IPEndPoint(new IPAddress(bytes), mappedPort);
Console.WriteLine(observed);
// The fixture passes the other observed address over a pipe.
var peer = IPEndPoint.Parse(Console.ReadLine()!);
Console.WriteLine($"BOUND local={local} observed={observed} peer={peer} dynamic={RuntimeFeature.IsDynamicCodeSupported}");
sock.ReceiveTimeout = 120;
for (int i = 0; i < 10; i++)
{
    sock.SendTo("probe"u8, SocketFlags.None, peer);
    try
    {
        int n = sock.ReceiveFrom(data, SocketFlags.None, ref from);
        if (!from.Equals(peer) || !data[..n].SequenceEqual("probe"u8)) continue;
        sock.SendTo("probe"u8, SocketFlags.None, peer);
        Console.WriteLine($"DIRECT_PATH_VALIDATED local={local} peer={peer}");
        uint ip = BinaryPrimitives.ReadUInt32BigEndian(peer.Address.GetAddressBytes());
        int result = Native.Run(sock.SafeHandle, ip, checked((ushort)peer.Port), role);
        return local.Equals(sock.LocalEndPoint) ? result : 4;
    }
    catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) {}
}
Console.WriteLine("NO_DIRECT_PATH");
return 10;

internal static partial class Native
{
    [LibraryImport("qcheck", EntryPoint = "awa_peer")]
    internal static partial int Run(SafeSocketHandle socket, uint ip, ushort port, uint role);
}
