# 在终端配对、串流和组网

[English](Command-line.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

家里的电脑只装 CLI，手机用 Android 图形界面，也能互相连接。以下用 `Alpha` 表示家中电脑，`Bravo` 表示访问端。截图来自 v0.2.1 的两台临时测试设备，请替换设备名、配对码和指纹。

## ① 打开菜单或直接敲命令

[下载](https://mysteriousmy.github.io/AwaConnect/downloads-zh-CN.html)对应系统的 **CLI 独立包**，解压到固定目录。Linux、macOS 在该目录运行 `./awaconnect`，Windows PowerShell 运行 `.\awaconnect.exe`。桌面包可用 `agent` 目录中的同名程序，macOS 在 `AwaConnect.app/Contents/Helpers/`。下面假定已加入 PATH。[OpenWrt](OpenWrt-zh-CN.md) 用 `awactl`，服务交给 procd 管理。

```bash
awaconnect start --name Alpha
awaconnect
```

![① 在交互菜单里用方向键选中「配对与账号」，按回车进入](images/cli-menu.png)

首次启动可以直接打开菜单，按提示启动后台。`--name` 只在首次初始化时命名。按上下键选择，回车确认，Esc 或 `q` 返回。退出主菜单或关闭桌面窗口后，后台继续运行。`awaconnect stop` 会中断连接。要混用界面和 CLI，请使用同一个系统账号和数据目录。

- **已有中心账号**可直接跳到下方「用管理手机批准电脑」。
- **独立配对**按菜单的「配对与账号 → 生成邀请二维码」操作，或退出菜单执行 `awaconnect pair`。② 和 ③ 是两种可选路径，完成任意一种即可。

## ② 扫码后直接发送请求

邀请 10 分钟内有效，配对成功后默认保留 7 天。需要更改期限可用 `pair --days 1` 或 `pair --days 30`。窗口放不下整张码时，输入未占用的 PNG 文件路径，或放大窗口后回车。Windows 7 或字体显示不完整的终端建议保存 PNG，用看图软件打开后再扫码。下面两条命令会导出二维码和文件，并继续等待请求。

```bash
awaconnect pair --png invite.png --out invite.awapair
awaconnect pair-wait
```

手机打开[独立配对扫码页](First-connection-zh-CN.md)，对准终端或从相册选择邀请。双方有可达的公网 IPv6 时点「发送配对请求」。同一可信 Wi-Fi 下也可以点「尝试直接发送」。另一端也用 CLI 时，先用 `awaconnect scan invite.png` 预览，再运行 `awaconnect scan invite.png --send`，按提示输入从邀请端独立核对的完整指纹。

![② 收到 Bravo 请求后，对照双方各四位一组的配对码](images/cli-pair.png)

`pair` 在交互终端会自动等待。电脑上确认是自己的设备，核对两端的 **8 位十六进制配对码**，完全一致才输入手机显示的码并回车。`n` 拒绝，直接回车稍后处理。按 Ctrl+C 离开等待后，可在邀请有效期内执行 `awaconnect pair-wait` 继续。脚本可用 `pair --no-wait`、`ls` 和 `accept` 分步处理。

## ③ 只有 IPv4 时回传应答

跨网且缺少共同的公网 IPv6 时，优先回传。手机按[文件配对步骤](../personal.md#手动交换文件)生成应答，私下交给 Alpha。若 Bravo 也是电脑，在 Bravo 上先检查邀请，核对来自 Alpha 的完整邀请指纹，再生成应答。

```bash
awaconnect scan invite.png
awaconnect reply invite.png --png reply.png
```

![③ Bravo 根据 IPv4 提示生成应答。图中的 $fp 代表已独立核对的完整邀请指纹](images/cli-reply.png)

交互终端按提示输入完整指纹。脚本必须像图中那样传入 `--fingerprint "$fp"`。要同时保存原始文件可加 `--out reply.awapair`。如果直接发送已经超时且请求仍保留，运行 `awaconnect reply --png reply.png`，先确认接受的确实是刚才的邀请。

**回到 Alpha**，按 Ctrl+C 退出等待，将收到的应答存为 `reply.png`，预览后通过另一条可信渠道与 Bravo 核对**应答指纹**。例如在 Bash 里分步执行，输入对方显示的完整 64 位应答指纹。

```bash
awaconnect scan reply.png
read -r reply_fp
awaconnect pair-import --file reply.png --fingerprint "$reply_fp"
awaconnect ls
```

也能换用 `reply.awapair`，或者在菜单中选「配对与账号 → 导入二维码或文件」。邀请和应答有不同的指纹。完成后删除交换文件。配对只建立信任，仍需要网络可达和应用授权。重新生成邀请会作废旧应答。

## ④ 只给 Bravo 开放 Moonlight

在 Alpha 上确认 Sunshine 已运行。查看设备名，再给 Bravo 开放两小时。

```bash
awaconnect ls
awaconnect share moonlight --to Bravo --for 2h
```

手机点共享弹窗的「一键连接」，在 **手机上的** Moonlight 手动添加 `127.0.0.1`，随后按[串流教程](Remote-access-zh-CN.md)完成 Sunshine 配对。若访问端是电脑，在 Bravo 上运行以下命令。

```bash
awaconnect ls Alpha
awaconnect use Alpha Moonlight
```

![④ 先看 7 个本机监听地址，再看底部的 HTTP 200 检查结果。隔离演示使用测试响应](images/cli-moonlight.png)

- **Ready / Reused** 表示入口已就绪或已复用。**Sunshine HTTP 200** 表示通过本机 47989 访问对端 `/serverinfo` 获得成功响应。实际画面、音频和输入仍需在 Moonlight 中确认。检测失败时入口会保留。
- **重复连接**可再次执行 `use`。对方停用再恢复同一授权后，原来启用的应用入口可以自动恢复。自己手动暂停过的入口需要确认，或显式执行 `awaconnect use Alpha Moonlight --resume`。重新创建或变更的授权要重新检查。
- **结束共享**在 Alpha 上执行 `awaconnect unshare Moonlight`。若只想移除本机入口，在 Bravo 上执行 `awaconnect close Moonlight`。

## ⑤ 查看哪台设备正在传输

```bash
awaconnect watch
awaconnect watch Alpha
awaconnect watch Alpha --interval 2 --count 6 --json
```

![⑤ 上方是设备服务总流量，中间是共享变更提示，下方是 Alpha 的路径、往返时间和上下行速率](images/cli-watch.png)

每次选一行。交互监测按回车返回。单设备筛选只影响设备列表，上方仍是本机总量。首次采样建立基线，下一次才有速率。黄色提示出现时可按提示执行 `awaconnect ls Alpha`。串流队列丢弃计数反映本地排队，不能单独用来推断公网丢包率。图中的延迟和流量来自本地隔离演示。

第三行每两秒输出一条 JSON，共六条，含首帧。速率字段 `data.totals.downBps` 和 `data.devices[].traffic.upBps` 的单位是字节每秒，变更见 `data.events`。

## ⑥ 启动已添加的虚拟网络

**只用应用映射可跳过**。先按[高级组网](Advanced-mode-zh-CN.md)共享网络并在访问端添加。也可在访问端执行 `awaconnect use Alpha Home`。两端分别查看自己的配置，核对每条连接、网段和 MTU，再同意系统提权。

```bash
awaconnect network ls
awaconnect network plan Home
awaconnect network up Home
awaconnect network ls
```

![⑥ 检查网卡和对端后输入 y，看到 Adapter ready，再用 network ls 确认运行状态](images/cli-network.png)

运行后用对端的虚拟 IP 测试。停用时执行 `awaconnect network down Home`，保留配置。重名用唯一 ID 前缀。OpenWrt 启动网卡沿用[路由器的管理员核准流程](../network.md#openwrt-上一次启动和开机恢复)。

### 本地和远端网段重叠

网关 `Gateway` 已共享家庭内网 `Servers` 时，在接收设备运行下列命令。第一次添加会自动避开检测到的重叠网段。接收端需要 v0.2.2 或更高版本。

```sh
awaconnect use Gateway Servers
awaconnect network lookup Servers 192.168.1.20
awaconnect network plan Servers
awaconnect network up Servers
```

例如 `lookup` 显示 `10.230.1.20` 时，用它访问家里的设备。`192.168.1.20` 仍可访问公司设备。换算在本机完成，不检查连通性。要固定地址，先停止该网络，执行 `awaconnect network alias Servers 10.240.1.0/24`，然后重新检查并启动。末项也可以用 `auto` 自动选择、`next` 换一段、`off` 在无冲突时还原。详见[命令示例](../cli.md)和[地址换算图解](Advanced-mode-zh-CN.md)。

## 用管理手机批准电脑

在新电脑运行 `awaconnect auth login.png`，核对中心身份，输入 `yes` 和设备账号密码。首台设备由管理员在中心批准并设为管理设备。后续电脑提交登录申请后执行 `awaconnect qr approval --png request.png`，由[管理手机扫码](Personal-mode-zh-CN.md)核对后批准。也可在管理电脑运行 `awaconnect approve Bravo`，输入申请端的 8 位十进制确认码。审批后仍需单独共享应用。

## 更新与排错

- `awaconnect update --check` 查看正式版变化，`awaconnect update` 有新版时可确认下载。替换前按[更新指南](Updates-zh-CN.md)独立验签。
- `active_invite` 表示已有邀请。用 `pair-wait` 继续，或用 `cancel-pair` 主动取消。`no_candidates` 时先执行 `awaconnect diagnose` 检查地址，试用同一可信局域网。
- 使用中心或支持协调的辅助节点时，`awaconnect paths --traversal-retries 2` 设置额外协调次数，可选 0 到 4 次。`awaconnect nat --json` 可查看[探测结果](../cli.md#查看中心模式的-ipv4-打洞过程)。
- `awaconnect -h` 看快捷操作，`awaconnect --help` 看全部命令。更多示例见[脚本和高级命令](../cli.md)与[开机服务、登录自启和防火墙](System-service-zh-CN.md)。

---

[返回目录](Home-zh-CN.md) · [下一篇](OpenWrt-zh-CN.md)
