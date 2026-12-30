# 开机运行、登录自启与永久防火墙规则

[English](System-service.md) · [使用手册](Home-zh-CN.md) · [下载](https://mysteriousmy.github.io/AwaConnect/downloads-zh-CN.html)

**想让家里电脑重启后也能从外面连上，就安装系统服务。** 只想登录桌面后自动打开 AwaConnect，选「登录自启」。平时关掉界面，独立后台仍可维持连接。电脑睡眠、断电或磁盘还未解锁时，请先解决机器本身的可用性。

![设置中依次提供系统服务、登录自启和入站防火墙](images/startup-settings.png)

在 Windows、Linux 或 macOS 桌面打开「设置」或「偏好设置」→「启动与防火墙」。① 在登录前运行后台，② 在登录后执行指定操作，③ 核对入站端口。纯命令行用 `awaconnect system` 查看同一组状态。安装包默认不启用任何一项。

## 安装到固定位置

先[校验签名](Updates-zh-CN.md)。给后台和界面使用同一个系统账号及数据目录。如果一直用 `--data`，每条管理命令都要带上原路径。例如 `awaconnect --data /home/me/awa service status`。请用平时操作 AwaConnect 的账号运行，等待系统要求管理员确认，避免误用其他账号的身份。

| 系统 | 安装方法 |
| --- | --- |
| Windows | 运行对应架构的安装程序，或完整解压 ZIP。命令行在 `agent\awaconnect.exe`。 |
| macOS | 从 DMG 把 AwaConnect 放到「应用程序」。命令行在 `/Applications/AwaConnect.app/Contents/Helpers/awaconnect`。 |
| Debian / Ubuntu | 从下载目录运行 `sudo apt install ./AwaConnect-0.2.2-linux-x64.deb`。 |
| Arch Linux | 运行 `sudo pacman -U ./awaconnect-bin-0.2.2-1-x86_64.pkg.tar.zst`。 |
| AppImage | 先 `chmod +x AwaConnect-0.2.2-linux-x64.AppImage`，再运行 `./AwaConnect-0.2.2-linux-x64.AppImage`。追加 `cli system` 可查看后台状态。 |

上表 Linux 示例为 x86_64。ARM64 换用文件名里的 `arm64`，pacman 包则是 `aarch64`。deb 和 pacman 包提供 `awaconnect-ui` 和 `awaconnect`。AppImage 首次启动会把应用组件放到当前用户的数据目录，供后台持续使用。Linux 便携归档也可以整目录解压后运行，勿单独移动可执行文件。

## 让家中主机开机就绪

1. 先手动完成一次[配对与连接](First-connection-zh-CN.md)。登录自启如果选了「只运行后台」，先关掉这一项。以前手工设置过启动脚本、计划任务或用户服务，也请先停用重复启动项。
2. 点「系统服务 → 安装」。后台运行中选 ④「安装，下次开机接管」可保留当前连接。能接受短暂断开时选 ⑤「安装并立即切换」。还没有运行后台时选「安装并启动」。
3. 批准系统提示。再次打开设置，点「重新检查」。延后接管时，到下次开机再核对状态。用手机连接同一台设备，确认原有配对和共享可用。

![后台运行时可选下次开机接管或立即切换](images/startup-service.png)

纯命令行按下列顺序操作。要立即接管，把第二条换成 `awaconnect service install --now`。

```bash
awaconnect service status
awaconnect service install
awaconnect system
```

Windows 通过服务管理器以当前账号运行。在系统凭据窗口使用该账号的密码，不能用 Windows Hello PIN。系统会保存服务登录信息，并授予账号「作为服务登录」权限。密码变更后请重新安装服务。卸载保留这项账号级权限，若需撤回，先确认其他服务未使用该账号。Linux 使用系统级 systemd，macOS 使用 LaunchDaemon，后台仍以原用户运行。主目录或程序路径在登录前不可访问时，改用登录自启。

## 只想在登录时启动

![登录自启可以打开界面、只运行后台或关闭](images/startup-login.png)

点「登录自启 → 设置」。选 ⑥「打开桌面界面」可与系统服务搭配。选 ⑦「只运行后台」适合没有安装系统服务的桌面设备。关闭登录自启不会停止当前后台。下列三项任选一项。

| 目标 | 命令 |
| --- | --- |
| 登录时打开桌面界面 | `awaconnect autostart enable --desktop` |
| 登录时只运行后台 | `awaconnect autostart enable` |
| 取消登录启动项 | `awaconnect autostart disable` |

纯 CLI 包没有桌面程序，服务器没有图形登录会话时，建议直接用系统服务。Linux 的登录启动项要求桌面环境支持 XDG Autostart。

## 只放行需要的入站连接

创建邀请或打开新的直连监听时，程序先检查本机防火墙。**确认后写入永久规则，停服和重启都保留。** 防火墙未运行时不会替你开启。没有需要放行的监听时也不会申请。用 `127.0.0.1` 访问 Moonlight 或本地 Web 控制台，无需把这些应用端口对外开放。

![UFW 示例。仅私网、实际 UDP 监听端口和永久放行按钮](images/startup-review.png)

1. ⑧ 先用「仅私网」测试。Windows 默认限专用和域网络中的私有地址。需要从互联网直接接收入站流量时才选「包含公网」。局域网发现和指定来源的入口仍有限制。
2. ⑨ 查看协议、地址族和实际端口。截图中的 UDP 端口只对应这台示例设备。切换 TCP、换端口或更改范围后要重新核对。新方案会替换当前配置原有的应用规则。
3. ⑩ 选择「永久放行」并批准系统提示，或点「暂不放行」保留原设置。已有规则且范围足够时会显示已放行。防火墙放行不会自动处理上级路由器、运营商 NAT 或云安全组。
4. 回到「入站防火墙 → 管理」可以随时点 ⑪「移除本机规则」并确认。建议在重置本机数据、更换数据目录、卸载软件之前，先清理不再需要的规则。

![已放行后，可在管理窗口底部单独移除当前配置的规则](images/startup-management.png)

```bash
awaconnect firewall status
awaconnect firewall allow
awaconnect firewall status
```

交互命令列出方案后，输入 `yes` 才会应用。要扩大直连范围，先查看 `awaconnect firewall status --public`，再决定是否运行 `awaconnect firewall allow --public`。运行 `awaconnect firewall remove` 可撤回。脚本先读 `firewall status --json` 的 `data.firewall.allowId` 或 `removeId`，核对后传给相应操作的 `--approve`。方案变化时需要重新读取。

Linux 支持 UFW、firewalld 和符合条件的 nftables 配置。多套管理器同时启用、识别失败或规则冲突时，请在系统中核对。macOS 应用防火墙按程序授权，允许后覆盖该后台的所有监听端口。若只接受单端口规则，请取消并自行管理。Android 无此步骤。

## 中心、路由器和卸载

原生 Linux 或 Windows 中心管理员在管理后台核对监听，然后在**中心主机**上指定实际数据目录运行以下命令。默认仅允许私网。如果中心面向公网，先在 `status` 命令添加 `--public` 核对，再用相同范围确认 `allow`。管理后台的本机端口不会列入设备入站规则。容器、云安全组和反向代理分别检查。

```bash
awaconnect-server firewall status --data ./data
awaconnect-server firewall allow --data ./data
```

用 `awaconnect-server firewall remove --data ./data` 移除中心规则。OpenWrt 的「开机启动」勾选框、LAN/WAN 永久规则及删除步骤见 [LuCI 与 Web 控制台图解](OpenWrt-zh-CN.md)。

升级桌面后查看 `awaconnect service status`，如提示路径或版本已变，重新安装服务。停止和启动分别使用 `awaconnect service stop` 与 `awaconnect service start`。移除前先停用登录自启、清理不再使用的规则，再运行 `awaconnect service uninstall`。这会中断由服务维持的连接，保留本机身份和配对。

---

[返回目录](Home-zh-CN.md) · [下一篇](Updates-zh-CN.md)
