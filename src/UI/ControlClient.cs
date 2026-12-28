using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwAUI.Platform;

namespace AwaConnect.UI;

public enum BackgroundAccess { Unsupported, Unknown, Optimized, Restricted, Allowed }

public abstract class ControlClient : IDisposable
{
    protected abstract ValueTask<(HttpClient Http, string Token)> GetChannelAsync(CancellationToken cancel);
    public virtual bool Browser => false;
    public virtual bool RequiresLogin => false;
    public virtual bool CanStart => false;
    public virtual bool CanManageHost => false;
    public virtual Task<HostReply> HostAsync(HostAction action, string? approval, CancellationToken cancel) =>
        Task.FromResult(new HostReply(false, Error:"not_supported"));
    public virtual Task<string?> StartAdapterAsync(AdapterRequest launch, CancellationToken cancel) =>
        Task.FromResult<string?>("adapter_unavailable");
    public virtual bool SoftwareDisplay => false;
    protected virtual string UnavailableError => "agent_unavailable";
    protected virtual string StatusTimeoutError => "center_timeout";
    private volatile bool visible = true;
    public void SetVisible(bool value) => visible = value;
    public virtual bool IsVisible => visible;
    public virtual bool NeedsLocalPermission => false;
    public virtual void ManageLocalPermission() { }
    public virtual BackgroundAccess Background => BackgroundAccess.Unsupported;
    public virtual bool CanRequestBackground => false;
    public virtual bool OemBatteryControl => false;
    public virtual void RequestBackground() { }
    public virtual bool SystemVpn => false;
    public virtual Task<bool> StartAsync(CancellationToken cancel) => Task.FromResult(false);
    protected virtual string? Csrf => null;
    protected virtual void HandleSession(Request command, ControlResponse response) {}
    protected virtual void ForgetSession() {}
    public abstract void Dispose();

    protected static int InvitationLimit(bool pairing) => pairing ? PairQr.MaxText : 8192;
    protected const int PairPictureLimit = PairQr.MaxImageBytes;
    protected static string DecodePairImage(byte[] bytes) => PairQr.ReadImage(bytes);

    public virtual bool CanScanPair => false;
    public virtual Task<string?> ScanPairAsync(CancellationToken cancel) => Task.FromResult<string?>(null);
    public virtual bool TryDownloadPair(byte[] bytes, string name, bool png) => false;
    public virtual Task<bool> CopyPairImageAsync(byte[] png) => Task.FromResult(false);
    public virtual Task<string?> PastePairImageAsync(CancellationToken cancel) => Task.FromResult<string?>(null);

    public virtual async Task<string?> PickPairImageAsync(StorageProvider files, CancellationToken cancel)
    {
        if (!files.IsSupported) throw new NotSupportedException();
        var options = new FilePickerOptions
        {
            Title = "选择配对二维码",
            FileTypes = { new FilePickerFileType("二维码图片")
            {
                Patterns = { "*.png", "*.jpg", "*.jpeg" },
                MimeTypes = { "image/png", "image/jpeg" },
                AppleUniformTypeIdentifiers = { "public.png", "public.jpeg" }
            }}
        };
        var file = await files.OpenFileAsync(options).WaitAsync(cancel).ConfigureAwait(false);
        if (file == null) return null;
        if (await file.GetSizeAsync().ConfigureAwait(false) is 0 or > PairQr.MaxImageBytes)
            throw new InvalidDataException();
        await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        return await ReadPairImageAsync(stream, cancel).ConfigureAwait(false);
    }

    // A picker may report an unknown or inaccurate size. Bound the stream
    // separately from the pixel limit enforced before decoding the image.
    protected static async Task<string> ReadPairImageAsync(Stream stream, CancellationToken cancel)
    {
        using var image = new MemoryStream();
        byte[] block = new byte[32 * 1024];
        int count;
        while ((count = await stream.ReadAsync(block, cancel).ConfigureAwait(false)) != 0)
        {
            if (image.Length + count > PairQr.MaxImageBytes) throw new InvalidDataException();
            image.Write(block, 0, count);
        }
        return await Task.Run(() => PairQr.ReadImage(image.ToArray()), cancel).ConfigureAwait(false);
    }

