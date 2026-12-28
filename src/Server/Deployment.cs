using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace AwaConnect.Server;

// Only read this allowlist. Bootstrap inputs must never become Kestrel
// configuration, appear in diagnostics, or overwrite a running installation.
internal sealed class Deployment(Func<string, string?> read)
{
    internal string? Get(string name) => read("AWA_" + name) is { Length: > 0 } value ? value : null;
    internal int? QuicPort => Get("QUIC_PORT") == null ? null : (int)Number("QUIC_PORT", 0, 0, 65535);

    internal bool Flag(string name, bool fallback = false) => Get(name)?.ToLowerInvariant() switch
    {
        null => fallback,
        "1" or "true" => true,
        "0" or "false" => false,
        _ => throw new CommandError($"AWA_{name} 需要 true 或 false")
    };

    private long Number(string name, long fallback, long min, long max)
    {
        if (Get(name) is not { } raw) return fallback;
        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long value) &&
            value >= min && value <= max) return value;
        throw new CommandError($"AWA_{name} 需要 {min} 至 {max} 之间的整数");
    }

    private string Password(string prefix)
    {
        string key = prefix + "_PASSWORD";
        string? value = Get(key), file = Get(key + "_FILE");
        if (file != null)
        {
            if (value != null) throw new CommandError($"AWA_{key} 和 AWA_{key}_FILE 只能选一个");
            try
            {
                // Bind-mounted secrets may have no length (for example a pipe).
                // Bound reads even if an operator accidentally points at a device.
                if (!Path.IsPathFullyQualified(file)) throw new ArgumentException();
                using var stream = File.OpenRead(file);
                Span<byte> bytes = stackalloc byte[4097];
                int count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                if (count == bytes.Length) throw new ArgumentException();
                value = new UTF8Encoding(false, true).GetString(bytes[..count]);
                if (value.EndsWith('\n')) value = value[..^1];
                if (value.EndsWith('\r')) value = value[..^1];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new CommandError($"无法读取 AWA_{key}_FILE，请检查绝对路径、读取权限与 UTF-8 文件内容");
            }
        }
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new CommandError($"设置 AWA_{key} 或 AWA_{key}_FILE，使用非空单行密码");
        return value;
    }

    private StorageSettings Storage()
    {
        var driver = Get("DB_DRIVER")?.ToLowerInvariant() ?? "sqlite";
        if (driver == "sqlite")
        {
            if (new[] { "HOST", "PORT", "NAME", "USER", "PASSWORD", "PASSWORD_FILE", "TLS" }
                .Any(key => Get("DB_" + key) != null))
                throw new CommandError("SQLite 不需要外部数据库参数，请检查 AWA_DB_DRIVER");
            return new(driver);
        }
        if (driver is not ("postgresql" or "mariadb" or "mysql"))
            throw new CommandError("AWA_DB_DRIVER 可选 sqlite、mysql、mariadb 或 postgresql");
        var settings = new StorageSettings(driver,
            Get("DB_HOST") ?? throw new CommandError("请指定 AWA_DB_HOST"),
            (int)Number("DB_PORT", driver == "postgresql" ? 5432 : 3306, 1, 65535),
            Get("DB_NAME") ?? throw new CommandError("请指定 AWA_DB_NAME"),
            Get("DB_USER") ?? throw new CommandError("请指定 AWA_DB_USER"),
            Password("DB"), Flag("DB_TLS", true));
        try { settings.Validate(); }
        catch (ArgumentException) { throw new CommandError("请检查 AWA_DB_* 参数，远程数据库必须开启 TLS 并校验证书"); }
        return settings;
    }

    internal (Installation Request, Instance Config) Prepare(int? quicPort = null)
    {
        string? endpoint = Get("ENDPOINT"), host = Get("HOST");
        if (endpoint != null && host != null)
            throw new CommandError("AWA_ENDPOINT 与 AWA_HOST 只能选一个");
        if (host != null) endpoint = $"https://{host}:{Number("PORT", 7443, 1024, 65535)}";
        if (WireFormat.Origin(endpoint) is not { } uri || uri.Port < 1024 ||
            uri.Host is "0.0.0.0" or "[::]" || uri.Port != Number("PORT", uri.Port, 1024, 65535))
            throw new CommandError("请设置设备可达的 AWA_HOST，或带端口的 HTTPS 根地址 AWA_ENDPOINT。端口须与 AWA_PORT 一致");
        var config = new Instance(uri.AbsoluteUri.TrimEnd('/'), Get("LISTEN") ?? "127.0.0.1",
            (int)Number("STUN_PORT", uri.Port, 0, 65535), Flag("RELAY", true),
            (int)Number("LEASE_SECONDS", 120, 5, 300))
        {
            MaxRelays = (int)Number("MAX_RELAYS", 128, 1, 128),
            RelayMbps = (int)Number("RELAY_MBPS", 0, 0, 100_000),
            RelayBytes = Number("RELAY_BYTES", 64L << 30, 65_536, 1L << 50)
        };
        config = config with { QuicPort = QuicRelay.InitialPort(config.Relay, quicPort ?? QuicPort) };
        var account = Get("PERSONAL_ACCOUNT");
        if (account == null && (Get("PERSONAL_PASSWORD") != null || Get("PERSONAL_PASSWORD_FILE") != null))
            throw new CommandError("请同时设置 AWA_PERSONAL_ACCOUNT 和独立的设备密码");
        var request = new Installation(Get("TITLE") ?? "AwaConnect", Get("ADMIN_ACCOUNT") ?? "admin",
            Password("ADMIN"), Storage(), config.Endpoint, config.Listen, config.StunPort, config.Relay,
            account == null ? null : new PersonalAccount(account, Password("PERSONAL")));
        return (request, config);
    }

    internal void Bootstrap(string home, int adminPort, int? quicPort = null, int stunAltPort = 0)
    {
        using var handle = FirstRun.LockEmpty(home);
        var (request, config) = Prepare(quicPort);
        try { FirstRun.InstallLocked(home, request, config, adminPort, stunAltPort); }
        catch (SocketException) { throw new CommandError("无法绑定设备端口，请检查 AWA_LISTEN 和 TCP、UDP 端口"); }
        catch (DatabaseInUseException) { throw new CommandError("数据库非空，请使用独立的空库"); }
        catch (ArgumentException)
        {
            throw new CommandError("请检查站点标题、监听地址、账号和密码。两套账号和密码必须独立，密码须为 15 至 128 个字符");
        }
        catch (Exception e) when (e is not CommandError and not OutOfMemoryException)
        {
            throw new CommandError("初始化未完成，请检查数据目录、数据库权限和 TLS 证书。请勿删除已有数据");
        }
    }
}
