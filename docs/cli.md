# 命令行使用手册

[English](wiki/Command-line.md) · [图文教程](wiki/Home-zh-CN.md) · [应用端口表](network.md) · [中心管理](center-admin.md)

**只装 CLI 就能和手机配对、共享应用、收取对端的共享、管理授权和查看状态。** 两端可以分别使用图形界面、命令行或同一个设备上的两种操作方式。命令行直接调用后台，日常使用无须启动浏览器。

## 交互终端速查

[六张实拍图解](wiki/Command-line-zh-CN.md)演示配对、串流与网卡操作。v0.2.1 起，直接运行 `awaconnect` 或 `awaconnect menu` 打开菜单。用 ↑ ↓ 或 j / k 选择，按回车执行，Esc 或 q 返回。首次使用可按提示启动设备服务。只有输入和输出都连接交互终端才会自动进入菜单。重定向、管道、`TERM=dumb` 或 `--json` 保持原来的 `ls` 行为。脚本建议显式写命令。

菜单支持 Alacritty 的普通和应用光标模式。Tab / Shift+Tab 向下或向上移动，Home / End 定位首尾，Page Up / Page Down 翻页。数字键只移动选中行，`0` 对应第 10 项，仍需按回车确认。

| 我要做什么 | 用什么 |
| --- | --- |
| 给手机出一张码、继续等待确认 | `pair`、`pair-wait` |
| 扫码与回传应答 | `scan invite.jpg`、`reply invite.jpg --png reply.png` |
| 打开或恢复应用入口 | `use Desk Moonlight`、`use Desk Moonlight --resume` |
| 观察流量、当前通道与通知 | `watch` 或 `watch Desk` |
| 启动已添加的虚拟网络 | `network ls`、`network up Home`、`network down Home` |
| 查 NAS 的虚拟 IP、换一个访问网段 | `network lookup Home 192.168.1.20`、`network alias Home next` |
| 看正式版更新说明并选择下载 | `update` 或 `update --check` |

## 找到正确的程序

| 安装方式 | 命令位置 |
| --- | --- |
| CLI 独立包 | 解压后的 `./awaconnect`，Windows 为 `.\awaconnect.exe` |
| Linux deb、pacman 安装 | `awaconnect`，图形界面用 `awaconnect-ui` |
| AppImage | `./AwaConnect-0.2.3-linux-x64.AppImage cli`，ARM64 选择对应文件 |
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

