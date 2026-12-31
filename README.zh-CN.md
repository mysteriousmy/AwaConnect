<p align="center"><img src="assets/awaconnect.svg" width="78" alt=""></p>
<h1 align="center">AwaConnect</h1>
<p align="center"><a href="README.md">English</a> · <strong>简体中文</strong></p>
<p align="center"><strong>从手机、笔记本或终端，连回自己的设备。</strong></p>
<p align="center">
  <a href="https://mysteriousmy.github.io/AwaConnect/zh-CN.html">官网</a> ·
  <a href="https://mysteriousmy.github.io/AwaConnect/downloads-zh-CN.html">下载正式版</a> ·
  <a href="https://mysteriousmy.github.io/AwaConnect/index-zh-CN.html">图文 Wiki</a> ·
  <a href="https://github.com/mysteriousmy/AwaConnect/archive/refs/heads/gh-pages.zip">离线手册 ZIP</a> ·
  <a href="docs/wiki/First-connection-zh-CN.md">扫码配对</a> ·
  <a href="docs/wiki/Remote-access-zh-CN.md">Moonlight 串流</a> ·
  <a href="docs/cli.md">命令行</a> ·
  <a href="docs/wiki/Troubleshooting-zh-CN.md">常见问题</a>
</p>
<p align="center">
  <a href="https://github.com/mysteriousmy/AwaConnect/actions/workflows/ci.yml"><img alt="测试" src="https://github.com/mysteriousmy/AwaConnect/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/mysteriousmy/AwaConnect/releases/latest"><img alt="正式版本" src="https://img.shields.io/github/v/release/mysteriousmy/AwaConnect?color=139889"></a>
  <a href="LICENSE"><img alt="MITNC 1.0" src="https://img.shields.io/badge/license-MITNC--1.0-315c86"></a>
</p>

AwaConnect 是一款支持自托管的跨平台内网穿透与虚拟组网工具。你可以只共享一款应用，把几台电脑组成虚拟网络，或通过家庭网关访问一台 NAS。两台设备可以直接配对，设备多了也可以自己部署中心，统一管理登录、审批和中继。**每个共享都由你指定允许访问的设备。**

![网络概览、实时流量、设备和当前连接](docs/wiki/images/dashboard.png)

## 从你的需求开始

