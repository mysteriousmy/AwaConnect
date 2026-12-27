using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace AwaConnect.Server;

// The reader and writer have independent lifetimes. End-to-end TLS owns
// graceful close. The relay handles opaque records on all carriers.
internal sealed class RelayTransport(Stream? input, Stream? output, WebSocket? socket = null) : Stream
{
    public const string Protocol = "awaconnect-stream-v1";

    public static async Task<Stream> OpenAsync(HttpContext context)
    {
        if (context.WebSockets.IsWebSocketRequest)
            return new RelayTransport(null, null, await context.WebSockets.AcceptWebSocketAsync(Protocol));

        if (HttpProtocol.IsHttp2(context.Request.Protocol))
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = null; // Only after Broker.Reserve, subject to RelayBudget.
            if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate)
                rate.MinDataRate = null;
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.ContentType = "application/octet-stream";
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            return new RelayTransport(context.Request.Body, context.Response.Body);
        }
        context.Response.Headers.Upgrade = Protocol;
        return await context.Features.GetRequiredFeature<IHttpUpgradeFeature>().UpgradeAsync();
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

    // HTTP/2 has no frame conversion. Pass through the stream's original
    // ValueTask even when a read must wait for the next network packet.
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        socket == null ? input!.ReadAsync(buffer, cancellationToken) : ReadFrameAsync(socket, buffer, cancellationToken);

    private static async ValueTask<int> ReadFrameAsync(WebSocket socket, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var frame = await socket.ReceiveAsync(buffer, cancellationToken);
        if (frame.MessageType == WebSocketMessageType.Close) return 0;
        if (frame.MessageType != WebSocketMessageType.Binary || frame.Count == 0)
            throw new IOException("Invalid relay frame");
        return frame.Count;
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        socket != null ? socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken)
            : output!.WriteAsync(buffer, cancellationToken);
    public override Task FlushAsync(CancellationToken cancellationToken) =>
        output?.FlushAsync(cancellationToken) ?? Task.CompletedTask;
    protected override void Dispose(bool disposing)
    {
        if (disposing) socket?.Dispose();
        base.Dispose(disposing);
    }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
