# 命令行使用手册

[English](wiki/Command-line.md) · [图文教程](wiki/Home-zh-CN.md) · [应用端口表](network.md) · [中心管理](center-admin.md)

**只装 CLI 就能和手机配对、共享应用、收取对端的共享、管理授权和查看状态。** 两端可以分别使用图形界面、命令行或同一个设备上的两种操作方式。命令行直接调用后台，日常使用无须启动浏览器。

## 找到正确的程序

| 安装方式 | 命令位置 |
| --- | --- |
| CLI 独立包 | 解压后的 `./awaconnect`，Windows 为 `.\awaconnect.exe` |
| Linux deb、pacman 安装 | `awaconnect`，图形界面用 `awaconnect-ui` |
| AppImage | `./AwaConnect-0.1.2-linux-x64.AppImage cli`，ARM64 选择对应文件 |
| Linux 桌面归档 | `./agent/awaconnect` |
| Windows 桌面归档 | `.\agent\awaconnect.exe` |
| macOS | `/Applications/AwaConnect.app/Contents/Helpers/awaconnect` |
| OpenWrt | 安装后由 procd 管理。用 `awactl` 替代以下命令中的 `awaconnect`，通过 `/etc/init.d/awaconnect` 控制启停 |
| 中心 | `awaconnect-server` 是另一程序，负责管理和协调。两台设备独立配对可以不用它 |

以下假定已把相应目录加入 PATH。使用同一系统账号、同一数据目录。首次启动给本机取一个好认的名字。已经用图形界面创建过身份时，`start` 会复用它。`--name` 只在初次创建时生效。关闭桌面窗口不影响后台。退出系统账号、重启或系统回收进程时，需要相应的[自启动配置](wiki/System-service-zh-CN.md)。

```bash
awaconnect start --name Desk
awaconnect ls
awaconnect -h
awaconnect --help
awaconnect share --help
```

使用自定义身份时，每条命令都带相同的 `--data`，例如 `awaconnect --data /srv/awa-desk ls`。不要让两个后台共用同一目录，也不要用不同系统账号轮流操作同一目录。`run` 用于服务管理器前台托管。`stop` 会中断这台设备的所有连接。

## 路线一 · 没有中心，电脑用命令行，手机扫码

1. **电脑**运行 `awaconnect pair`。把终端拉宽，保持等宽字符、完整留白。如果终端太窄，改用下面的 PNG 方式，两种方式选一个。邀请有效 10 分钟。`--days` 决定配对成功后有效 1、7 或 30 天，默认 7 天。
2. **手机**打开「我的设备 → 独立配对」扫码，或在识别二维码页面选择图片。确认邀请来自自己的电脑，点「发送配对请求」。已有中心身份时先切换到独立配对。
3. **电脑**执行 `awaconnect ls`。两端显示的 8 位十六进制配对码必须完全一样。按实际值运行 `awaconnect accept 你的配对码`。不一致用 `awaconnect cancel-pair`，绝不要照抄陌生人发来的数字。
4. 再次执行 `awaconnect ls`，记下设备名。配对本身没有开放任何服务。假设手机名叫 `Phone`，下一步只给它共享。

```bash
# 可选。一次生成图片和原始文件，使用新的文件名
awaconnect pair --days 7 --png invite.png --out desk.awapair

# 完成核对和确认之后
awaconnect share moonlight --to Phone
awaconnect ls
```

