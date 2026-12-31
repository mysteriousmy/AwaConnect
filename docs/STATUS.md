# AwaConnect 平台与验证范围

**0.2.3** · [发行说明](releases/v0.2.3.md) · [使用手册](wiki/Home-zh-CN.md) · [本版验证](verification/0.2.3.md) · [复现方法](verification/README.md)

## 个人模式与高级模式

独立配对可通过二维码或文件逐台加入，最多保存 64 个对端。自建中心可由管理手机扫码确认新电脑，集中管理账号与授权，并签发限时离线直连许可。家庭网络默认隔离成员，按需开放互访。纯命令行可以与桌面和 Android 混用。[终端图解](wiki/Command-line-zh-CN.md)涵盖实时监测、配对应答、应用恢复、网卡核准和更新。[个人模式](wiki/Personal-mode-zh-CN.md) · [高级模式](wiki/Advanced-mode-zh-CN.md) · [命令行](cli.md)

连接优先尝试 QUIC，也能指定 TCP 或启用中继。没有中心时需要有可达的地址。缓存的候选地址可能失效，不能保证跨网络打洞成功。中心中断后，已有的离线许可在到期前仍可使用，撤销传播可能延迟。中继依赖对应服务可用。参阅[网络说明](network.md)与[安全边界](SECURITY.md)。

0.2.0 阶段的实验结果见[双端随机映射、HTTP/2 起播与 Android 内存](verification/ipv4-resilient.md)。上次记录见[双端随机 IPv4 映射复测](verification/ipv4-expanded.md)和[中继串流对照](verification/relay-quality.md)。实验只在隔离网关和测试进程中进行。文中的直连率不能推算运营商实网表现，正式发布包仍以对应版本记录为准。

### 多网段与回程路由（v0.2.3）

Linux 和 OpenWrt 可为每台设备独立选择多个内网地址、来源、协议和方向。接收端按网段处理地址冲突。网关基于实际路由核准下一跳。默认仍用 SNAT 和标准协议。额外 IPv4 单播协议需要保留源 IP、可达的回程和无冲突的真实地址。详见[网关图解](wiki/Subnet-routing-zh-CN.md)和[本版测试范围](verification/0.2.3.md)。

### 同网段访问（v0.2.2）

接收端支持 IPv4 家庭内网和高级点对网的本地地址换算。自动分配按网段进行，每个获准主机保留独立地址和原端口。现有网关仍核验真实网段。Linux 隔离测试覆盖双网关和旧版网关互通。Windows 10、更新后的 Windows 7 SP1 和 Android 16 虚拟环境也已验证两端地址和端口相同时的访问、重连与撤权。参阅[跨平台验证](verification/virtual-networks.md#当前核对范围)和[图文步骤](wiki/Advanced-mode-zh-CN.md)。请将接收端的界面和设备服务一起升级至 v0.2.2。

## 开机启动与防火墙

[桌面和命令行](wiki/System-service-zh-CN.md)区分开机运行的系统服务与登录启动项。关闭界面可保留后台连接。防火墙放行需用户批准，重启后保留。原生 Linux 与 Windows 中心只对实际设备监听生成放行方案。OpenWrt 使用 LuCI 或 `awactl` 管理持久规则。Android 由系统管理网络权限和后台运行。

## 中心管理与静态部署

直接运行 `awaconnect-server`，默认使用工作目录内的 `./data` 并在 `http://127.0.0.1:7450/` 提供管理后台。请在受保护的环境完成首次安装，再允许其他管理员访问。Linux 静态版和 Windows 原生版均内置管理页面，均发布 x64 与 ARM64。Windows 中心要求 Windows 11 或 Server 2022 及以上。默认 SQLite，也可选择 MySQL、MariaDB 或 PostgreSQL。

[初始化与管理](center-admin.md) · [Docker 一键部署](wiki/Docker-zh-CN.md) · [systemd 和容器运维](deployment.md) · [备份恢复](recovery.md)

## 平台边界

| 平台 | 已有验证记录 | 仍需按设备确认 |
| --- | --- | --- |
| Linux | x64 与 ARM64 客户端按 glibc 2.27 构建。x64 有原生、X11 和 Wayland 测试，Debian 13 虚拟机验证开机服务和防火墙。 | 各发行版的桌面、驱动、启动时可用的用户目录。ARM64 的部分测试使用 QEMU。 |
| Windows | 在 Windows 7 SP1 x64 虚拟机验证安装、配对、共享、Wintun、服务开机运行和防火墙。Windows 包使用 UPX，关闭 CFG。 | ARM64 真机、不同显卡驱动和域策略。Windows 包未附 Authenticode 签名。 |
| macOS | Intel 和 Apple 芯片分别构建，提供通用应用和 DMG。 | 未完成原生交互、LaunchDaemon 与应用防火墙实机验收。使用 ad hoc 签名，未经 Apple 公证。 |
| Android | x64 模拟器覆盖 4 KiB 与 16 KiB 页，后台恢复、通知和权限。 | ARM64 手机厂商的冻结与回收策略不同。请按[手机图解](wiki/Android-zh-CN.md)实测。 |
| OpenWrt | [六种 ABI](verification/openwrt.md)完成安装、换址、升级、双向收发和撤销。x64 另有[真实 LuCI 与控制台交互](wiki/OpenWrt-zh-CN.md)。 | 各型号的剩余闪存、内核、浮点 ABI、硬件吞吐与长期稳定性。 |

已发布的兼容构建不能替代操作系统安全更新。项目尚未经过独立安全审计。涉及生产网络或重要资源时，请先在自己的测试环境核对权限、故障恢复和备份。
