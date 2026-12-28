using System.Net;
using System.Security.Authentication;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace AwaConnect.Server;

internal static class Host
{
    public static async Task RunAsync(Registry storage, AdminBinding? binding = null, int? quicPort = null, int stunAltPort = 0)
    {
        using var exclusive = storage.AcquireServiceLock();
        storage.PreparePersonal();
        using var certificates = new Certificates(storage.Home);
        var config = storage.Config;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        // Only the operator's instance.json may create listeners. Ignore ambient
        // Kestrel endpoints, hosting URLs and settings from the working directory.
        builder.Configuration.Sources.Clear();
        builder.Services.ConfigureHttpJsonOptions(options => Wire.Configure(options.SerializerOptions).TypeInfoResolverChain.Insert(0, ServerJson.Default));
        builder.Services.Configure<HostOptions>(opts => opts.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.Logging.ClearProviders(); // Never log request paths, authorization or application payloads.
        builder.Services.AddSingleton(storage);
        builder.Services.AddSingleton(certificates);
        builder.Services.AddSingleton<Broker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Broker>());
        builder.Services.AddHostedService<Discovery>();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("login", w =>
            {
                w.PermitLimit = 20;
                w.Window = TimeSpan.FromMinutes(1);
            });
            options.AddPolicy("personal", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.ClientCertificate is { } leaf ? Certificates.Id(leaf) : "anonymous", _ =>
                    new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
            options.AddPolicy("enroll", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "local", _ =>
                    new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
            options.AddPolicy("renew", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.ClientCertificate is { } leaf ? Certificates.Id(leaf) : "anonymous", _ =>
                    new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1) }));
            options.AddPolicy("path", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.ClientCertificate is { } leaf ? Certificates.Id(leaf) : "anonymous", _ =>
                    new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 4096;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
            options.Limits.MaxConcurrentConnections = 512;
            options.Limits.MaxConcurrentUpgradedConnections = 384;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(6);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            options.Listen(IPAddress.Parse(config.Listen), config.Address.Port, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(https =>
                {
                    https.SslProtocols = SslProtocols.Tls13;
                    https.HandshakeTimeout = TimeSpan.FromSeconds(8);
                    https.ServerCertificate = certificates.Server;
                    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    https.ClientCertificateValidation = (cert, _, _) => certificates.Validate(cert);
                    https.OnAuthenticate = (_, options) =>
                    {
                        options.AllowTlsResume = false;
                        options.AllowRenegotiation = false;
                    };
                });
            });
        });
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (context.Request.QueryString.HasValue || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (context.Request.Path == "/v1/personal/sync")
            {
                if (context.Connection.ClientCertificate == null) { context.Response.StatusCode = 401; return; }
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    size.MaxRequestBodySize = 256 * 1024;
            }
            try { await next(context); }
            catch (Exception) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 500;
                await context.Response.WriteAsJsonAsync(new Failure("unavailable"), Wire.Context.Failure);
            }
        });
        app.UseRateLimiter();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.MapGet("/healthz", (Broker broker) =>
            Results.StatusCode(broker.Ready ? StatusCodes.Status204NoContent : StatusCodes.Status503ServiceUnavailable));
        app.MapPost("/v1/enroll", (EnrollmentRequest input, Registry registry, Certificates issuer) =>
        {
            var issued = registry.Enroll(input, issuer);
            return issued == null ? Results.Json(new Failure("invalid_invitation"), Wire.Context.Failure, statusCode: 403) : Results.Json(issued, Wire.Context.EnrollmentResponse);
        }).RequireRateLimiting("enroll").WithName("Enroll").Produces<EnrollmentResponse>().Produces<Failure>(403);
        app.MapPost("/v1/renew", (HttpContext context, Registry registry, Certificates issuer) =>
        {
            if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
                return Results.BadRequest(new Failure("invalid_request"));
            if (context.Connection.ClientCertificate is not { } cert) return Results.Unauthorized();
            var issued = registry.Renew(cert, issuer);
            return issued == null ? Results.Json(new Failure("renewal_refused"), Wire.Context.Failure, statusCode: 403) : Results.Json(issued, Wire.Context.EnrollmentResponse);
        }).RequireRateLimiting("renew").WithName("Renew").Produces<EnrollmentResponse>().Produces<Failure>(403);
        app.MapPost("/v1/personal/login", (PersonalLogin input, Registry registry, Certificates issuer, Broker broker) =>
        {
            var receipt = registry.PersonalEnroll(input, issuer);
            if (receipt == null) return AdminHost.Error("invalid_credentials", 403);
            broker.PersonalChanged(registry.PersonalAccount?.Manager);
            return Results.Json(receipt, Wire.Context.LoginReceipt);
        }).RequireRateLimiting("login");
        app.MapPost("/v1/personal/transfer", (HttpContext context, Registry registry, TransferProof input, Broker broker) =>
        {
            if (Identify(context, registry) is not { } id || registry.ConfirmTransfer(id, input.Code) is not { } receipt)
                return AdminHost.Error("invalid_code", 403);
            broker.PersonalChanged();
            return Results.Json(receipt, Wire.Context.TransferReceipt);
        }).RequireRateLimiting("personal");
        app.MapPost("/v1/personal/sync", (HttpContext context, Registry registry, SharedReport report) =>
        {
            if (Identify(context, registry) is not { } id) return Results.Unauthorized();
            var state = registry.Sync(id, report);
            return state == null ? AdminHost.Error("personal_disabled", 403) : Results.Json(state, Wire.Context.PersonalSync);
        }).RequireRateLimiting("personal");
        app.MapPost("/v1/personal/review", (HttpContext context, Registry registry, DeviceReview review, Broker broker) =>
        {
            if (Identify(context, registry) is not { } id || !registry.Review(review, id))
                return AdminHost.Error("invalid_code", 403);
            broker.PersonalChanged();
            return Results.NoContent();
        }).RequireRateLimiting("personal");
        app.MapGet("/v1/control", ControlAsync);
        app.MapGet("/v1/path/tcp", ObserveTcp).RequireRateLimiting("path");
        app.MapGet("/v1/relay", RelayAsync);
        app.MapPost("/v1/relay", RelayAsync);
        var coordinator = app.Services.GetRequiredService<Broker>();
        coordinator.AlternatePort = stunAltPort;
        using var firewall = new ServerFirewall(storage.Home);
        using var quic = new QuicListener(storage, certificates, coordinator, firewall, quicPort, app.Lifetime.ApplicationStopping);
        quic.Start();
        Console.WriteLine($"AwaConnect · {config.Endpoint} · {storage.Fingerprint}");
        await using var admin = binding == null ? null : AdminHost.Create(binding, storage, coordinator, certificates, quic);
        storage.ResetAdmin(admin != null);
        try
        {
            if (admin != null)
            {
                await admin.StartAsync();
                Console.WriteLine($"管理后台 · {binding!.Origin}");
            }
            using var started = app.Lifetime.ApplicationStarted.Register(() => quic.PublishFirewall());
            await app.RunAsync();
        }
        finally
        {
            if (admin != null)
            {
                await admin.StopAsync();
                storage.ResetAdmin(false);
            }
        }
    }

    private static string? Identify(HttpContext context, Registry registry)
    {
        var certificate = context.Connection.ClientCertificate;
        if (certificate == null) { context.Response.StatusCode = 401; return null; }
        if (certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
        { context.Response.StatusCode = 403; return null; }
        var id = Certificates.Id(certificate);
        var status = registry.State(id);
        if (status == "approved") return id;
        context.Response.StatusCode = status == "pending" ? 425 : 403;
        return null;
    }

    // The result goes only to the authenticated caller over this socket.
    // Never use a forwarded address, a client-supplied port, or an ID in a
    // query parameter. The broker's normal grant still gates the exchange.
    private static Task ObserveTcp(HttpContext context, Registry registry)
    {
        if (Identify(context, registry) == null) return Task.CompletedTask;
        if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding") ||
            context.Connection.RemoteIpAddress is not { } address || context.Connection.RemotePort is < 1024 or > 65535)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return Task.CompletedTask;
        }
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        context.Response.Headers["Awa-Observed-Tcp"] = new IPEndPoint(address, context.Connection.RemotePort).ToString();
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    private static async Task ControlAsync(HttpContext context, Registry registry, Broker broker)
    {
        var id = Identify(context, registry);
        if (id == null) return;
        var run = context.Request.Headers["Awa-Run"].ToString();
        if (!context.WebSockets.IsWebSocketRequest || !context.WebSockets.WebSocketRequestedProtocols.Contains(Wire.Version) ||
            (run.Length != 0 && !Wire.IsHex(run, 32)))
        { context.Response.StatusCode = 400; return; }
        if (context.Request.Headers["Awa-Path"] == "tcp-v1")
            context.Response.Headers["Awa-Path"] = "tcp-v1";
        using var ws = await context.WebSockets.AcceptWebSocketAsync(Wire.Version);
        var client = new Control(id, ws, new DateTimeOffset(context.Connection.ClientCertificate!.NotAfter).ToUnixTimeSeconds(),
            run.Length == 0 ? null : run) {
            Extended = context.Request.Headers["Awa-Features"].ToString() == "personal-v1",
            Traversal = context.Request.Headers["Awa-Traversal"].ToString() == "check-v1",
            ReciprocalV2 = context.Request.Headers["Awa-Traversal-Plan"].ToString() == "reciprocal-v2",
            AdaptiveChecks = context.Request.Headers["Awa-Traversal-Adaptive"].ToString() == "1",
            RotatingChecks = context.Request.Headers["Awa-Traversal-Rotation"].ToString() == "1",
            SingleObserverChecks = context.Request.Headers["Awa-Traversal-Single"].ToString() == "1",
            SharedObserver = context.Request.Headers["Awa-Traversal-Observer"].ToString() == "shared-v1",
            ExpandedChecks = context.Request.Headers["Awa-Traversal-Mutual"].ToString() == "40",
            WideTraversal = context.Request.Headers["Awa-Traversal-Pool"].ToString() == "24"
        };
        broker.Add(client);
        try { await client.RunAsync(broker.Receive, context.RequestAborted); }
        finally { broker.Remove(client); }
    }

    private static async Task RelayAsync(HttpContext context, Registry registry, Broker broker)
    {
        var id = Identify(context, registry);
        if (id == null) return;
        var sid = context.Request.Headers["Awa-Session"].ToString();
        if (!RelayTransport.Valid(context) || !Wire.IsHex(sid, 32))
        { context.Response.StatusCode = 400; return; }
        var reservation = broker.Reserve(id, sid);
        if (reservation is not { } pair) { context.Response.StatusCode = 403; return; }
        try
        {
            await using var stream = await RelayTransport.OpenAsync(context);
            await pair.Item1.AttachAsync(pair.Item2, stream, context.RequestAborted);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException or System.Net.WebSockets.WebSocketException) { }
        finally { pair.Item1.Stop(); }
    }
}
