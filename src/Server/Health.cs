using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AwaConnect.Server;

internal static class Health
{
    // Probe the listener directly, including when the public DNS name is not
    // reachable from inside a container. TLS still validates the public name
    // and this instance's root. Never follow a redirect or use a system proxy.
    internal static async Task CheckAsync(Registry registry)
    {
        using var root = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(registry.Home, "control.crt"));
        var config = registry.Config;
        var address = IPAddress.Parse(config.Listen);
        if (address.Equals(IPAddress.Any)) address = IPAddress.Loopback;
        if (address.Equals(IPAddress.IPv6Any)) address = IPAddress.IPv6Loopback;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowTlsResume = false,
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { root },
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                    ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") }
                }
            },
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(address, config.Address.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await client.GetAsync(new Uri(config.Address, "/healthz"),
                HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode != HttpStatusCode.NoContent)
                throw new InvalidOperationException("服务未就绪，请检查设备目录和控制服务");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            throw new InvalidOperationException("健康检查失败，请检查本机服务、监听端口和实例证书", error);
        }
    }
}