    public virtual async Task<string?> PickInvitationAsync(StorageProvider files, CancellationToken cancel, bool pairing=false)
    {
        if (!files.IsSupported) throw new NotSupportedException();
        var file = await files.OpenFileAsync(new FilePickerOptions { Title = pairing?"选择配对文件":"选择 AwaConnect 邀请" })
            .WaitAsync(cancel).ConfigureAwait(false);
        if (file == null) return null;
        long? size = await file.GetSizeAsync().ConfigureAwait(false);
        if (size is <= 0 || size > InvitationLimit(pairing))
            throw new InvalidDataException();
        await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        return await ReadInvitationAsync(stream, cancel, pairing).ConfigureAwait(false);
    }

    // Never trust a picker or document provider's declared length.
    protected static async Task<string> ReadInvitationAsync(Stream stream, CancellationToken cancel, bool pairing)
    {
        int limit=InvitationLimit(pairing);
        byte[] bytes = new byte[limit + 1];
        try
        {
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, cancel).ConfigureAwait(false);
            if (count==0 || count>limit) throw new InvalidDataException();
            return new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF');
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static readonly Request StatusRequest = new("status");
    private static readonly byte[] StatusBody = JsonSerializer.SerializeToUtf8Bytes(StatusRequest, AgentJson.Default.Request);

    public Task<StatusReply> GetStatusAsync(CancellationToken cancel) =>
        SendCoreAsync(StatusRequest, AgentJson.Default.StatusReply, StatusReply.Fail, cancel);

    public Task<Reply> SendAsync(Request command, CancellationToken cancel = default) =>
        SendCoreAsync(command, AgentJson.Default.Reply, Reply.Fail, cancel);

    private async Task<T> SendCoreAsync<T>(Request command, JsonTypeInfo<T> type, Func<string,T> fail,
        CancellationToken cancel) where T : ControlResponse
    {
        if (RequiresLogin && command.Op != null) return fail("auth_required");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(command.Op switch {
            "status"=>3, "discover" when command.Retry==true=>31, "checkMoonlight"=>31, _=>15
        }));
        byte[]? buffer = null;
        try
        {
            var (http, key) = await GetChannelAsync(timeout.Token).ConfigureAwait(false);
            // Only the immutable, credential-free status command is shared.
            if (!ReferenceEquals(command, StatusRequest))
                buffer = JsonSerializer.SerializeToUtf8Bytes(command, AgentJson.Default.Request);
            using var request = new HttpRequestMessage(HttpMethod.Post, command.Op == null ? "/v1/login" : "/v1/api");
            request.Content = new ByteArrayContent(buffer ?? StatusBody);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Awa-Request", "1");
            if (!string.IsNullOrEmpty(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (Csrf is { Length: > 0 } csrf) request.Headers.Add("X-Awa-Csrf", csrf);
            // Keep HttpClient's 2 MiB limit, including responses with no Content-Length.
            // Read its buffered content as a stream instead of copying it into a new byte[].
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var data = await JsonSerializer.DeserializeAsync(body, type, timeout.Token).ConfigureAwait(false);
            if (data == null || data.Ok != response.IsSuccessStatusCode ||
                data is StatusReply { Ok:true, Data:not { Api:1 } }) return fail("invalid_response");
            HandleSession(command, data);
            return data;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or HttpRequestException
            or InvalidOperationException or JsonException or FormatException or TimeoutException or System.Net.Sockets.SocketException)
        {
            return fail(e switch {
                JsonException => "invalid_response",
                UnauthorizedAccessException => "insecure_permissions",
                OperationCanceledException when !cancel.IsCancellationRequested =>
                    command.Op == "status" ? StatusTimeoutError : "center_timeout",
                _ => UnavailableError
            });
        }
        finally
        {
            if (buffer != null) CryptographicOperations.ZeroMemory(buffer);
            // A network failure must not leave a "logged out" tab authenticated.
            if (command.Op == "logout") ForgetSession();
        }
    }
}
