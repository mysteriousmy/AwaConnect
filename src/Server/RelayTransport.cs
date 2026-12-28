using System.IO.Pipelines;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace AwaConnect.Server;

// The reader and writer have independent lifetimes. End-to-end TLS owns
// graceful close. The relay handles opaque records on all carriers.
internal sealed class RelayTransport : IAsyncDisposable
{
    public const string Protocol = "awaconnect-stream-v1";
    private readonly Stream? stream;
    private readonly WebSocket? socket;
    public PipeReader? Input { get; }
    public PipeWriter? Output { get; }

    public RelayTransport(Stream stream) => this.stream = stream;
    private RelayTransport(WebSocket socket) => this.socket = socket;
    internal RelayTransport(PipeReader input, PipeWriter output) => (Input, Output) = (input, output);

    public static async Task<RelayTransport> OpenAsync(HttpContext context)
    {
        if (context.WebSockets.IsWebSocketRequest)
            return new RelayTransport(await context.WebSockets.AcceptWebSocketAsync(Protocol));

        if (HttpProtocol.IsHttp2(context.Request.Protocol))
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = null; // Only after Broker.Reserve, subject to RelayBudget.
            if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate)
                rate.MinDataRate = null;
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.ContentType = "application/octet-stream";
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.BodyWriter.FlushAsync(context.RequestAborted);
            return new RelayTransport(context.Request.BodyReader, context.Response.BodyWriter);
        }
        context.Response.Headers.Upgrade = Protocol;
        return new RelayTransport(await context.Features.GetRequiredFeature<IHttpUpgradeFeature>().UpgradeAsync());
    }

    public static bool Valid(HttpContext context)
    {
        var request = context.Request;
        if (HttpProtocol.IsHttp2(request.Protocol))
            return HttpMethods.IsPost(request.Method) && request.ContentLength == null &&
                request.ContentType == "application/octet-stream" && request.Headers["Awa-Protocol"].ToString() == Protocol;
        if (!HttpMethods.IsGet(request.Method)) return false;
        return context.WebSockets.IsWebSocketRequest ?
            context.WebSockets.WebSocketRequestedProtocols.Contains(Protocol) :
            context.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true && request.Headers.Upgrade.ToString() == Protocol;
    }

    // HTTP/2 is forwarded through the request/response pipes directly.
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        socket == null ? stream!.ReadAsync(buffer, cancellationToken) : ReadFrameAsync(socket, buffer, cancellationToken);

    private static async ValueTask<int> ReadFrameAsync(WebSocket socket, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var frame = await socket.ReceiveAsync(buffer, cancellationToken);
        if (frame.MessageType == WebSocketMessageType.Close) return 0;
        if (frame.MessageType != WebSocketMessageType.Binary || frame.Count == 0)
            throw new IOException("Invalid relay frame");
        return frame.Count;
    }
    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
        socket != null ? socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken)
            : stream!.WriteAsync(buffer, cancellationToken);
    public Task FlushAsync(CancellationToken cancellationToken) =>
        stream?.FlushAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        // Kestrel owns both HTTP/2 pipes and completes them with the request.
        socket?.Dispose();
        return stream?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
