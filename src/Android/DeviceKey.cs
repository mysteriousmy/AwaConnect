using Android.Runtime;
using Android.Security.Keystore;
using Java.Security;
using Java.Security.Cert;
using Java.Security.Spec;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AwaConnect.Mobile;

// Each network slot has its own key in the app's private :agent process. The callback is an
// unmanaged entry point for the process lifetime, never a delegate or a
// Service reference. Do not initialize Keystore on the Android UI thread.
internal static unsafe partial class DeviceKey
{
    private const string Provider = "AndroidKeyStore";
    private const string Alias = "org.awaconnect.mobile.identity.v1";
    private const uint Load = 1, Create = 2, Import = 3, Sign = 4, Delete = 5, Alternate = 0x100;

    [LibraryImport("awaconnect_core", EntryPoint = "awa_android_keys_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Register(
        delegate* unmanaged[Cdecl]<uint, byte*, nuint, byte*, nuint, byte*, nuint, nuint> callback);

    internal static bool Install() => Register(&Use) == 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint Use(uint op, byte* input, nuint length, byte* cert, nuint certSize,
        byte* destination, nuint capacity)
    {
        try
        {
            if (destination == null || capacity is 0 or > 128 || length > 16384 || certSize > 4096 ||
                (length != 0 && input == null) || (certSize != 0 && cert == null)) return 0;
            using var store = KeyStore.GetInstance(Provider)!;
            store.Load(null, null);
            var alias = (op & Alternate) == 0 ? Alias : Alias + ".alternate";
            op &= ~Alternate;
            if (op == Delete)
            {
                if (length != 0 || certSize != 0 || capacity != 1) return 0;
                if (store.ContainsAlias(alias)) store.DeleteEntry(alias);
                if (store.ContainsAlias(alias)) return 0;
                *destination = 1;
                return 1;
            }
            byte[]? result;
            if (op == Sign)
            {
                if (length == 0 || certSize != 0) return 0;
                using var raw = store.GetKey(alias, null);
                if (raw is null || raw.Format is not null) return 0;
                var privateKey = raw.JavaCast<IPrivateKey>();
                using var signature = Java.Security.Signature.GetInstance("SHA256withECDSA")!;
                signature.InitSign(privateKey);
                signature.Update(new ReadOnlySpan<byte>(input, (int)length).ToArray());
                result = signature.Sign();
            }
            else
            {
                if (op == Import)
                {
                    if (length is 0 or > 4096 || certSize == 0) return 0;
                    // A process death between SetEntry and unlink leaves both
                    // copies. Never overwrite the existing alias. Rust checks
                    // its SPKI and a new signature before deleting the old file.
                    if (!store.ContainsAlias(alias))
                        Migrate(store, alias, new ReadOnlySpan<byte>(input, (int)length),
                            new ReadOnlySpan<byte>(cert, (int)certSize));
                }
                else
                {
                    if (length != 0 || certSize != 0 || op is not (Create or Load)) return 0;
                    if (!store.ContainsAlias(alias))
                    {
                        if (op != Create) return 0;
                        Generate(alias);
                    }
                }
                using var certificate = store.GetCertificate(alias);
                using var publicKey = certificate?.PublicKey;
                result = publicKey?.GetEncoded();
            }
            if (result is not { Length: > 0 } || (nuint)result.Length > capacity) return 0;
            result.CopyTo(new Span<byte>(destination, (int)capacity));
            return (nuint)result.Length;
        }
        catch (Exception)
        {
            // Never cross the native boundary with a managed exception, log
            // key material or silently fall back to a file-based identity.
            return 0;
        }
    }

    private static void Generate(string alias)
    {
        using var generator = KeyPairGenerator.GetInstance("EC", Provider)!;
        using var spec = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Sign);
        using var curve = new ECGenParameterSpec("secp256r1");
        spec.SetAlgorithmParameterSpec(curve);
        spec.SetDigests(KeyProperties.DigestSha256!);
        using var parameters = spec.Build();
        generator.Initialize(parameters);
        using var pair = generator.GenerateKeyPair();
    }

    private static void Migrate(KeyStore store, string alias, ReadOnlySpan<byte> source, ReadOnlySpan<byte> cert)
    {
        var encoding = source.ToArray();
        try
        {
            using var factory = KeyFactory.GetInstance("EC")!;
            using var spec = new PKCS8EncodedKeySpec(encoding);
            using var key = factory.GeneratePrivate(spec);
            using var certificates = CertificateFactory.GetInstance("X.509")!;
            using var stream = new MemoryStream(cert.ToArray(), writable: false);
            using var certificate = certificates.GenerateCertificate(stream);
            using var entry = new KeyStore.PrivateKeyEntry(key!, [certificate!]);
            using var builder = new KeyProtection.Builder(KeyStorePurpose.Sign);
            builder.SetDigests(KeyProperties.DigestSha256!);
            using var policy = builder.Build();
            store.SetEntry(alias, entry, policy);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoding);
        }
    }
}
