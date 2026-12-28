using System.Net;
using System.Net.Sockets;
using AwaConnect.Server;
using Xunit;

namespace AwaConnect.Tests;

public sealed class DeploymentTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("awa-bootstrap-").FullName;
    private readonly Dictionary<string, string> env = new()
    {
        ["AWA_HOST"] = "center.example.org",
        ["AWA_ADMIN_PASSWORD"] = "example admin passphrase"
    };

    private Deployment Options => new(key => env.GetValueOrDefault(key));
    private string Home => Path.Combine(root, "state");
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void NewNativeCentersChooseAQuicPortButLegacyDescriptorsRemainClosed()
    {
        Assert.Equal(QuicRelay.Linked ? 7444 : 0, QuicRelay.InitialPort(true,null));
        Assert.Equal(0, QuicRelay.InitialPort(false,null));
        Assert.Equal(0, QuicRelay.InitialPort(true,0));
        var cfg = new Instance("https://127.0.0.1:7443", "127.0.0.1", 7443, true, 120);
        var saved = System.Text.Json.JsonSerializer.Serialize(cfg,Wire.Context.Instance);
        Assert.DoesNotContain("quicPort",saved);
        Assert.Equal(0,System.Text.Json.JsonSerializer.Deserialize(saved,Wire.Context.Instance)!.QuicPort);
        env["AWA_QUIC_PORT"]="9444";
        Assert.Equal(9444, Options.Prepare().Config.QuicPort);
        Assert.Equal(0, Options.Prepare(0).Config.QuicPort);
        foreach (int invalid in new[]{-1, 1, 1023, 7443, 65536})
            Assert.Throws<CommandError>(() => Registry.Validate(cfg with { QuicPort = invalid }));
        Assert.Throws<CommandError>(() => Registry.Validate(cfg with { QuicPort = 7444, Relay = false }));
        Assert.Throws<CommandError>(() => Discovery.ValidatePort(7444,cfg,7444));
    }

    [Fact]
    public void SettingsHaveSafeNativeDefaultsAndSupportExplicitPorts()
    {
        var (request, config) = Options.Prepare();
        Assert.Equal("admin", request.Account);
        Assert.Equal("sqlite", request.Storage.Driver);
        Assert.Null(request.Personal);
        Assert.Equal(new Instance("https://center.example.org:7443", "127.0.0.1", 7443, true, 120), config);
        env.Remove("AWA_HOST");
        env["AWA_ENDPOINT"] = "https://[2001:db8::2]:8443/";
        env["AWA_LISTEN"] = "::";
        env["AWA_STUN_PORT"] = "0";
        env["AWA_RELAY"] = "false";
        env["AWA_LEASE_SECONDS"] = "75";
        env["AWA_MAX_RELAYS"] = "15";
        env["AWA_RELAY_MBPS"] = "25";
        env["AWA_RELAY_BYTES"] = "1048576";
        Assert.Equal(new Instance("https://[2001:db8::2]:8443", "::", 0, false, 75)
            { MaxRelays = 15, RelayMbps = 25, RelayBytes = 1048576 }, Options.Prepare().Config);
    }

    [Theory]
    [InlineData("HOST", "0.0.0.0")]
    [InlineData("HOST", "connect.example.org/router")]
    [InlineData("ENDPOINT", "https://other.example.org:7443")]
    [InlineData("PORT", "443")]
    [InlineData("ADMIN_PASSWORD", "")]
    [InlineData("ADMIN_PASSWORD_FILE", "missing")]
    [InlineData("PERSONAL_ACCOUNT", "devices")]
    [InlineData("PERSONAL_PASSWORD", "example device passphrase")]
    [InlineData("LEASE_SECONDS", "301")]
    [InlineData("RELAY", "typo")]
    [InlineData("STUN_PORT", "65536")]
    [InlineData("RELAY_MBPS", "100001")]
    [InlineData("RELAY_BYTES", "0")]
    [InlineData("MAX_RELAYS", "129")]
    [InlineData("DB_DRIVER", "typo")]
    [InlineData("DB_PASSWORD", "should never be logged")]
    public void RejectInvalidBootstrapBeforeWritingState(string key, string value)
    {
        env["AWA_" + key] = value;
        var error = Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 7450, 0));
        Assert.False(File.Exists(Path.Combine(Home, "instance.json")));
        Assert.DoesNotContain("should never be logged", error.Message);
        Assert.DoesNotContain("example admin passphrase", error.Message);
    }

    [Theory]
    [InlineData("postgresql", 5432)]
    [InlineData("mysql", 3306)]
    [InlineData("mariadb", 3306)]
    public void ExternalStoreRequiresTlsExceptOnLoopback(string driver, int port)
    {
        env["AWA_DB_DRIVER"] = driver;
        env["AWA_DB_HOST"] = "db.example.org";
        env["AWA_DB_NAME"] = "awaconnect";
        env["AWA_DB_USER"] = "app";
        env["AWA_DB_PASSWORD_FILE"] = Path.Combine(root, "db-password");
        File.WriteAllText(env["AWA_DB_PASSWORD_FILE"], " trailing space \r\n");
        var store = Options.Prepare().Request.Storage;
        Assert.Equal(port, store.Port);
        Assert.Equal(" trailing space ", store.Password);
        Assert.True(store.Tls);
        env["AWA_DB_TLS"] = "false";
        Assert.Throws<CommandError>(() => Options.Prepare());
        env["AWA_DB_HOST"] = "127.0.0.1";
        Assert.False(Options.Prepare().Request.Storage.Tls);
    }

    [Fact]
    public void FirstBootProtectsBothCredentialsAndRefusesToReplaceData()
    {
        if (OperatingSystem.IsWindows()) return;
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        env["AWA_PORT"] = port.ToString();
        env["AWA_STUN_PORT"] = "0";
        env["AWA_TITLE"] = "家庭中心";
        env["AWA_PERSONAL_ACCOUNT"] = "devices";
        env["AWA_PERSONAL_PASSWORD_FILE"] = Path.Combine(root, "device-pass");
        File.WriteAllText(env["AWA_PERSONAL_PASSWORD_FILE"], env["AWA_ADMIN_PASSWORD"]);
        Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 0, 0));
        File.WriteAllText(env["AWA_PERSONAL_PASSWORD_FILE"], "separate device password\n");
        Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 0, 0));
        Assert.False(File.Exists(Path.Combine(Home, "instance.json")));
        socket.Stop();
        Options.Bootstrap(Home, 0, 0);
        File.Delete(env["AWA_PERSONAL_PASSWORD_FILE"]);
        using var store = new Registry(Home, pooling: false);
        Assert.Equal("家庭中心", store.Site.Title);
        Assert.True(Owner.Verify(env["AWA_ADMIN_PASSWORD"], store.Site.Credential));
        Assert.True(Owner.Verify("separate device password", store.PersonalAccount!.Credential));
        string fingerprint = store.Fingerprint;
        env["AWA_ADMIN_PASSWORD"] = "another admin passphrase";
        Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 0, 0));
        Assert.Equal(fingerprint, store.Fingerprint);
        Assert.False(Owner.Verify(env["AWA_ADMIN_PASSWORD"], store.Site.Credential));
    }

    [Fact]
    public void BridgeDoesNotExposeSetupOrBypassConsoleIsolation()
    {
        var bridge = AdminBinding.Parse(7450, null, false, 7443, true)!;
        Assert.Equal("http://127.0.0.1:7450/", bridge.Origin.AbsoluteUri);
        Assert.Throws<CommandError>(() => AdminHost.Build(bridge, Home, null));
        Assert.Throws<CommandError>(() => AdminBinding.Parse(7450, null, true, 7443, true));
        Assert.False(AdminBinding.Parse(7450, null, false, 7443)!.Bridge);
        Assert.Null(AdminBinding.Parse(0, null, false, 7443));
    }

    [Fact]
    public void RejectIncompleteStateAndQuicConflictWithoutTouchingExistingFiles()
    {
        PrivateFiles.CreateDirectory(Home);
        var marker = Path.Combine(Home, "control.pk8");
        File.WriteAllText(marker, "do not replace");
        Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 7450, 0));
        Assert.Equal("do not replace", File.ReadAllText(marker));
        File.Delete(marker);
        Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 7450, 7443));
        env["AWA_RELAY"] = "0";
        Assert.Throws<CommandError>(() => Options.Bootstrap(Home, 7450, 7444));
        Assert.False(File.Exists(Path.Combine(Home, "instance.json")));
    }
}
