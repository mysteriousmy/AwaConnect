using AwAUI.UI;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace AwaConnect.Desktop;

// niri has no minimized state. Only while hidden, accept a local, same-user
// wake-up for this display and profile. No commands, credentials or UI data.
internal sealed class NiriActivation : IDisposable
{
    private readonly string path;
    private NamedPipeServerStream? listener;

    private NiriActivation(string path) => this.path = path;

    public static NiriActivation? ForProfile(string root)
    {
        var desktops = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':');
        if (desktops?.Contains("niri", StringComparer.OrdinalIgnoreCase) != true ||
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is not { Length: > 0 } runtime ||
            !Path.IsPathFullyQualified(runtime) ||
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is not { Length: > 0 } display ||
            string.Equals(Environment.GetEnvironmentVariable("AWAUI_LINUX_BACKEND"), "x11",
                StringComparison.OrdinalIgnoreCase)) return null;

        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(display + "\0" + profile));
        return new NiriActivation(Path.Combine(runtime, "awa-ui-" + Convert.ToHexString(id.AsSpan(0, 16))));
    }

    public bool TryRestore()
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var signal = new NamedPipeClientStream(".", path, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            signal.Connect(50);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return false;
        }
    }

    public bool TryHide(Window window, DesktopClient client)
    {
        var dispatcher = window.Host?.Dispatcher;
        if (dispatcher == null || listener != null) return false;
        try
        {
            listener = new NamedPipeServerStream(path, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Never hide without a working way back.
            return false;
        }
        var pipe = listener;
        client.SetVisible(false);
        window.Hide();
        _ = WakeAsync();
        return true;

        async Task WakeAsync()
        {
            try { await pipe.WaitForConnectionAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { return; }
            catch (IOException) { /* Wake on listener failure as well. */ }
            dispatcher.Post(() =>
            {
                Dispose();
                if (window.IsClosed) return;
                client.SetVisible(true);
                window.BringToFront();
            });
        }
    }

    public void Dispose()
    {
        listener?.Dispose();
        listener = null;
    }
}
