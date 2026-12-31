# 从源码构建

以下命令在仓库根目录执行。构建主机为 Linux x64，使用普通用户、Bash、独立目录和足够的剩余空间。首次构建建议预留 30 GiB，完整多架构构建和第二份离线副本需要更多。不要在构建目录存放生产密钥或运行数据。

- 只试用 Linux 版，可先走「本机构建」。准备个人长期存档时，建议同时做一次「离线重建」。
- 已有可信构建产物可直接看[快速开始](quickstart.md)。安装位置、系统依赖和实测范围见[客户端安装与平台范围](platforms.md)。
- 开始之前先审阅来源。锁文件和摘要只能检查与当前可信源码的一致性。不要用待校验的下载包内的脚本去证明该包可信。见[发行验证](release.md)。

## 只构建中心

Linux x64 构建机需要 Node.js 24、pnpm 12.30.1、Clang、LLD、llvm-objcopy、CMake、Make、tar、curl 和 util-linux 的 flock。请准备可运行 .NET SDK 的宿主依赖。中心发布流程用固定版 Rust nightly 和 rust-src 静态链接 Quinn 中继入口，运行时仍只需一个二进制文件。无需桌面图形库或 WASM 工作负载。普通调试构建不含该入口，测试可选的 UDP 中继端口时请用下方脚本生成的程序。

```bash
./scripts/setup-dotnet.sh
./scripts/setup-rust.sh
./scripts/build-server.sh linux-x64
./scripts/build-server.sh linux-arm64
./scripts/build-server.sh win-x64
./scripts/build-server.sh win-arm64
```

Windows 两个目标额外需要 `unzip` 和 `llvm-ar`。脚本从已锁定的 AotAnywhere 工具链调用 Zig，以[固定摘要](../scripts/windows-sqlite.sha256)检查 SQLite 源码，链接 SQLite、Quinn 和内嵌管理页，输出 `artifacts/<目标>/server/awaconnect-server.exe`。HTTPS 使用系统 Schannel，目标系统为 Windows 11 或 Windows Server 2022 及以上。可设 `AWA_WINDOWS_UPX=0` 构建启用 CFG 的未压缩版。旧的离线缓存需要重新执行 `offline fetch` 补齐 SQLite 源码。

