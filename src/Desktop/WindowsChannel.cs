using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AwaConnect.UI;

[SupportedOSPlatform("windows")]
internal static partial class WindowsChannel
{
    public static byte[] Unprotect(byte[] encrypted)
    {
        try
        {
            return ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException e)
        {
            throw new UnauthorizedAccessException("Local agent identity unavailable", e);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    public static void Configure(SocketsHttpHandler handler, Ipc ipc)
    {
        if (ipc.Pipe is not { Length: 32 } name || !name.All(char.IsAsciiHexDigitLower) || ipc.Pid < 1)
            throw new UnauthorizedAccessException();

        handler.ConnectCallback = async (_, token) =>
        {
            var pipe = new NamedPipeClientStream(".", "awaconnect-" + name, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(1000, token).ConfigureAwait(false);
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid != ipc.Pid)
                    throw new UnauthorizedAccessException();
                // The agent sets the owner to TokenUser. CurrentUserOnly compares
                // against TokenOwner, which can be the Administrators group on an
                // elevated token. Verify the account SID on this same handle before
                // letting HttpClient send the bearer token.
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                if (identity.User is not { } user ||
                    !user.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
                    throw new UnauthorizedAccessException();
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        };
    }
}
