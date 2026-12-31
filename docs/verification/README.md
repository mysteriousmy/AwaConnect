# 验证指南

当前正式版见 [0.2.3 多网段、来源与协议验证](0.2.3.md)，也可回顾 [0.2.2 同网段、端口与重连验证](0.2.2.md)和 [0.2.1 终端验证](0.2.1.md)。以下为此前各阶段的测试方法与实验结果。

**参阅[个人模式、离线和组网验证](personal.md)和[虚拟网络与服务目录短验证](mesh.md)。** 其余条目保留早期的本机自测。使用临时实例、独立密钥和受控回显服务。没有借用用户的家庭网络、真实路由器或线上中心。原型成绩见[选型实验](../experiments/quic/README.md)，不计入产品测试。

中心安装向导和管理操作见[当前验证范围](../STATUS.md#中心管理与静态部署)。`tests/ui/setup.mjs` 以临时实例检查首次安装、移动端布局、口令更换和重启恢复，`tests/ui/center.mjs` 再用真实客户端测试审批和吊销。测试远端驱动只用一次性专属空库，不使用生产账号。

| 要判断的问题 | 记录 |
| --- | --- |
| 发布前验证的直连率、起播首帧、后台回收与资源限制 | [双端随机映射、HTTP/2 起播与 Android 内存](ipv4-resilient.md) |
| QUIC 和 HTTP/2 中继的帧时限、带宽骤降恢复与中心流量 | [中继串流对照](relay-quality.md) |
| Moonlight 限速、切换网络、重连及地址族 | [串流与映射恢复实验](streaming.md) |
| 独立配对多台手机、允许成员互访、跨网段访问 | [虚拟网络预览](virtual-networks.md) |
| 双层 NAT、对称 NAT 和受限 UDP 的本地对照结果 | [跨网络连接实验](connectivity-lab.md) |
| 默认两次重试时的双端随机映射、独立配对和串流负载 | [双端随机映射复测](ipv4-expanded.md) |
| 新旧客户端交错测试、应用回显、资源开销与动态模型 | [双端随机映射下的直连实测](ipv4-authorized.md) |
| 有中心、独立配对和自建辅助节点的 IPv4 冷启动实测 | [直连率与失败边界](ipv4-traversal.md) |
| 在同一组网关条件下对比等量映射与单侧完整覆盖 | [IPv4 动态映射对照](ipv4-mapping-replay.md) |
| 什么网络能直连，何时中继，切网后旧流会怎样 | [网络和恢复](network.md) |
| 一条新连接要等多久，持续传输能跑多快，弱网 UDP 会丢多少 | [延迟、吞吐与资源](performance.md) |
| 状态刷新、连接授权和新建直连的开销有什么变化 | [.NET 性能对照](dotnet-performance.md) |
| 长时间运行是否释放资源，进程重启是否重复请求 | [稳定性](stability.md) |
| 窗口为何只剩一小块，如何核对 AwAUI 版本和动画开销 | [Linux 桌面](linux-rendering.md) |
| 关掉应用、系统回收和主动停止各有什么结果 | [Android](android.md) |
| 六种路由器 ABI 的占用、升级与撤销情况 | [OpenWrt](openwrt.md) |
| 源码能否独立恢复，如何核对自建发行包 | [构建与部署](distribution.md) |

[个人网络、离线预授权和传输验证](personal.md) · [使用教程](../personal.md)

## 从本地开始

使用 Linux x64 普通用户。先按[构建说明](../build.md)生成 Linux x64 中心、桌面、Web 和纯 Rust 的 `target/release/awaconnect`。核心的两种入口分别由 C# NativeAOT 宿主和 Rust CLI 调用。做版本对照时保留整套二进制和测试脚本的快照，避免用新产物覆盖测试正在重启的进程。

```bash
./scripts/demo.sh --check
./scripts/verify.sh unit
./scripts/verify.sh integration
./scripts/verify.sh network
```

[验证入口](../../scripts/verify.sh)一次接收一个组名。组内任何命令出错就停止。除单元测试的正常还原外，大多数测试可以在已准备好依赖的机器上断网执行。程序会临时绑定回环端口，隔离网络组只在新建的用户、进程和网络命名空间内配置测试地址、网关与丢包条件。不要以 root 身份运行，不要把单个 `tc` 或 `nft` 操作复制到宿主网络。若系统禁用无特权命名空间，改用一次性 Linux 虚拟机。

| 组名 | 工作内容 | 额外条件 |
| --- | --- | --- |
| `unit` | Rust 格式、Clippy、单元测试，.NET 中心 xUnit | 已锁定的 .NET SDK，含 rustfmt 和 Clippy 的 Rust |
| `integration` | 每个 [集成测试组](../../tests/AwaConnect.Lab) 独立进程，重启、三设备演示和[快速开始实跑](../../tests/AwaConnect.Lab/Carriers.cs) | util-linux、iproute2、age 和 age-keygen |
| `mesh` | 真实 TUN、网关、UDP、授权目录、应用组合、局域网来源检查和反向 QUIC | iproute2、util-linux、ping、TUN 和 nftables |
| `network` | 拓扑、握手、端口碰撞、IPv6、弱网、空闲与撤销的短回归 | util-linux、iproute2、nftables |
| `matrix` | 主要场景每组 100 次，另有一次性故障用例。含 200 次断网 10 秒和 200 次移除地址 18 秒，预计两小时以上 | 同上 |
| `latency` | 比较新请求与已有流，双 NAT 和禁止 UDP 两种环境 | 同上 |
| `streaming` | IPv6 模拟视频、音频和控制，比较直发、变时延、临时降速和反馈恢复 | 网络组工具和 ethtool，需要 netem seed |
| `datagrams` | 在网关注入时延、丢包、重复及乱序。5 个种子、两条路径、3 种网络 | 同上，还需 ethtool 与支持 netem seed 的 tc 和内核 |
| `mixed` | 大文件、小请求和两路 UDP 并行。交替比较两种 QUIC 拥塞控制与中继 | 网络组工具和 ethtool |
| `performance` | 隔离千兆桥接网络。含明文基线、进程冷启动、短请求和双向大流量 | 网络组工具和 ethtool |
| `desktop` | 私有 X11 窗口实际启动和关闭，检查后台、默认路径、身份、流量与接管 | Xvfb、xvfb-run、xauth、xdotool、pgrep、X11 开发文件、C 编译器 |
| `web` | 中心管理页、客户端控制台、浏览器登录、实际转发、权限、断开、诊断、窄屏和退出 | Node.js 22+ 和下文的 Playwright 引擎 |
| `release` | [测试目录](../../tests/AwaConnect.Build.Tests)中的签名、清单、离线输入和平台格式用例 | Minisign |

不同的网络、CPU 与后台负载会改变时延和吞吐结果。样本数和失败数应与成功样本的延迟分位数一起阅读。热启动、同机回环、模拟广域网与真实互联网不能合并统计。每次更换内核、依赖、目标 ABI 或传输配置都要针对性复验。

## 浏览器与桌面

[中心管理测试](../../tests/ui/center.mjs)使用已发布的中心单文件和真实 Agent，检查管理入口与设备入口分离、来源校验、一次性登录、邀请下载、设备注册、审批、备注、限额、窄屏、吊销和退出。只验证中心时，准备浏览器后可在仓库根目录执行 `node tests/ui/center.mjs`。

首次准备 Playwright 时需要访问依赖源。进入测试目录安装锁文件中的版本。Linux 发行版需要提供对应浏览器的动态库。

```bash
(
    cd tests/ui
    npm ci --ignore-scripts
    ./node_modules/.bin/playwright install chromium firefox webkit
)
for engine in chromium firefox webkit; do
    AWA_TEST_BROWSER="$engine" ./scripts/verify.sh web || break
done
```

[浏览器测试](../../tests/ui/console.mjs)使用一个临时中心、五个设备配置和独立浏览器上下文。启动后校验输入来自预期回环地址。检查登录凭据没有持久化、跨实例共享码被拒、过期编辑不能重新授权、撤销后映射消失、关闭控制台时原有两条业务连接仍在。还模拟了退出响应丢失，检查页面停止轮询。版本信息复制操作只捕获测试页面本次写入的文本，不访问宿主剪贴板。

使用 Playwright 1.66.1 的 Linux 构建，桌面 1220 × 850，另测 390 × 844 和 1120 × 900。Chromium 161.0.8219.4 与 WebKit 27.2 报告 WebGL2，Firefox 162.0.1 报告软件绘制。三者均完成测试。Chromium 在隔离环境中使用软件图形驱动，WebKit 还需配套 ICU 74。这是浏览器引擎测试，没有覆盖 Safari、厂商 WebView、触控输入或读屏软件。

Windows 兼容性检查需要先构建 `win-x64`、Linux x64 中心和 Agent，再运行 `./tests/windows/verify-wine.sh`。它使用 bubblewrap、Wine、Xvfb 和临时前缀。Wine 11.23 下验证了打包布局中的 UI 首次启动服务、关闭和重新打开时保持两条原会话、命名管道管理、两个方向的 TCP 与 UDP、超长报文和撤销。Windows 原生系统的安装、登录任务、设备凭据与系统策略需要另测。详见[按平台说明](../platforms.md)。

## 证据范围

[当前进度](../STATUS.md)列出交付限制。这些记录属于开发过程中的自测。项目未接受独立复核、真实公网验收或外部安全审计。切换日常服务前，请在自己的设备上用不会影响生产的测试目标重新验证双向身份、所选路径、上传下载、撤销和恢复。