1. **电脑**运行 `awaconnect pair`。终端空间不足时，输入新文件路径保存 PNG，或调整窗口后回车显示原二维码。显式导出见下方示例。邀请有效 10 分钟。`--days` 决定配对成功后有效 1、7 或 30 天，默认 7 天。
2. **手机**打开「我的设备 → 独立配对」扫码，或在识别二维码页面选择图片。确认邀请来自自己的电脑，有公网 IPv6 路径时点「发送配对请求」。仅 IPv4 时优先生成应答并发回电脑，按[手动交换文件](personal.md#手动交换文件)核验并跳过第 3 步。同一可信 Wi-Fi 下也可点「尝试直接发送」继续第 3 步。已有中心身份时先切换到独立配对。
3. **电脑**的交互式 `pair` 自动等待。核对对方名称和 8 位十六进制配对码，一致才输入对端显示的码，`n` 拒绝，直接回车稍后处理。Ctrl+C 离开，`awaconnect pair-wait` 继续。使用 `--no-wait`、`--png`、`--out`、`--json` 或重定向时只生成邀请。此时可用 `pair-wait` 或 `ls` 核对，确认一致再运行 `awaconnect accept 你的配对码`。不一致用 `awaconnect cancel-pair`。
4. 再次执行 `awaconnect ls`，记下设备名。配对本身没有开放任何服务。假设手机名叫 `Phone`，下一步只给它共享。

```bash
# 可选。一次生成图片和原始文件，使用新的文件名
awaconnect pair --days 7 --png invite.png --out desk.awapair

# 完成核对和确认之后
awaconnect share moonlight --to Phone
awaconnect ls
```

手机收到「可用服务」后点「一键连接」。看到「本机入口」就绪，打开 Moonlight 手动添加 `127.0.0.1:47989`，按 Sunshine 的要求完成 PIN 配对。电脑必须已安装并运行 Sunshine。保持手机上的 AwaConnect 后台活动。手机返回桌面后断连可看[后台设置](personal.md#android-切到-moonlight-后连不上)。

访问端可用 `awaconnect scan invite.png` 预览。核对邀请方显示的完整指纹，根据提示选择以下一种方式。

- 双方有可达公网 IPv6，或处于同一可信局域网，可执行 `awaconnect scan invite.png --send`。交互时按提示输入完整指纹。要立即返回可附加 `--no-wait`。自动请求超时且仍处在未送达状态时，`awaconnect reply --png reply.png` 会确认是否在本机接受并导出应答。
- 纯 IPv4 跨网，优先执行 `awaconnect reply invite.png --png reply.png --out reply.awapair`，把任一应答文件私下交回。邀请方离开等待，执行 `awaconnect scan reply.png`，与访问端核对完整的**应答指纹**，再执行 `awaconnect pair-import --file reply.png --fingerprint "$reply_fp"`。脚本对邀请和应答都必须传入各自已核实的完整指纹。详细过程见[手动交换文件](personal.md#手动交换文件)。

配对后仍需可达路径。重新生成前用 `cancel-pair`，也可用 `pair --replace` 作废旧邀请。例子里的 `checked_fingerprint` 来自独立核对。脚本发送后，邀请方需要完成审批。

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

# 外地 Laptop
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
- 自定义 TCP 或 UDP 共享默认由接收端自动分配端口。要让两端优先使用相同端口，在 Desk 执行 `awaconnect share tcp://127.0.0.1:8123 --to Laptop --name HomeLab --same-port`。在 Laptop 执行 `awaconnect use Desk HomeLab`，优先监听 `127.0.0.1:8123`。端口不可用时系统自动另选端口，请以输出的实际地址为准。接收端指定的 `--port` 或已保存的固定端口优先。该选项不会开启局域网监听，也不改变应用预设。
- 高级命令 `publish` 也支持 `--same-port`。修改已有共享时，`permit` 可传 `--same-port true` 或 `--same-port false`，省略则保留原设置。请同时提供要保留的完整授权列表和有效期。旧版接收端可从共享列表连接，升级两端后才能使用同端口偏好。
- `use` 读取最新共享目录。相同授权且监听正常时复用本机入口，不指定 `--mode` 时沿用已保存的连接方式。对端恢复同一授权后，自动尝试恢复先前已启用的应用端口。手动停用仍需确认。脚本先检查 `mapping_paused`，只在确实需要恢复时传入 `--resume`。
- `use Desk Moonlight` 默认通过本机入口验证 Sunshine，`--no-check` 跳过。JSON 顶层 `ok` 表示映射是否成功，`data.reused`、`data.resumed` 区分复用与恢复，`data.check.ok` 表示应用检测结果，失败原因见 `data.check.error`。响应成功后可读 `data.check.data.elapsedMs`。检测失败不会删除入口。
- 在访问端用 `awaconnect status` 找到 `data.accesses` 中 Moonlight 本机入口的 `id`，执行 `awaconnect check-moonlight --id <入口ID>`。它使用同组的本机回环映射访问 47989 的 `/serverinfo`，成功时返回 `http` 和 `elapsedMs`。最近一次传输路径和协议可在 `data.attempts` 中查看。整个检查不保存主机信息，也不会发起配对或串流。
- 预设有 `ssh`、`rdp`、`moonlight`、`http`、`https`、`vnc`、`smb` 和 `minecraft`。自定义转发使用 `tcp://IP:端口` 或 `udp://IP:端口`。目标是共享端能访问的地址。使用 HTTPS 时保留正确的服务名和证书校验。SSH 初次使用时仍要核对主机密钥。
- `--for 30m`、`--for 2h` 或 `--for 7d` 让共享到期。也可以指定绝对时间 `--expires`，单位是 Unix 秒。省略表示无预设截止时间，仍受配对、证书及授权限制。
- 在中心模式，可另用 `--offline-days 1`、`7` 或 `30` 为选中的设备授权离线直连。仅在信任的设备间使用。已配置的共享可用 `offline --id "$id" --peer "$peer" --days 0` 撤销离线授权。中心不可达时设备可能要到截止时间才收到撤销。需要立即停止时，在共享端停用。
- `close` 关闭接收端入口，`unshare` 撤回发布端的整组共享。撤销经完整目录确认后另一端会释放监听。CLI 用户再次运行 `ls` 查看变化。收到共享提示不会静默开放监听。

## 监测流量与共享变更

```bash
awaconnect watch
awaconnect watch Desk
awaconnect watch Desk --count 6 --interval 2 --json
```

默认每秒一次，`--interval` 支持 1 到 60 秒。`--count` 包含首次采样。交互监测按回车退出，也可 Ctrl+C。一次最多保留最近 60 次有效速率采样，按窗口宽度展示，图形各自按峰值缩放，比较大小请看速率数字。未得到两次连续读数时显示横线。设备筛选不改变总量。监测读取本机状态，不创建新的应用连接。

`awaconnect ls Desk` 和菜单「连接设备」会显示「本次读取共享列表」的路径。有应用正在传输时，另列「业务连接」及条数。例如列表走 QUIC 直连，原有串流仍可走 HTTP/2 中继。判断串流走哪条路时看「业务连接」。同一台设备同时使用两种路径时，监测显示「直连和中继」，对应 `data.devices[].path` 的 `mixed`。要逐条核对可运行 `awaconnect status`。

JSON 每行一份快照，首次和计数回退时相应速率为空。所有速率均为字节每秒。`data.sampleMs` 为实际采样间隔，`data.totals` 和 `data.devices[].traffic` 中的 `received`、`sent` 是累计字节，`downBps` 和 `upBps` 是速率。`data.devices[]` 含路径、协议、地址族、`rttUs` 和业务连接数。没有可测的活动会话时部分字段为空。

`data.events` 中 `share` 表示共享新增、撤回或变化，`videoDrops` 表示本次采样内已观察到的同设备视频会话新增至少 12 个队列丢弃。它们是采样间的状态变化，短时间多次变更可能合并。对端共享变更后用 `awaconnect ls Desk` 核对实际列表。

## 一条授权共享多个网段

在网关打开 `awaconnect`，选「虚拟组网 → 共享内网 IP 或网段」，指定设备后选「从本机路由选择」。按回车勾选或取消，按 `1` 定位到「完成选择」，核对数量并回车。已有共享可选「编辑内网授权」。更改后接收端重新添加。详见[菜单图解](wiki/Command-line-zh-CN.md#一次共享多个网段)。

使用 `awaconnect lan-routes` 查看候选，`publish-mesh` 或 `publish-network` 用 `--routes 172.24.10.0/24,172.24.30.25/32` 一次传入。`update-lan --id` 只改一条授权，需传完整范围与策略。`--preserve-source` 保留客户端虚拟 IP，先准备回程，`--protocols 1,6,17,47` 指定协议，`--allow-inbound` 允许内网主动发起。接收端停用后可用 `network alias 名称 next --subnet 原网段`。详见[两端完整命令](wiki/Subnet-routing-zh-CN.md)。

## 按名称控制虚拟网卡

在已有网络上使用 `network plan Home` 查看计划，`network up Home` 核对并启动，`network down Home` 断开且保留配置。重名用唯一 ID 前缀。同一发布端同名多成员网络会展示其关联链路。脚本取 `network plan Home --json` 中的 `data.approval`，审阅同一结果中的计划、所有成员及路由，再执行 `network up Home --approve "$reviewed_digest" --json`。配置或进程变化后需要重新审阅。该摘要不能替代系统权限。Linux 出口使用者计划和启动时都需传同一个 `--exit-uid`。OpenWrt 使用[路由器管理员流程](network.md#openwrt-上一次启动和开机恢复)。

### 两端内网相同时怎样访问 NAS

在 Linux 或 OpenWrt 网关的「虚拟组网」里选「共享内网 IP 或网段」，选择已信任设备、输入地址和名称、设置期限并确认。单填 `192.168.1.20` 只授权这一台主机。输入 `192.168.1.0/24` 会授权整个网段。接收端通过「连接设备」添加共享，双方分别核对并启动网卡。

接收端可从「虚拟组网」选择已接入的网络，进入「查询虚拟 IP」或「更改访问网段」。单主机授权直接显示访问 IP，命令行可省略地址，例如 `awaconnect network lookup NAS`。切换网段前先断开该网卡，保存后重新核对并启动。

下面用 `Gateway` 表示已信任的 Linux 网关，`Servers` 表示网络名。网关要能访问目标，并已配置 [TUN、转发和防火墙](network.md#通过-linux-或-openwrt-访问家庭网段)。在网关上把 `laptop_id` 设为已核验的接收设备完整 ID。只访问 NAS 时，可把授权改成 `192.168.1.20/32`。

```sh
awaconnect publish-mesh --name Servers --allow "$laptop_id" --subnet 192.168.1.0/24
awaconnect network up Servers
```

在接收端执行以下命令。首次接入会在检测到地址重叠时自动选择虚拟网段。请将接收端升级至 v0.2.2 或更高版本。

```sh
awaconnect use Gateway Servers
awaconnect network ls
awaconnect network lookup Servers 192.168.1.20
awaconnect network plan Servers
awaconnect network up Servers
```

`lookup` 只在本机计算，不发送探测包。假如显示 `10.230.1.20`，在浏览器打开 `http://10.230.1.20:8080/` 即可访问家里的服务。本地的 `192.168.1.20:8080` 仍指向本地。请将示例端口换成目标应用的实际端口。加 `--json` 后读 `data.local`。`data.active` 仅说明网卡状态。

首次导入也可以直接指定 `awaconnect use Gateway Servers --alias 10.240.1.0/24`。以后如需修改，先 `awaconnect network down Servers`，从下表选一条，在本机重新核对计划，再执行 `awaconnect network up Servers`。已有的启动核准摘要需重新生成。

| 接收端命令 | 效果 |
| --- | --- |
| `awaconnect network alias Servers auto` | 未设置时分配，已设置且仍可用时保留 |
| `awaconnect network alias Servers next` | 跳过当前网段，自动选择另一个空闲网段 |
| `awaconnect network alias Servers 10.240.1.0/24` | 指定空闲私有网段。与原网段等长，单台主机需带 `/32` |
| `awaconnect network alias Servers off` | 原网段没有冲突时恢复原地址 |

同名条目用 `network ls` 显示的唯一 ID 前缀区分。`network plan Servers --json` 的 `data.plan.network.subnet` 是网关授权的原网段，`data.plan.alias` 是接收端可选的访问网段，附加链路分别见 `data.links`。`data.conflicts` 非空时先处理所列条目。只改接收端，其他成员继续使用自己的地址。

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

所有 `qr` 命令均可加 `--png 新文件名`。`scan` 支持 PNG、JPEG 和原始文本。`scan -` 支持从标准输入读取图片或二维码内容，例如 `wl-paste --type image/png | awaconnect scan -`。图片最大 8 MiB，单边不超过 8192 像素，总像素不超过 1280 万，建议只保留一个码。`--out` 将识别文本另存到私有文件。不要把真实二维码上传到在线解码器、工单或群聊。终端负责显示码和解码图片，实时摄像头扫描用手机。

## 连接策略与维护

```bash
awaconnect paths --transport auto --tcp true
awaconnect paths --transport quic
awaconnect paths --transport tcp --punch true
awaconnect paths --transport relay --carrier h2
awaconnect preferences --theme ocean --dark false --reduced true
awaconnect preferences --auto-update false
awaconnect update --check
awaconnect update
awaconnect update --out ./client-update.tar.gz
# 也可继续使用原有命令
awaconnect updates
awaconnect download --target linux-x64-cli.tar.gz --out ./client-update.tar.gz
# 如果使用 Arch Linux，也可按架构获取 pacman 包
awaconnect download --target linux-x64.pkg.tar.zst --out ./client-update.pkg.tar.zst
awaconnect diagnose
```

每行可单独使用。固定协议影响新连接。仅 TCP 时，独立配对两端都需允许 TCP。已有加密通道可同步当前监听端口，双方允许时可尝试同时打开。没有可用地址时在可信局域网开启 `paths --lan true`、配置辅助节点，或用 `pair --peer` 更新地址。强制 TCP 不会把应用流量改走 QUIC。详见[排障](wiki/Troubleshooting-zh-CN.md)。

`update --check` 仅查看 GitHub 正式版。`update` 在发现新版时提示下载，`--out` 显式保存到新文件，默认选择本平台 CLI 包，`--target` 可指定其他附件。主菜单和持续交互监测沿用自动检查开关及后台的每日检查限制。脚本和普通状态查询不会触发自动检查。`download` 检查文件长度和 GitHub 提供的 SHA-256，拒绝覆盖文件，不执行安装。另用[独立签名验证](release.md)确认发布者。

## 查看中心模式的 IPv4 打洞过程

在发起连接的一端设置自动重试。该设置也适用于支持协调的独立辅助节点。默认首次尝试后最多重试 2 次，取值为 0 到 4。设为 0 仍会进行首次直连。设置会保存，同一设备的界面和命令行共用它。将 `Desk` 换成目标设备名。

```bash
awaconnect paths --traversal-retries 2
awaconnect ls Desk
awaconnect nat --json
```

- `data.profile` 是当前 QUIC 主端口的近期观测。只有一个观察点时 `mapping` 为 `unknown`。同一中心两个 UDP 端口能检验更换目标端口时映射是否改变。 新版中心会优先使用独立的 `--stun-alt-port`。未设置时，符合条件的客户端可以复用已开启的 QUIC 中继端口获取第二个观察结果。
- `data.traversal` 保留最近一次探测，最长 10 分钟。换网、中心连接代次变化或撤销信任会使旧记录失效。`outgoing` 表示哪端发起，`path` 为 `quic`、`tcp` 或 `relay` 才表示这次会话已建立。复用已有通道时不会产生新记录。
- `rounds[0]` 记录主端口。双方和中心都支持多轮、允许 QUIC 且没有指定固定 UDP 端口时，按需追加至多两轮。通常第一轮最多用 8 个端口，第二轮最多 24 个，都包含主端口。至少一端的映射发生变化，或单观察点下两端的局域网端口明确且至少一端公网端口被改写时，兼容的 64 位设备可从 24 个开始。32 位设备继续使用小池。
- 如果中心确认两端更换目标端口时公网 IP 不变且端口都发生变化，兼容的 64 位非路由器客户端可在一轮内登记主端口和至多 40 个临时端口。`listening` 表示只等回包的旧端口。支持共用观察端口的低资源设备也可获得第二次观测，仍按小批次尝试。
- 本版在完整检查后仍无回应、下一轮候选齐全且资源充足时，可以增加只在本机使用的端口。`localSockets` 是本轮新增数，`localSent` 是其中已发的检查数，`localListening` 是上轮留下来等回包的数量。它们不扩大对端地址列表。将本机的 `--traversal-retries` 设为 0 可关闭这项扩展，两端设置各自生效。开销见[双端随机映射复测](verification/ipv4-resilient.md)。
- `sent` 和 `received` 只计连通性探测，`changed` 记录来源端口和候选不同的匹配包，`paired` 记录临时端口之间收到的匹配包。收到匹配包后仍须验证 QUIC 对端身份。
- 设备页的「连接」、简易命令 `awaconnect ls Desk` 和 `awaconnect discover --id <设备ID> --retry` 使用同一上限。自动模式下，首次连接和重连都优先尝试 QUIC 直连。完整探测后仍未连通才申请下一次协调，每次约多等 4 秒。成功、取消、授权失效或身份校验错误会停止重试。只有获准使用中继时才能回退。
- 直接访问已保存的本机回环入口、重新连接虚拟网络也可触发协调。对同一设备同时发起的自动 TCP、UDP 和组网连接可共用准备过程，各自申请实际访问授权。固定协议和局域网转发保持原策略。独立配对使用自己的协商机制。后台刷新不主动追加重试。
- `awaconnect status` 的 `data.sessions` 里，排除 `protocol=catalog` 后查看各业务的 `path` 与 `carrier`。例如 `relay` 和 `h2` 表示本端经 HTTP/2 中继。新读到的共享列表能走 QUIC 直连时，已在中继上的串流会保留原路径，结束串流并重连应用可重新选路。
- `retryIndex` 从 0 开始，`retryLimit` 为本次允许的额外次数，`retry` 表示本组是否为重试，`preparingApp` 表示由应用入口触发。在临时端口轮次里，`peersMs` 为从开启该轮到收到候选列表的毫秒数，空值表示尚未收到。`pairSent` 和 `paired` 分别统计临时端口配对探测的主动发送数和匹配接收数。`durationMs` 仅统计当前这一组打洞。
- 可以从 `strategy` 查看本轮调度。`rotation` 表示双方分批使用本轮登记的地址，短暂保留部分本机端口以便接收迟到的回复。`expanded-rotation` 表示中心实测两侧都更换了端口。`helper-rotation` 表示辅助节点确认两端都完成较小批次但没有收到匹配回包，随后协商了较大批次。`paced-anchors` 表示本机分批准备接收，`paced-fanout` 表示本机分批尝试对方已确认的地址。一个观察点时看到 `unknown` 和 `rotation` 同时出现是正常的。单观察点中心与辅助节点可参考端口保持情况，不能凭此确认 NAT 类型。
- 使用交叉配对策略时，首轮会在相同的探测次数内交替试两组已观测的端口组合。至少要有两组有效样本。`crossSent` 和 `crossReceived` 是上面配对计数中属于交叉配对的部分。对端证书和访问权限仍会单独校验。
- `cooldownMs` 是中心要求等待的毫秒数。若任一设备刚参加过其他协调，中心会给兼容的两端发送一次等待提示，最长 4 秒。随后在同一会话内重新申请首轮，无需消耗额外重试次数。等待期间主连接仍可成功，取消操作仍然生效。
- `pattern` 描述本轮中心实际看到的端口样本，可为 `preserved`、`sequential`、`irregular` 或 `insufficient`。不据此推测或遍历其他端口。`hit` 记录连接从哪条路径建立，包括 `reverse` 反向拨入、`round1` 或 `round2` 临时端口命中。 `file` 表示双向交换地址后的直连，`rebind` 表示更换本机端口后到达已知地址。`strategy` 只描述调度方式，一个观察点时 `mapping` 仍为 `unknown`。
- 需要跨地址对照时，可单独执行 `awaconnect nat --compare --json`。这会从同一 QUIC 套接字请求一次 [Cloudflare STUN](https://developers.cloudflare.com/realtime/turn/)，向它透露公网 IP 和 UDP 端口。候选最多使用 55 秒，结果最多显示 5 分钟，不写入自动探测配置。
- `awaconnect status --json` 的 `data.personal.mapping[0].firstHop` 为 `true` 时，网关只建立了首层 UDP 租约，上游还有 NAT。此时 `mappedUdp` 仍为 `false`，不会把网关的内网地址作为公网入口。

## 独立配对的 IPv4 寻址

两端分别执行所需的选项。默认不开启外部探测。已有自建服务时，切换到 Cloudflare 前需要明确移除它。

启用自动探测后，在两台设备上照常交换邀请和应答。生成应答后尽快交回，建议在 30 秒内完成。加速用的临时地址最多有效 90 秒，配对有效期不变。如果两端同时换了公网地址，各自在原有配对上执行 `awaconnect pair --peer Desk`，将设备名换成对方，互相导入新地址码。只有一端换网时可以先试 `awaconnect ls Desk`。

仅在双方希望同时尝试 TCP 时，分别执行 `awaconnect paths --transport auto --tcp true --punch true`。Linux、Android、macOS 和 OpenWrt 可通过自建辅助节点或自建自动探测服务交换实测 TCP 地址。后一种方式要求同一公网 IPv4 地址和端口能响应 TCP STUN。内置自动探测服务只用于 UDP。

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

支持协调的辅助节点会按需协商临时端口，默认最多额外尝试两组。设备和节点版本不同时，仍能使用双方都支持的寻址能力。纯文件交换没有在线协调端，已开启自动探测的设备会在确认后的短时间内使用同一份签名资料重试，额外预算最多两组。关闭自动探测后，自建 STUN 仍只按手动配置使用。

## 给独立 CLI 包补充本机 Web 控制台

如果只在终端使用，可以省略 Web 资源。需要浏览器管理时，用 `awaconnect update --target web.zip --out AwaConnect-0.2.3-web.zip` 获取独立资源包。先用 `update --check` 确认正式版仍是 0.2.3。后续版本请使用匹配的后台与资源，并替换文件名。按[发行说明](release.md)验签，解压，将其中包含 `index.html` 的 `wwwroot` 目录放在设备服务可执行文件旁，保持权限只允许受信用户修改。安排空闲时段重启后台后，执行以下命令。

```bash
awaconnect web-enable --port 18562
awaconnect web-code
```

本机浏览器打开 `http://127.0.0.1:18562/`，使用 `data.code` 登录。不要分享一次性登录码。结束后运行 `awaconnect web-disable`。高级用法可为前台 `run` 提供 `--web-root` 绝对路径。OpenWrt 请用[对应的 Web 附加包](wiki/OpenWrt-zh-CN.md)。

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
| 虚拟网卡与多节点 | `publish-network`、`publish-mesh`、`network`、`network-plan`、`adapter`、`network-down`，见[按平台操作](network.md) |
| 寻址与辅助节点 | `gateway`、`paths`、`helper-init`、`helper-card`、`helper-preview`、`helper` |
| 本机 Web 控制台 | `web-enable`、`web-code`、`web-lock`、`web-disable`，需安装 Web 静态资源 |
| 本机身份 | `switch-network`、`reset`，执行前[核对指纹和配置版本](personal.md#在本机切换网络) |

高级命令返回 JSON，快捷命令加 `--json` 即可。`request` 从标准输入读一条最多 64 KiB 的本地请求，使用同一套 IPC 权限和版本校验。只发送自己理解的请求。诊断示例可直接运行。

```bash
awaconnect ls --json
printf '%s\n' '{"op":"diagnose"}' | awaconnect request
```

完整状态和名片可能含地址、设备信息或临时代码。分享问题时优先用 `diagnose` 并检查内容。若要迁移主机或清空本机，先阅读[备份与恢复](recovery.md)。
