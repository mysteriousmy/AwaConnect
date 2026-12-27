# 参与开发

AwaConnect 为个人自托管而设计。所有设备默认属于同一个所有者，访问控制落到每项具体服务。开发中请保留无需厂商账号、第三方中继或隐式外联即可运行和恢复的能力。

提交前请确认你有权按 [MITNC 1.0](../LICENSE) 提供代码和文档。第三方材料保留原许可与署名。安全问题请按[安全说明](SECURITY.md)私下反馈。不要把可复用凭据、业务数据或敏感漏洞细节写进公开议题和测试样本。

## 从一个改动开始

1. 在普通用户目录中准备[构建环境](build.md)，用 `./scripts/demo.sh --check` 验证基线。手工浏览可执行 `./scripts/demo.sh`。只使用临时身份和自己的测试服务。
2. 用一个可观察的操作描述问题。列出复现条件、期望行为、实际结果和失败时应保留的状态。修复前先让最小用例在旧实现上失败，修复后一起保留回归测试。
3. 尽可能只修改直接相关的组件。确认 UI 上的操作、CLI 及后台服务给出一致的结果。涉及互通性时运行两端测试。涉及权限时覆盖成功、明确拒绝和失去授权后的旧连接。
4. 在[验证指南](verification/README.md)中选择相应的检查，记录运行环境、版本、测量方法、失败和未覆盖项。截屏使用隔离环境内的临时数据。任何性能结论都要注明链路条件、并发数、样本量和计量方向。

## 代码位置

| 改动 | 先看 | 验证入口 |
| --- | --- | --- |
| 登记、邀请、吊销、中继、恢复 | [中心](../src/Server)、[协议](../src/Protocol/README.md) | [xUnit](../tests/AwaConnect.Tests)、[进程联调](../tests/AwaConnect.Lab)、[部署](../tests/AwaConnect.Lab/Deployment.cs) |
| 连接、传输、许可、CLI、IPC | [Rust 核心](../src/Core/src)、[NativeAOT 宿主](../src/Agent) | `cargo test --locked`、`./scripts/verify.sh integration`、网络矩阵 |
| 桌面、Android、Web | [共享页面](../src/UI)、[原生通道](../src/Native)、[Web 宿主](../src/Browser) | [界面](../tests/ui)、[Android](../tests/android)，以及对应目标的 Release 发布 |
| OpenWrt | [安装与托管](../scripts/deploy/openwrt)、[构建](../scripts/build-openwrt.sh) | [虚拟设备安装与通信](../tests/openwrt) |
| 构建、签名、第三方清单 | [脚本](../scripts)、[发行流程](release.md) | `./scripts/verify.sh release`、干净目录的离线重建 |

## 兼容与边界

- 跨端数据遵循[协议 v1](../src/Protocol/README.md)。共享格式要有语言无关样例，注明版本协商、兼容方向、旧格式拒绝条件与恢复方法。变更身份、信任、路由或过期行为时更新[架构记录](adr)和[安全说明](SECURITY.md)。
- 用户确认的对端身份与发布端的当前允许列表分别检查。不要用路径重试掩盖身份或权限错误。业务请求交给目标后不得自动重放。
- NativeAOT 和 WASM 的新 JSON 模型要加进相应源生成上下文。保留发布、裁剪与真机测试的差异。不要只依据普通运行时的构建结果声明某平台可用。
- OpenWrt 要留意 32 位地址空间、端序、指令集和系统库。升级 Rust 或传输依赖后复查六个具体 ABI。
- 客户端文案用短句说明当前状态、受影响对象和可采取的操作。出错、无数据和等待授权都应能直接理解。窗口大小变化、键盘导航、界面关闭和重新打开要单独验证。

## 提交前自查

- 保持现有文件的风格，确保 `cargo fmt --all -- --check` 和 `cargo clippy --locked --all-targets -- -D warnings` 通过。用固定 SDK 和已审阅的锁文件构建。
- 构建与联调工具使用 .NET 11。用 `scripts/awa --help` 查看命令，用 `scripts/lab --list` 查看联调用例。Shell 脚本用 ShellCheck 检查，OpenWrt 上使用 BusyBox 提供的命令和解释器。
- 新增或删除源文件时同步更新[源码包清单](../scripts/source-files.txt)。这是逐项审阅的清单。用 `scripts/awa package source --out 新目录` 封装，在另一目录解包验证。只允许明确选入的源码、文档和测试材料。
- 新依赖需说明用途、来源、许可、离线输入、可替代性和增加的体积。同步维护 Cargo、NuGet、npm 锁文件、离线摘要及[第三方说明](../THIRD_PARTY.md)。确认发布包带有相应的声明。
- 不提交个人配置、邀请、密钥、令牌、数据库、含端点的诊断记录、原始进程转储、SDK、测试输出或安装包。贡献说明和测试记录里同样避免包含这些内容。
- 说明用户可见的变化、验证命令、结果和限制。需要迁移或不可回退的操作必须给出前置条件和失败处理方式。
