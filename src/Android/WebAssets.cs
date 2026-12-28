#if WEB_CONSOLE
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AwaConnect.Mobile;

// Keep the optional console off the connection and sticky restart paths.
// The entry point lives for the process lifetime and holds no Service.
internal static unsafe partial class WebAssets
{
    private static readonly System.Threading.Lock Gate = new();

    [LibraryImport("awaconnect_core", EntryPoint = "awa_android_web_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RegisterFactory(delegate* unmanaged[Cdecl]<byte*, nuint, int> callback);

    internal static void Register()
    {
        try { _ = RegisterFactory(&Prepare); }
        catch (EntryPointNotFoundException) { } // An older core may still run without the console.
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Prepare(byte* destination, nuint length)
    {
        if (destination == null || length != SHA256.HashSizeInBytes) return 1;
        try
        {
            lock (Gate)
            {
                var context = Android.App.Application.Context;
                using var parent = context.NoBackupFilesDir!;
                var root = Path.Combine(parent.CanonicalPath, "web");
                const string asset = "wwwroot.zip";
                using var source = context.Assets!.Open(asset);
                var hash = new Span<byte>(destination, SHA256.HashSizeInBytes);
                SHA256.HashData(source, hash);
                var digest = Convert.ToHexString(hash);
                var current = Path.Combine(root, digest);
                if (File.Exists(Path.Combine(current, "index.html"))) return 0;
                Directory.CreateDirectory(root);
                var staging = Path.Combine(root, "staging");
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                // AssetManager streams need not be seekable. A seekable
                // scratch file avoids a second full archive in the GC heap.
                using (var bundle = context.Assets.Open(asset))
                using (var file = new FileStream(Path.Combine(root, "install.tmp"), FileMode.Create,
                    FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose))
                {
                    bundle.CopyTo(file, 65536);
                    file.Position = 0;
                    ZipFile.ExtractToDirectory(file, staging);
                }
                if (!File.Exists(Path.Combine(staging, "index.html"))) return 1;
                if (Directory.Exists(current)) Directory.Delete(current, true);
                Directory.Move(staging, current);
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (name.Length == 64 && name.All(char.IsAsciiHexDigit) && name != digest)
                        Directory.Delete(dir, true);
                }
                return 0;
            }
        }
        catch { return 1; } // No managed exception may cross the native boundary.
    }
}
#endif
