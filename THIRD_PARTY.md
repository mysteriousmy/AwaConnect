# 第三方组件与材料

AwaConnect 自有代码和资料使用 [MITNC 1.0](LICENSE)。第三方代码、图形、字体、运行时与工具保留各自的许可。发行附件包含第三方材料清单以及单独的依赖源码包。

## 查看当前构建用了什么

二进制归档顶层包含 `THIRD-PARTY-NOTICES.txt` 和 `dependencies.cdx.json`。前者列出版本、声明、收集到的版权和许可文本，后者为 [CycloneDX 1.6](https://cyclonedx.org/docs/1.6/json/) JSON。两者均覆盖多种目标及开发依赖。某一目标通常只使用其中一部分。

| 用途 | 本版输入 | 核对位置 |
| --- | --- | --- |
| 中心、设备宿主、界面 | .NET 11.0.1、ASP.NET Core、Microsoft.Data.Sqlite 11.0.1、SQLitePCLRaw 3.0.5 | [中心项目](src/Server/AwaConnect.Server.csproj)与各项目的 `packages*.lock.json` |
| 直连、加密和异步 I/O | Quinn 0.11.12、rustls 0.23.49、aws-lc-rs 1.20.0、Tokio 1.55.0 | [Cargo.lock](Cargo.lock)与 [Agent 清单](src/Core/Cargo.toml) |
| UI 与平台宿主 | [AwAUI 0.3.28](https://github.com/AwAUI/AwAUI/tree/78be1fc0097afdde847508f731ac90a6a637555c)，包含同版本的本地化组件 | [共享 UI](src/UI/AwaConnect.UI.csproj)、[上游许可](licenses/AwAUI.txt) |
| 终端菜单与图片识别 | console 0.16.8、jpeg-decoder 0.3.2、png、quircs、qrcodegen | [Cargo.lock](Cargo.lock) 与发行包中的 `THIRD-PARTY-NOTICES.txt` |
| 独立配对二维码 | [ZXing.Net 0.16.11](https://www.nuget.org/packages/ZXing.Net/0.16.11)，仅客户端本地编码和识别 | Apache-2.0，见[共享 UI 依赖锁](src/UI/packages.lock.json)与随包清单 |
| 组件与图标 | [AwAUI.Arc.Primitives、AwAUI.Arc.Core 0.3.11](https://github.com/AwAUI/AwA.Arc/tree/7ea57ed2a768c471603a44ec62519c1b2a040cc7) | [许可](licenses/AwA.Arc.txt)与下方说明 |
| 字体 | Noto Sans CJK SC、Noto Sans Mono CJK SC 2.004，已修改并重命名的子集 | [SIL OFL 1.1](src/Browser/wwwroot/fonts/OFL.txt)、[原文件摘要和子集脚本](scripts/AwaConnect.Build/FontSubset.cs) |
| 官网西文字体 | [Geist Variable](https://github.com/vercel/geist-font/blob/d07fbc10040381664adb11ca590ba9402ee1914c/packages/next/dist/fonts/geist-sans/Geist-Variable.woff2)，原版 WOFF2 | [SIL OFL 1.1](docs/handbook/site/Geist-OFL.txt) |
| 桌面交叉构建 | [StuDev.AotAnywhere 1.2.1](https://www.nuget.org/packages/StuDev.AotAnywhere/1.2.1)，对应目标的链接工具 | [链接设置](scripts/NativeLink.targets)和[构建步骤](docs/build.md) |
| Windows 虚拟网卡 | [Wintun 0.14.1](https://www.wintun.net/)，仅通过公开 API 调用，原样附带匹配架构的 DLL 和许可 | [原始条款](licenses/Wintun-0.14.1.txt)与[归档及 DLL 摘要](scripts/AwaConnect.Build/Binaries.cs) |
| 中心 ORM 与驱动 | FreeSql、SqliteCore、MySqlConnector 与 Custom 提供程序 3.5.312，MySqlConnector 3.0.0，Npgsql 11.0.0 | [FreeSql](licenses/FreeSql-3.5.312.txt)、[MySqlConnector](licenses/MySqlConnector-3.0.0.txt)、[Npgsql](licenses/Npgsql-11.0.0.txt) |
| 发布压缩 | [UPX 5.3.1](https://github.com/upx/upx/releases/tag/v5.3.1) | Windows、Linux 和 OpenWrt 使用未修改的官方程序。解压代码的许可例外见[随附许可](licenses/UPX-5.3.1.txt) |
| Linux 中心原生库 | Alpine 3.25 的 musl 1.2.6、OpenSSL 3.5.10、SQLite 3.54.1、LLVM compiler-rt 与 libunwind 23.1.6 | [归档校验值](scripts/server-native.sha256)、[musl](licenses/musl-1.2.6.txt)、[OpenSSL](licenses/OpenSSL-3.5.10.txt)、[compiler-rt](licenses/compiler-rt-23.1.6.txt)、[libunwind](licenses/libunwind-23.1.6.txt) |
| Windows 中心原生库 | [SQLite 3.55.0](https://sqlite.org/2026/sqlite-amalgamation-3550000.zip) 静态链接，属公有领域。HTTPS 使用系统 Schannel | [归档校验值](scripts/windows-sqlite.sha256)、[SQLite 许可声明](https://sqlite.org/copyright.html) |
| 中心管理页 | Vite 8.4.6、pnpm 12.30.1、React 19.3.1、Zustand 5.1.1、Motion、Lucide 和 qrcode.react 4.2.0 | [锁文件](src/Admin/pnpm-lock.yaml)、[离线输入](scripts/admin-archives.txt)、[随页依赖声明](licenses/Center-Web.txt) |
| Arc UI | [uiarc.dev](https://uiarc.dev/docs/installation) 注册表中的基础样式和组件源码，少量本地化改动 | [MIT 许可](src/Admin/src/components/arc/LICENSE)、[组件目录](src/Admin/src/components/arc) |
| 浏览器验证 | Playwright 1.66.1，仅测试使用 | [npm 锁文件](tests/ui/package-lock.json) |
| 管理页确认码 | jsQR 1.4.0，本地识别 PNG | [Apache-2.0](licenses/jsQR-1.4.0.txt) |
| Windows 兼容与分发 | [VC-LTL5 5.3.1](https://github.com/Chuyu-Team/VC-LTL5/tree/v5.3.1)、YY-Thunks 1.2.3、[Inno Setup](https://jrsoftware.org/isinfo.php) | [EPL-2.0](licenses/VC-LTL5-5.3.1.txt)、[YY-Thunks 许可](licenses/YY-Thunks-1.2.3.txt)、[安装器许可](https://jrsoftware.org/files/is/license.txt) |
| Linux AppImage | [type2-runtime 20251108](https://github.com/AppImage/type2-runtime/tree/20251108)、libfuse 3.15.0、squashfuse 0.5.2 | [运行时声明](licenses/AppImage-20251108.txt)、[LGPL](licenses/libfuse-LGPL2.txt)、[squashfuse](licenses/squashfuse-0.5.2.txt) |

`third-party-source.tar.gz` 另附 VC-LTL5、AppImage runtime、libfuse 和 squashfuse 的上游源码及重建说明，包括运行时作者的 libfuse 补丁。对应来源和 SHA-256 见[材料清单](scripts/AwaConnect.Build/Corresponding.cs)。运行时可以替换，应用的 SquashFS 载荷独立保存。按 LGPL 的许可，可为调试相关修改而对该组件进行逆向分析。

`ArcIcons` 的图形几何来自 Lucide。`AwA.Arc.Core` 的样式、配色和组件设计还有其他来源。归档同时保留[对应提交的上游声明第 1 至 5 节](licenses/AwA.Arc.Core-NOTICES.md)、[Lucide 1.59.0 与 Feather 许可](licenses/Lucide-1.59.0.txt)以及 [Ant Design Colors 许可](licenses/Ant-Design-Colors.txt)。来源见 [Arc 完整声明](https://github.com/AwAUI/AwA.Arc/blob/7ea57ed2a768c471603a44ec62519c1b2a040cc7/THIRD-PARTY-NOTICES.md)、[Lucide](https://github.com/lucide-icons/lucide/blob/1.59.0/LICENSE) 和 [Ant Design Colors](https://github.com/ant-design/ant-design-colors/blob/master/LICENSE)。引入额外的 Arc 模块前应核查对应章节。

字体子集为 `AwaConnect Console`、`AwaConnect Names`、`AwaConnect Mono`。Web 端从本地加载，桌面可用系统字体补充。子集不能覆盖所有 Unicode 字符。原始 Noto 字体文件没有随源码分发。Android 使用系统字体。

## 重建清单

完成[全目标依赖还原](docs/build.md)后，在可信 Linux 构建环境运行。只构建少数目标、缺少其他目标的 NuGet 包时，可以使用已离线核实的归档。维护者需要保留原始归档和生成清单的源码版本。

```bash
source scripts/build-environment.sh
awaconnect_cross_rust
scripts/awa inventory
```

使用之前按[离线流程](docs/build.md#离线重建)准备并检查的本地缓存时，可将最后一行换成如下命令。Cargo 仍需有锁定的本地依赖。离线构建脚本会设置对应的 vendor 目录。

```bash
scripts/awa inventory --archive-feed "$archive/inputs/nuget"
```

本版从已锁定输入生成 400 条组件记录，包括 229 个 Cargo、119 个 NuGet、35 个 npm 和 17 个通用组件，收集到 187 份不同文本。输出写入 `artifacts/inventory/`。升级依赖时检查清单差异、授权条款、源码提供方式和内嵌代码。

### 清单的范围

- Cargo 使用锁定包的 SHA-256。NuGet 使用原始 nupkg 的 SHA-512，另以锁文件和恢复元数据检查包内容标识。npm 部分来自锁文件的 integrity 字段。清单还包含部分工作负载运行时。字体与部分内嵌材料在文本声明中单独记录。
- 这些是跨目标的输入清单。它没有按单个二进制还原静态链接、裁剪后的依赖图，也不穷举编译器内部组件、操作系统、容器基础层、模拟器、浏览器、JDK、Android SDK/NDK、固件或安装机器上的系统库。
- [离线构建](docs/build.md#离线重建)的输入缓存、测试系统镜像与开发工具只供本地维护。公开归档不自动包含这些文件。需要分发任何额外材料时，分别核实来源、对应版本和再分发条款。
