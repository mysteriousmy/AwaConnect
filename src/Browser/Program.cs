using System.Runtime.InteropServices.JavaScript;
using AwaConnect.UI;
using AwAUI.Browser;

namespace AwaConnect.Web;

internal static partial class Program
{
    [JSImport("globalThis.awaOrigin")]
    internal static partial string Origin();

    [JSImport("globalThis.awaVisible")]
    internal static partial bool Visible();

    [JSImport("globalThis.awaPickInvitation")]
    internal static partial Task<string?> PickInvitation(int limit);

    [JSImport("globalThis.awaPickPairImage")]
    internal static partial Task<JSObject?> PickPairImage(int limit, bool clipboard);

    [JSImport("globalThis.awaCopyPairImage")]
    internal static partial Task<bool> CopyPairImage([JSMarshalAs<JSType.Array<JSType.Number>>] byte[] png);

    [JSImport("globalThis.awaDownloadPair")]
    internal static partial void DownloadPair([JSMarshalAs<JSType.Array<JSType.Number>>] byte[] data, string name, bool png);

    public static Task<int> Main(string[] args)
    {
        var client = new BrowserClient(new Uri(Origin()));
        return BrowserAppBuilder.Create()
            .UseFallbackFont("/fonts/Console.otf", preload:true)
            .UseFallbackFont("/fonts/Mono.otf", preload:true)
            .UseFallbackFont("/fonts/Names.otf")
            .RunApplicationAsync(new ConnectApplication(client), args);
    }
}

// Credentials live only in this WASM instance. Nothing in query strings, cookies,
// browser storage, root component attributes or external requests.
internal sealed class BrowserClient(Uri address) : ControlClient
{
    private readonly HttpClient http = new() { BaseAddress = address, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    private string token = "", csrf = "";
    private long started, wall;
    public override bool Browser => true;
    public override bool IsVisible => Program.Visible();
    public override bool RequiresLogin
    {
        get
        {
            if (token.Length == 0) return true;
            // SSH-forwarded controllers can have a different wall clock. Measure
            // locally, including suspension. The agent enforces its own deadline.
            if (Environment.TickCount64 - started < 900_000 &&
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - wall is >= 0 and < 900_000)
                return false;
            ForgetSession();
            return true;
        }
    }
    public override Task<string?> PickInvitationAsync(AwAUI.Platform.StorageProvider files, CancellationToken cancel, bool pairing=false) =>
        Program.PickInvitation(InvitationLimit(pairing)).WaitAsync(cancel);

    public override bool TryDownloadPair(byte[] bytes, string name, bool png)
    {
        Program.DownloadPair(bytes, name, png);
        return true;
    }
    public override Task<bool> CopyPairImageAsync(byte[] png) => Program.CopyPairImage(png);
    public override Task<string?> PastePairImageAsync(CancellationToken cancel) => ReadImageAsync(true, cancel);
    public override Task<string?> PickPairImageAsync(AwAUI.Platform.StorageProvider files, CancellationToken cancel) =>
        ReadImageAsync(false, cancel);
    private static async Task<string?> ReadImageAsync(bool clipboard, CancellationToken cancel)
    {
        try
        {
            using var image = await Program.PickPairImage(PairPictureLimit, clipboard).WaitAsync(cancel);
            return image == null ? null : DecodePairImage(image.GetPropertyAsByteArray("bytes") ?? throw new InvalidDataException());
        }
        catch (JSException) { throw new InvalidDataException(); }
    }
    protected override string? Csrf => csrf;
    protected override ValueTask<(HttpClient Http, string Token)> GetChannelAsync(CancellationToken cancel)
        => ValueTask.FromResult((http, token));
    protected override void HandleSession(Request command, ControlResponse response)
    {
        if (command.Op == null && response is Reply { Ok:true } login)
        {
            started = Environment.TickCount64;
            wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            token = login.Read("token");
            csrf = login.Read("csrf");
        }
        else if (response.Error == "auth_required") ForgetSession();
    }
    protected override void ForgetSession() => token = csrf = "";
    public override void Dispose() { ForgetSession(); http.Dispose(); }
}
