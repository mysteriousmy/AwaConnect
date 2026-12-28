using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AwaConnect.Server;

internal sealed record QuicChange(int Port, int Previous);

// A replacement can bind before the old socket is released. Native callbacks
// must still claim an active grant on the currently published port.
internal sealed class QuicListener(Registry store, Certificates certificates, Broker broker,
    ServerFirewall firewall, int? portOverride, CancellationToken stopping) : IDisposable
{
    private readonly Lock gate = new();
    private QuicRelay? current;
    private bool disposed;
    public bool Fixed => portOverride.HasValue;

    public void Start()
    {
        int port = portOverride ?? store.Config.QuicPort;
        Discovery.ValidatePort(broker.AlternatePort, store.Config, port);
        try
        {
            current = QuicRelay.Start(port, store, certificates, broker, stopping);
        }
        catch (CommandError e) when (!Fixed && port != 0)
        {
            // A saved port can become occupied after a restart. Keep the
            // dashboard reachable to repair it, without advertising the
            // failed listener or changing the saved setting. An explicit
            // command-line/environment override still fails fast.
            Console.Error.WriteLine($"UDP {port} 未启用。{e.Message}。可在管理后台重新设置 QUIC 中继。");
            port = 0;
        }
        broker.PublishQuic(port, persist: false);
    }

    public void PublishFirewall(bool suggest = true)
    {
        lock (gate)
            if (!disposed) firewall.Publish(store.Config, broker.QuicPort ?? 0, broker.AlternatePort, suggest);
    }

    public IResult Change(QuicChange input)
    {
        lock (gate)
        {
            if (disposed || stopping.IsCancellationRequested) return AdminHost.Error("unavailable", 503);
            if (Fixed) return AdminHost.Error("quic_fixed", 409);
            if (!store.Config.Relay) return AdminHost.Error("relay_disabled", 409);
            if (!QuicRelay.Linked) return AdminHost.Error("quic_unsupported", 409);
            if (input.Previous != (broker.QuicPort ?? 0)) return AdminHost.Error("quic_changed", 409);
            if (input.Port == input.Previous && input.Port == store.Config.QuicPort) return Results.NoContent();
            try
            {
                QuicRelay.ValidatePort(input.Port, store.Config);
                Discovery.ValidatePort(broker.AlternatePort, store.Config, input.Port);
            }
            catch (CommandError) { return AdminHost.Error("quic_invalid"); }

            QuicRelay? replacement;
            try { replacement = QuicRelay.Start(input.Port, store, certificates, broker, stopping); }
            catch (CommandError) { return AdminHost.Error("quic_bind", 409); }
            try
            {
                if (!broker.PublishQuic(input.Port, persist: true)) return AdminHost.Error("quic_busy", 409);
                // Drop the previous listener outside the broker lock.
                (current, replacement) = (replacement, current);
            }
            finally { replacement?.Dispose(); }
            PublishFirewall(suggest: false);
            store.Record("relay_quic");
            return Results.NoContent();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            current?.Dispose();
        }
    }
}

// A native Quinn endpoint avoids a shared libmsquic dependency on musl.
// Only a private socket pair is passed up. No persistent local control listener.
internal sealed partial class QuicRelay : SafeHandle
{
    private sealed record Context(Registry Storage, Certificates Certificates, Broker Broker, int Port, CancellationToken Stopping);
#if AWA_STATIC_QUINN
    internal static bool Linked => true;
#else
    internal static bool Linked => false;
#endif
    internal const int DefaultPort = 7444;
    internal static int InitialPort(bool relay, int? requested) =>
        requested ?? (relay && Linked ? DefaultPort : 0);
    private GCHandle context;
    private QuicRelay() : base(0, true) { }
    public override bool IsInvalid => handle == 0;

    [LibraryImport("awaconnect_quic_relay", EntryPoint="awa_quic_start_v2")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial nint StartNative(byte* address, nuint addressSize, byte* cert, nuint certSize,
        byte* key, nuint keySize, byte* issuer, nuint issuerSize, delegate* unmanaged[Cdecl]<nint, nint, void> accept,
        delegate* unmanaged[Cdecl]<nint, uint, ushort, byte*, void> observe, nint context);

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
            service.context = GCHandle.Alloc(new Context(registry, certificates, broker, port, stopping));
            delegate* unmanaged[Cdecl]<nint, uint, ushort, byte*, void> observe =
                broker.AlternatePort == 0 && registry.Config.StunPort != 0 ? &Observe : null;
            fixed (byte* address = bind, cert = leaf, secret = key, ca = issuer)
                service.SetHandle(StartNative(address, (nuint)bind.Length, cert, (nuint)leaf.Length, secret, (nuint)key.Length,
                    ca, (nuint)issuer.Length, &Accept, observe, GCHandle.ToIntPtr(service.context)));
            if (service.IsInvalid) throw new CommandError("QUIC 中继启动失败，请检查 UDP 端口和实例证书");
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
    private static unsafe void Observe(nint state, uint ip, ushort port, byte* nonce)
    {
        try
        {
            var target = (Context)GCHandle.FromIntPtr(state).Target!;
            if (target.Stopping.IsCancellationRequested) return;
            Span<byte> address = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(address, ip);
            var key = Convert.ToHexStringLower(new ReadOnlySpan<byte>(nonce, 12));
            target.Broker.Observe(key, new(new IPAddress(address), port), alternate: true, sharedPort: target.Port);
        }
        catch { /* Optional measurements must never unwind across the native boundary. */ }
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
            if (ctx.Broker.Reserve(id,sid,ctx.Port) is not { } pair) return;
            try
            {
                await stream.WriteAsync(new byte[]{1},limit.Token);
                await pair.Item1.AttachAsync(pair.Item2, new RelayTransport(stream), ctx.Stopping);
            }
            finally { pair.Item1.Stop(); }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or TimeoutException
            or CryptographicException or ObjectDisposedException or InvalidOperationException) { }
    }
}
