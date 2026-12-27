using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AwaConnect.Server;

// A native Quinn endpoint avoids a shared libmsquic dependency on musl.
// Only a private socket pair is passed up. No persistent local control listener.
internal sealed partial class QuicRelay : SafeHandle
{
    private sealed record Context(Registry Storage, Certificates Certificates, Broker Broker, CancellationToken Stopping);
    private GCHandle context;
    private QuicRelay() : base(0, true) { }
    public override bool IsInvalid => handle == 0;

    [LibraryImport("awaconnect_quic_relay", EntryPoint="awa_quic_start_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial nint StartNative(byte* address, nuint addressSize, byte* cert, nuint certSize,
        byte* key, nuint keySize, byte* issuer, nuint issuerSize, delegate* unmanaged[Cdecl]<nint, nint, void> accept, nint context);

    [LibraryImport("awaconnect_quic_relay", EntryPoint="awa_quic_stop_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void StopNative(nint handle);

    protected override bool ReleaseHandle()
    {
        StopNative(handle); // Stops and joins the callback thread before unrooting.
        context.Free();
        return true;
    }

    internal static void ValidatePort(int port, Instance config)
    {
        if (port != 0 && (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) ||
            !config.Relay || port is <1024 or >65535 || port == config.StunPort))
            throw new CommandError("QUIC 中继需要已启用的中继以及独立于 STUN 的 UDP 端口（1024 至 65535）");
    }

    internal static unsafe QuicRelay? Start(int port, Registry registry, Certificates certificates, Broker broker, CancellationToken stopping)
    {
        if (port == 0) return null;
        ValidatePort(port, registry.Config);
        byte[] bind = Encoding.ASCII.GetBytes(new IPEndPoint(IPAddress.Parse(registry.Config.Listen),port).ToString());
        byte[] leaf = certificates.Server.RawData, issuer = certificates.IssuerPublic.RawData;
        // The Windows Schannel key container intentionally disallows export.
        byte[] key = File.ReadAllBytes(Path.Combine(registry.Home, "https.pk8"));
        var service = new QuicRelay();
        try
        {
            service.context = GCHandle.Alloc(new Context(registry, certificates, broker, stopping));
            fixed (byte* address = bind, cert = leaf, secret = key, ca = issuer)
                service.SetHandle(StartNative(address, (nuint)bind.Length, cert, (nuint)leaf.Length, secret, (nuint)key.Length,
                    ca, (nuint)issuer.Length, &Accept, GCHandle.ToIntPtr(service.context)));
            if (service.IsInvalid) throw new CommandError("QUIC 中继启动失败，请检查 UDP 端口和实例证书");
            broker.QuicPort = port;
            return service;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new CommandError("当前构建未包含 Quinn，请使用 scripts/build-server.sh 发布的静态中心");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (service.IsInvalid && service.context.IsAllocated) service.context.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Accept(nint state, nint fd)
    {
        var owned = new SafeSocketHandle(fd, true);
        try
        {
            var target = (Context)GCHandle.FromIntPtr(state).Target!;
            _ = Task.Run(() => AttachAsync(owned, target));
        }
        catch { owned.Dispose(); } // Exceptions may never cross the native boundary.
    }

    private static async Task AttachAsync(SafeSocketHandle owned, Context ctx)
    {
        using (owned)
        try
        {
            using var socket = new Socket(owned);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ctx.Stopping);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            byte[] length = new byte[2];
            await stream.ReadExactlyAsync(length,limit.Token);
            int count = BinaryPrimitives.ReadUInt16BigEndian(length);
            if (count is <1 or >4096) return;
            byte[] data = new byte[count + 16];
            await stream.ReadExactlyAsync(data,limit.Token);
            using var certificate = X509CertificateLoader.LoadCertificate(data.AsSpan(0,count));
            if (!ctx.Certificates.Validate(certificate)) return;
            string id = Certificates.Id(certificate);
            if (ctx.Storage.State(id) != "approved") return;
            var sid = Convert.ToHexStringLower(data.AsSpan(count));
            if (ctx.Broker.Reserve(id,sid) is not { } pair) return;
            try
            {
                await stream.WriteAsync(new byte[]{1},limit.Token);
                await pair.Item1.AttachAsync(pair.Item2,stream,ctx.Stopping);
            }
            finally { pair.Item1.Stop(); }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or TimeoutException
            or CryptographicException or ObjectDisposedException or InvalidOperationException) { }
    }
}
