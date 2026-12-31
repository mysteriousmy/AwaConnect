# Changelog · 变更记录

## 0.2.3 · 2026-12-31

[Release notes](releases/v0.2.3.md) · [Subnet routing](wiki/Subnet-routing.md) · [多网段与回程路由](wiki/Subnet-routing-zh-CN.md) · [验证记录](verification/0.2.3.md)

- Select multiple IPv4 destinations per device on a Linux or OpenWrt gateway. Review each interface and next hop. Aliases stay attached to the original subnet.
- Keep SNAT or preserve the virtual client IP. Choose protocol numbers and inbound initiation separately. Both endpoints must support extended grants.
- Include illustrated LuCI and subnet guides in OpenWrt archives, and resolve omitted help links against the corresponding release tag.
- Fix a launch crash on Intel Macs. Test both NativeAOT programs and a local agent session on macOS before packaging.
- Capture `awaconnect start --json` in PowerShell without waiting for the service to stop.
- Use Alacritty arrow keys in either cursor mode. Select routes, look up hosts and change per-subnet aliases in the terminal. Use `--same-port` for custom services and check the path of active traffic independently of the catalog.
- Manage and review LAN shares in LuCI, the client or the CLI. Restore a reviewed router adapter at startup. Routed LANs handle bounded IPv4 reassembly and related ICMP feedback.

网关可一次授权多段内网，接收端只添加一次。默认保留熟悉的访问方式。高级模式可选择保留来源、协议号和访问方向，LuCI 支持核准网卡与开机启动。改进地址冲突处理、分片和路径 MTU 反馈。升级后请重新核准网关启动计划。

修复 PowerShell 读取 `awaconnect start --json` 输出时一直等待后台退出的问题。终端修复 Alacritty 方向键。支持勾选多个网段、按网段查询及更换别名、优先使用相同端口，并区分读取列表和业务连接的路径。

## 0.2.2 · 2026-12-30

[Download and upgrade](releases/v0.2.2.md) · [Subnet walkthrough](wiki/Advanced-mode.md) · [同网段图解](wiki/Advanced-mode-zh-CN.md) · [验证记录](verification/0.2.2.md)

- Reach multiple hosts behind a Linux or OpenWrt gateway even when both LANs use the same IPv4 addresses. Look up each host’s local alias in the app or with `network lookup`. Change the prefix with `network alias`. Thanks to [@hd2y for the use case](https://github.com/mysteriousmy/AwaConnect/issues/1).
- Custom TCP and UDP shares can suggest the same local port. Automatic listeners fall back to a free port. Explicit local settings take priority.
- Automatic reconnects check direct QUIC first and respect the initiator’s retry limit. The service list separates active application paths from the latest directory request.
- 已授权的网段可以在接收端换用独立的虚拟网段。相同地址的本地和远端主机都保留原端口。支持查询、复制、更换与恢复原地址。
- 自定义 TCP、UDP 共享可选「两端端口一致」。首选端口不可用时自动另选，保留本机指定的端口。
- 自动重连优先检查 QUIC 直连，按发起端设置重试。界面分开显示当前业务和读取共享列表的连接路径。Windows 7 缺少所需系统更新时，在申请管理员权限前提示。
- Android versionCode 202 · stable manifest 107

## 0.2.1 · 2026-12-29

[Download and upgrade](releases/v0.2.1.md) · [CLI walkthrough](wiki/Command-line.md) · [终端实拍图解](wiki/Command-line-zh-CN.md) · [验证记录](verification/0.2.1.md)

- Run `awaconnect` for a keyboard menu. Monitor per-device rates, RTT, share changes and video queue drops with `watch`. Stream snapshots with `--json`.
- Wait for a verified pairing request, resume with `pair-wait` and exchange signed replies with `reply`. Scan JPEG and PNG images.
- Reuse application entries, test Sunshine over the actual listener, start reviewed networks by name and download stable CLI updates on request.
- 终端可直接打开交互菜单，`watch` 分设备查看流量、通道、延迟、共享变化和串流队列丢弃。可按采样输出 JSON。
- 独立邀请支持等待、继续核对和应答二维码回传。修复最后一组共享临时撤回后无法自动恢复的问题，保留本机主动停用的选择。
- `use` 支持复用入口并检查 Sunshine。`network` 按名称预览、启动或关闭网卡。`update` 展示更新说明并可下载和校验附件。
- Android versionCode 201 · stable manifest 106

## 0.2.0 · 2026-12-28

[Download and upgrade](releases/v0.2.0.md) · [Phone approval](wiki/Personal-mode.md) · [手机扫码审批](wiki/Personal-mode-zh-CN.md) · [验证记录](verification/0.2.0.md)

- Enroll a new PC with a manager phone. Independent pairing keeps multiple peers and guides IPv4 users through the reply exchange. Windows and Linux portable launchers are at the archive root.
- Retry coordinated IPv4 traversal, retain authorized reply paths and support QUIC relays by default on fresh centers. Show per-device transfer rates, path status and session recovery.
- Use optional member forwarding, direct member paths, dual stack, limited discovery, dedicated bridges and scoped IPv4 exits. Update both devices and back up their profiles before enabling these options.
- 管理手机扫码确认新设备。独立配对可逐台添加，纯 IPv4 跨网时优先交换应答。Windows 和 Linux 便携包从顶层启动。
- 改善双端随机映射的直连、串流队列和中继起播。新装中心默认启用 QUIC 中继，支持 Docker 端口配置。首页显示每台设备的上下行速率。
- 家庭网络可选成员互访与优先直连。高级模式增加双栈、受限发现、隔离网桥和公网 IPv4 出口。使用前备份并更新双方的设备服务和界面。
- AwAUI 0.3.28 · AwAUI.Arc.Primitives 0.3.11 · Android versionCode 200 · stable manifest 104 (initial), 105 (Windows refresh)

## 0.1.2 · 2026-12-27

[Historical notes](releases/v0.1.2.md) · [Docker guide](wiki/Docker.md) · [Docker 图文教程](wiki/Docker-zh-CN.md) · [验证记录](verification/0.1.2.md)

- Run a self-hosted center on Windows x64 or ARM64. The executable includes the admin console, SQLite and the optional QUIC relay. Use Windows 11 or Server 2022 and later.
- Install from a Linux server archive with `sh start.sh connect.example.org`. Compose creates private persistent storage and separate administrator and device passwords. The long-running container keeps neither password file mounted.
- Configure a new native or container instance with `AWA_*` or password files. Existing centers reuse their saved accounts, certificates and database.

### 中文说明

- Windows 新增 x64 和 ARM64 服务中心。解压即可运行，内置管理界面、SQLite 和可选 QUIC 中继。系统要求为 Windows 11 或 Windows Server 2022 及以上。
- Linux 服务端包内执行 `sh start.sh connect.example.org` 即可使用 Compose 部署。自动创建持久化存储、管理员和设备账号，常驻容器不挂载初始化密码。
- 原生中心与容器均支持通过环境变量和密码文件预配置首次安装。旧实例沿用原有账号、证书和数据库。

## 0.1.1 · 2026-12-27

[Historical notes](releases/v0.1.1.md) · [Illustrated guide](wiki/Home.md) · [图文教程](wiki/Home-zh-CN.md) · [验证记录](verification/0.1.1.md)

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
