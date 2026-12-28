using System.Net;
using System.Net.Sockets;

namespace AwaConnect.Server;

internal sealed record SiteInfo(string Title, bool Setup, bool PasswordEnabled,
    bool? QuicSupported = null, int? QuicOverride = null, int? StunAltPort = null);
internal sealed record StorageTest(StorageSettings Storage);
internal sealed record Installation(string Title, string Account, string Password,
    StorageSettings Storage, string Endpoint, string Listen, int StunPort, bool Relay,
    PersonalAccount? Personal = null, int? QuicPort = null)
{
    public override string ToString() => "Installation (credentials omitted)";
}

// The setup listener is loopback-only (or a private Unix socket) and has
// no device, session or management routes. Stop it once the instance exists.
internal sealed class FirstRun(string home, AdminBinding binding, int? quicPort = null, int stunAltPort = 0)
{
    private readonly TaskCompletionSource<bool> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();

    private IResult CheckStorage(StorageSettings settings)
    {
        settings.Validate();
        try
        {
            if (!settings.Local)
            {
                using var database = new CenterDatabase(home, settings, pooling: false);
                database.CheckEmpty(settings);
            }
            return Results.NoContent();
        }
        catch (DatabaseInUseException) { return AdminHost.Error("database_not_empty", 409); }
        catch (Exception) { return AdminHost.Error("database_unavailable", 422); }
    }

    private IResult Install(Installation request)
    {
        var uri = Registry.EndpointOrigin(request.Endpoint);
        var settings = new Instance(uri.AbsoluteUri.TrimEnd('/'), request.Listen, request.StunPort, request.Relay, 120)
        {
            QuicPort = QuicRelay.InitialPort(request.Relay, quicPort ?? request.QuicPort)
        };
        if (settings.QuicPort != 0 && !QuicRelay.Linked) return AdminHost.Error("quic_unsupported");
        try
        {
            InstallLocked(home, request, settings, binding.Port, stunAltPort);
            completed.TrySetResult(true);
            return Results.NoContent();
        }
        catch (CommandError) { return AdminHost.Error("invalid_listener"); }
        catch (SocketException) { return AdminHost.Error("invalid_listener", 409); }
        catch (DatabaseInUseException) { return AdminHost.Error("database_not_empty", 409); }
        catch (ArgumentException) { throw; }
        catch (Exception) { return AdminHost.Error("installation_failed", 422); }
    }

    // Both the local wizard and unattended startup hold the same exclusive
    // lock and use exactly the same checks and descriptor-last commit.
    internal static void InstallLocked(string home, Installation request, Instance settings, int adminPort, int alternate = 0)
    {
        Owner.Validate(request.Title, request.Account);
        request.Storage.Validate();
        Registry.Validate(settings);
        int port = settings.Address.Port;
        if (port == adminPort || port < 1024 || settings.StunPort is > 0 and < 1024)
            throw new CommandError("设备端口须在 1024 至 65535 之间，TCP 不能与管理端口相同。STUN 可用 0 关闭");
        int quic = settings.QuicPort;
        Discovery.ValidatePort(alternate, settings, quic);
        var site = new SiteRow
        {
            Title = request.Title, Account = request.Account, Credential = Owner.Protect(request.Password)
        };
        var personal = request.Personal is { Enabled: true } input ? Registry.MakeAccount(input, site) : null;
        // Check port availability before any remote DDL or key installation.
        {
            var ip = IPAddress.Parse(settings.Listen);
            using var tcp = new TcpListener(ip, port);
            tcp.Start();
            using var udp = settings.StunPort == 0 ? null : new UdpClient(new IPEndPoint(ip, settings.StunPort));
            using var relay = quic == 0 ? null : new UdpClient(new IPEndPoint(ip, quic));
            using var second = alternate == 0 ? null : new UdpClient(new IPEndPoint(ip, alternate));
        }

        var stage = Path.Combine(home, ".initialize-" + Guid.NewGuid().ToString("N"));
        PrivateFiles.CreateDirectory(stage);
        try
        {
            Registry.Populate(stage, settings, request.Storage, site, personal: personal);
            // Verify that this exact native build can reopen the new store.
            using (var check = new Registry(stage, pooling: false))
            {
                if (check.Site.Account != site.Account || check.Site.Title != site.Title)
                    throw new InvalidOperationException("无法确认初始化结果");
            }
            // Commit the descriptor last. Never overwrite an existing file.
            foreach (var path in Directory.GetFiles(stage).OrderBy(p => Path.GetFileName(p) == "instance.json"))
                File.Move(path, Path.Combine(home, Path.GetFileName(path)));
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    private IResult Run(Func<IResult> operation)
    {
        if (!Monitor.TryEnter(gate)) return AdminHost.Error("setup_busy", 409);
        try
        {
            if (completed.Task.IsCompleted || File.Exists(Path.Combine(home, "instance.json")))
                return AdminHost.Error("already_initialized", 409);
            return operation();
        }
        finally { Monitor.Exit(gate); }
    }

    internal static FileStream LockEmpty(string home, bool unix = false)
    {
        void CheckDirectory()
        {
            foreach (string name in Directory.EnumerateFileSystemEntries(home).Select(p => Path.GetFileName(p)))
                if (name != "service.lock" && !(unix && name == "admin.sock"))
                    throw new CommandError("初始化需要一个空的私有目录，请检查现有实例和备份");
        }
        PrivateFiles.CreateDirectory(home);
        CheckDirectory();
        PrivateFiles.CheckFile(Path.Combine(home, "service.lock"), writable: true, optional: true);
        var handle = Registry.LockHome(home);
        try { CheckDirectory(); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal async Task<bool> StartAsync()
    {
        using var maintenance = LockEmpty(home, binding.Unix);
        await using var app = AdminHost.Build(binding, home, null, quicPort, stunAltPort);
        var setup = app.MapGroup("/api/setup").RequireRateLimiting("login");
        setup.MapPost("/test", (StorageTest input) => Run(() => CheckStorage(input.Storage)));
        setup.MapPost("/install", (Installation input) => Run(() => Install(input)));
        await app.StartAsync();
        Console.WriteLine($"请在浏览器中打开 {binding.Origin} 完成初始化");
        using var stopping = app.Lifetime.ApplicationStopping.Register(() => completed.TrySetResult(false));
        bool installed = await completed.Task;
        await app.StopAsync();
        return installed;
    }
}
