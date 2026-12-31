# 主题、更新、签名校验和恢复

[English](Updates.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

## 更换主题

![深色模式、强调色和减少动效](images/appearance.png)

打开「设置」或「偏好设置」，找到「外观」。**① 深色模式** 切深浅，**②** 选主题颜色，**③ 减少动效** 可跳过网络切换动画等效果。偏好保存在本机，不影响连接和授权。

![同一客户端的浅色主题](images/daylight.png)

## 检查新版

「应用更新 → 检查更新」会查询 GitHub 的最新正式版。开启自动检查后，界面打开期间每天检查一次。有新版时可选下载或进入发布页挑选安装包。不会自动替换正在传输的后台。不希望连接 GitHub 时可以关闭自动检查。

终端执行 `awaconnect update --check` 查看当前版本、最新正式版和更新说明。执行 `awaconnect update` 有新版时可选择下载。Linux 用 `awaconnect update --out update.tar.gz`，Windows 和 macOS 用 `awaconnect update --out update.zip` 保存本平台的 CLI 包。桌面版可指定完整附件类型，例如 `--target win-x64.zip`。命令检查长度和 GitHub 提供的 SHA-256，安装前请单独验证发布者签名。

[终端菜单和持续监测](Command-line-zh-CN.md)沿用后台的自动检查开关和每日限制。使用 `awaconnect preferences --auto-update false` 关闭自动检查，仍可主动运行 `update`、`updates` 和 `download`。命令行不会自动安装或重启服务。

在 Arch 上可以使用 `--target linux-x64.pkg.tar.zst` 或 `--target linux-arm64.pkg.tar.zst`。从使用旧文件名的版本升级时，如果界面没有匹配的下载链接，请使用[下载页](https://mysteriousmy.github.io/AwaConnect/downloads-zh-CN.html)。

## 验证发布者

通过另一条可信渠道核对公钥。若下载站本身失陷，站上的公钥和摘要可能一起被换掉。v0.2.3 的发行公钥文件 SHA-256 为 `8c1ea96b28e5ddbd5919090c16ea06a7909f8b0a6343bcaa9d41492fa0ac50f6`。准备原文件名的归档、同名加 `.minisig` 的签名文件和已核实的 `awaconnect.pub`。

请使用支持 SLH-DSA 的 Minisign 2（本版使用 2.0.1）。用 `-x` 明确指定下载的签名文件。

```bash
sha256sum awaconnect.pub
file=AwaConnect-0.2.3-linux-x64-cli.tar.gz
minisign -V -H -p awaconnect.pub -m "$file" -x "$file.minisig"
```

核对签名注释中的文件名和期望版本。需要抵御降级时用[带状态的发行校验器](../release.md)。正式渠道清单序号为 102，自签发起有效期 90 天。过期时检查有没有更新的已验证版本。

Android 签名证书 SHA-256 为 `7f0cef0ac24f618c576f2f327c75702f5ba5f192792a413a1e3dd12e0ef6d040`。用 `apksigner verify --print-certs 文件名.apk` 核对。

## 升级时保留身份

1. 选一个空闲时间，记录设备和中心完整指纹与数据路径。按[恢复说明](../recovery.md)备份当前和备用两套身份。使用外部库时一起做数据库一致性备份。
2. 用 `awaconnect stop` 或服务管理器关闭设备后台。只关窗口会留下旧后台。替换中心程序前也要先停止对应服务。
3. 新目录安装，旧目录保留到核对完成。使用**原账号和原数据目录**启动。打开界面，确认版本、设备指纹、中心指纹，然后实际访问一次应用。
4. 失败时先停新服务，再恢复配套的旧程序和备份。不要同时运行两个持有相同身份的实例。「重置本机数据」会清除本机两套身份，中心的旧记录仍需单独撤销。

### 网关升级到 v0.2.3

同时更新网关核心、已安装的 LuCI 或 Web 附加包以及接收端，再启用多网段或保留来源。原有普通单网段共享仍可用。请重新检查网关的出口接口和下一跳，开机启动批准也要重新核准。回退时请配套恢复备份。[多网段图解](Subnet-routing-zh-CN.md)

## 平台限制

- **Linux** 桌面和 CLI 目标为 glibc 2.27。Ubuntu 18.04 已做界面和服务启动检查，部分 ARM64 验证使用模拟环境。图形程序仍需合适的显示库、字体和 CPU。Linux 中心使用静态 musl 构建。
- **Windows 服务端**使用系统 TLS 1.3，最低为 Windows 11 或 Windows Server 2022。参阅[服务端安装](Self-hosting-zh-CN.md)。
- **Windows 客户端** x64 通过兼容层面向 Windows 7 SP1。虚拟网卡需要[安装系统更新](Troubleshooting-zh-CN.md#其他常见问题)并保留匹配架构的 Wintun DLL。测试覆盖 Windows 7 SP1 x64、Windows 10 x64 虚拟机和 Wine，无法覆盖所有真机、显卡、驱动和 TLS 环境。ARM64 包面向现代 Windows。UPX 压缩版关闭 CFG，未附商用 Authenticode 签名。
- **macOS** 通用包为临时签名，没有 Developer ID 和 Apple 公证。先核对源码与发布签名。
- **Android** 的包名为 `org.awaconnect.client`。核对签名后覆盖安装。如系统提示签名不一致，请停止安装并核实下载来源。卸载会删除本机设备身份。
- 优先使用仍有安全更新的系统。兼容旧系统无法补上系统本身缺失的安全修复。

---

[返回目录](Home-zh-CN.md) · [下一篇](Troubleshooting-zh-CN.md)
