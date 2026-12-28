using System.IO.Compression;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace AwaConnect.Server;

/// <summary>Short-lived proof of local operator access.</summary>
internal sealed record AdminLogin(string? Code = null, string? Account = null, string? Password = null);
/// <summary>Single-owner browser session, valid until the indicated Unix time.</summary>
internal sealed record AdminSession(string Token, long Expires);
/// <summary>One-use enrollment lifetime, in seconds.</summary>
internal sealed record NewInvite(int Seconds);
/// <summary>Device identity and the requested new state.</summary>
internal sealed record DeviceChange(string Id, string State);
/// <summary>Aggregate relay concurrency and Mbps, plus the byte limit for one pair.</summary>
internal sealed record RelayLimits(int MaxRelays, int RelayMbps, long RelayBytes);
/// <summary>Opaque management reference to an active relay pair.</summary>
internal sealed record StopRelay(string Reference);
/// <summary>Non-secret operator view of this instance and its current activity.</summary>
internal sealed record AdminView(string Version, string Fingerprint, long Now, long HttpsExpires,
    Instance Config, NetworkView Network, Device[] Devices, DeviceLabel[] Labels, int Invitations, AuditItem[] Recent,
    string Title, string Account, string Driver, int? QuicPort = null,
    bool QuicFixed = false, bool QuicSupported = false, int StunAltPort = 0);

internal sealed record AdminBinding(int Port, Uri Origin, bool Unix, bool Bridge = false)
{
    internal static AdminBinding? Parse(int port, string? origin, bool unix, int servicePort, bool bridge = false)
    {
        if (bridge && unix) throw new CommandError("管理后台不能同时使用容器桥接和 Unix 套接字");
        if (port == 0 && origin == null && !unix) return null;
        if (port is < 1024 or > 65535 || port == servicePort)
            throw new ArgumentException("管理端口须在 1024 至 65535 之间，并与设备端口分开");
        var address = origin == null ? new Uri($"http://127.0.0.1:{port}") : Registry.EndpointOrigin(origin);
        return new(port, address, unix, bridge);
    }
}

internal static class AdminHost
{
    internal static IResult Error(string code, int status = 400) =>
        Results.Json(new Failure(code), Wire.Context.Failure, statusCode: status);

    private static string? Token(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
    }

