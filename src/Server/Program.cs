using System.Reflection;
using System.Text.Json;

namespace AwaConnect.Server;

// Only surface explicit operator messages. Driver exceptions can contain
// connection settings, values or provider-generated SQL.
internal sealed class CommandError(string message) : Exception(message);

public static class Program
{
    internal static readonly string Version = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--version"] or ["version"])
            {
                Console.WriteLine($"awaconnect-server {Version} ({Wire.Version})");
                return 0;
            }
            if (args is ["--help" or "help" or "-h", ..])
            {
                Console.WriteLine("""
                    AwaConnect Server
                      awaconnect-server [serve] [--data DIR] [--admin-port PORT] [--quic-port PORT] [--stun-alt-port PORT]
                        Defaults to serve --data ./data --admin-port 7450
                        New release installs enable QUIC relay on UDP 7444 when relay is allowed.
                        --quic-port 0 disables QUIC. An explicit port overrides the console setting.
                        Open http://127.0.0.1:7450/ to set up or sign in.
                        Use --admin-port 0 to run an initialized center without the console.
                        Optional: --admin-origin https://admin.example, --admin-unix
                      All commands default to --data ./data in the current working directory.
                      bootstrap [--data DIR]   Initialize an empty directory from AWA_* and exit.
                        AWA_SETUP=true does this on first serve only. See docs/wiki/Docker.md.
                        Required: AWA_HOST or AWA_ENDPOINT, AWA_ADMIN_PASSWORD or AWA_ADMIN_PASSWORD_FILE.
                        Optional: AWA_TITLE, AWA_ADMIN_ACCOUNT, AWA_PERSONAL_ACCOUNT and its
                        password, AWA_DB_DRIVER, AWA_LISTEN, AWA_STUN_PORT and relay settings.
                        Runtime: AWA_DATA, AWA_ADMIN_PORT, AWA_ADMIN_ORIGIN, AWA_ADMIN_UNIX,
                        AWA_ADMIN_BRIDGE (initialized containers only), AWA_QUIC_PORT and AWA_STUN_ALT_PORT.
                        Explicit CLI arguments override their corresponding environment settings.
                      init [--data DIR] [--endpoint https://127.0.0.1:7443] [--listen 127.0.0.1]
                           [--stun-port 7443] [--quic-port 7444] [--lease-seconds 120] [--no-relay]
                           [--max-relays 128] [--relay-mbps 0] [--relay-bytes 68719476736]
                      limits [--data DIR] [--max-relays N] [--relay-mbps N] [--relay-bytes N] (offline)
                      firewall [status | allow | remove] [--data DIR] [--public] [--json] [--approve ID]
                        Inspect or approve permanent Linux or Windows rules for active device listeners.
                      admin-code | admin-lock | health [--data DIR]
                      invite [--data DIR] --out FILE [--ttl 600]
                      cancel-invites [--data DIR]
                      devices | info | audit [--data DIR]
                      approve | deny | revoke [--data DIR] --id DEVICE_ID
                      backup [--data DIR] --out NEW_DIRECTORY (--recipient AGE_PUBLIC | --plaintext) [--age ABS_PATH]
                      restore [--data NEW_DIRECTORY] --from BACKUP_DIRECTORY --sha256 DIGEST [--identity AGE_FILE] [--age ABS_PATH]
                              [--endpoint https://new.example:7443] [--listen IP] [--stun-port N]
                      renew-https [--data DIR]
                    """);
                return 0;
            }
            if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
                args = ["serve", .. args];
            if (OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                throw new CommandError("中心要求系统支持 TLS 1.3，请使用 Windows 11 或 Windows Server 2022 及以上版本");
            string? firewall=null;
            if (args[0]=="firewall")
            {
                firewall="status";
                if (args.Length>1 && !args[1].StartsWith("--", StringComparison.Ordinal))
                {
                    firewall=args[1];
                    args=[args[0], ..args[2..]];
                }
            }
            var options = new Dictionary<string, string>();
            for (var i = 1; i < args.Length; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal) || options.ContainsKey(name))
                    throw new CommandError("无效或重复参数");
                options.Add(name, name is "--no-relay" or "--admin-unix" or "--plaintext" ||
                    firewall!=null && name is "--public" or "--json" ? "true" :
                    ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(args[i])
                        ? args[i] : throw new CommandError("缺少参数值"));
            }
            string Take(string name, string? defaultValue = null) =>
                options.Remove("--" + name, out var value) && !string.IsNullOrWhiteSpace(value) ? value :
                defaultValue ?? throw new CommandError($"缺少 --{name}");
            void Check()
            {
                if (options.Count != 0) throw new CommandError("存在未知参数");
            }
            Instance WithLimits(Instance config) => config with
            {
                MaxRelays = int.Parse(Take("max-relays", config.MaxRelays.ToString())),
                RelayMbps = int.Parse(Take("relay-mbps", config.RelayMbps.ToString())),
                RelayBytes = long.Parse(Take("relay-bytes", config.RelayBytes.ToString()))
            };
            var deployment = new Deployment(Environment.GetEnvironmentVariable);
            int? QuicOption() => options.Remove("--quic-port", out var value)
                ? int.Parse(value) : deployment.QuicPort;
            var home = Path.GetFullPath(Take("data", deployment.Get("DATA") ?? "./data"));
            if (firewall != null)
            {
                bool internet=options.Remove("--public"),json=options.Remove("--json");
                options.Remove("--approve",out var approval);
                Check();
                using var rules=new ServerFirewall(home);
                await rules.CommandAsync(firewall,internet,approval,json);
                return 0;
            }
            if (args[0] == "init")
            {
                var url = Registry.EndpointOrigin(Take("endpoint", "https://127.0.0.1:7443"));
                var config = WithLimits(new Instance(url.AbsoluteUri.TrimEnd('/'), Take("listen", "127.0.0.1"),
                    int.Parse(Take("stun-port", url.Port.ToString())), Take("no-relay", "false") != "true",
                    int.Parse(Take("lease-seconds", "120"))));
                config = config with { QuicPort = QuicRelay.InitialPort(config.Relay, QuicOption()) };
                Check();
                using var newInstance = Registry.Initialize(home, config);
                Console.WriteLine($"已初始化 {config.Endpoint}\n实例指纹 {newInstance.Fingerprint}");
                return 0;
            }
            if (args[0] == "restore")
            {
                var source = Take("from");
                var digest = Take("sha256");
                options.Remove("--identity", out var identity);
                options.Remove("--endpoint", out var endpoint);
                options.Remove("--listen", out var listen);
                int? stunPort = options.Remove("--stun-port", out var stun) ? int.Parse(stun) : null;
                var age = Take("age", "/usr/bin/age");
                Check();
                using var restored = await Registry.RestoreAsync(home, source, digest, identity, age, endpoint, listen, stunPort);
                Console.WriteLine($"已恢复 {restored.Fingerprint}，旧邀请失效。请逐台核对公钥并重新批准设备");
                return 0;
            }
            bool initialized = File.Exists(Path.Combine(home, "instance.json"));
            if (!initialized && args[0] is "admin-code" or "admin-lock")
                throw new CommandError("中心尚未初始化，请直接启动 awaconnect-server 并打开安装向导");
            if (args[0] is "serve" or "bootstrap")
            {
                int? quicPort = QuicOption();
                if (quicPort is not (null or 0 or >= 1024 and <= 65535))
                    throw new CommandError("QUIC 中继端口应为 0 或 1024 至 65535");
                int stunAltPort = int.Parse(Take("stun-alt-port", deployment.Get("STUN_ALT_PORT") ?? "0"));
                if (stunAltPort is not (0 or >= 1024 and <= 65535))
                    throw new CommandError("备用 STUN 端口应为 0 或 1024 至 65535");
                string? origin = options.Remove("--admin-origin", out var address) ? address : deployment.Get("ADMIN_ORIGIN");
                bool forceUnix = options.Remove("--admin-unix");
                bool unix = forceUnix || deployment.Flag("ADMIN_UNIX");
                bool bridge = !forceUnix && deployment.Flag("ADMIN_BRIDGE");
                if (OperatingSystem.IsWindows() && (unix || bridge))
                    throw new CommandError("Windows 中心仅使用本机管理端口，请关闭 Unix 套接字和容器桥接选项");
                var binding = AdminBinding.Parse(int.Parse(Take("admin-port", deployment.Get("ADMIN_PORT") ?? "7450")),
                    origin, unix, -1, bridge);
                Check();
                if (args[0] == "bootstrap" && initialized)
                    throw new CommandError("实例已初始化，保留原配置。请使用 serve 启动");
                if (!initialized && (args[0] == "bootstrap" || deployment.Flag("SETUP")))
                {
                    deployment.Bootstrap(home, binding?.Port ?? 0, quicPort, stunAltPort);
                    Console.WriteLine("中心已初始化。以后启动将沿用数据目录中的配置和账号");
                    if (args[0] == "bootstrap") return 0;
                    initialized = true;
                }
                if (!initialized)
                {
                    if (binding == null)
                        throw new CommandError("实例尚未初始化，请直接启动 awaconnect-server 进入向导，或先运行 init");
                    if (binding.Unix || origin != null)
                        Console.WriteLine("首次安装时，请仅允许受信任的管理设备访问向导。");
                    if (!await new FirstRun(home, binding, quicPort, stunAltPort).StartAsync()) return 0;
                }
                using var active = new Registry(home);
                if (binding?.Port == active.Config.Address.Port)
                    throw new CommandError("管理端口与设备端口必须分开");
                await Host.RunAsync(active, binding, quicPort, stunAltPort);
                return 0;
            }
            using var registry = new Registry(home);
            switch (args[0])
            {
                case "limits":
                    if (options.Count == 0) throw new CommandError("至少指定一项中继限制");
                    var changed = WithLimits(registry.Config);
                    Check();
                    registry.UpdateLimits(changed);
                    Console.WriteLine(JsonSerializer.Serialize(changed, Wire.Context.Instance));
                    break;
                case "admin-code": Check(); Console.WriteLine(registry.AdminCode()); break;
                case "admin-lock": Check(); registry.LockAdmin(); Console.WriteLine("ok"); break;
                case "health": Check(); await Health.CheckAsync(registry); Console.WriteLine("ok"); break;
                case "devices": Check(); Console.WriteLine(JsonSerializer.Serialize(registry.Devices(), Wire.Context.DeviceArray)); break;
                case "audit": Check(); Console.WriteLine(JsonSerializer.Serialize(registry.History(), Wire.Context.AuditItemArray)); break;
                case "renew-https":
                    Check();
                    Console.WriteLine($"HTTPS 证书有效期至 {Certificates.RenewServer(registry):O}");
                    break;
                case "info":
                    Check();
                    using (var leaf = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(Path.Combine(home, "https.crt")))
                        Console.WriteLine(JsonSerializer.Serialize(new ServerInfo(registry.Config, registry.Fingerprint, leaf.NotAfter.ToUniversalTime()), Wire.Context.ServerInfo));
                    break;
                case "invite":
                    var output = Take("out");
                    var ttl = int.Parse(Take("ttl", "600"));
                    Check();
                    if (File.Exists(output)) throw new CommandError("邀请文件已存在");
                    PrivateFiles.WriteJson(output, registry.Invite(ttl), Wire.Context.Invitation);
                    Console.WriteLine("一次性邀请已写入，请通过可信渠道传递");
                    break;
                case "cancel-invites":
                    Check();
                    Console.WriteLine(JsonSerializer.Serialize(new CancellationCount(registry.CancelInvitations()), Wire.Context.CancellationCount));
                    break;
                case "approve" or "deny" or "revoke":
                    var id = Take("id");
                    Check();
                    var state = args[0] switch { "approve" => "approved", "deny" => "denied", _ => "revoked" };
                    if (!registry.Transition(id, state)) throw new CommandError("设备不存在或状态不允许此操作");
                    Console.WriteLine(state);
                    break;
                case "backup":
                    var target = Take("out");
                    var plaintext = options.Remove("--plaintext");
                    if (options.Remove("--recipient", out var recipient) == plaintext)
                        throw new CommandError("请选择 --recipient AGE_PUBLIC 加密备份，或明确指定 --plaintext");
                    var tool = Take("age", "/usr/bin/age");
                    Check();
                    Console.WriteLine($"SHA-256 {await registry.BackupAsync(target, recipient, tool)}");
                    Console.WriteLine(plaintext ? "明文备份包含实例私钥，请立即离线加密保管" :
                        "加密备份完成，请将解密身份、备份与摘要分开保管");
                    break;
                default: throw new CommandError("未知命令。使用 --help 查看用法");
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e switch
            {
                CommandError => e.Message,
                InvalidOperationException or ArgumentException => "配置或实例状态无效，请检查数据目录及启动参数",
                FormatException or OverflowException => "地址或数字参数无效，请检查 --help",
                Microsoft.Data.Sqlite.SqliteException err => $"数据库不可用（{err.SqliteErrorCode}）",
                UnauthorizedAccessException => "无法访问实例目录",
                IOException => "文件或端口不可用",
                _ => $"无法完成操作（{e.GetType().Name}）"
            });
            return 1;
        }
    }
}