每个 Linux 目标只需带走 `artifacts/<目标>/server/awaconnect-server`。在目标机器上按[部署手册](deployment.md)初始化，按需[启用管理后台](center-admin.md)。构建阶段使用 pnpm 冻结锁文件、TypeScript 检查、Vite 和 Brotli，随后将 HTML、CSS、JS 和 SVG 作为程序集资源编入原生程序。相关设计参考[内嵌静态资源的示例](https://blog.darkthread.net/blog/aspnetcore-emb-static-files/)。需要更新界面时重新运行目标构建脚本。

Linux 中心使用 [ASP.NET Core Minimal API 与 NativeAOT](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/native-aot)、请求委托生成器和 System.Text.Json 源生成上下文。普通 `dotnet build` 只用于开发，不会自动跑 pnpm。发布脚本选择 `linux-musl-x64` 或 `linux-musl-arm64`，用 [NativeAOT 静态链接设置](https://github.com/dotnet/runtime/blob/main/src/coreclr/nativeaot/docs/compiling.md)和项目的[交叉工具链](../scripts/server-toolchain.cmake)构建目标 OpenSSL 适配层。两个架构使用匹配的 musl、SQLite、OpenSSL 和 LLVM 静态文件。ARM64 交叉链接依赖此自定义流程，升级 .NET SDK 或原生库时需重新验证。

业务表由 [FreeSql Code First](https://github.com/dotnetcore/FreeSql) 管理。参见 [CenterDatabase.cs](../src/Server/CenterDatabase.cs) 和 [Entities.cs](../src/Server/Entities.cs)。SQLite 使用 SqliteCore，MySQL 与 MariaDB 使用 MySqlConnector，PostgreSQL 使用 FreeSql.Provider.Custom 的 PostgreSQL 方言和 Npgsql 11。驱动均编入程序，无需独立数据库客户端。自动结构同步关闭。初始化、SQLite v1 升级和个人网络扩展按指定实体建表。SQLite 的 WAL 与结构版本使用 PRAGMA。

FreeSql 和部分驱动仍会报告 IL2104、IL3053、IL3000 或 IL3002。项目显式创建驱动并保留实体元数据，没有屏蔽警告。增加实体、变更查询表达式或升级依赖后需用发布出的 NativeAOT 程序检查受影响的路径。`node tests/ui/setup.mjs` 在临时目录验证向导和登录，默认使用 SQLite。运行前按本仓库的浏览器验证步骤安装 Playwright 及对应浏览器。

首次构建从 Alpine 3.25 下载对应 CPU 的[固定归档](../scripts/server-native.sha256)并逐一核对 SHA-256，仅读取所需头文件、对象与静态库。缓存位于 `artifacts/vendor/server`。如设置 `AWA_SERVER_ARCHIVES`，脚本只读取指定目录下的 `x86_64/` 或 `aarch64/`。打包前[检查 ELF](../scripts/AwaConnect.Build/Binaries.cs) 的架构、PIE、解释器、共享库依赖和可执行栈。静态链接库有安全更新时，需更新清单、重建并重新部署。

## 发布时压缩

Linux x64 构建机直接使用 [UPX 5.3.1 官方发行版](https://github.com/upx/upx/releases/tag/v5.3.1)。[工具清单](../scripts/upx.json)固定版本、下载地址、压缩包与工具二进制的 SHA-256。首次使用时自动下载到 `artifacts/vendor/`，只读取归档中指定的可执行文件。校验失败会停止构建。不会使用 PATH 或 NuGet 缓存中的其他版本。

- [NativeAOT 发布目标](../scripts/NativeCompression.targets)在 Release 发布结束时调用[压缩脚本](../scripts/AwaConnect.Build/Binaries.cs)，只处理最终目录里的程序。中心、桌面端和设备服务的链接原件、调试文件与第三方库保持独立。OpenWrt 的六个架构在完成 ELF 检查后使用同一脚本，先压缩再制作 APK 和签名。
- Linux 和 OpenWrt 的文件通过 `upx -t` 后还要解压，并核对原始 SHA-256。中心额外检查静态 PIE、管理页面和程序版本。
- Windows x64、ARM64 的桌面端和后台默认在编译时关闭 CFG。压缩时保留重定位信息，不传 `--force`。检查原始、压缩及解压后的 PE 架构、ASLR 和 NX 标记，x64 另查 CET 兼容标记。UPX 重建 PE 头时可能改变文件布局，因此 Windows 不要求解压结果逐字节相同。打包时再检查压缩完整性。
- macOS、已签名的 `wintun.dll`、Android APK、浏览器资源和源码不做 UPX 处理。压缩可节省安装空间，程序启动时会有解压开销。

要保留 Windows [控制流防护](https://learn.microsoft.com/zh-cn/windows/win32/secbp/control-flow-guard)，可在构建时选用未压缩版本。此选项同时作用于 NativeAOT、Rust 和 C，不修改 Windows 系统设置。

```bash
AWA_WINDOWS_UPX=0 ./scripts/build-desktop.sh win-x64
AWA_WINDOWS_UPX=0 ./scripts/build-desktop.sh win-arm64
```

离线环境可以通过 `AWA_UPX_ARCHIVE` 指向已下载的官方归档，或通过 `AWA_UPX` 指向该版本的官方 Linux x64 可执行文件。两者都必须匹配固定摘要。使用下方离线归档流程时，`fetch` 会自动准备 `upx/upx.tar.xz`。旧缓存中已移除的 NuGet 包会触发额外文件检查，请在新目录准备归档。升级 UPX 时同步更新工具清单、许可文件和目标平台检查。

## 本机构建

完整构建还需要上节的中心工具链。在 Debian 13 x64 测试过的工具包括构建工具链、Clang、CMake、Ninja、Perl、pkg-config、curl、tar、xz、zstd、zip、unzip、Git、zlib 开发文件、ICU、OpenSSL 和标准 C++ 运行库。使用带 C/C++ 编译器的完整系统。隔离网络矩阵由 [C# 联调工具](../tests/AwaConnect.Lab) 驱动，部分测试还需要 Linux 的用户、PID、挂载和网络命名空间。

```bash
./scripts/setup-dotnet.sh wasm-tools
./scripts/setup-rust.sh
source scripts/build-environment.sh
./scripts/build-server.sh linux-x64
./scripts/build-web.sh
./scripts/build-desktop.sh linux-x64
./scripts/demo.sh --check
```

默认下载到仓库内的 `.dotnet/` 和 `.rust-nightly/`。安装器检查归档摘要，不替换已有的不同工具链。`global.json` 锁定 SDK 11.0.101，工作负载集为 11.0.101.2，自包含运行时为 11.0.1。Rust 交叉构建用 [2026-12-23 的 nightly 组件清单](../scripts/rust-dist.sha256)，包含目标标准库和 `rust-src`。本机不需要另外装全局 Rustup。PowerShell 或其他 shell 中设置的 SDK 环境不一定传递到当前 Bash。

`artifacts/linux-x64/server/` 是独立的 ASP.NET Core 中心。构建暂存目录里的 `desktop/AwaConnect` 和 `agent/awaconnect` 是两个不同的 NativeAOT 可执行文件，服务静态链接 Rust 核心。运行 `./scripts/demo.sh` 会启动临时环境并打开窗口。退出窗口后演示数据会清理。

本地试用包和发布包使用同一条命令 `scripts/awa package desktop linux-x64`，Windows 换成对应的 `win-x64` 或 `win-arm64`。请使用打包器生成的归档，避免直接压缩暂存目录。Windows 和 Linux 桌面包解压到独立文件夹后，主程序 `AwaConnect.exe` 或 `AwaConnect` 位于根目录，旁边是 `agent/`、`fonts/`、可选的 `web/wwwroot/`、系统集成模板 `integration/` 和文档及许可 `help/`。

**无需客户端 Web 控制台的构建**可省略 `wasm-tools` 和 `build-web.sh`，改用 `AWA_WITH_WEB=0 ./scripts/build-desktop.sh linux-x64`。精简包仍需字体。打包时使用 `scripts/awa package desktop linux-x64 --no-web`。如只需要手工运行 Linux 上的纯 Rust CLI，可用下列命令。

```bash
source scripts/build-environment.sh
awaconnect_cross_rust
AWS_LC_SYS_USE_SYSTEM=0 cargo build --locked --release
./target/release/awaconnect --help
```

本机调试可使用自备稳定版 Rust 和 `AWA_NATIVE_LINK=1 ./scripts/build-desktop.sh linux-x64`。该路径使用本机链接环境，生成物可能依赖本机 glibc。分发构建默认走 AotAnywhere 的固定链接工具。`AWA_REFRESH_LOCKS=1` 只用于显式更新依赖，更新后要审阅对应 RID 的锁文件、来源和许可，再更新离线摘要。

## 其他桌面与服务端

先完成上面的 SDK 和 Web 构建。依次运行，避免多个 RID 同时改写还原目录。包版本与链接过程在各项目文件、[桌面构建脚本](../scripts/build-desktop.sh)和 [NativeLink.targets](../scripts/NativeLink.targets) 中固定。

```bash
./scripts/build-server.sh linux-arm64
for rid in linux-arm64 win-x64 win-arm64 osx-x64 osx-arm64; do
    ./scripts/build-desktop.sh "$rid" || break
done
```

Linux 桌面和 Agent 的交叉链接目标为 glibc 2.27。`scripts/awa check-compat` 从解压后的实际程序检查引用版本，`scripts/test-bionic.sh` 在 Ubuntu 18.04 镜像运行启动检查。中心使用静态 musl。macOS 由 AotAnywhere 链接存根生成 Mach-O，GitHub Actions 在 macOS 上合并通用程序并进行临时签名。Intel 目标需保留原生运行时写屏障的两个 `ESI` 入口。更新工具链时请在 Intel Mac 上用 `bash scripts/ci/test-macos.sh artifacts/osx-x64/agent/awaconnect artifacts/osx-x64/desktop/AwaConnect x86_64` 检查程序和本地服务。运行仍受 CPU、窗口后端、系统库和驱动限制。

上面的通用 Windows 构建适用于现代系统。客户端正式版 x64 采用[兼容构建](../scripts/ci/build-windows.ps1)，配套 VS C++ 工具与 SDK、`x86_64-win7-windows-msvc` 标准库、[兼容链接设置](../scripts/WindowsCompatibility.targets)、YY-Thunks 和 VC-LTL5。Linux 构建机也可将 `AWA_WINDOWS_SDK` 指向已取得许可的 xwin SDK 目录并执行 `scripts/build-win7.sh`。Windows ARM64 继续使用现代目标。

Windows 客户端构建通过 [Wintun 校验工具](../scripts/AwaConnect.Build/Binaries.cs) 从 [Wintun 官网](https://www.wintun.net/) 获取 `wintun-0.14.1.zip` 并校验归档和对应架构 DLL 的 SHA-256。可用 `AWA_WINTUN_ARCHIVE` 指定已经核对的原始归档。离线缓存新增 `wintun/` 目录，旧缓存请补齐后再检查。

## Android

需要可用的 JDK 21、Android SDK 的 `platforms;android-37.0`、`build-tools;37.0.0`、`platform-tools` 和 `ndk;28.2.13676358`。在自己的开发环境中按 Android 工具的许可要求安装。将 `JAVA_HOME` 和 `ANDROID_HOME` 设为对应的绝对路径。随后执行以下命令。

```bash
./scripts/setup-dotnet.sh wasm-tools android
./scripts/build-web.sh
./scripts/build-android.sh android-x64
./scripts/build-android.sh android-arm64
```

输出在 `artifacts/android/{x64,arm64}/`。脚本检查 ABI、APK 签名、非调试属性、嵌入资源和 16 KiB 对齐。发布时需要使用原有的签名密钥。`AWA_WITH_WEB=0` 可省略内嵌控制台。单独的[模拟器测试](verification/android.md)仅在隔离环境运行。

## OpenWrt

路由器端只使用 Rust。无需 .NET、JIT 或 Web 运行时。先运行 `./scripts/setup-rust.sh`。构建脚本按 [25.12.7 的工具链摘要](experiments/quic/router/SHA256SUMS) 下载并核对 musl 工具链，用对应目标的 `rust-src` 构建标准库。目标名与 ABI 的对应关系见[平台说明](platforms.md#openwrt)。

```bash
for target in malta/be malta/le x86/generic x86/64 armsr/armv7 armsr/armv8; do
    ./scripts/build-openwrt.sh "$target" || break
done
```

输出为 `artifacts/openwrt/<ABI>/awaconnect`。工具链从 OpenWrt 下载。传输中断或校验失败时会尝试备用镜像，每次解包前均核对仓库锁定的 SHA-256。可用 `OPENWRT_ARCHIVES` 指向已归档文件的顶层 `openwrt` 目录。`OPENWRT_SDK_DIR` 指向调用者自己验证并解包的单个工具链目录，此时不走脚本的归档校验。MIPS 的字节序、浮点 ABI、指令级别和固件 libc 都必须匹配。通用归档与供路由器安装的签名 APK 是两种产物，后者见[平台说明](platforms.md#openwrt)。

## 离线重建

在可信联网环境一次性归档所有输入。`fetch` 会访问 .NET、NuGet、Rust、crates.io、Alpine、npm 和所选的 OpenWrt 下载源。它检查固定的工件摘要以及 Cargo vendor 树，已有文件不符会停止。缓存可与源码分开保存。不要把安全公告、漏洞数据库、Android SDK、JDK 和发行密钥混到这个目录。

```bash
archive=$(mktemp -d)
scripts/awa offline fetch "$archive/inputs" --openwrt --android
scripts/awa offline check "$archive/inputs" --openwrt --android
```

将可信源码、缓存、可重建的构建主机环境和对应的校验记录一起保留。首次重建在带 `bubblewrap` 的 Linux x64 主机运行。输出目录必须不存在，父目录必须存在。以下示例接续使用上一步的 `archive` 变量。只要 Linux x64 时可以在准备阶段省略两个平台选项，并将 `--profile all` 换为 `--profile linux-x64`。

```bash
scripts/awa offline build "$archive/inputs" "$archive/rebuilt" --profile all
"$archive/rebuilt/scripts/demo.sh" --check
```

| 配置 | 生成的归档 |
|---|---|
| `server` | Linux 静态中心和 Windows 原生中心各两种架构及其内置管理页。无需安装 WASM 工作负载 |
| `linux-x64` | Linux x64 中心、桌面和 Web |
| `desktop` | 四种中心、六种桌面和 Web |
| `openwrt` | 六种路由器 ABI |
| `all` | `desktop` 与 `openwrt`，共 15 个 |
| `android` | 两种 ABI 的 APK 的归档和 Web，另需本地 SDK 与 JDK |

```bash
scripts/awa offline build "$archive/inputs" "$archive/mobile" \
    --profile android --android-sdk "$ANDROID_HOME" --jdk "$JAVA_HOME"
```

使用 `--profile server` 时，仍校验公共缓存并为整个项目生成依赖清单。离线构建机需要系统 Node.js 24。pnpm 本身从已验证的 Linux x64 归档提取，应用依赖通过本地 tar 包填充到新存储。断网构建仅使用已核对的锁文件和归档，不查询注册表的发布时间。联网更新时要重新审阅依赖和版本。

重建只复制 [允许归档的文件](../scripts/source-files.txt)。构建沙箱只见回环网络，使用只读工具和缓存、新的主目录及独立工作区，不读取用户的 NuGet 配置和生产签名材料。系统软件、内核和可用的 SDK 文件本身仍需由管理员核验。离线时没有实时漏洞公告，联网准备时应单独检查。输出在 `<构建目录>/artifacts/packages/`，组件清单在 `artifacts/inventory/`。比较两次独立构建时可在一个输出目录运行 `sha256sum AwaConnect-* > /path/to/checksums`，再在另一个目录执行 `sha256sum -c /path/to/checksums`。用固定的、自行控制的路径替换示例路径。

## 开发期间的资源与验证

- 仓库包含本地字体子集和图标，正常构建直接使用。修改中文界面时，使用 HarfBuzz 的 `libharfbuzz-subset` 和[脚本指定的 Noto CJK 源文件](../scripts/AwaConnect.Build/FontSubset.cs)重新生成 `scripts/awa subset-font /path/to/NotoSansCJK-Regular.ttc`。`./scripts/build-icons.sh` 用本地 SVG、librsvg、ImageMagick 和 Perl 生成图标。
- `./scripts/verify.sh unit` 使用带 rustfmt 和 Clippy 的 Rust 工具链及 xUnit。固定的精简交叉工具链不包含这两个开发工具。CLI、网络、浏览器和打包测试的条件及运行方式见[验证说明](verification/README.md)。
- 完整发行归档前要核对[依赖清单和第三方许可](../THIRD_PARTY.md)，按[发行说明](release.md)打包。仅完成某个本地平台时，优先使用该平台的构建目录，不要把早期留在其他目录的二进制混入同一批制品。
