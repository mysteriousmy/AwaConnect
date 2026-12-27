# Changelog · 变更记录

## 0.1.2 · 2026-12-27

[Download and upgrade](releases/v0.1.2.md) · [Docker guide](wiki/Docker.md) · [Docker 图文教程](wiki/Docker-zh-CN.md) · [验证记录](verification/0.1.2.md)

- Run a self-hosted center on Windows x64 or ARM64. The executable includes the admin console, SQLite and the optional QUIC relay. Use Windows 11 or Server 2022 and later.
- Install from a Linux server archive with `sh start.sh connect.example.org`. Compose creates private persistent storage and separate administrator and device passwords. The long-running container keeps neither password file mounted.
- Configure a new native or container instance with `AWA_*` or password files. Existing centers reuse their saved accounts, certificates and database.

### 中文说明

- Windows 新增 x64 和 ARM64 服务中心。解压即可运行，内置管理界面、SQLite 和可选 QUIC 中继。系统要求为 Windows 11 或 Windows Server 2022 及以上。
- Linux 服务端包内执行 `sh start.sh connect.example.org` 即可使用 Compose 部署。自动创建持久化存储、管理员和设备账号，常驻容器不挂载初始化密码。
- 原生中心与容器均支持通过环境变量和密码文件预配置首次安装。旧实例沿用原有账号、证书和数据库。

## 0.1.1 · 2026-12-27

[Download and upgrade](releases/v0.1.1.md) · [Illustrated guide](wiki/Home.md) · [图文教程](wiki/Home-zh-CN.md) · [验证记录](verification/0.1.1.md)

- Install the agent as a boot service under the existing profile or start the desktop at sign-in. Inspect and remove them independently from the desktop or CLI.
- Check the firewall before asking for permanent inbound rules. Review the actual listener, address family and scope. Rules stay until you change or remove them.
- Install a LuCI app on OpenWrt for pairing, shares, startup and firewall controls. A separate optional Web console stays on loopback.
- Use DEB, AppImage or pacman packages on x64 and ARM64. Download names now put the platform first.
- Reconnect after a route change, release a revoked virtual adapter when the original notification cannot reach the client, and wait for the old process to finish during a fast restart.
- Build, verification, release and handbook tools use C# and the pinned .NET 11 SDK.

### 中文说明

- 桌面和命令行都可设置开机运行的系统服务，以及登录后打开界面或启动后台。沿用本机账号和配对数据。
- 运行时先检查防火墙，再按实际监听提出永久规则。用户确认后才写入，可在停止服务后单独移除。
- 新增 OpenWrt LuCI 应用。配对、共享、开机启动和放行规则都在路由器管理页操作。本地 Web 控制台可单独安装。
- Linux x64 和 ARM64 提供 DEB、AppImage、pacman 及便携归档。下载文件按平台和架构命名。
- 修复切网后直连恢复不稳定、撤销组网时可能残留本机路由，以及快速重启时后台偶发退出的问题。
- 构建、验证、签名发布和图文手册生成工具迁至 C# 与 .NET 11。
