using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AwaConnect.Desktop;
using AwaConnect.UI;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
if (args is not [var profile] || !Path.IsPathFullyQualified(profile) || Directory.Exists(profile))
    throw new ArgumentException("Expected a fresh, absolute profile path.");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
Console.WriteLine($"Windows token owner differs from account: {identity.Owner != identity.User}");

// Use the desktop's actual discovery, launch and authenticated HTTP client.
// A successful status from the CLI alone misses desktop-only SID failures.
using (var first = new DesktopClient(profile, null))
{
    if (!await first.StartAsync(timeout.Token) || !(await first.GetStatusAsync(timeout.Token)).Ok)
        throw new InvalidOperationException("Desktop could not start and query its bundled agent.");
}
using (var reopened = new DesktopClient(profile, null))
{
    if (!(await reopened.GetStatusAsync(timeout.Token)).Ok)
        throw new InvalidOperationException("Reopening the desktop lost the running agent.");
}

var bytes = WindowsChannel.Unprotect(File.ReadAllBytes(Path.Combine(profile, "ipc.dpapi")));
Ipc ipc;
try { ipc = JsonSerializer.Deserialize(bytes, AgentJson.Default.Ipc)!; }
finally { CryptographicOperations.ZeroMemory(bytes); }
await ExpectDenied(ipc with { Pid = Environment.ProcessId });
if (identity.Owner != identity.User)
{
    // An elevated job can also create a pipe owned by the default group.
    // Even with a matching PID that must never count as the account's pipe.
    var name = Guid.NewGuid().ToString("N");
    using var other = new NamedPipeServerStream("awaconnect-" + name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    if (Equals(other.GetAccessControl().GetOwner(typeof(SecurityIdentifier)), identity.User))
        throw new InvalidOperationException("Expected a group-owned test pipe.");
    var accepted = other.WaitForConnectionAsync(timeout.Token);
    await ExpectDenied(ipc with { Pipe = name, Pid = Environment.ProcessId });
    await accepted;
}

async Task ExpectDenied(Ipc mismatch)
{
    using var handler = new SocketsHttpHandler();
    WindowsChannel.Configure(handler, mismatch);
    try
    {
        using var unexpected = await handler.ConnectCallback!(null!, timeout.Token);
        throw new InvalidOperationException("Accepted the wrong pipe server.");
    }
    catch (UnauthorizedAccessException) { }
}
