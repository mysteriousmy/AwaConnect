# 从零部署中心服务

[English](Self-hosting.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

多台设备长期使用、统一审批、直连困难时需要中继，可自建中心。使用独立配对可以跳过本章。希望自动初始化可选 [Docker 与 Compose](Docker-zh-CN.md)。原生运行请先下载并[校验](Updates-zh-CN.md)与主机架构匹配的**服务端包**。

## 1. 选一个能长期保存数据的目录

### Windows 11 或 Windows Server 2022 及以上

Intel 和 AMD 电脑选 `win-x64-server.zip`，ARM64 主机选 `win-arm64-server.zip`。中心依赖系统的 [Schannel TLS 1.3](https://learn.microsoft.com/en-us/windows/win32/secauthn/protocols-in-tls-ssl--schannel-ssp-)。Windows 7 兼容范围适用于 x64 **客户端**。管理页面、SQLite、Quinn 均已内置，中心无需安装 .NET 或虚拟网卡。

把 ZIP 解压到本机私有目录，打开 `server`，双击 `awaconnect-server.exe`，保持窗口运行。想把数据保存在固定目录，也可以从解压包顶层打开 PowerShell 执行以下命令。两种方式选一种，后续启动始终用同一路径。

```powershell
.\server\awaconnect-server.exe --data "$env:LOCALAPPDATA\AwaConnect-Center\data"
```

让中心在 NTFS 上自行创建最后一级数据目录。程序会限制账号权限并拒绝权限过宽的目录和链接。完成向导后另开 PowerShell，使用相同账号与路径检查服务。

```powershell
$state = "$env:LOCALAPPDATA\AwaConnect-Center\data"
.\server\awaconnect-server.exe health --data $state
.\server\awaconnect-server.exe firewall status --data $state
```

双击启动时，将 `$state` 改成实际生成的 `server\data` 绝对路径。按需确认[永久防火墙规则](System-service-zh-CN.md)，需要管理员权限时用同一账号在提升权限的终端中执行防火墙命令。希望开机运行，可在任务计划程序中用数据所有者账号创建启动任务，程序与 `--data` 参数均填绝对路径。先退出交互进程再测试任务。升级前备份原数据目录。

### Linux

下例从已解压的服务包根目录执行，使用普通用户。配置自启动时也要保持工作目录一致，或使用绝对数据路径。

```bash
umask 077
mkdir -p "$HOME/awa-center"
install -m 755 ./server/awaconnect-server "$HOME/awa-center/"
cd "$HOME/awa-center"
./awaconnect-server
```

直接运行等效于 `./awaconnect-server serve --data ./data --admin-port 7450`。如果旧中心升级后又出现安装向导，先停下来核对工作目录和数据路径，避免初始化出另一个中心。

### 两个平台都在浏览器继续

打开 [本机安装页](http://127.0.0.1:7450/)。**向导没有初始化码，首次能访问的人可以创建管理员。** 远程服务器可以先用受保护的管理网络，或者在自己的电脑上临时运行以下命令，再打开同一地址。

```bash
ssh -N -L 127.0.0.1:7450:127.0.0.1:7450 user@your-server
```

## 2. 把设备入口和管理页分开

![站点标题、设备地址、高级选项和下一步](images/center-setup.png)

1. **① 站点标题** 填一个自己容易辨认的名称。
2. **② 设备连接地址** 填各台设备实际可以访问的地址，例如 `https://connect.example.org:7443`。跨设备使用时勾选「允许其他设备连接中心」，简易设置会在所有 IPv4 网卡监听设备端口。
3. 需要指定监听 IP、UDP 探测端口、中继策略或外部数据库时，勾选 **③ 自定义监听地址、中继与数据库**。
4. 点 **④ 下一步**。默认使用 SQLite，简易流程会直接进入账号设置。

| 默认端口 | 用途 | 配置建议 |
| --- | --- | --- |
| TCP 7443 | 设备控制和适用的中继传输 | 允许设备访问 |
| UDP 7443 | 地址探测 | 启用时放行。与中继使用独立的 UDP 端口 |
| UDP 7444 | QUIC 中继 | 新版官方包新装且允许中继时默认开启。云安全组、防火墙和容器都要允许同号 UDP 端口 |
| TCP 7450 | 浏览器管理和获取中心登录信息 | 默认仅本机。对外代理时需保护管理入口 |

在「实例设置」或「中继服务」找到 **QUIC 中继 → 设置端口**。老实例保留原配置，打开后填 7444 或其他空闲端口。等 QUIC 中继连接结束再改端口。若保存的端口在重启后被占用，可在此重试或更换。使用 `--quic-port` 或 `AWA_QUIC_PORT` 时由启动配置控制，改配置后重启。容器还要[同步更改映射](Docker-zh-CN.md)。

![开启 QUIC 中继、核对端口并保存](images/admin-quic.png)

在 **①** 开启 QUIC 中继，**②** 填实际要放行的 UDP 端口，点 **③** 保存。防火墙和容器映射要使用同一个端口。UDP 不通时，自动模式可退回设备 TCP 端口上的 HTTP/2 中继。

完成初始化后可以使用 Nginx 或 OpenResty 反代管理页。建议单独域名，校验回源证书，按部署说明设置正确的 Host 和 Origin。设备入口保留实际可达的地址和端口。普通 HTTP 代理无法代替 UDP 探测。详见[部署说明](../deployment.md)和[中心后台](../center-admin.md)。

## 3. 按需选择数据库

![SQLite、PostgreSQL 和继续按钮](images/center-storage.png)

个人自用可直接选 **① SQLite**。选择 **② PostgreSQL**、MySQL 或 MariaDB 时，准备专用空库和具备建表权限的独立账号。远程数据库要校验证书和主机名。点 **③** 时会测试外部库连接。私有数据目录中也保存着实例身份和数据库凭据，备份时要与数据库一并保护。

## 4. 创建超级管理员

![超级管理员账号、密码和初始化按钮](images/center-owner.png)

① 填管理员账号。② 设置 15 至 128 个字符的独立密码，用密码管理器保存。再次输入密码，点 **③ 完成初始化**。也能在这一步勾选同时设置个人设备账号。日常客户端使用设备账号。

## 5. 加入第一台设备

![个人模式管理首页的设置设备账号和高级模式](images/center-empty.png)

登录后台，点 **① 设置设备账号**。② 是高级管理入口。推荐先添加自己的手机，勾选「允许这台设备确认以后的加入申请」。以后电脑登录，[管理手机扫码即可批准](Personal-mode-zh-CN.md)。需要开机自动运行时按 [systemd 或容器部署](../deployment.md)操作，指定刚刚初始化的同一份数据目录。

---

[返回目录](Home-zh-CN.md) · [下一篇](Personal-mode-zh-CN.md)
