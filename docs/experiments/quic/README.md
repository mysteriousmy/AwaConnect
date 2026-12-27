# AwaConnect 的 QUIC 选型与验证

2026-12-23 · 对应[开发计划书 v2.0](../../AwaConnect-开发计划书.md)和[技术栈可行性验证第 4 节](../../AwaConnect-技术栈可行性验证.md#4-对连接方案的影响)

**建议下一轮原型采用 C# NativeAOT Agent，在进程内静态链接 Rust 的 Quinn 和 rustls。** ASP.NET Core 中心、AwAUI 客户端和独立后台进程的分工可以保留。下面的实验只验证传输选型，没有实现完整 Agent，也没有改变产品的支持范围。

**OpenWrt 补充验证**　[独立 Rust 程序与六种架构的实测](router/README.md)覆盖 MIPS、MIPSel 和 32 位 x86，另含两种 MIPS 与 C# NativeAOT 客户端的互通实验。下文的 .NET 目标限制仅适用于采用 .NET 入口的构建。

## 选什么

| 候选 | 与 AwaConnect 需求的匹配情况 | 本次判断 |
|---|---|---|
| [.NET 11.0.1 System.Net.Quic](https://github.com/dotnet/runtime/blob/v11.0.1/src/libraries/System.Net.Quic/ref/System.Net.Quic.cs) | 可指定本地端点，公开 API 缺少接管已有 UDP Socket 和 [DATAGRAM](https://github.com/dotnet/runtime/issues/53533) 的入口。下层 [MsQuic](https://github.com/microsoft/msquic) 自身支持数据报 | 上次 OpenWrt 的 `IsSupported == false` 只反映系统后端。补装该后端仍有接口限制 |
| 纯托管 [Incursa.Quic 1.0.7](https://www.nuget.org/packages/Incursa.Quic/1.0.7) | 已有 DATAGRAM。检查公开接口只找到端点配置。在 Linux x64 普通运行和 NativeAOT 下，传入带私钥的客户端证书均抛出 `NotSupportedException`，与[校验器源码](https://github.com/incursa/quic-dotnet/blob/4ae0c3bf75d6f28e2c705bd12bcf593d5343f9df/src/Incursa.Quic/QuicClientConnectionOptionsValidator.cs#L75-L82)一致 | 暂不满足双向证书认证要求 |
| [Cloudflare quiche](https://docs.quic.tech/quiche/) 与社区 [Cloudflare.QuicheNet](https://github.com/IsaMorphic/Cloudflare.QuicheNet) | Rust 实现，提供 [C API](https://github.com/cloudflare/quiche/blob/master/quiche/include/quiche.h)。C# 封装能接收已有 Socket，支持流与 DATAGRAM。Linux x64 已与 Quinn 互通 | 适合希望由 C# 控制 UDP 收发的一方。需处理封装版本和 musl 原生资产 |
| [Quinn 0.11.12](https://github.com/quinn-rs/quinn) 与 rustls | [Endpoint::new](https://docs.rs/quinn/latest/quinn/struct.Endpoint.html#method.new) 接受已绑定 UDP Socket。[Connection](https://docs.rs/quinn/latest/quinn/struct.Connection.html) 提供双向流、数据报、对端身份和数据报上限 | **首选**。需要维护一小层 C ABI，已通过下述两类实验 |
| [iroh](https://github.com/n0-computer/iroh) | 提供设备身份、QUIC 连接、NAT 穿透和中继。已有社区 [N0.IrohNet](https://github.com/IsaMorphic/N0.IrohNet) 绑定 | 适合整体评估 P2P 层。仅查阅文档，没有测试绑定、平台或协议兼容性 |

### QuicheNet 的版本差异

- Linux x64 的 NativeAOT 客户端使用 [0.30.104 发布包](https://www.nuget.org/packages/Cloudflare.QuicheNet)和原生 quiche 0.30.1。探测和握手成功后，常规 `ReadExactlyAsync` 曾提前收到流结束。[该版本的读取逻辑](https://github.com/IsaMorphic/Cloudflare.QuicheNet/blob/d8fe9c4ac2f4d4155a301e30cb8a156381a25d79/Cloudflare.QuicheNet/QuicheStream.cs#L96-L120)在暂无数据时可能返回 0。仅作诊断时，限时重试能读到随后抵达的数据。
- 保留同一原生库，用合并 [PR #119](https://github.com/IsaMorphic/Cloudflare.QuicheNet/pull/119) 的 [`cb5dfe0`](https://github.com/IsaMorphic/Cloudflare.QuicheNet/commit/cb5dfe01e9ba2bf0d1a8eadac9c6cbd0debb549e) 构建托管层后，常规流读取与 DATAGRAM 均通过。错误服务端主机名、缺少客户端证书和未配对客户端都未完成业务回送。部分拒绝发生在客户端报告连接成功之后，业务就绪必须等到对端授权确认。
- 用 `readelf` 检查 [Linux 包](https://github.com/IsaMorphic/Cloudflare.QuicheNet/blob/d8fe9c4ac2f4d4155a301e30cb8a156381a25d79/Cloudflare.QuicheNet.NativeAssets.Linux/Cloudflare.QuicheNet.NativeAssets.Linux.csproj)中的两个原生库，x64 与 ARM64 都引用 glibc，缺少可直接给本次 OpenWrt 使用的 musl 和 ARMv7 资产。另行编译 quiche 仍是可选路线。

### iroh 的自托管条件

[iroh 的 N0 预设](https://docs.rs/iroh/latest/iroh/endpoint/presets/struct.N0.html)会使用公共中继和地址发现服务。若采用 iroh，应从 [Minimal](https://docs.rs/iroh/latest/iroh/endpoint/presets/struct.Minimal.html) 开始，由自有中心交换地址，显式设置 [RelayMode::Custom 或 Disabled](https://docs.rs/iroh/latest/iroh/endpoint/enum.RelayMode.html)，并用隔离网络核查实际外联。需要重新核对设备密钥、撤销、映射授权与现有 TCP 中继协议。不能直接假定能沿用原中继服务。

## 实验一 · OpenWrt 上复用 C# 套接字

[C# 入口](Program.cs)在回环地址绑定两个 UDP Socket，先互发探测包，然后暂停读写。通过 [NativeAOT 静态链接](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)和 `LibraryImport` 将两个 `SafeSocketHandle` 传给 [Rust](native/src/lib.rs)。Rust 复制 POSIX 文件描述符，保留底层套接字，交给 Quinn。各端检查本地地址和对端源端口。这里的两个端点在一个进程里。

每轮使用 TLS 1.3 双向证书认证，禁用 0-RTT，检查 ALPN 和双方配对身份。C# 生成的值经过双向流和 [RFC 9221 DATAGRAM](https://www.rfc-editor.org/rfc/rfc9221.html) 回送再由 C# 比对。额外确认 65,536 字节的数据报被拒绝。将客户端或服务端分别换成同一 CA 签发、用途和名称均正确的另一张证书，配对检查都在业务收发前拒绝了它。

| 运行环境 | 成功回送 | 拒绝错误身份 | 验证程序大小 |
|---|---:|---:|---:|
| Linux x64 主机，glibc | 3/3 | 2/2 | 4.50 MiB |
| OpenWrt x86/64 | 3/3 | 2/2 | 7.64 MiB |
| OpenWrt armsr/armv8，Cortex-A53 | 3/3 | 2/2 | 7.32 MiB |
| OpenWrt armsr/armv7，Cortex-A15，硬浮点与 NEON | 3/3 | 2/2 | 6.30 MiB |

OpenWrt 25.12.7 使用官方[内核和根文件系统](https://downloads.openwrt.org/releases/25.12.7/targets/)，核对 SHA-256。QEMU 11.1.4 全系统仿真，128 MiB RAM，无外接网卡，自定义 init 启动。三个 musl 文件的 `DT_NEEDED` 都只有 `libc.so`。Quinn 已静态链接，无需单独安装 Rust 运行时或 libmsquic。体积只统计去掉调试符号的实验可执行文件。完整服务、真实硬件、procd 常驻、功耗和长期内存占用都需另测。

## 实验二 · 两个进程、两台模拟路由器

[Linux 隔离网络](../../../tests/AwaConnect.Lab/QuicProbe.cs)包含两个独立的 NativeAOT 进程、两台使用 nftables 做源地址转换的路由器，以及一个仅处理固定格式 IPv4 [STUN Binding](https://www.rfc-editor.org/rfc/rfc8489.html) 的本地响应端。每个 [C# 对端](nat/Peer.cs)查询自己的映射地址，通过测试管道交换候选地址，双方从原端口发起 UDP 探测。[Quinn](native/src/nat.rs)接管同一套接字，在双向认证和配对核验后，等待服务端发回许可，再交换流与数据报。

| 路由器行为 | 隔离实验结果 |
|---|---|
| 保留源端口 | 12/12 轮完成握手、流和 DATAGRAM |
| 将端口改写为固定值，对 STUN 与对端保持一致 | 12/12 轮完成同样的交换 |
| 访问 STUN 和访问对端时分配不同端口，两边同时严格过滤入站流量 | 3/3 轮双方均在探测阶段超时，未启动 QUIC |

**防火墙行为会影响结果。** 上表中，路由器丢弃发往路由器自身的未请求入站包，只转发内网发起的通信和已建立关联的回包。早期对照中，路由器本机接受这些入站包，先到的探测包可能先占用连接跟踪条目。观察到一次对外端口从 41002 变成 3924。该配置下保留端口的用例仅 2/8 轮成功，固定改写的用例仅 4/8 轮成功。两组数据只描述本地拓扑，无法推算公网成功率。

## 对实现的约束

1. **只让一个组件读取同一 UDP 队列。** 本次按阶段交接，复制描述符仍共享队列和非阻塞状态。若 [ICE](https://www.rfc-editor.org/rfc/rfc8445.html) 要持续探测或做同意检查，建议在 Rust 统一收包，按[协议分流](https://www.rfc-editor.org/rfc/rfc9443.html)，为 Quinn 实现 [AsyncUdpSocket](https://docs.rs/quinn/latest/quinn/trait.AsyncUdpSocket.html)。本次没有验证并发分流和完整 ICE。
2. **把握手和授权分开。** 实验为方便复测固定整张叶证书。正式版应按计划绑定设备公钥，处理续期、轮换、撤销与每条映射的访问控制。对端确认就绪后才能转发。身份或授权失败直接终止。
3. **保留自托管中继。** UDP 不可达时按计划并行准备 TCP 中继，在中继内建立设备间端到端 TLS。DATAGRAM 可能丢失，实际可用大小要逐连接读取。当前未测试中继、TCP 半关闭、UDP 映射、断网切换或公网穿透。
4. **明确跨平台成本。** 生产环境应复用异步运行时，限制排队与缓冲区，定义取消、关闭和错误码，避免每包跨语言调用。Rust 库按目标 ABI 单独编译，AotAnywhere 负责 .NET 端的跨目标链接。Windows 需要独立的 Winsock 句柄路径。macOS、Android 和 Windows 的混合构建均未验证。OpenWrt 32 位 x86、MIPS、MIPSel 仍缺少对应的 .NET NativeAOT 发布目标。

## 复测

本节的主脚本覆盖上面两个 Quinn 实验。独立 Rust 程序的复测方法见[路由端说明](router/README.md)。QuicheNet 和 Incursa.Quic 的对比测试用于选型，未包含在脚本内。验证环境为 Linux x64、.NET SDK 11.0.100、NativeAOT 11.0.1、Rust/Cargo 1.100.1、Quinn 0.11.12、rustls 0.23.49、AWS-LC、Tokio 1.55.0。Rust 依赖由 [Cargo.lock](native/Cargo.lock) 固定。

在 Linux x64 普通用户终端运行。需要 Bash、.NET 11 NativeAOT 编译依赖、Rust、Cargo、Clang、CMake、OpenSSL 命令行和 GNU binutils。构建会还原依赖。脚本在临时目录生成短期测试证书，退出时清理，不导入系统信任库。

```bash
cd docs/experiments/quic
bash check.sh
bash check.sh nat
```

`nat` 还需要 util-linux、iproute2、nftables 和允许非特权用户创建 user 与 network namespace 的 Linux 内核。无需 sudo。网络仅在新建的命名空间中配置。正例返回 `[0, 0]`，目的地相关映射的预期结果为 `[10, 10]`，脚本会同时检查两端的输出与返回码。

OpenWrt 另需 LLVM 的 `llvm-ar`、curl、cpio、GNU tar、QEMU 的 x86_64、aarch64 和 arm 全系统模拟器。使用 [StuDev.AotAnywhere 1.2.1](https://www.nuget.org/packages/StuDev.AotAnywhere/1.2.1) 和 Zig 0.17.1。默认从该 SDK 还原的 NuGet 工具目录取 Zig，也可以将 `ZIG` 指向对应可执行文件。使用 rustup 管理工具链时可按下列方式补充目标。

```bash
rustup target add x86_64-unknown-linux-musl aarch64-unknown-linux-musl armv7-unknown-linux-musleabihf
bash check.sh linux-musl-x64
bash check.sh linux-musl-arm64
bash check.sh linux-musl-arm
```

[构建入口](check.sh)链接目标工具链随附的 `libunwind.a`，保留 musl 动态加载器。[虚拟机脚本](openwrt.sh)下载并校验固定版本镜像，使用临时内存根文件系统。成功标志是 `PROBE_OK` 和 `GUEST-RESULT=0`，任一必要断言失败都会返回非零退出码。
