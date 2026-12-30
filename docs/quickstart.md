# 第一次连接

这里用一台 Linux 主机模拟笔记本 A、家中工作站 B 和中心。命令使用同一个 Bash 终端。先在不暴露业务端口的环境里跑通，再把对应角色装到自己的设备上。

**首次使用或从原有设备迁入，推荐先看[个人模式](personal.md)。** 在设备账号下确认各台设备后，可以直接选择共享应用。 串流、远程桌面、按 IP 互访和通过 OpenWrt 访问 NAS 的图文步骤见[连接方式与组网](network.md)。升级时请同时更新中心与通信双方，重启旧后台。

下文采用命令行 `init` 创建 SQLite 实例。如需从浏览器选择数据库和设置超级管理员，先参照[首次安装](center-admin.md#首次安装)直接运行 `./awaconnect-server`，跳过下文的 `init`。默认打开本机管理端口 7450。下文命令行创建的实例可在另一个终端对同一目录运行 `admin-code`，取得一次性登录码。详见[中心管理后台](center-admin.md)。客户端自己的 Web 控制台仍负责本机的共享和映射。

## 最快验证

在仓库根目录，以普通用户执行。不要用 `sudo`，演示需要无特权用户命名空间、`ip`、`unshare` 和 .NET 11 SDK（运行演示脚本需要，发布的客户端和中心可独立运行）。

```bash
./scripts/demo.sh --check
./scripts/demo.sh
```

`--check` 会验证第三台设备即使已配对并拿到共享码，缺少授权时也到不了目标。图形演示需要本地图形会话，打开后有两条真实 TCP 连接和临时回显服务。仅演示模式会随窗口退出而清理后台进程。它在独立网络中运行，浏览器不能从演示网络外直接打开其本机控制台。

如果只有源码，先阅读[从源码构建](build.md)。已有经过核验的两个 Linux 包时，可以在**新的源码目录**放入这些文件。示例以 x64 为例，`PACKAGES` 指向可信包目录。中心包去掉外层目录，便携包直接解压，保留根目录下的 `AwaConnect` 和 `agent/`。

```bash
rid=linux-x64
dest="artifacts/$rid"
test ! -e "$dest" && mkdir -p "$dest" || exit 1
tar -xzf "$PACKAGES/AwaConnect-0.2.2-$rid-server.tar.gz" --strip-components=1 -C "$dest" --wildcards '*/server/*'
tar -xzf "$PACKAGES/AwaConnect-0.2.2-$rid.tar.gz" -C "$dest"
```

## 在两台真实设备上使用

**个人自用推荐[个人模式](personal.md)**。从中心「我的设备」添加电脑或手机，登录设备账号、[用管理手机扫码确认](wiki/Personal-mode-zh-CN.md)，在家中电脑选择要共享的应用即可。已经登记的设备可以保留身份和映射迁入。以下是按设备逐个核验的高级方式，适用于原有配置及临时来宾。

先按[部署指南](deployment.md)启动中心。把 `--endpoint` 设为两台设备都能访问的 HTTPS 地址。中心主机上的 `127.0.0.1` 只能供同一网络命名空间中的设备连接。不要把根证书导入系统全局信任库。

1. 在中心主机本地运行 `info`。保存输出中的完整实例指纹。每台设备各执行一次 `invite --out 新文件`，通过受保护的渠道单独传递。一次性邀请默认 10 分钟到期。避免录屏、公共剪贴板、网盘同步和原文日志。
2. 打开 A 和 B 上的客户端。点击「导入邀请」并选择邀请文件，或粘贴完整 JSON。确认显示的地址和每一组指纹都与独立渠道获得的值相同，再提交。可在此时给设备命名。原生界面会在需要时启动独立 Agent。
3. 在客户端「本机身份」查看**设备公钥指纹**。管理员逐台核对中心 `devices` 输出中的完整 `id`，再执行 `approve --id 完整指纹`。误申请用 `deny`。不要按同名设备猜测身份。
4. A 和 B 分别进入「我的设备」，点击对端，比较对端本机显示的完整指纹，确认信任。双方都要操作。
5. 在 B 的「服务映射」中选择「添加映射 → 共享本机服务」。选 TCP，填写固定目标，例如 B 上已开启认证的 SSH `127.0.0.1:22`。只勾选 A，需要时设置时限。空允许列表保持私有。
6. 在 A 的「我的设备」点击 B，选择「连接此设备 → 连接选项」。也可以选择「添加映射 → 访问其他设备」，导入 B 生成的共享码。核对来源与协议，填入空闲端口，例如 `127.0.0.1:24022`。默认「直连优先」。用自己的业务客户端连接，例如 `ssh -p 24022 用户名@127.0.0.1`。首次连接还要核验 SSH 主机密钥。
7. 打开「当前连接」查看实际路径、建立用时、字节计数及许可剩余时间。再到 B 停用对应映射，确认旧连接关闭，重连失败。业务客户端确定行为符合预期后再恢复授权。

此处的单端口共享码只描述来源、公钥、协议、映射 ID、版本和名称，不含真实目标或业务凭据。网络共享码另含双方虚拟 IP 和获准网段。它可能暴露关联信息，建议私下传递。调整允许列表或期限会增加版本并关闭该映射的全部旧连接。重新导出，在 A 的「编辑本地访问」中更新共享码即可保留端口。换目标或协议请新建映射，核对权限后停用旧项。

## 手工跑通命令行

以下操作使用临时目录和回环地址。请在同一台主机上的专用 Bash 子终端中按序运行，准备 `jq`、`curl` 和仓库指定的 .NET 11 SDK。示例需要空闲的 17443、18081、28081 端口。不要将演示使用的端口暴露给网络。在多用户主机上，其他进程也可能访问回环端口。

<!-- begin-verified-tour -->

### 启动三个进程

```bash
set -euo pipefail
umask 077
scripts/lab --list >/dev/null
case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) exit 1 ;;
esac
server="$PWD/artifacts/$rid/server/awaconnect-server"
agent="$PWD/artifacts/$rid/agent/awaconnect"
demo=$(mktemp -d /tmp/awaconnect-tour.XXXXXXXX)
jobs_to_stop=()
finish_awaconnect_tour() {
  for job in "${jobs_to_stop[@]}"; do kill "$job" 2>/dev/null || true; done
  for job in "${jobs_to_stop[@]}"; do wait "$job" 2>/dev/null || true; done
  rm -rf -- "$demo"
}
trap finish_awaconnect_tour EXIT
tour_center() { "$server" "$@" --data "$demo/center"; }
tour_a() { "$agent" --data "$demo/a" "$@"; }
tour_b() { "$agent" --data "$demo/b" "$@"; }
tour_center init --endpoint https://127.0.0.1:17443
"$server" serve --data "$demo/center" &
jobs_to_stop+=("$!")
tour_a init --name Laptop
tour_b init --name Home
"$agent" --data "$demo/a" run &
jobs_to_stop+=("$!")
"$agent" --data "$demo/b" run &
jobs_to_stop+=("$!")
for try in {1..80}; do
  if tour_a status >/dev/null 2>&1 && tour_b status >/dev/null 2>&1 && tour_center health >/dev/null 2>&1; then break; fi
  sleep .1
done
tour_center health
```

### 登记与互认

这里的三个进程归同一个临时环境管理。实际分机部署时，务必通过独立可信渠道核验指纹。不要只用邀请中自带的值决定信任。

```bash
fp=$(tour_center info | jq -er .fingerprint)
id_a=$(tour_a status | jq -er .data.id)
id_b=$(tour_b status | jq -er .data.id)
tour_center invite --out "$demo/a.invite"
tour_center invite --out "$demo/b.invite"
tour_a inspect --file "$demo/a.invite" | jq -e --arg key "$fp" '.data.instance == $key'
tour_b inspect --file "$demo/b.invite" | jq -e --arg key "$fp" '.data.instance == $key'
tour_a join --file "$demo/a.invite" --fingerprint "$fp"
tour_b join --file "$demo/b.invite" --fingerprint "$fp"
tour_center devices
tour_center approve --id "$id_a"
tour_center approve --id "$id_b"
tour_a reconnect
tour_b reconnect
for try in {1..80}; do
  if tour_a status | jq -e '.data.devices | any(.online)' >/dev/null &&
     tour_b status | jq -e '.data.devices | any(.online)' >/dev/null; then break; fi
  sleep .1
done
tour_a trust --id "$id_b"
tour_b trust --id "$id_a"
```

### 只共享一个临时页面

示例中的 HTTP 服务仅监听本机回环地址，只返回固定的一行测试内容。它不会读取任何目录。

```bash
scripts/lab demo_http --port 18081 &
web_pid=$!
jobs_to_stop+=("$web_pid")
ready=0
for try in {1..80}; do
  kill -0 "$web_pid"
  if curl --silent --fail --max-time 1 --noproxy '*' http://127.0.0.1:18081/ | grep -qx 'AwaConnect OK'; then
    ready=1
    break
  fi
  sleep .1
done
test "$ready" = 1
svc=$(tour_b publish --name Sample --protocol tcp --target 127.0.0.1:18081 --allow "$id_a")
svc_id=$(jq -er .data.id <<<"$svc")
share=$(jq -er .data.code <<<"$svc")
access=$(tour_a attach --code "$share" --listen 127.0.0.1:28081 --mode auto)
access_id=$(jq -er .data.id <<<"$access")
curl --fail --noproxy '*' --max-time 12 http://127.0.0.1:28081/
tour_a status | jq '.data | {phase,totals}'
tour_a edit --id "$access_id" --mode relay
curl --fail --noproxy '*' --max-time 12 http://127.0.0.1:28081/
tour_b disable --id "$svc_id"
if curl --silent --fail --noproxy '*' --max-time 6 http://127.0.0.1:28081/; then exit 1; fi
tour_center revoke --id "$id_a"
tour_center devices
```

两次访问都应返回 `AwaConnect OK`，停用后第三次访问应失败。退出这个专用 Bash 子终端会清理临时目录和进程。共享码作为 CLI 参数可能出现在本机进程表中，共享码本身不授予访问权。一次性邀请只通过 `--file` 读取。

<!-- end-verified-tour -->

## 常用操作

| 目的 | 在对应设备运行 |
| --- | --- |
| 检查本机原始状态 | `awaconnect status`，包含标识与地址，勿公开 |
| 获取脱敏摘要 | `awaconnect diagnose`，先预览再分享 |
| 只断一个流 | `awaconnect disconnect --id 会话ID` |
| 查看、停用、恢复或删除映射 | `status` 查找对应本机 ID。再运行 `disable`、`enable` 或 `remove` 并指定 `--id` |
| 调整 B 的授权 | `awaconnect permit --id 服务ID --allow 设备ID,设备ID --expires Unix秒`，再用 `export --id 服务ID`。不传 `--allow` 会清空名单，不传期限则设为不限期 |
| 更换 A 的共享码 | `awaconnect edit --id 本地映射ID --code 共享码`，编辑会断开该项现有连接 |
| 关闭某个对端的本地信任 | `awaconnect untrust --id 对端完整指纹`。将它从本机服务的允许列表移除并停用来自它的映射 |
| 停止本机后台 | `awaconnect stop`。由系统托管的实例请使用相应服务管理器 |
| 强制重新同步 | `awaconnect reconnect`。不会自动重放业务内容 |

UDP 将两端映射的协议设为 `udp`，按来源建立关联。单条 UDP 应用载荷上限 16,384 字节，超限丢弃并计数。中继承载在可靠连接上，弱网时可能排队。实时业务应先在自己的链路测试。仅中继可避免与对端交换直连候选。仅直连失败时不会切到中继。

在「诊断日志 → UDP 详情」查看**本机**自服务启动以来的丢弃数。可在两端各看一次，先记下计数，再复现一次超时并比较变化。

| 计数 | 下一步 |
| --- | --- |
| 超过报文上限 | 检查请求和回复的大小。单条应用载荷须在 16,384 字节以内，超限时整条丢弃 |
| 队列或来源已满 | 检查同一映射的来源数和突发流量，降低并发或发送频率 |
| 等待发送超时 | 暂停同一路径的大文件传输，比较报文延迟和计数 |
| 会话已失效 | 检查会话、对端和授权状态，确认应用是否仍在使用已经关闭的关联 |

CLI 的 `status` 和脱敏诊断的 `udpDrops` 按上表顺序对应 `oversized`、`capacity`、`expired`、`closed` 四个字段。总数只覆盖本机服务主动丢弃的报文，不包含操作系统缓冲区或链路丢包。QUIC 判丢包数是整条传输路径的估计值。一个传输包可以携带多条应用消息。

## 可选本机 Web 控制台

安装了 Web 资源的客户端可在「偏好设置」中开启。也可在相同用户和相同 `--data` 下执行。

```bash
awaconnect web-enable --port 0
awaconnect web-code
```

浏览器只打开返回的 `http://127.0.0.1:端口`。使用 90 秒内有效的一次性登录码。不要把码放入 URL 或保存到日志。会话只在内存中持续至多 15 分钟。刷新页面后重新登录。`web-lock` 立即作废会话和未兑换的登录码，`web-disable` 关闭控制台并保留业务连接。按需开启的控制台随 Agent 退出而关闭。用 `run --web 端口` 启动的服务会在下次同参数启动时再次开启。

## 同时在多个地方编辑

桌面端、Android 和 Web 会在打开编辑表单时记住本机配置版本。其他操作已改变权限、信任或映射时，旧表单无法覆盖新配置。见到「本次未保存」请重新打开并核对。服务重启也会使旧表单失效。取消信任、停用和断开连接不必等待。

脚本可读取 `status` 的 `data.configTag`，在 `trust`、`publish`、`permit`、`attach`、`edit` 或 `enable` 后加 `--if-match "$tag"`。不匹配时返回 `config_changed`，文件和当前连接保持不变。不要自动读取新版本后原样重试。省略参数表示按命令直接操作。这个版本只用于检测本机编辑冲突，与共享码里的映射版本彼此独立。

## 排查顺序

1. `status` 失败先核对服务进程、当前用户与 `--data`。只有一个服务可持有同一目录。不要把权限放宽到所有用户。
2. `pending` 在中心本机确认审批。`revoked` 先核对设备状态和证书有效期。`center_tls` 核对域名、时钟与实例，不要关闭证书校验。
3. 确认双方在线并双向信任。核对 B 上的目标、协议、到期时间和允许列表，再核对 A 上的版本与端口。
4. 从 B 本机检查目标应用。目标拒绝与路径不通会显示不同事件。看到「监听中」只能说明本机端口可接入。UDP 是否收到响应须由应用确认。
5. 观察「当前连接」与「诊断日志」。直连不可用时检查 UDP 条件与中继配置。断网恢复后重新连接业务应用，旧连接可能已经中断。

在「服务映射」选择本地访问项，点「访问诊断」。上半部分显示**当前**本机监听、中心连接、对端在线和本机核验状态。下半部分按顺序展示**最近一次**访问获得许可、建立加密通道、连接目标和收到首次返回的累计耗时。打开页面不会额外连接目标。TCP 能连到端口并不能证明应用可用。UDP 直到有数据报返回才算验证了返回路径。

Agent 只在内存里给每个监听保留一次记录。停止监听或重启后记录清空。本机 `status` 的 `attempts` 可供脚本读取，脱敏诊断不包含这些记录。

![本地访问诊断。示例中对端已核验，时间线显示许可、通道、目标与首个响应各阶段的实际累计耗时。](media/inspection.png)
