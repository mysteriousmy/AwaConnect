using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AwaConnect.Desktop;
using AwaConnect.UI;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
if (args is not [var profile] || !Path.IsPathFullyQualified(profile) || Directory.Exists(profile))
    throw new ArgumentException("Expected a fresh, absolute profile path.");

await CheckCapturedStartup(profile + " cli");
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

// Capturing CLI output must not wait for the background agent to exit.
static async Task CheckCapturedStartup(string data)
{
    string exe = Path.Combine(AppContext.BaseDirectory, "agent", "awaconnect.exe");
    Process Launch(string command, bool capture) => Process.Start(new ProcessStartInfo(exe)
    {
        ArgumentList = { "--data", data, "--json", command },
        UseShellExecute = false,
        RedirectStandardOutput = capture,
        RedirectStandardError = capture
    }) ?? throw new InvalidOperationException("Could not launch CLI");

    using var start = Launch("start", true);
    try
    {
        var output = start.StandardOutput.ReadToEndAsync();
        var errors = start.StandardError.ReadToEndAsync();
        await Task.WhenAll(start.WaitForExitAsync(), output, errors).WaitAsync(TimeSpan.FromSeconds(25));
        using var result = JsonDocument.Parse(await output);
        if (start.ExitCode != 0 || !result.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException("Captured start failed.");
    }
    finally
    {
        if (File.Exists(Path.Combine(data, "ipc.dpapi")))
        {
            using var stop = Launch("stop", false);
            await stop.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            if (stop.ExitCode != 0) throw new InvalidOperationException("Could not stop test agent.");
        }
    }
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