    // A separate Kestrel pipeline means that even a forged Host or proxy header
    // on the public mTLS listener can never select an administrative endpoint.
    internal static WebApplication Build(AdminBinding binding, string home, Registry? store,
        int? quicOverride = null, int stunAltPort = 0)
    {
        // A Docker bridge needs a non-loopback listener inside the container.
        // Never make an unauthenticated first-run wizard reachable this way.
        if (binding.Bridge && store == null)
            throw new CommandError("容器桥接不允许开放安装向导，请先设置 AWA_SETUP=true 和管理员密码");
        if (!AdminFiles.Available)
            throw new CommandError("缺少管理页面，请运行 scripts/build-server.sh 重新发布中心");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o =>
            Wire.Configure(o.SerializerOptions).TypeInfoResolverChain.Insert(0, ServerJson.Default));
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddFixedWindowLimiter("login", w =>
            {
                w.PermitLimit = 10;
                w.Window = TimeSpan.FromMinutes(1);
            });
            o.AddFixedWindowLimiter("operation", w =>
            {
                w.PermitLimit = 60;
                w.Window = TimeSpan.FromMinutes(1);
            });
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 12288;
            options.Limits.MaxRequestHeadersTotalSize = 12288;
            options.Limits.MaxConcurrentConnections = 48;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(6);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            if (binding.Unix)
                options.ListenUnixSocket(Path.Combine(home, "admin.sock"), l => l.Protocols = HttpProtocols.Http1);
            else options.Listen(binding.Bridge ? IPAddress.Any : IPAddress.Loopback,
                binding.Port, l => l.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        var origin = binding.Origin.GetLeftPart(UriPartial.Authority);
        app.Use(async (ctx, next) =>
        {
            var req = ctx.Request;
            var res = ctx.Response;
            res.Headers.CacheControl = "no-store";
            res.Headers.XContentTypeOptions = "nosniff";
            res.Headers.XFrameOptions = "DENY";
            res.Headers["Referrer-Policy"] = "same-origin";
            res.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            res.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            bool post = HttpMethods.IsPost(req.Method);
            bool api = req.Path.StartsWithSegments("/api");
            if (!string.Equals(req.Host.Value, binding.Origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                req.QueryString.HasValue || req.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site" ||
                ((post || req.Headers.ContainsKey("Origin")) && req.Headers.Origin.ToString() != origin) ||
                (api && req.Headers["X-Awa-Admin"].ToString() != "1"))
            {
                res.StatusCode = 403;
                return;
            }
            if (post && !req.HasJsonContentType())
            {
                res.StatusCode = 415;
                return;
            }
            try
            {
                bool publicRoute = HttpMethods.IsGet(req.Method) && (req.Path.Value == "/api/site" || store != null && req.Path.Value == "/api/connect") ||
                    post && (store == null ? req.Path.Value is "/api/setup/test" or "/api/setup/install" :
                        req.Path.Value == "/api/session");
                if (api && !publicRoute && (store == null || !store.Authorized(Token(ctx))))
                {
                    res.StatusCode = 401;
                    return;
                }
                await next(ctx);
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (!res.HasStarted) { res.StatusCode = ex.StatusCode; }
            catch (ArgumentException) when (!res.HasStarted) { await Error("invalid_request").ExecuteAsync(ctx); }
            catch (Exception) when (!res.HasStarted) { await Error("unavailable", 503).ExecuteAsync(ctx); }
        });
        app.UseRateLimiter();
        app.MapGet("/", (HttpContext ctx) => AdminFiles.Send(ctx, "index.html"));
        app.MapGet("/assets/{file}", (HttpContext ctx, string file) => AdminFiles.Send(ctx, file));
        app.MapGet("/api/site", () =>
        {
            var site = store?.Site;
            return Results.Json(new SiteInfo(site?.Title ?? "AwaConnect", site == null,
                site?.Credential.Length > 0, site == null ? QuicRelay.Linked : null,
                site == null ? quicOverride : null, site == null ? stunAltPort : null), Wire.Context.SiteInfo);
        });
        return app;
    }

    internal static WebApplication Create(AdminBinding binding, Registry store, Broker broker, Certificates certs, QuicListener quic)
    {
        var app = Build(binding, store.Home, store);
        app.MapPost("/api/session", (AdminLogin input) =>
        {
            var session = input switch
            {
                { Code: not null, Account: null, Password: null } => store.Login(input.Code),
                { Code: null, Account: not null, Password: not null } => store.LoginPassword(input.Account, input.Password),
                _ => null
            };
            return session == null ? Error(input.Code == null ? "invalid_credentials" : "invalid_code", 401)
                : Results.Json(session, Wire.Context.AdminSession);
        }).RequireRateLimiting("login").WithName("Login");
        var api = app.MapGroup("/api");
        // Public bootstrap contains only the root certificate and device origin.
        // The device never sends its login password to the management origin.
        api.MapGet("/connect", () => store.PersonalAccount is { Credential.Length: > 0 }
            ? Results.Json(store.Card, Wire.Context.CenterCard) : Error("personal_disabled", 404));
        api.MapGet("/personal", () => Results.Json(store.PersonalOverview(), Wire.Context.PersonalView));
        api.MapPost("/personal/account", (PersonalAccount input) =>
        {
            store.ConfigurePersonal(input);
            broker.PersonalChanged();
            return Results.NoContent();
        }).RequireRateLimiting("login");
        api.MapPost("/personal/transfer", (ManagerChange input) => store.StartTransfer(input.Id) is { } transfer
            ? Results.Json(transfer, Wire.Context.TransferCode) : Error("device_changed", 409))
            .RequireRateLimiting("operation");
        api.MapPost("/personal/review", (DeviceReview input) =>
        {
            if (!store.Review(input)) return Error("invalid_code", 409);
            broker.PersonalChanged();
            return Results.NoContent();
        }).RequireRateLimiting("operation");
        api.MapPost("/personal/manager", (ManagerChange input) =>
        {
            if (!store.SetManager(input.Id)) return Error("device_changed", 409);
            broker.PersonalChanged();
            return Results.NoContent();
        }).RequireRateLimiting("operation");
        api.MapPost("/personal/stop", (ShareStop input) =>
        {
            if (!store.StopShare(input)) return Error("device_changed", 409);
            broker.PersonalChanged(input.Device);
            return Results.NoContent();
        }).RequireRateLimiting("operation");
        api.MapPost("/logout", (HttpContext ctx) =>
        {
            store.LockAdmin(Token(ctx));
            return Results.NoContent();
        }).WithName("Logout");
        api.MapGet("/state", () =>
        {
            var site = store.Site;
            return Results.Json(new AdminView(Program.Version, store.Fingerprint, Wire.Now,
                new DateTimeOffset(certs.Server.NotAfter).ToUnixTimeSeconds(), store.Config, broker.Network(),
                store.Devices(), store.Labels(), store.InvitationCount(), store.History(8),
                site.Title, site.Account, store.Driver, broker.QuicPort, quic.Fixed, QuicRelay.Linked,
                broker.AlternatePort), Wire.Context.AdminView);
        }).WithName("Overview");
        api.MapPost("/owner", (OwnerChange change, HttpContext ctx) =>
            store.ChangeOwner(change, Token(ctx)) ? Results.NoContent() : Error("invalid_proof", 400))
            .RequireRateLimiting("login").WithName("UpdateOwner");
        api.MapGet("/audit", () => Results.Json(store.History(), Wire.Context.AuditItemArray)).WithName("History");
        var actions = api.MapGroup("").RequireRateLimiting("operation");
        actions.MapPost("/invitations", (NewInvite request) =>
            Results.Json(store.Invite(request.Seconds), Wire.Context.Invitation, statusCode: 201)).WithName("CreateInvite");
        actions.MapPost("/invitations/cancel", () =>
            Results.Json(new CancellationCount(store.CancelInvitations()), Wire.Context.CancellationCount)).WithName("CancelInvites");
        actions.MapPost("/devices/state", (DeviceChange request) =>
            store.Transition(request.Id, request.State) ? Results.NoContent() : Error("device_changed", 409))
            .WithName("ChangeDevice");
        actions.MapPost("/devices/label", (DeviceLabel request) =>
            store.Annotate(request) ? Results.NoContent() : Error("invalid_label")).WithName("LabelDevice");
        actions.MapPost("/relay/limits", (RelayLimits request) =>
            broker.TrySetLimits(request) ? Results.NoContent() : Error("relay_busy", 409)).WithName("UpdateLimits");
        actions.MapPost("/relay/quic", (QuicChange request) => quic.Change(request)).WithName("UpdateQuicRelay");
        actions.MapPost("/relay/stop", (StopRelay request) =>
            broker.StopRelay(request.Reference) ? Results.NoContent() : Error("relay_ended", 409)).WithName("StopRelay");
        return app;
    }
}

internal static class AdminFiles
{
    private static readonly System.Reflection.Assembly Assembly = typeof(AdminHost).Assembly;
    internal static bool Available => Assembly.GetManifestResourceInfo("Admin.index.html.br") != null;

    internal static async Task Send(HttpContext ctx, string file)
    {
        var response = ctx.Response;
        var mime = file switch
        {
            "index.html" when ctx.Request.Path == "/" => "text/html; charset=utf-8",
            _ when file.EndsWith(".js", StringComparison.Ordinal) => "text/javascript; charset=utf-8",
            _ when file.EndsWith(".css", StringComparison.Ordinal) => "text/css; charset=utf-8",
            _ when file.EndsWith(".svg", StringComparison.Ordinal) => "image/svg+xml",
            _ => null
        };
        if (mime == null || file.Length > 128 || file.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
        {
            response.StatusCode = 404;
            return;
        }
        using var stream = Assembly.GetManifestResourceStream("Admin." + file + ".br");
        if (stream == null) { response.StatusCode = 404; return; }
        response.ContentType = mime;
        response.Headers.Vary = "Accept-Encoding";
        if (file != "index.html") response.Headers.CacheControl = "public,max-age=31536000,immutable";
        if (ctx.Request.GetTypedHeaders().AcceptEncoding?.Any(e =>
                e.Value.Equals("br", StringComparison.OrdinalIgnoreCase) && e.Quality != 0) == true)
        {
            response.Headers.ContentEncoding = "br";
            response.ContentLength = stream.Length;
            await stream.CopyToAsync(response.Body, ctx.RequestAborted);
            return;
        }
        using var plain = new BrotliStream(stream, CompressionMode.Decompress);
        await plain.CopyToAsync(response.Body, ctx.RequestAborted);
    }
}
