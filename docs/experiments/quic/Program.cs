using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} dynamic={RuntimeFeature.IsDynamicCodeSupported}");
if (RuntimeFeature.IsDynamicCodeSupported) return 1;

for (int round = 1; round <= 3; round++)
{
    Run(Scenario.Paired);
    Console.WriteLine($"CS_ECHO_OK round={round}");
}

Run(Scenario.UnpairedClient);
Run(Scenario.UnpairedServer);
Console.WriteLine("PROBE_OK");
return 0;

static void Run(Scenario scenario)
{
    using Socket server = Bind();
    using Socket client = Bind();
    Probe(client, server, "preflight"u8);
    Probe(server, client, "confirmed"u8);

    var serverAddress = server.LocalEndPoint!;
    var clientAddress = client.LocalEndPoint!;
    Console.WriteLine($"CS_BOUND server={serverAddress} client={clientAddress} scenario={scenario}");
    uint token = (uint)Random.Shared.Next(1, int.MaxValue);

    // No concurrent reads. Quinn sets O_NONBLOCK on the shared socket description.
    long actual = Native.Echo(server.SafeHandle, client.SafeHandle, token, (uint)scenario);
    long expected = scenario == Scenario.Paired ? token : -(long)scenario;
    if (actual != expected || !serverAddress.Equals(server.LocalEndPoint) || !clientAddress.Equals(client.LocalEndPoint))
        throw new IOException($"Unexpected result for {scenario}, got {actual}, expected {expected}");
    if (scenario != Scenario.Paired) Console.WriteLine($"SAME_CA_REJECTED {scenario}");
}

static Socket Bind()
{
    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    socket.ReceiveTimeout = 3000;
    return socket;
}

static void Probe(Socket src, Socket dst, ReadOnlySpan<byte> expected)
{
    src.SendTo(expected, SocketFlags.None, dst.LocalEndPoint!);
    Span<byte> bytes = stackalloc byte[64];
    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
    int count = dst.ReceiveFrom(bytes, SocketFlags.None, ref from);
    if (!from.Equals(src.LocalEndPoint) || !bytes[..count].SequenceEqual(expected))
        throw new IOException("UDP probe mismatch");
}

enum Scenario : uint { Paired, UnpairedClient, UnpairedServer }

internal static partial class Native
{
    [LibraryImport("qcheck", EntryPoint = "awa_echo_fds")]
    internal static partial long Echo(SafeSocketHandle server, SafeSocketHandle client, uint token, uint scenario);
}
