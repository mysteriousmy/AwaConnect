using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace AwaConnect.UI;

internal abstract partial class LocalClient(string directory) : ControlClient
{
    protected string DirectoryPath => directory;
    protected bool ValidAdapter(AdapterRequest launch)
    {
        if (!launch.Valid() || launch.Active) return false;
        lock (gate)
        {
            if(channelProcess<=0 || launch.Args[4]!=channelProcess.ToString(System.Globalization.CultureInfo.InvariantCulture))
                return false;
        }
        var socket=launch.Args[2];
        if(OperatingSystem.IsWindows())return socket.Length==32&&socket.All(char.IsAsciiHexDigitLower);
        var expected=Path.GetFullPath(Path.Combine(directory,"net.sock"));
        return expected==socket || OperatingSystem.IsMacOS() && "/private"+expected==socket;
    }

    protected async Task<string?> WaitForAdapterAsync(AdapterRequest launch, CancellationToken cancellation,
        Func<bool>? exited=null)
    {
        // The user may need time to approve an OS prompt. No elevated
        // command is retried on timeout, denial or application shutdown.
        for(int n=0;n<150;n++)
        {
            await Task.Delay(200,cancellation).ConfigureAwait(false);
            var state=await GetStatusAsync(cancellation).ConfigureAwait(false);
            if(!state.Ok)return state.Error;
            if(state.Data?.Adapters.Contains(launch.Plan.Id)==true)return null;
            if(exited?.Invoke()==true)return "adapter_denied";
        }
        return "adapter_unavailable";
    }
    protected string IpcPath => Path.Combine(directory, OperatingSystem.IsWindows() ? "ipc.dpapi" : "ipc.json");
    private readonly Lock gate = new();
    private HttpClient? http;
    private string? channelKey;
    private int channelProcess;

    [LibraryImport("libc", EntryPoint = "geteuid")]
    protected static partial uint UserId();

    [LibraryImport("libSystem.dylib", EntryPoint = "getpeereid")]
    private static partial int PeerUser(int fd, out uint uid, out uint gid);

    // Authenticate the process before HttpClient can send a bearer token.
    private static void VerifyPeer(Socket socket, int process)
    {
        if (process <= 0) throw new UnauthorizedAccessException();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            const int SolSocket = 1, SoPeerCred = 17;
            Span<byte> cred = stackalloc byte[12]; // Linux ucred = pid, uid, gid
            if (socket.GetRawSocketOption(SolSocket, SoPeerCred, cred) != cred.Length ||
                BitConverter.ToInt32(cred) != process || BitConverter.ToUInt32(cred[4..]) != UserId())
                throw new UnauthorizedAccessException();
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            const int SolLocal = 0, LocalPeerEpid = 3;
            Span<byte> pid = stackalloc byte[4];
            if (socket.GetRawSocketOption(SolLocal, LocalPeerEpid, pid) != pid.Length ||
                BitConverter.ToInt32(pid) != process)
                throw new UnauthorizedAccessException();
            var handle = socket.SafeHandle;
            bool retained = false;
            try
            {
                handle.DangerousAddRef(ref retained);
                if (PeerUser(handle.DangerousGetHandle().ToInt32(), out var uid, out _) != 0 || uid != UserId())
                    throw new UnauthorizedAccessException();
            }
            finally { if (retained) handle.DangerousRelease(); }
            return;
        }
        throw new PlatformNotSupportedException();
    }

    protected override ValueTask<(HttpClient Http, string Token)> GetChannelAsync(CancellationToken cancel)
    {
        var file = IpcPath;
        if (!File.Exists(file)) throw new FileNotFoundException();
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException();
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(directory) & others) != 0 || (File.GetUnixFileMode(file) & others) != 0 ||
                new DirectoryInfo(directory).LinkTarget != null || new FileInfo(file).LinkTarget != null)
                throw new UnauthorizedAccessException();
        }
        if (new FileInfo(file).Length > 16384) throw new InvalidOperationException();
        var bytes = File.ReadAllBytes(file);
#if !ANDROID
        if (OperatingSystem.IsWindows()) bytes = WindowsChannel.Unprotect(bytes);
#endif
        Ipc? ipc;
        try { ipc = JsonSerializer.Deserialize(bytes, AgentJson.Default.Ipc); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (ipc is not { Address: "localhost", Token.Length: 64 } || !ipc.Token.All(char.IsAsciiHexDigitLower))
            throw new UnauthorizedAccessException();
        lock (gate)
        {
            if (http != null && channelKey == ipc.Token && channelProcess == ipc.Pid)
                return ValueTask.FromResult((http, ipc.Token));
            var handler = new SocketsHttpHandler
            {
                UseCookies = false, UseProxy = false, AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(1),
                MaxConnectionsPerServer = 3, PooledConnectionLifetime = TimeSpan.FromSeconds(90)
            };
            if (!OperatingSystem.IsWindows())
            {
                var endpoint = new UnixDomainSocketEndPoint(Path.Combine(directory,"control.sock"));
                handler.ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(endpoint, token);
                        VerifyPeer(socket, ipc.Pid);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                };
            }
#if !ANDROID
            else WindowsChannel.Configure(handler, ipc);
#endif
            http?.Dispose();
            http = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://{ipc.Address}"), MaxResponseContentBufferSize = 2 * 1024 * 1024
            };
            channelKey = ipc.Token;
            channelProcess = ipc.Pid;
            return ValueTask.FromResult((http, ipc.Token));
        }
    }

    public override void Dispose() { lock (gate) { http?.Dispose(); http = null; channelKey = null; } }
}
