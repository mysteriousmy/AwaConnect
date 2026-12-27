# OpenWrt 无头 Agent 的 Rust 方案

**2026-12-23 · 可行性实验**　[QUIC 选型与原有实验](../README.md) · [开发计划书](../../../AwaConnect-开发计划书.md)

**建议 OpenWrt 全系列使用独立的 Rust 可执行程序，共用桌面 Agent 的 Rust 传输模块。** 本次在六个 OpenWrt 目标上完成了真实 QUIC 握手与回送，其中两个 MIPS 目标还与独立的 .NET 11 NativeAOT 客户端互通。尚未实现完整 Agent 或发布设备安装包。

## 结果

使用 OpenWrt 25.12.7 官方内核、根文件系统及对应 GCC 14.3.0 工具链。通过 QEMU 11.1.4 进行全系统仿真，MIPS 使用 64 MiB RAM 与 ext4 磁盘，其他目标使用 128 MiB RAM 与内存根文件系统。测试进程由临时 init 以 UID 65534 启动。

| OpenWrt 目标 | 包架构 | CPU 模型 | 可执行文件 | 回环峰值 RSS | 与 PC 互通时的路由端峰值 RSS |
|---|---|---|---:|---:|---:|
| [malta/be](https://downloads.openwrt.org/releases/25.12.7/targets/malta/be/) | `mips_24kc` | 24Kc，大端 | 3.21 MiB | 4.88 MiB | 4.14 MiB |
| [malta/le](https://downloads.openwrt.org/releases/25.12.7/targets/malta/le/) | `mipsel_24kc` | 24Kc，小端 | 3.28 MiB | 4.83 MiB | 4.10 MiB |
| [x86/generic](https://downloads.openwrt.org/releases/25.12.7/targets/x86/generic/) | `i386_pentium4` | qemu32 | 2.21 MiB | 3.88 MiB | 未测 |
| [x86/64](https://downloads.openwrt.org/releases/25.12.7/targets/x86/64/) | `x86_64` | max | 2.84 MiB | 4.61 MiB | 未测 |
| [armsr/armv7](https://downloads.openwrt.org/releases/25.12.7/targets/armsr/armv7/) | `arm_cortex-a15_neon-vfpv4` | Cortex-A15 | 1.88 MiB | 3.45 MiB | 未测 |
| [armsr/armv8](https://downloads.openwrt.org/releases/25.12.7/targets/armsr/armv8/) | `aarch64_generic` | Cortex-A53 | 2.45 MiB | 4.25 MiB | 未测 |

文件大小取去符号后的 ELF 长度，常驻内存采用单次进程 `/proc/self/status` 中的 `VmHWM`。回环测试在同一进程里运行两个端点。互通测试只在路由器上运行一个端点。数值只反映这个小程序，不包含正式控制面、映射转发、日志、Web 资源和升级空间。QEMU 无法给出真机吞吐量或最低硬件配置。

### 实际验证了什么

- **六种架构的回环测试。** [Rust 入口](../native/src/router.rs)先绑定两个 UDP 套接字，完成探测后交给[共享 QUIC 代码](../native/src/lib.rs)。每个目标都通过 3 轮 TLS 1.3 双向证书认证、ALPN 核验、可靠双向流和 DATAGRAM 回送，超大数据报按预期被拒。客户端和服务端分别换成同一 CA 签发、用途正确的未配对证书后，两种错误身份均被拒绝。共 18 轮成功回送、12 次预期拒绝。
- **两个 MIPS 目标与 PC 互通。** [Linux x64 C# 客户端](Peer.cs)编译为 .NET 11 NativeAOT。在独立网络命名空间中，主机经 TAP 连接 QEMU 网卡，系统没有公网出口。两端先从原套接字交换探测包，然后调用[同一套 Rust 会话逻辑](../native/src/nat.rs)，完成配对核验、服务端确认、流与数据报回送。每端只持有自己的叶证书私钥。这里验证的是跨进程、跨架构的协议兼容性，不涉及公网穿透。
- **运行依赖。** Rust 入口禁用 `native-ffi`，不依赖 .NET 运行时和 libmsquic。六个 ELF 的 `DT_NEEDED` 均为 `libc.so` 和 `libgcc_s.so.1`。应用代码使用 Rust，TLS 依赖 rustls 和 [AWS-LC](https://github.com/aws/aws-lc-rs)，构建仍需要 C 工具链。Quinn 0.11.12、rustls 0.23.49 和其他依赖由[同一份 Cargo.lock](../native/Cargo.lock) 固定。

## 哪些设备有希望

两个 MIPS 目标均为 **32 位 MIPS32r2、O32、软浮点、musl**。大端加载器为 `/lib/ld-musl-mips-sf.so.1`，小端为 `/lib/ld-musl-mipsel-sf.so.1`。OpenWrt 25.12.7 的 [ath79/generic](https://downloads.openwrt.org/releases/25.12.7/targets/ath79/generic/profiles.json) 使用 `mips_24kc`，[ramips/mt7621](https://downloads.openwrt.org/releases/25.12.7/targets/ramips/mt7621/profiles.json) 和 [ramips/mt76x8](https://downloads.openwrt.org/releases/25.12.7/targets/ramips/mt76x8/profiles.json) 使用 `mipsel_24kc`。它们适合作为真机候选。相同包架构不能证明具体固件、闪存和 CPU 余量足够。未覆盖 MIPS32r1、MIPS64、不同浮点 ABI、其他 libc 或所有 ARM32 设备。

[Rust 平台支持表](https://doc.rust-lang.org/rustc/platform-support.html#tier-3)将 `mips-unknown-linux-musl` 和 `mipsel-unknown-linux-musl` 列为 Tier 3。上游不提供常规预编译标准库与自动化测试保障。本次用固定日期的 nightly、`rust-src` 和 [Cargo build-std](https://doc.rust-lang.org/cargo/reference/unstable.html#build-std) 从源码构建标准库。后续升级 Rust、Quinn、TLS 后端或 OpenWrt 后，应先跑完目标架构回归，再更新版本锁定。

## 对产品架构的建议

- 保留 .NET 11 ASP.NET Core 中心、桌面 C# NativeAOT 服务和独立 AwAUI 界面。连接、探测、设备身份校验和映射协议逐步抽到共享 Rust 库。桌面通过进程内 C ABI 调用，OpenWrt 直接调用 Rust API，避免两套传输实现分化。
- OpenWrt 使用独立后台进程，生产版接入 procd。Web 控制台作为可选静态资源包，浏览器执行 AwAUI WASM。小闪存设备只装无头服务也应能使用。AotAnywhere 继续服务于 .NET 发布，路由端用 Cargo 和对应的 OpenWrt 工具链。
- 生产验收还需覆盖设备公钥固定与轮换、按映射授权和撤销、自有中继、长时间传输、断网恢复、包升级与回滚。实验使用临时叶证书固定，未验证完整授权链或真实设备。优先在两种字节序上各找一台实际设备，测空闲和负载下的内存、吞吐、CPU 占用及安装空间。

## 如何复测

在 Linux x64 普通用户环境运行。需要 Bash、curl、GNU tar、zstd、cpio、binutils、OpenSSL 命令行、CMake、基础编译工具、QEMU 全系统模拟器及 MIPS 磁盘工具 `mkfs.ext4`。测试使用 Rust 1.103.0-nightly，提交 `7e1da703d`。使用 rustup 时可执行下列命令。

```bash
cd docs/experiments/quic/router
rustup toolchain install nightly-2026-12-23 --profile minimal --component rust-src
bash check.sh malta/be
bash check.sh malta/le
bash check.sh x86/generic
bash check.sh x86/64
bash check.sh armsr/armv7
bash check.sh armsr/armv8
```

[构建脚本](check.sh)默认下载目标对应的三份官方文件，在解压前核对[固定 SHA-256](SHA256SUMS)。如已下载，可把 `OPENWRT_ARCHIVES` 设为缓存的绝对路径，例如大端文件放在其下的 `malta-be/` 目录。测试在临时目录生成证书，退出后清理。成功输出含 `RUST_ONLY_OK` 和 `GUEST-RESULT=0`。

互通模式还要求主机有 .NET 11 SDK、NativeAOT 构建依赖、iproute2、util-linux、可用的 `/dev/net/tun` 和非特权 user 与 network namespace 支持。网络配置仅出现在测试命名空间内。无需 sudo。

```bash
bash check.sh malta/be peer
bash check.sh malta/le peer
```

[虚拟机脚本](boot.sh)检查退出码、非 root 身份和目标平台。互通成功输出含 `HOST_RESULT=0`、`RUST_PEER_OK` 和 `GUEST-RESULT=0`。`guest-init.sh` 是虚拟机内部的临时 init，仅由脚本装入测试镜像。