手机收到「可用服务」后点「一键连接」。看到「本机入口」就绪，打开 Moonlight 手动添加 `127.0.0.1:47989`，按 Sunshine 的要求完成 PIN 配对。电脑必须已安装并运行 Sunshine。保持手机上的 AwaConnect 后台活动。手机返回桌面后断连可看[后台设置](personal.md#android-切到-moonlight-后连不上)。

如果只有电脑终端没有摄像头，可在对端传来图片后执行 `awaconnect scan invite.png`。默认只预览。先从邀请方屏幕独立核对完整指纹，再发请求。不能自动到达时，按[两次文件交换](personal.md#手动交换文件)手动配对。两台设备仍需要可达路径。重新生成前用 `cancel-pair`，也可以有意使用 `pair --replace` 作废旧邀请。

```bash
# 在收到邀请的第二台电脑操作
awaconnect start --name Laptop
awaconnect scan invite.png
awaconnect scan invite.png --send --fingerprint "$checked_fingerprint"
# 邀请方核对并确认后
awaconnect ls Desk
awaconnect use Desk Moonlight
```

## 路线二 · 已有自托管中心

在可信的管理后台设置**设备账号**。超级管理员留在管理页。可以把「添加设备」中的登录二维码保存为 PNG，私下传给新设备。以下两种登录方式选一种。

```bash
awaconnect auth login.png
# 或者提供已经配置 HTTPS 的管理域名和设备账号
awaconnect auth https://panel.example.org home
```

核对中心指纹后输入 `yes`，再输入设备密码。无图形环境也可以在中心复制名片并用 `auth` 读取受信文件。无人值守时用 `--password-stdin`，通过密码管理器提供一行数据，使用此前核实的 `--fingerprint` 或带有实例身份的登录名片。不要把密码写进参数、脚本或历史。

新设备会显示 8 位**十进制**确认码。首台设备由管理后台确认，可按需勾选「允许这台设备确认以后的加入申请」。以后可由已有管理设备运行以下命令。核对时以新设备屏幕为准。审批不会自动开放应用。

```bash
# 新设备，也可以直接读登录结果中的 8 位确认码
awaconnect qr approval --png approval.png

# 现有管理设备
awaconnect ls
awaconnect approve Phone
# 如果不是自己发起的申请，用 awaconnect deny Phone
```

已有高级模式的设备使用[迁入流程](personal.md#已有设备如何迁入)。登录和迁入都是敏感操作，确认完整的中心和设备身份。

## 共享、连接和撤回

```bash
# 家中 Desk。只选需要的一行或几行
awaconnect share ssh --to Laptop --for 2h
awaconnect share rdp --to Laptop,Phone --name Work
awaconnect share tcp://127.0.0.1:8080 --to Laptop --name Notes
awaconnect share https --host 192.168.10.20 --to Laptop --name NAS

# 办公室 Laptop
awaconnect ls Desk
awaconnect use Desk ssh
ssh -p 24022 alice@127.0.0.1
awaconnect use Desk Notes --port 18080
curl http://127.0.0.1:18080/
awaconnect close Notes

# 回到家中 Desk
awaconnect unshare Notes
```

- `--to` 必填。设备重名时用唯一的设备 ID 前缀，至少 8 个字符。服务重名同理。只剩一个可用服务时可执行 `awaconnect use Desk`。`--port` 适用于单端口或 RDP，Moonlight 保留原有端口组合。
- 预设有 `ssh`、`rdp`、`moonlight`、`http`、`https`、`vnc`、`smb` 和 `minecraft`。自定义转发使用 `tcp://IP:端口` 或 `udp://IP:端口`。目标是共享端能访问的地址。使用 HTTPS 时保留正确的服务名和证书校验。SSH 初次使用时仍要核对主机密钥。
- `--for 30m`、`--for 2h` 或 `--for 7d` 让共享到期。也可以指定绝对时间 `--expires`，单位是 Unix 秒。省略表示无预设截止时间，仍受配对、证书及授权限制。
- 在中心模式，可另用 `--offline-days 1`、`7` 或 `30` 为选中的设备授权离线直连。仅在信任的设备间使用。已配置的共享可用 `offline --id "$id" --peer "$peer" --days 0` 撤销离线授权。中心不可达时设备可能要到截止时间才收到撤销。需要立即停止时，在共享端停用。
- `close` 关闭接收端入口，`unshare` 撤回发布端的整组共享。撤销经完整目录确认后另一端会释放监听。CLI 用户再次运行 `ls` 查看变化。收到共享提示不会静默开放监听。

## 二维码与脚本

| 场景 | 生成 | 接收 |
| --- | --- | --- |
| 独立邀请或地址更新 | `pair`、`pair --peer Phone` 或 `qr pair 已有文件` | `scan 图.png` 预览，自动请求用 `--send` 和已核对的指纹 |
| 登录中心 | `qr login` | `auth 登录.png` |
| 新设备确认 | `qr approval` | 由管理设备先预览，再 `scan 确认.png --apply` |
| 核对设备 | `qr me` | 在同一中心核对设备后 `scan 身份.png --apply` |
| 应用共享 | `qr share Moonlight` | `scan 共享.png` 检查，确认后 `--apply`，仍须在允许名单内 |
| 传统加入邀请 | `qr invite 家庭.awainvite` | 预览并核对后用 `join` |
| 辅助节点 | `qr helper` | `scan 节点.png` 预览，按[独立寻址](personal.md#可选的独立辅助节点)配置 |

所有 `qr` 命令均可加 `--png 新文件名`。`scan -` 支持从标准输入读取二维码内容，`--out` 将识别文本另存到私有文件。不要把真实二维码上传到在线解码器、工单或群聊。终端负责显示码和解码图片，实时摄像头扫描用手机。

## 连接策略与维护

```bash
awaconnect paths --transport auto --tcp true
awaconnect paths --transport quic
awaconnect paths --transport tcp --punch true
awaconnect paths --transport relay --carrier h2
awaconnect preferences --theme ocean --dark false --reduced true
awaconnect preferences --auto-update false
awaconnect updates
awaconnect download --target linux-x64-cli.tar.gz --out ./client-update.tar.gz
# 如果使用 Arch Linux，也可按架构获取 pacman 包
awaconnect download --target linux-x64.pkg.tar.zst --out ./client-update.pkg.tar.zst
awaconnect diagnose
```

每行可单独使用。固定协议影响新连接。仅 TCP 时，独立配对两端都需允许 TCP。已有加密通道可同步当前监听端口，双方允许时可尝试同时打开。没有可用地址时在可信局域网开启 `paths --lan true`、配置辅助节点，或用 `pair --peer` 更新地址。强制 TCP 不会把应用流量改走 QUIC。详见[排障](wiki/Troubleshooting-zh-CN.md)。

更新命令从 GitHub 最新正式版获取文件。`download` 检查文件长度和 GitHub 提供的 SHA-256，拒绝覆盖文件，不执行安装。另用[独立签名验证](release.md)确认发布者。

## 独立配对的 IPv4 寻址

两端分别执行所需的选项。默认不开启外部探测。已有自建服务时，切换到 Cloudflare 前需要明确移除它。

```bash
# 二选一。自动探测会向所选服务透露公网 IP 和 UDP 端口
awaconnect paths --stun off --auto-ipv4 cloudflare
awaconnect paths --stun 203.0.113.5:3478 --auto-ipv4 custom

# 网络仍能直连时，先查看设备名，再打开对端共享列表。将 Desk 换成实际名称
awaconnect ls
awaconnect ls Desk
awaconnect nat --refresh
awaconnect nat

# 停止自动探测并保留手动配置，或彻底清除 STUN
awaconnect paths --auto-ipv4 off
awaconnect paths --stun off
```

`nat` 的 `data.ipv4.state` 为 `ready` 表示本机已获得候选地址。对端的 `verified` 表示曾经直连成功，`helper` 表示刚收到节点提供的地址。诊断只返回类别。路由器行为检测 `--nat-check true` 另需支持 RFC 5780 的自建 IPv4 服务，普通 STUN 即可用于地址探测。

双方没有可用旧地址时，在一台有公网 IPv4 的 Linux 服务器上运行下面的命令，将示例 IP 替换为实际地址。`home` 和 `phone` 是两端从 `awaconnect status` 获得的完整 `data.id`。首次运行使用独立的空目录。TCP 和 UDP 的 7460 都需要可达。

```bash
./awaconnect --data ./awa-helper helper --listen 0.0.0.0:7460 \
  --endpoint 203.0.113.5:7460 --allow "$home,$phone" --qr
```

两端核对同一张名片及指纹，或将末尾的 `--qr` 改为 `--png helper.png` 输出到新文件。命令行可使用 `awaconnect scan helper.png --json` 预览。核对后，使用 `awaconnect paths --helper "$card"` 设置节点，`card` 是节点输出的完整 `awahelp1.` 名片。运行 `awaconnect paths --helper off` 即可移除。默认命令只协调打洞，不开启中继。更严格的网络可能仍需要[显式允许中继](personal.md#可选的独立辅助节点)。

## 开机启动和永久入站规则

用 `awaconnect system` 同时查看三项状态。每个命令使用同一系统账号和数据目录。参阅[桌面与 CLI 图文教程](wiki/System-service-zh-CN.md)。

| 功能 | 命令 |
| --- | --- |
| 开机运行，无需登录 | `service status`、`service install`、`service install --now`、`service start`、`service stop`、`service uninstall` |
| 登录后自动启动 | `autostart status`、`autostart enable`、`autostart enable --desktop`、`autostart disable` |
| 永久入站规则 | `firewall status`、`firewall allow`、`firewall remove`。直连包含公网时显式加 `--public`。脚本审核方案后用 `--approve` 传对应的操作编号 |

## 高级命令索引

| 操作 | 命令 |
| --- | --- |
| 管理后台进程、查看状态 | `init`、`run`、`status`、`diagnose`、`disconnect`、`reconnect`、`renew`、`relocate`、`stop` |
| 注册与信任 | `center`、`login-card`、`login`、`review`、`transfer`、`inspect`、`join`、`trust`、`untrust` |
| 发布与授权 | `publish`、`preset`、`permit`、`sharing`、`offline`、`enable`、`disable`、`remove` |
| 导出、导入与更新映射 | `export`、`preview`、`attach`、`edit`、`discover`、`connect`、`routes-export`、`routes-import` |
| 虚拟网卡与多节点 | `publish-network`、`publish-mesh`、`network-plan`、`adapter`、`network-down`，见[按平台操作](network.md) |
| 寻址与辅助节点 | `gateway`、`paths`、`helper-init`、`helper-card`、`helper-preview`、`helper` |
| 本机 Web 控制台 | `web-enable`、`web-code`、`web-lock`、`web-disable`，需安装 Web 静态资源 |
| 本机身份 | `switch-network`、`reset`，执行前[核对指纹和配置版本](personal.md#在本机切换网络) |

高级命令返回 JSON，快捷命令加 `--json` 即可。`request` 从标准输入读一条最多 64 KiB 的本地请求，使用同一套 IPC 权限和版本校验。只发送自己理解的请求。诊断示例可直接运行。

```bash
awaconnect ls --json
printf '%s\n' '{"op":"diagnose"}' | awaconnect request
```

完整状态和名片可能含地址、设备信息或临时代码。分享问题时优先用 `diagnose` 并检查内容。若要迁移主机或清空本机，先阅读[备份与恢复](recovery.md)。