| 想做的事 | 建议读这篇 |
| --- | --- |
| 没有服务器，先试试电脑和手机 | [扫码邀请、确认与应答](docs/wiki/First-connection-zh-CN.md) |
| 在外连接家中电脑 | [个人模式](docs/wiki/Personal-mode-zh-CN.md) · [Sunshine、Moonlight、远程桌面和 SSH](docs/wiki/Remote-access-zh-CN.md) |
| 自建服务，统一管理设备 | [Docker Compose 一键部署](docs/wiki/Docker-zh-CN.md) · [Windows 和 Linux 安装向导](docs/wiki/Self-hosting-zh-CN.md) |
| 电脑没有桌面，手机用图形界面 | [纯 CLI 与混合使用](docs/wiki/Command-line-zh-CN.md) · [安卓手机实操](https://mysteriousmy.github.io/AwaConnect/android-zh-CN.html) · [OpenWrt 安装](docs/wiki/OpenWrt-zh-CN.md) |
| 让多台设备互通，或只访问一台 NAS | [高级模式、虚拟网卡和点对网](docs/wiki/Advanced-mode-zh-CN.md) |
| 一台网关共享多个网段 | [选择网段、保留客户端来源及按协议授权](docs/wiki/Subnet-routing-zh-CN.md) |
| 担心临时连不上中心 | [提前设置离线授权](docs/personal.md#中心停机时保持连接) |

离线阅读请解压手册 ZIP，打开 `index-zh-CN.html`，可以搜索和放大截图。也可以在仓库内阅读 [Markdown 版](docs/wiki/Home-zh-CN.md)。

## 下载与安装

打开 [GitHub Releases](https://github.com/mysteriousmy/AwaConnect/releases/latest)，按平台选择。下表除 pacman 包外，省略文件名前面的 `AwaConnect-版本号-`。`.minisig` 是签名文件。首次安装请先看[签名校验和升级](docs/wiki/Updates-zh-CN.md)。

| 平台 | 选择哪个包 | 如何启动 |
| --- | --- | --- |
| Windows x64 / ARM64 | `win-x64-setup.exe` 或 `win-arm64-setup.exe`，另有便携 ZIP | 安装后打开 AwaConnect。便携版先全部解压到单独文件夹，双击里面的 **AwaConnect.exe** |
| Linux x64 / ARM64 | `linux-x64.AppImage`、`.deb` 或 `.tar.gz`，ARM64 同理 | AppImage 添加执行权限，安装包从应用菜单打开，便携版完整解压到单独文件夹后运行 **`./AwaConnect`** |
| Arch Linux x64 / ARM64 | `awaconnect-bin-版本号-1-x86_64.pkg.tar.zst` 或 `aarch64` | 下载后用 `sudo pacman -U ./文件名` 安装 |
| macOS Intel / Apple 芯片 | `osx-universal.dmg` 或通用 ZIP | 拖入「应用程序」。通用包使用临时签名，未经 Apple 公证 |
| Android | 多数手机选 `android-arm64.apk`，x86-64 设备选 `android-x64.apk` | 核对签名后覆盖安装，保留设备身份和配对 |
| 无桌面主机 | `linux-x64-cli.tar.gz`、`win-x64-cli.zip` 或 `osx-arm64-cli.zip`，三个系统均有两种架构 | 解压后执行 `awaconnect -h` |
| Linux 中心 · x64 / ARM64 | `linux-*-server.tar.gz` | 用 Docker 执行 `sh start.sh connect.example.org`，原生运行用 `./server/awaconnect-server` |
| Windows 中心 · x64 / ARM64 | `win-*-server.zip` | Windows 11 或 Server 2022 及以上，运行 `server\awaconnect-server.exe`。无需另装 .NET 或 Wintun |
| OpenWrt | `openwrt-apk.tar.gz` 含签名安装包，另有六种 ABI 的归档 | 查准确 ABI，按 [LuCI 与 Web 控制台图解](docs/wiki/OpenWrt-zh-CN.md)操作 |

打开桌面界面时会自动启动本机后台，关闭窗口后连接继续保持，重新打开会复用正在运行的后台。便携版请保留主程序旁边的 `agent` 和 `fonts` 文件夹。手动停过已安装的系统服务时，可从界面重新启动。 说明文档和许可证在 `help` 文件夹。

完整桌面版附带可选的本机 Web 控制台，`*-lean.*` 省去这部分资源。两种桌面包都能直接用 CLI。服务中心的管理后台已嵌入服务端程序。

Linux 桌面和 CLI 的目标基线为 glibc 2.27，覆盖 Ubuntu 18.04。Windows 7 SP1 x64 虚拟机已验证安装、直连、Wintun、系统服务和永久防火墙规则。Windows 7 使用 Wintun 需要安装系统更新。老硬件、驱动和 GPU 的实际可用性需单独确认。Windows 压缩包内的程序关闭了 CFG，可从源码构建保留 CFG 的未压缩版本。详见[实测与平台限制](docs/platforms.md)。

## v0.2 新变化

- **[v0.2.3](docs/releases/v0.2.3.md) 一次添加多个网段**。在 Linux 或 OpenWrt 网关勾选路由，或粘贴 `172.24.10.0/24, 172.24.30.25/32` 这样的清单。接收端只添加一条网络。日常沿用默认的网关地址，需要区分来源时可配置回程路由、保留客户端虚拟 IP，再按 IPv4 协议号和方向授权。新功能需两端升级。[图文步骤](docs/wiki/Subnet-routing-zh-CN.md) · [LuCI 操作](docs/wiki/OpenWrt-zh-CN.md) · [验证记录](docs/verification/0.2.3.md)
- **v0.2.3 终端操作**修复了 Alacritty 方向键选择。用[交互菜单](docs/wiki/Command-line-zh-CN.md)勾选多个网段、修改单台设备的授权、查询 IP 或更换一段别名。自定义 TCP 或 UDP 共享可用 `--same-port` 优先使用相同端口。查看共享时可分别确认列表读取和实际应用的连接路径。
- **[v0.2.2](docs/releases/v0.2.2.md) 两地网段相同也能访问**。两边都有 `192.168.1.20` 时，本地设备保留原地址，家里 NAS 使用接收端分配的地址，例如 `10.230.1.20`。一台 Linux 或 OpenWrt 网关能共享多台设备。[查看虚拟 IP 图解](docs/wiki/Advanced-mode-zh-CN.md)
- **重连与端口映射**。自动重连优先检查 QUIC 直连，遵循发起端的重试设置。自定义 TCP、UDP 共享可优先使用相同端口，占用时自动改用空闲端口。[查看实际连接路径](docs/wiki/Troubleshooting-zh-CN.md)
- **[v0.2.1](docs/releases/v0.2.1.md) 命令行更新**。输入 `awaconnect` 打开交互菜单，也可以用单条命令和手机配对、检测 Sunshine、查看单台设备流量、按名称启动虚拟网卡。[命令行图文教程](docs/wiki/Command-line-zh-CN.md)
- **双端 IPv4 随机映射下的直连**。在[双端各两层网关的隔离实验](docs/verification/ipv4-resilient.md)中，每侧 16,384 个端口的映射池，中心协调 640 次，597 次完成 QUIC 直连和 TCP、UDP 应用回显，43 次使用中继。公网表现取决于实际网络。
- **串流与流量**。中心提供 QUIC 和 HTTP/2 中继。首页能分别看总流量、每台设备的实时上下行，以及 Moonlight 本机入口。
- **一台电脑连接多部手机**。独立配对可继续添加设备。虚拟组网默认隔离成员，按需开启[允许成员互访](docs/wiki/Advanced-mode-zh-CN.md)，转发和直连使用相同的虚拟 IP。

## 第一次连接

**有中心时**，建议先[把手机设为管理设备](docs/wiki/Personal-mode-zh-CN.md)。新电脑登录后点「显示确认二维码」，用管理手机扫码、核对指纹并点「确认加入」。不用手输确认码，直接从第 3 步开始。

1. **无中心时**，家中电脑打开「独立配对」，生成邀请二维码并保留邀请窗口，Android 手机扫码。
2. 若可直达，手机发送请求，核对两边的配对码后在电脑确认。纯 IPv4 跨网时，优先把应答二维码或文件私下发回电脑，电脑导入并核对完整指纹。邀请 10 分钟内有效，配对期限可选 24 小时、7 天或 30 天。
3. 在家中电脑点「共享此设备」，选择应用，只勾选希望授权的设备。比如电脑已运行 Sunshine，就选「串流」。
4. 手机会弹出「可用服务」。点「一键连接」，在本机入口核对监听端口后，打开 Moonlight 手动添加 `127.0.0.1:47989`，再在 Sunshine 中确认 PIN。只用应用映射时无需启动系统 VPN。

常在 Wi-Fi 和移动网络之间切换时，可在两端的「设置 → 独立寻址」选择「自动」并保存。趁设备还能通过 IPv6 或局域网进行 QUIC 直连，提前验证备用 IPv4 地址。公网探测默认关闭。

若双方同时换网、旧地址都已失效，可[交换地址码或自建辅助节点](docs/wiki/Troubleshooting-zh-CN.md#独立配对换网后连不上)，无需重新配对。严格的 NAT 仍可能阻止直连。需要中继时，可选启用中继的[自建中心](docs/wiki/Self-hosting-zh-CN.md)，或经双方同意的独立辅助节点。

## 一端命令行，一端用手机

直接运行 `awaconnect` 进入交互菜单。也可以在家里电脑上逐条执行以下命令。

```bash
awaconnect start --name Desk
awaconnect pair
# 手机扫码。若直接发送了请求，核对两端屏幕，在电脑上输入匹配的配对码
awaconnect ls
awaconnect share moonlight --to Phone --for 2h
awaconnect watch Phone
```

把 `Phone` 换成 `ls` 里的设备名。终端放不下整张码时，按提示输入新 PNG 路径。纯 IPv4 跨网优先[回传应答二维码或文件](docs/wiki/Command-line-zh-CN.md)并核对指纹。手机打开共享后，在 Moonlight 添加 `127.0.0.1`。

如果访问端也是电脑，`awaconnect use Desk Moonlight` 可以打开或复用入口，并通过入口检测 Sunshine。脚本用 `awaconnect watch --json` 持续读取快照。已有虚拟网络可以用 `awaconnect network up Home` 核对并启动网卡，`awaconnect update --check` 查看正式版更新说明。详见[命令行参考](docs/cli.md)。

![隔离网络里的命令行监测，显示总速率、共享变更提示与单台设备的延迟和速率](docs/wiki/images/cli-watch.png)

## 开机运行

桌面端打开「设置 → 启动与防火墙」。希望开机后不用登录就能访问电脑，选择安装系统服务。希望登录后自动打开窗口，单独设置登录自启。无桌面主机可以用原系统账号执行 `awaconnect system` 检查状态，再运行 `awaconnect service install`。

检测到防火墙正在运行时，请核对实际监听端口和来源范围。批准的规则重启后仍然生效。[安装、自启和永久防火墙规则图解](docs/wiki/System-service-zh-CN.md)包含 CLI 命令和撤回步骤。

## 自建中心

### Linux 用 Docker Compose 一键部署

**首次安装**时，把 `connect.example.org` 换成设备能直达的域名或 IPv4 地址。在已安装 Docker 和 Compose 插件的 x64 或 ARM64 主机上下载并检查[安装脚本](https://mysteriousmy.github.io/AwaConnect/docker/install.sh)，再运行一次。

```sh
curl -fsSL https://mysteriousmy.github.io/AwaConnect/docker/install.sh -o install.sh
sh install.sh connect.example.org
cd awaconnect-center
docker compose ps
```

已有校验过的 Linux 服务端包，解压后在顶层目录执行 `sh start.sh connect.example.org` 即可。两种方式都会在本机构建镜像、初始化 SQLite 并生成两套密码。使用远程域名时会在所有 IPv4 网卡发布 **TCP 7443、UDP 7443 和 UDP 7444**，后台只发布到服务器本机 [127.0.0.1:7450](http://127.0.0.1:7450/)。把 `.secrets/admin` 中的管理员 `admin` 密码和 `.secrets/personal` 中的设备账号 `devices` 密码分别转存到密码管理器。设备首次登录后，在后台核对并批准。

想自己设置站点名、账号、数据库和中继上限，可以将 `example.env` 复制为 `.env`，权限设为 `600`，填好域名、绑定地址和密码，再执行 `docker compose up -d --build --wait`。已有实例沿用原配置。密码文件、外部数据库、单独使用 Docker、QUIC 中继设置以及升级步骤见 [Docker 图文教程](docs/wiki/Docker-zh-CN.md)。

### Windows 或 Linux 直接运行

从解压目录运行 Windows 的 `.\server\awaconnect-server.exe` 或 Linux 的 `./server/awaconnect-server`。默认使用当前工作目录下的 `./data`，在本机浏览器打开 [127.0.0.1:7450](http://127.0.0.1:7450/)。**首次能打开向导的人可以创建管理员。** 初次安装在可信本机或受保护的管理网络完成，远程主机也可以临时用 SSH 转发。

默认使用 SQLite。在高级设置中可选 MySQL、MariaDB、PostgreSQL。填写设备实际可达的地址，勾选允许其他设备连接。新版中心新装默认用 TCP 7443 做设备控制和兼容中继、UDP 7443 做地址探测、UDP 7444 做 QUIC 中继。新版客户端还能复用这个中继端口对照 IPv4 映射，无需第三方服务。管理页面单独走 7450。已有实例可在「实例设置 → QUIC 中继」开启并放行相应 UDP 端口。完整步骤见[带标注的安装教程](docs/wiki/Self-hosting-zh-CN.md)。

![个人中心管理三台设备和两个应用的授权](docs/wiki/images/center-hero.png)

## 日常使用

- 桌面窗口可以关闭，设备后台继续运行。Android 切到串流应用时请允许后台活动。
- 优先 QUIC 直连。可以开启 TCP 备用、固定协议，或使用中继。切换网络后会重新寻址，显示「正在打洞」时不必反复点。
- 对方新共享时会弹出列表，由你决定是否建立入口。撤销经完整目录确认后自动移除入口并释放监听。「入口就绪」仅表示本机准备好接收访问。
- 已同步离线许可的设备能在期限内重新直连。中心不可达时也可能延后收到撤销。中继本身停机时，经过该中继的连接会中断。

## 源码构建

打开 [AwaConnect.slnx](AwaConnect.slnx) 可以浏览基于 .NET 11 的 C# 项目。在仓库根目录运行 Cargo 命令即可使用 [Rust 工作区](Cargo.toml)。

| 模块 | 源码入口 |
| --- | --- |
| 设备服务与命令行 | [NativeAOT 宿主](src/Agent) · [Rust 传输核心、CLI 和 OpenWrt 后台](src/Core) · [通信协议](src/Protocol) |
| 客户端 | [AwAUI 共享界面](src/UI) · [桌面端](src/Desktop) · [Android](src/Android) · [浏览器控制台](src/Browser) · [本机进程通信](src/Native) |
| 自托管中心 | [ASP.NET Core 服务](src/Server) · [QUIC 中继](src/ServerQuic) · [React 管理界面](src/Admin) |
| 构建与测试 | [构建脚本](scripts) · [打包和签名](scripts/AwaConnect.Build) · [部署文件和 LuCI](scripts/deploy) · [测试](tests) |

以下为已准备好 Rust 工具链、Node.js 24、pnpm 12、Clang、LLVM 和 .NET 11 的 Linux x64 示例。具体版本和跨平台依赖见[从源码构建](docs/build.md)与[发行工作流](.github/workflows/release.yml)。

```bash
scripts/setup-dotnet.sh
bash scripts/build-admin.sh
bash scripts/verify.sh unit
scripts/build-server.sh linux-x64
scripts/build-server.sh win-x64
AWA_WITH_WEB=0 scripts/build-desktop.sh linux-x64
```

[协议与架构](src/Protocol/README.md) · [变更记录](docs/CHANGELOG.md) · [安全边界](docs/SECURITY.md) · [参与贡献](docs/CONTRIBUTING.md) · [第三方组件](THIRD_PARTY.md)

## 许可证

项目采用 [MIT + NO CLAUDE 1.0](LICENSE)，源自 [the-shop/mitnc](https://github.com/the-shop/mitnc)。源码公开，许可包含排除条款和再分发条件，请在使用和分发前阅读全文。第三方组件保留各自的许可。
