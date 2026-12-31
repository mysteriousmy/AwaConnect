# 本地打包、签名和校验

正式版从 [GitHub Releases](https://github.com/mysteriousmy/AwaConnect/releases/latest) 下载。v0.2.3 的正式渠道为 `stable`，清单序号为 `109`。先通过独立渠道核对[公开发行密钥](../assets/keys/awaconnect.pub)，该文件的 SHA-256 为 `8c1ea96b28e5ddbd5919090c16ea06a7909f8b0a6343bcaa9d41492fa0ac50f6`。单文件验签见[更新指南](wiki/Updates-zh-CN.md)。不要从未经验证的下载包中执行脚本。

## 校验收到的包

在 Linux 使用 .NET 11 SDK和 [Minisign](https://jedisct1.github.io/minisign/)。示例使用 2.0.1。先准备可信源码、可靠时钟和受当前用户保护的私有目录。

### 正式版校验

在已核验的源码根目录执行。将清单、清单签名、目标包和目标包签名放入同一目录。`trust` 只在首次建立信任时执行。以后保留同一份私有状态，按实际版本调用 `verify`。签名者可以通过后续递增的清单序号发布更新。只使用校验器返回的私有副本。

```bash
state="$HOME/.local/state/awaconnect-release/stable"
mkdir -p "$(dirname "$state")"
scripts/awa release trust --state "$state" --channel stable \
  --public assets/keys/awaconnect.pub --sha256 8c1ea96b28e5ddbd5919090c16ea06a7909f8b0a6343bcaa9d41492fa0ac50f6 \
  --minimum 109 --minimum-version 0.2.3
scripts/awa release verify --state "$state" \
  --bundle "$HOME/Downloads/AwaConnect" --version 0.2.3 --target desktop-linux-x64
```

### 使用自己的签名渠道

以下命令演示渠道 `home`、序号从 10 开始。请用实际核验的值替换。为每个渠道和发布者使用不同的 `state`。不要把它放在下载位置、安装目录或服务数据中。

<!-- begin-verified-release -->
```bash
set -euo pipefail
umask 077
state="$HOME/.local/state/awaconnect-release/home"
mkdir -p "$(dirname "$state")"
version=0.2.3
: "${RELEASE_PUBLIC:?指定独立核验的发行公钥文件}"
: "${RELEASE_PIN:?指定该文件经独立核验的 64 位小写十六进制 SHA-256}"
: "${RELEASE_BUNDLE:?指定待校验目录}"
scripts/awa release trust --state "$state" --channel home \
  --public "$RELEASE_PUBLIC" --sha256 "$RELEASE_PIN" \
  --minimum 10 --minimum-version "$version"
```

首次执行 `trust` 会新建目录。以后更新只用下段命令，继续使用原来的 `state`，显式指定期望版本、平台和待校验目录。先校验，确认成功后再解包。脚本失败会返回非零退出码。成功时输出经过验证的私有副本的路径。

```bash
verified=$(scripts/awa release verify --state "$state" \
  --bundle "$RELEASE_BUNDLE" --version "$version" --target desktop-linux-x64)
printf '%s\n' "$verified"
```
<!-- end-verified-release -->

只使用 `"$verified"` 指定的文件。Linux 版可按[快速开始](quickstart.md)在新目录解包。**原下载目录仍不可信。** 同一份签名清单里的其他平台可逐个校验。例如中心用 `server-linux-x64`，源码用 `source`，通用 MIPSel 归档用 `openwrt-mipsel_24kc`。支持的完整列表见 [Downloads](../scripts/AwaConnect.Build/Packages.cs)。

校验器先核对清单签名，再检查产品、渠道、序号、版本、时间和全部清单项。指定归档的大小、SHA-256 以及独立签名都须匹配。校验器不联网、不安装、不提权、不启动程序。它会记录已接受的最高序号、清单散列、版本和时间。重复校验相同清单是允许的。校验新的清单会推进记录，即使还没有安装。保管好 `trust.json`。本机同一账号被接管、记录被删除或回滚、签发密钥泄露均超出这套检查的保护范围。

## 归档自己的构建

使用独立、干净的源码树。先按[构建指南](build.md)构建所需目标，核对[第三方材料](../THIRD_PARTY.md)并完成对应[检查](verification/README.md)。源码归档只包含 [source-files.txt](../scripts/source-files.txt) 中的路径。逐项审阅新增文件和差异，排除密钥、配置、测试用户数据、备份和带个人信息的日志。使用未被其他进程修改的可信构建目录。

```bash
scripts/awa inventory
scripts/awa package source
scripts/awa package server linux-x64
scripts/awa package server win-x64
scripts/awa package desktop linux-x64
```

- `scripts/awa package all` 生成本地归档，默认输出到 `artifacts/packages/`。建议用 `--out` 指定本轮专属目录。不要用通配符签入往期遗留包。
- `desktop --no-web` 是单独的精简版本。OpenWrt 通用包用于离线保存，安装到路由器的签名 `.apk` 另见[平台说明](platforms.md#openwrt)。
- Android 归档要求 `ANDROID_HOME`、`JAVA_HOME` 和匹配的 Build Tools。`build-android.sh` 与归档都验证 APK 签名、包名、版本、ABI、禁用调试、ZIP 和原生库对齐、传输核心及 Web 资源。公开发布前需在本机用正式密钥签名并核对证书指纹，详见[更新与核验](wiki/Updates-zh-CN.md)。
- Windows Authenticode、Apple Developer ID、公证、Android 生产签名和 OpenWrt 仓库签名有各自的信任来源。发行包签名不能代替这些步骤。

## 签发与轮换

在隔离的签名环境中妥善保存密钥。发行、中心、设备和备份的密钥相互独立。私钥路径和输出目录须由自己控制，父目录不允许其他用户写。使用 Minisign 2 的 `minisign -G -p 路径.pub -s 路径.key` 可交互生成口令保护的密钥。先确认所有目标校验端支持该公钥格式。不要把口令写入命令、仓库、环境变量或自动构建日志。

对已经核对过的确切文件执行签名。以下示例要求已设置 `RELEASE_PUBLIC`、`RELEASE_SECRET` 和一个尚不存在的输出目录 `SIGNED_OUT`。每份新清单必须使用更大的序号。每个包单独签名，`manifest.json` 也要签名。有效期默认 21 天，可设 1 到 90 天。

<!-- begin-verified-sign -->
```bash
scripts/awa release sign --channel home --serial 10 \
  --version 0.2.3 --days 21 \
  --public "$RELEASE_PUBLIC" --secret "$RELEASE_SECRET" --out "$SIGNED_OUT" \
  artifacts/packages/AwaConnect-0.2.3-linux-x64.tar.gz
```
<!-- end-verified-sign -->

将签名清单及其 `.minisig`、选定归档及其 `.minisig` 一起保存。私钥不随包分发。到期后拒绝用旧清单新安装。长期离线复原请保存可独立核验的源码、输入和历史记录，复查后重新签发，保留原来的安全下限。

| 情况 | 操作 |
| --- | --- |
| 传输中断 | 重新取得同一清单和文件，再次验证。不要清空受信目录 |
| 时钟偏差 | 单独核实并校准时间。禁止用修改时间绕过有效期 |
| 换钥 | 通过独立渠道核验新旧公钥散列。使用下方命令。新序号下限必须高于已接受的最高序号，两个安全下限都不能降低 |
| 需要回退程序 | 签发序号更高的新清单。为 `verify` 加 `--rollback-from 上次已接受的完整版本号`。不得低于安全下限。检查[应用兼容性和撤销状态](deployment.md)，不要用回滚数据代替回滚程序 |
| 签发密钥可能泄露 | 暂停接受包，独立核实安全版本、调查已经安装的文件。使用新密钥与新下限。不能依赖失陷密钥自己宣布替代密钥 |
| 受信目录丢失 | 再次独立核对当前公钥、最新安全序号和版本。不能直接恢复较旧的记录 |

```bash
scripts/awa release rotate --state "$state" \
  --current-sha256 "$RELEASE_PIN" --public "$NEW_PUBLIC" --sha256 "$NEW_PIN" \
  --minimum 11 --minimum-version 0.2.3
```

此校验器支持本地信任和版本下限。界面可以自动检查 GitHub 新版，CLI 可以按 GitHub 摘要下载。两者都不会静默安装。请独立核对发行签名并保留安全下限。没有透明日志、多方签名或远程吊销服务。先在隔离环境演练[恢复](recovery.md)和升级。

## 官方包如何生成

[发行工作流](../.github/workflows/release.yml) 在 main 上手动运行，使用只读仓库令牌，执行测试、构建中心与客户端、生成各平台安装包、依赖清单和校验输入。Android 构建只输出未签名 APK。工作流不持有发布密钥，不负责把草稿切为正式版。

程序包内的 Markdown 优先链接本地文件。打包工具为未附带的章节和源码生成对应版本的 GitHub 链接。通用清单见 `scripts/package-docs.txt`，路由器专用清单见 `scripts/package-openwrt-docs.txt`。OpenWrt 下载归档中的 `docs/wiki/OpenWrt-zh-CN.md` 和 `docs/wiki/Subnet-routing-zh-CN.md` 可在管理电脑上离线阅读，不占路由器的安装空间。

手动触发时，`macos_builder` 默认选 `apple-silicon`。若 GitHub 未能分配该类构建机，重新触发时可选 `intel`。此项只改变合并通用包的主机。工作流先在 Intel 构建机运行 x86_64 版的界面与后台版本命令，并用临时目录检查初始化、启动、查询和停止。合并后在所选主机上复测本机架构，另检查通用包的 arm64 与 x86_64 切片、应用签名和磁盘映像。只从同一次成功的工作流取件。

维护者在与工作流提交一致的干净 Linux 工作区执行 [发行工具](../scripts/AwaConnect.Build/Maintainer.cs)。依赖 GitHub CLI、.NET 11 SDK、Minisign 2、OpenSSL、apk-tools 3、Android SDK Build Tools 37、JDK 与本机 Secret Service。维护机上的三个加密私钥分别用于 Android、OpenWrt、发行签名。它们和密钥环凭据均不得提交。独立维护者应替换公钥、证书指纹、上游仓库与更新地址，建立自己的信任链。

```bash
# 使用刚刚完成且完全成功的手动工作流 ID 及单调递增的发行序号
args=(--run "$RUN_ID" --serial "$SERIAL" --work "$NEW_PRIVATE_WORKSPACE")
scripts/awa maintain-release fetch "${args[@]}"
scripts/awa maintain-release sign "${args[@]}"
scripts/awa maintain-release check "${args[@]}"
# 检查清单、构建记录及发布说明，再上传为草稿
scripts/awa maintain-release draft "${args[@]}"
# 逐个比对服务端摘要后发布，已有正式标签时拒绝覆盖
scripts/awa maintain-release publish "${args[@]}"
```

下载阶段检查仓库、分支、事件、工作流路径、提交、结果和 Actions 归档摘要。签名前限制 ZIP 的文件列表、大小和平台，检查 APK 内容、签名后证书及应用负载。OpenWrt 使用同批次的编译结果和临时内存盘中的解密密钥单独签署。发行目录附带源代码、依赖源码、组件清单、公开验证材料和签名，私钥始终留在维护机。

### 草稿上传中断时

先用 `gh release view v0.2.3 --json isDraft,targetCommitish,assets` 核对草稿、提交和已有附件。其他版本请替换标签。确认没有另一台维护机在上传、尚未发布且仍是这次构建后，保留本机原签名目录，以同一组参数重跑 `draft`。脚本先核对已上传文件的 SHA-256，只补传缺失的附件。若文件不符或远端上传尚未结束，先查清原因，避免覆盖已有附件。

创建和发布后 GitHub 的查询结果偶尔会滞后。新的维护脚本只重试读取，不会自动重复创建或发布。若发布命令返回后查询仍未同步，先检查正式版页面、标签指向和全部摘要，再决定如何处理。已公开的版本请保留原标签和附件。
