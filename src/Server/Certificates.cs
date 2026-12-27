using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AwaConnect.Server;

// The HTTPS trust anchor and the device issuer are intentionally independent.
internal sealed class Certificates : IDisposable
{
    private const string PeerDnsName = "peer.awaconnect.invalid";
    private readonly X509Certificate2 issuer;
    public X509Certificate2 Server { get; }
    public X509Certificate2 IssuerPublic { get; }

    public Certificates(string dir)
    {
        issuer = LoadKeypair(dir, "devices");
        Server = LoadKeypair(dir, "https", forTls: true);
        IssuerPublic = X509CertificateLoader.LoadCertificate(issuer.RawData);
    }

    public static string Id(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    internal static X509Certificate2 LoadKeypair(string dir, string name, bool forTls = false)
    {
        using var cert = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(dir, $"{name}.crt"));
        using var key = ECDsa.Create();
        var privateData = File.ReadAllBytes(Path.Combine(dir, $"{name}.pk8"));
        try
        {
            key.ImportPkcs8PrivateKey(privateData, out _);
            var pair = cert.CopyWithPrivateKey(key);
            if (!forTls || !OperatingSystem.IsWindows()) return pair;
            // Schannel requires a key container. Import only the HTTPS leaf in
            // the current user profile and let disposal release the temporary key.
            using (pair)
            {
                string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                byte[] pfx = pair.Export(X509ContentType.Pkcs12, password);
                try { return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet); }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(privateData); }
    }

    private static void SavePrivate(string path, ECDsa key)
    {
        var exported = key.ExportPkcs8PrivateKey();
        try { PrivateFiles.WriteNew(path, exported); }
        finally { CryptographicOperations.ZeroMemory(exported); }
    }

    private static X509Certificate2 Authority(string dir, string name, string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var certificate = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(10));
        PrivateFiles.WriteNew(Path.Combine(dir, $"{name}.crt"), certificate.RawData);
        SavePrivate(Path.Combine(dir, $"{name}.pk8"), key);
        return certificate;
    }

    internal static void Create(string dir, Uri endpoint)
    {
        using var root = Authority(dir, "control", "AwaConnect Control " + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
        using var devices = Authority(dir, "devices", "AwaConnect Devices " + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
        WriteServer(dir, endpoint, root);
    }

    internal static void WriteServer(string dir, Uri endpoint, X509Certificate2 root)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = ServerCertificate(endpoint, root, key);
        PrivateFiles.WriteNew(Path.Combine(dir, "https.crt"), cert.RawData);
        SavePrivate(Path.Combine(dir, "https.pk8"), key);
    }

    private static X509Certificate2 ServerCertificate(Uri endpoint, X509Certificate2 root, ECDsa key)
    {
        var req = new CertificateRequest("CN=AwaConnect Control", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(endpoint.IdnHost, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(endpoint.IdnHost);
        return Sign(root, req, san, false);
    }

    internal static DateTime RenewServer(Registry registry)
    {
        using var exclusive = registry.AcquireServiceLock();
        using var root = LoadKeypair(registry.Home, "control");
        using var current = LoadKeypair(registry.Home, "https");
        using var key = current.GetECDsaPrivateKey()!;
        using var cert = ServerCertificate(registry.Config.Address, root, key);
        // Keep the existing key so a crash cannot leave a mismatched pair.
        var temp = Path.Combine(registry.Home, Path.GetRandomFileName());
        PrivateFiles.WriteNew(temp, cert.RawData);
        File.Move(temp, Path.Combine(registry.Home, "https.crt"), overwrite: true);
        return cert.NotAfter.ToUniversalTime();
    }

    private static X509Certificate2 Sign(X509Certificate2 root, CertificateRequest req, SubjectAlternativeNameBuilder san, bool peer)
    {
        var usage = new OidCollection { new("1.3.6.1.5.5.7.3.1") };
        if (peer) usage.Add(new("1.3.6.1.5.5.7.3.2"));
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usage, false));
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var end = DateTimeOffset.UtcNow.AddDays(365);
        var limit = new DateTimeOffset(root.NotAfter.ToUniversalTime()).AddMinutes(-1);
        return req.Create(root, DateTimeOffset.UtcNow.AddMinutes(-2), end < limit ? end : limit, RandomNumberGenerator.GetBytes(16));
    }

    // LoadSigningRequest verifies the proof of possession. No requested extensions,
    // subject or CA bits are copied from untrusted input.
    public EnrollmentResponse Issue(byte[] csr)
    {
        var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default);
        using var key = request.PublicKey.GetECDsaPublicKey();
        if (key == null || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException("需要 P-256 设备密钥");
        return IssueForKey(request.PublicKey);
    }

    internal EnrollmentResponse IssueForKey(PublicKey provenKey)
    {
        var req = new CertificateRequest(new X500DistinguishedName("CN=AwaConnect Device"), provenKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(PeerDnsName);
        using var cert = Sign(issuer, req, san, true);
        return new(Id(cert), Convert.ToBase64String(issuer.RawData), Convert.ToBase64String(cert.RawData), new DateTimeOffset(cert.NotAfter).ToUnixTimeSeconds());
    }

    public bool Validate(X509Certificate2 client)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(IssuerPublic);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        // This isolated CA has no CRL URLs. Device revocation is enforced in Registry and Broker.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.2"));
        return chain.Build(client) && chain.ChainElements.Count == 2;
    }

    public void Dispose()
    {
        IssuerPublic.Dispose();
        Server.Dispose();
        issuer.Dispose();
    }
}
