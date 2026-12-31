# 客户端安装与平台范围

本页覆盖 `0.2.3` 和相关测试记录。首次安装请先核对[签名和平台限制](wiki/Updates-zh-CN.md)与[安全边界](SECURITY.md)。尚未经过独立安全审计。

[下载正式版](https://github.com/mysteriousmy/AwaConnect/releases/latest) · [按用途选包](../README.zh-CN.md#下载与安装) · [个人模式](personal.md) · [网卡权限与路由](network.md)。部分平台的硬件和固件记录来自 [个人模式验证](verification/personal.md)，不代表本版已重复每一项。

| 系统 | 构建目标 | 平台验证历史 |
| --- | --- | --- |
| Linux 服务端 | x64、ARM64 | x64 原生进程及隔离 Debian 13 虚拟机中的 systemd 与 Compose。ARM64 通过 QEMU 用户态运行互通测试 |
| Windows 服务端 | x64、ARM64 | 面向 Windows 11 或 Windows Server 2022 起的系统 TLS 1.3。解压后执行 `server\awaconnect-server.exe`，见[安装向导](wiki/Self-hosting-zh-CN.md) |
| Linux 桌面 | x64、ARM64 | UI 和 CLI 面向 glibc 2.27，Ubuntu 18.04 容器启动测试。ARM64 本地使用 QEMU。另有 Debian、Arch 与 AppImage 包 |
| Windows 客户端 | x64、ARM64 | Windows 7 SP1 x64 虚拟机实测安装、直连、开机服务和防火墙。虚拟网卡需要系统更新，已在更新后的 Windows 7 SP1 和 Windows 10 上验证[同网段访问](verification/virtual-networks.md#当前核对范围)。ARM64 面向现代系统 |
| macOS | Intel x64、Apple silicon | 独立架构压缩包和通用 ZIP、DMG。通用包使用临时签名。无 Developer ID 和公证，未做完整原生桌面验收 |
| Android | x86_64、arm64-v8a | 两种 ABI 均发布正式 APK。基础功能见[报告](verification/0.1.1.md)。新增的[同网段访问](verification/virtual-networks.md#当前核对范围)已在 Android 16 x86_64 模拟器验证，厂商后台限制需要按设备确认 |
| OpenWrt | 下表六种 musl ABI | 25.12.7 对应内核和根文件系统的隔离虚拟机，含大端、小端 MIPS。未在用户路由器上安装 |
| 中心管理后台 | 内置静态网页 | x64 通过 Chromium、Firefox、WebKit 浏览器交互验证和空白容器检查。ARM64 中心经 QEMU 用户态与 Chromium 互通。独立的[启用方法](center-admin.md) |
| 客户端 Web 控制台 | 浏览器 WASM | Linux 上用 Playwright 的 Chromium、Firefox 和 WebKit 实测桌面与窄屏。移动设备浏览器、Safari 和读屏软件仍待验证 |

## 桌面通用

日常安装推荐[开机启动、登录自启和永久防火墙规则](wiki/System-service-zh-CN.md)。Windows 的系统服务、Linux 的系统级 systemd 服务和 macOS 的 LaunchDaemon 都复用用户身份。也可用登录自启只启动后台或同时打开界面。以下各平台的手动配置适用于已有部署，请避免重复注册。

**便携版请先全部解压到单独文件夹**。Windows 双击根目录的 `AwaConnect.exe`，Linux 在这个目录运行 `./AwaConnect`。只复制主程序、直接在 ZIP 内打开或移动 `agent` 目录都可能导致找不到后台。要在桌面放快捷方式，请让它指向解压目录中的主程序。 说明文档和许可证位于 `help` 目录。

桌面界面与 Agent 是两个 NativeAOT 进程。界面会优先连接已有后台，尚未启动时自动调用随包的 `awaconnect start`，首次启动会在当前用户的默认目录生成身份。启动暂时失败时会自动补试一次。关闭窗口保留服务，重新打开可接管同一用户同一目录的进程。若已安装系统服务并手动停止，可在首页点「启动系统服务」。注销、强制关机、系统回收进程等情况取决于操作系统。

遇到「找不到本机服务程序」时，请检查下表中的两个程序是否都已解压，再点「重新检测」。若提示系统阻止启动，请检查企业策略或程序执行权限。保留原来的数据目录即可，无需重置设备。

Windows 和 Linux 的窗口按钮位于页面标题右侧，依次为最小化、最大化或还原、关闭。拖动标题文字或顶栏空白处可移动窗口，双击可切换最大化。窗口未最大化时可拖动四边和四角调整大小。macOS 使用左上角原生红黄绿按钮，双击行为跟随系统偏好。

在 niri 的 Wayland 会话中，最小化会隐藏窗口并暂停界面轮询。再次以相同数据目录启动 AwaConnect 可恢复原窗口。若启动时用了 `--data`，恢复时请传入同一目录。其他桌面使用系统的最小化操作。

| 环境 | 程序位置（相对于已解包目录） | 默认状态目录 |
| --- | --- | --- |
| Linux | `AwaConnect` 和 `agent/awaconnect` | `$XDG_STATE_HOME/awaconnect`，未设置、为空或为相对路径时用 `$HOME/.local/state/awaconnect` |
| Windows | `AwaConnect.exe` 和 `agent\awaconnect.exe` | `%LOCALAPPDATA%\AwaConnect` |
| macOS | `AwaConnect.app` 和 `Contents/Helpers/awaconnect` | `~/Library/Application Support/AwaConnect` |

可在桌面程序或 Agent 指定 `--data 绝对路径`。桌面程序还接受 `--agent 可信可执行文件绝对路径`。使用自定义目录时，所有管理命令都需带相同的 `--data`。Unix 控制套接字需要较短的路径。程序目录与状态目录必须分开。不要从公共可写目录启动自动运行的二进制文件。

Linux 遵循 [XDG 状态目录约定](https://specifications.freedesktop.org/basedir-spec/latest/)。若之前在空的或相对的 `XDG_STATE_HOME` 下启动过旧版本，原来的身份可能存放在启动目录下。先停止原服务，核对旧目录所有者、权限和完整设备指纹，用 `--data` 明确指定该目录。不要合并两份身份。桌面和命令行都不会从当前工作目录自动搜索旧配置。找不到有效的用户目录时需显式指定路径。

**查看版本**。进入「偏好设置 → 本机控制 → 版本信息」，可查看客户端和本机服务各自的版本、编译时使用的 AwAUI 和 AwA.Arc 版本、当前窗口平台以及实际的渲染后端。复制只包含这些信息。浏览器里显示的是 Web 界面的图形环境。Linux 上也可直接运行 `./AwaConnect --version`，无需打开窗口或启动 Agent。

Agent 默认记住系统分配的两个 QUIC 高端口，分别对应 IPv4 和 IPv6。重启时优先尝试原端口，有助于继续利用网关未过期的 UDP 映射。端口被占用或与本地 UDP 规则冲突时会重新分配。该提示保存在私有目录的 `quic-ports.json`（Windows 为 `quic-ports.dpapi`），可以在停服时删除，迁移时无需复制。每次启动都会重新验证身份和建立连接。

需要每次随机分配时，用 `awaconnect run --udp-port 0`。需要固定端口时，传入 1024 至 65535 的数值。指定端口被占用会使本次启动的直连不可用，自动模式在双方允许时仍可使用自建中继。QUIC 端口仅用于已授权设备间的传输，业务接入端口仍只绑定回环。

控制中心暂时不可达时，Agent 会逐渐延长重试间隔。Linux 和 OpenWrt 只在较长的网络重试等待中订阅地址与路由变化，Windows 和 macOS 的桌面服务使用[系统地址变化通知](https://learn.microsoft.com/en-us/dotnet/api/system.net.networkinformation.networkchange.networkaddresschanged)。系统不提供通知时仍按计时器重试。换网不保证已有连接连续，恢复在线后可以重新连接原端口。

### Linux

在本地图形会话中启动 `./AwaConnect`。最小系统需具备相应的 Wayland 或 X11、字体与图形运行库。无桌面时可只用 `./agent/awaconnect`，见[命令行示例](cli.md)。OpenWrt 使用单独的 musl 产物。Ubuntu 18.04 的 glibc 兼容测试不涵盖所有桌面驱动。配置了较老 CPU、内核或 GPU 的机器请先验证实际使用场景。

当前使用 AwAUI 0.3.28 和 AwAUI.Arc.Primitives 0.3.11。Linux 桌面优先用 Vulkan，驱动无法初始化时允许框架回退到软件渲染。显式设置的 `AWAUI_RENDERER` 会优先于应用默认值。若只剩背景、文字消失或图表上下颠倒，请退出窗口后试用 `./AwaConnect --software`，并检查是否曾强制指定 GLES。界面重启不需要重启后台服务或删除数据。详见[渲染回归记录](verification/linux-rendering.md)。

若要登录时自动启动，在已解包的客户端顶层执行。这里使用与中心相同的分版本安装布局。新安装前核实路径没有被占用。

```bash
set -euo pipefail
if [[ -e /opt/awaconnect/client || -L /opt/awaconnect/client ]]; then exit 1; fi
version=/opt/awaconnect/versions/0.2.3
sudo install -d -m 0755 /opt/awaconnect /opt/awaconnect/versions "$version"
test ! -e "$version/client"
sudo install -d -m 0755 "$version/client"
sudo cp -R --no-preserve=ownership AwaConnect agent fonts integration "$version/client/"
if test -d web; then sudo cp -R --no-preserve=ownership web "$version/client/"; fi
sudo chmod -R u=rwX,go=rX "$version/client"
sudo ln -s "$version/client" /opt/awaconnect/client
install -Dm644 integration/awaconnect-agent.service "$HOME/.config/systemd/user/awaconnect-agent.service"
install -Dm644 integration/org.awaconnect.Desktop.desktop "$HOME/.local/share/applications/org.awaconnect.Desktop.desktop"
systemd-analyze --user verify "$HOME/.config/systemd/user/awaconnect-agent.service"
systemctl --user daemon-reload
```

仅在**未初始化**时运行一次 `/opt/awaconnect/client/agent/awaconnect init --name Laptop`。已由界面初始化的设备，先关闭界面并用相同用户执行 `/opt/awaconnect/client/agent/awaconnect stop` 停止手工进程，再切换到服务托管。

```bash
systemctl --user enable --now awaconnect-agent
systemctl --user status awaconnect-agent --no-pager
for attempt in {1..20}; do
    if /opt/awaconnect/client/agent/awaconnect status >/dev/null 2>&1; then break; fi
    sleep 0.25
done
/opt/awaconnect/client/agent/awaconnect status
```

用户级服务默认按登录会话运行。退出登录后是否保留取决于本机用户管理策略。无头主机按需由管理员审核并开启 [linger](https://man7.org/linux/man-pages/man1/loginctl.1.html)。它影响整个用户的服务生命周期。卸载时关闭界面，`systemctl --user disable --now awaconnect-agent`，移走上述用户服务文件与桌面项并 `systemctl --user daemon-reload`。按记录撤销专为此项目开启的 linger。保留个人数据和中心端的独立安装。

### Windows

x64 和 ARM64 的压缩版 EXE 默认使用 UPX，编译时关闭 CFG。保留此项防护可使用[未压缩构建选项](build.md#发布时压缩)。Wintun 的签名库以原文件随包提供，仅在启用虚拟网卡时加载。Windows 7 SP1 兼容构建限 x64，仍受 .NET 11 指令集基线、系统补丁、图形和驱动限制。

在当前用户的私有程序目录解包并启动 `AwaConnect.exe`。CLI 使用 `.\agent\awaconnect.exe status`。身份、配置和 IPC 文件通过当前用户的 DPAPI 保护，控制通道使用限制到当前用户的命名管道。不要把这些文件复制到其他系统账户当作备份。

首次使用后，想让当前用户登录时启动 Agent，可先在可信 PowerShell 中检查 `.\integration\StartAtSignIn.ps1 -Action Enable -WhatIf`。再用 `-Action Enable`、`-Action Status` 或 `-Action Disable` 管理当前用户任务。脚本需要任务计划程序模块，受系统策略限制。不要为了开发包绕过脚本执行策略。禁用任务后另行停止正在运行的服务，关闭界面并移走程序目录。真实系统上的安装、任务注册与卸载还需验证。

### macOS

当前打包的最低系统版本声明为 macOS 15.0。请在可信构建环境中完成签名与公证，验证应用及嵌套辅助程序后再安装。不提供关闭 Gatekeeper 的指令。配套的 `org.awaconnect.agent.plist` 以 `/Applications/AwaConnect.app/Contents/Helpers/awaconnect` 为启动路径。先完成身份初始化并停止手工进程，核实路径后使用当前用户的 LaunchAgent。

```bash
plutil -lint org.awaconnect.agent.plist
install -d "$HOME/Library/LaunchAgents"
install -m 0644 org.awaconnect.agent.plist "$HOME/Library/LaunchAgents/"
launchctl bootstrap "gui/$(id -u)" "$HOME/Library/LaunchAgents/org.awaconnect.agent.plist"
launchctl print "gui/$(id -u)/org.awaconnect.agent"
```

卸载前 `launchctl bootout "gui/$(id -u)/org.awaconnect.agent"`，移走本项目的 plist 和应用。以上为待实机验证的安装流程。

## Android

安装包名为 `org.awaconnect.client`，最低 API 为 26，目标 API 为 37。正常升级要求包名和签名相同，覆盖安装可保留配对。卸载会删除应用私有身份。见[签名核验](wiki/Updates-zh-CN.md)。

- 第一次在前台打开应用并启动服务，按系统提示授予通知及需要的本地网络权限。Android 17 访问局域网受限时，可从「偏好设置」进入系统权限管理。邀请支持系统文件选择器或粘贴，不索取整个文件系统的访问权。
- 若手机上窗口花屏或文字缺失，在支持[应用快捷方式](https://developer.android.com/develop/ui/views/launch/shortcuts/creating-shortcuts)的桌面上长按图标，选择「兼容显示」或「使用软件渲染打开」。它会重新创建界面，尚未提交的表单内容可能丢失。可在「偏好设置 → 本机控制」确认软件渲染。此选项只对本次界面生效，模拟器默认使用软件渲染。
- 界面与连接服务使用不同的进程。`:agent` 为应用私有的 connectedDevice 前台服务，从通知或设置可停止。应用数据放在私有的 `NoBackupFilesDir`。没有默认开机自启，也没有要求关闭系统省电功能。
- Android 13 及以上[拒绝通知权限](https://developer.android.com/develop/ui/compose/notifications/notification-permission)后，通知栏可能没有服务按钮。要断开所有连接，在应用中打开「偏好设置 → 设备服务 → 停止服务」，再核对服务已停止。
- 新设备的 P-256 签名私钥由 [Android Keystore](https://developer.android.com/privacy-and-security/keystore) 生成和使用。应用持有密钥引用，TLS 与登记使用签名接口。硬件保护级别取决于设备。配置文件仍在应用私有目录中。
- 从早期开发包同签名升级时，服务会在持有数据目录锁的情况下导入原私钥。核对公钥指纹并验证实际签名后才移除原文件。升级中断后可再次启动，**不要回装只支持文件私钥的旧包**。删除文件无法保证闪存中的历史副本被擦除。遇到身份异常请按[设备身份恢复说明](recovery.md#android-设备密钥不可用)处理。
- 关闭界面时，连接仍由前台服务维持。若系统回收了服务，**已有连接会中断**。系统之后可[重建用户启动的服务](https://developer.android.com/reference/android/app/Service#START_STICKY)，重新核实身份、恢复监听并申请新许可。旧业务请求不会被重放，Web 控制台不会自动重新开放。恢复时机取决于系统。主动停止、强行停止应用或重启手机后需要重新启动。请在实际机型上测试待机、省电策略与网络切换。详见[模拟器验证](verification/android.md)与 [Android 前台服务说明](https://developer.android.com/develop/background-work/services/fgs)。
- 恢复网络后，服务会尝试提前结束网络故障引起的重试等待。看到「在线」时可以重新连接原来的本机端口。旧的 SSH、远程桌面等会话仍可能需要手动重连。应用不会自动重发断网前的操作。
- 若 Android [拒绝前台服务启动](https://developer.android.com/develop/background-work/services/fgs/troubleshooting)，应用保留身份与映射并停止本次启动。重新打开应用并留在前台。如果仍显示「启动受限」，点击「重试」或「打开应用设置」检查本机限制。无需清除应用数据。

## OpenWrt

使用 GitHub 正式版时直接看[OpenWrt 签名包安装](wiki/OpenWrt-zh-CN.md)。下文的打包、测试密钥和安装命令供自行构建使用。

v0.2.3 可在 [LuCI 共享多个内网网段](wiki/OpenWrt-zh-CN.md)，核对下一跳、保留来源和开机启动。网关模式需与固件匹配的 `kmod-tun`、`ip-full`、nftables、IPv4 转发和相应路由。普通端口转发无需 TUN。核心、LuCI 和 Web 请使用同版本的包。按[本版验证记录](verification/0.2.3.md)区分实际转发测试和仅编译的目标。

路由器核心为 Rust Agent 和 CLI，可选装 `luci-app-awaconnect`、`awaconnect-web`。选择 **apk 报告的确切 ABI**。先核对 `cat /etc/openwrt_release`、`apk --print-arch`、`df -k / /tmp` 与 `free`。处理器家族一致仍可能有浮点、字节序、指令集、libc 或固件差异。目前验收范围仅含 OpenWrt 25.12.7，表中的虚拟板型用于验证 ABI。

| 构建参数 | 安装包架构 | 处理器 |
| --- | --- | --- |
| `malta/be` | `mips_24kc` | MIPS32 大端，24Kc |
| `malta/le` | `mipsel_24kc` | MIPS32 小端，24Kc |
| `x86/generic` | `i386_pentium4` | x86 32 位 |
| `x86/64` | `x86_64` | x64 |
| `armsr/armv7` | `arm_cortex-a15_neon-vfpv4` | ARMv7 硬浮点 |
| `armsr/armv8` | `aarch64_generic` | ARM64 |

### 先确认存储空间

在 OpenWrt 25.12.7 虚拟机上，主包下载约 2.1 至 2.5 MiB，安装增加约 2.2 至 2.6 MiB。LuCI 附加包约 12 KiB，不含固件的 LuCI 依赖。选装 Web 再下载约 5.1 MiB。仅使用 CLI 可省去整个 Web 包。见[六种 ABI 的实测值](verification/openwrt.md)。

```sh
df -k / /tmp /usr /etc
free
apk --print-arch
```

关注存放程序和配置的可写分区，以及 `/tmp` 所在的内存盘。下载文件、已安装文件和升级时的临时副本可能同时存在。升级前请在保留旧版本和配置后，再为一份完整的新安装和文件系统开销留出空间。曾在仅剩 4204 KiB 可写空间时遇到字体解包失败。具体占用随固件、压缩和分区格式变化。

虚拟组网需要按固件准备 kmod-tun 与完整的 iproute2 工具。点对网还需要已启用 IPv4 转发和 nftables。常驻服务用普通用户，单独的 `awa-network` 只按审批结果启动对应网卡。参阅[使用网关和固定开机计划](network.md)。

### 在构建机打包

完成[源码构建](build.md)后，在 Linux 构建机上使用 apk-tools 3、OpenSSL 和自己的 APK 签名密钥。单架构归档只包含程序与脚本。以下是单独测试安装用的临时密钥，私钥只在构建机上。正式使用时另行管理离线签名、可信公钥登记和轮换。不要把测试公钥加入系统全局信任目录。

```bash
set -euo pipefail
umask 077
testkeys=$(mktemp -d)
mkdir "$testkeys/private" "$testkeys/public"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$testkeys/private/awa-lab.pem"
openssl pkey -in "$testkeys/private/awa-lab.pem" -pubout -out "$testkeys/public/awa-lab.pem"
sha256sum "$testkeys/public/awa-lab.pem"
abi=mipsel_24kc
APK_SIGN_KEY="$testkeys/private/awa-lab.pem" ./scripts/pack-openwrt.sh "$abi"
```

需要 LuCI 时给最后一行加 `--luci`。需要本机 Web 控制台就先构建 Web，再加 `--web`。两个选项可同时使用。`awaconnect-web` 只包含静态资源，依赖相同版本的服务包。附加包采用 gzip 预压缩，需支持 gzip 的浏览器。WASM 在管理设备的浏览器中运行。仅 CLI 使用不需要这部分空间。

### 在设备安装

在设备上通过可信的管理通道新建仅管理员可写的临时目录，例如 `stage=$(mktemp -d /tmp/awa.XXXXXX)`，再执行 `mkdir -m 700 "$stage/keys"`。只传送构建机 `artifacts/openwrt/$abi/` 下的已签名 APK 到 `$stage`，以及 `public/awa-lab.pem` 到 `$stage/keys/awa-lab.pem`。独立核对公钥摘要。私钥不离开构建机。预留已安装程序、配置、升级和系统运行所需的空间，内存盘上的下载文件也会占用 RAM。

```sh
set -eu
cd "$stage"
printf '输入从构建机独立核对的公钥 SHA-256 摘要 > '
read -r expected
test "${#expected}" = 64
test "$(sha256sum keys/awa-lab.pem | cut -c1-64)" = "$expected"
set -- ./awaconnect-0.2.3-r1.apk
for addon in luci-app-awaconnect awaconnect-web; do
    if [ -f "./$addon-0.2.3-r1.apk" ]; then set -- "$@" "./$addon-0.2.3-r1.apk"; fi
done
apk --keys-dir "$stage/keys" --no-network verify "$@"
apk --keys-dir "$stage/keys" --no-network --force-non-repository add "$@"
/etc/init.d/awaconnect enable
/etc/init.d/awaconnect start
```

`--force-non-repository` 允许安装未在当前仓库索引中的本地包。上述流程保留签名校验。设备需已有 `libc`、`libgcc1`、`procd` 等依赖。管理公共软件源或升级固件前先自行验证包兼容性。不要在签名失败时关闭校验。

安装不会自行启动进程。启用并启动后等待几秒，执行 `awactl status`。`procd` 首次启动会用专用非 root 用户建立 `/etc/awaconnect` 中的设备身份。管理员运行 `awactl` 时会切换到相同用户访问本机接口。不要用 root 直接操作该私有目录中的配置。邀请可通过受保护通道传入仅服务用户可读、可达的文件，加入后清除邀请。将[快速开始](quickstart.md)中设备命令的 `awaconnect` 替换为 `awactl` 即可。

### 升级本地 APK

在维护时段操作，停服会断开现有连接。先备份私有状态，另存原公钥及签名包，核对设备指纹。若已安装 Web 或 LuCI，已安装的包必须来自同一版，在同一条 `apk add` 中升级。在构建机上可用 `AWA_APK_REVISION=2` 生成同一软件版本的第二个打包修订，默认值为 1。包的修订号和[发布清单的防回退序号](release.md)相互独立。不要重用同一版本号和修订号分发不同内容。

以下以从 `r1` 到 `r2` 为例。按首次安装的步骤在新临时目录中独立核对信任公钥，检查要安装的包与发布记录，重新检查空间。保留旧配置。仅升级用户已安装的组件。

```sh
set -eu
cd "$stage"
set -- ./awaconnect-0.2.3-r2.apk
for addon in luci-app-awaconnect awaconnect-web; do
    if apk --no-network list --installed --manifest | grep -q "^$addon "; then
        set -- "$@" "./$addon-0.2.3-r2.apk"
    fi
done
apk --keys-dir "$stage/keys" --no-network verify "$@"
/etc/init.d/awaconnect stop
apk --keys-dir "$stage/keys" --no-network --force-non-repository add "$@"
apk --no-network list --installed --manifest | grep '^awaconnect'
/etc/init.d/awaconnect start
```

核对 `awactl status` 的设备指纹、状态、映射和监听端口，再试一次真实业务请求。Web 需手动重新开启。若安装失败，保留原状态并检查实际已安装的版本，避免启动一套只更新了一部分的文件。确认发布策略允许后，使用完整的已验证包修复。通过本地文件安装会在 apk 的 world 中记录约束，详见 [apk-add 手册](https://man.archlinux.org/man/apk-add.8.en)。

### 可选管理与卸载

[LuCI 启动、授权、防火墙与本机控制台图解](wiki/OpenWrt-zh-CN.md)。Web 附加包放在 `/usr/share/awaconnect/wwwroot`。如果服务已经启动，安装或移除该包后需在维护时段重启服务。控制台默认关闭。开启后只监听设备自己的回环地址。可通过已有的 SSH 管理通道转发到管理机的**同一个**回环端口，Host 与 Origin 必须和服务返回的值完全相同。

1. 在设备上运行 `awactl web-enable --port 18562`，确认返回 `127.0.0.1:18562`。
2. 在已核验 SSH 主机身份的管理机上，运行 `ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:18562:127.0.0.1:18562 router`。`router` 代表自己的 SSH 主机配置。
3. 在设备执行 `awactl web-code`，在管理机浏览器打开 `http://127.0.0.1:18562/`，手工输入一次性码。不要开放 WAN 或 LAN 管理端口。结束后运行 `awactl web-disable` 并关闭 SSH 转发。
4. 卸载前先检查并移除不再需要的 `awactl firewall` 永久规则，再按需吊销身份、导出映射，再执行 `/etc/init.d/awaconnect stop` 和 `/etc/init.d/awaconnect disable`。若有附加包，先对已安装的包执行 `apk del luci-app-awaconnect` 或 `apk del awaconnect-web`，再 `apk del awaconnect`。卸载保留专用用户及权限为 0700 的状态目录。固件升级前另行核实配置保留范围，备份中可能含密钥。
