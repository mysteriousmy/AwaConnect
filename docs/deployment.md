# 在自己的 Linux 主机部署中心

个人使用优先阅读 [Docker 一键安装与全部环境变量](wiki/Docker-zh-CN.md)或 [Windows 和 Linux 原生向导](wiki/Self-hosting-zh-CN.md)。下文适合手动管理专用账号、systemd 和持久化路径。

中心管理一个所有者的设备。选择**原生 systemd**或**单机 Compose**中的一种。两种方式使用同一套文件格式和管理命令。禁止把同一份状态挂给两个中心同时运行。

示例面向已经核验的 `linux-x64-server.tar.gz` 或 `linux-arm64-server.tar.gz` 包。请从解包后的顶层目录执行。请先核对下载来源，公开发行流程见[版本校验](release.md)。Debian 13 x64 在隔离 KVM 中实际验证过，其他平台见[安装矩阵](platforms.md)。

## 永久防火墙规则

中心服务启动设备监听后先核对本机防火墙。交互运行时可直接确认，作为系统服务运行时请在中心主机执行 `awaconnect-server firewall status --data /实际数据目录`，确认范围后再执行 `awaconnect-server firewall allow --data /实际数据目录`。默认限私网。公网接入请先给 `status` 加 `--public`，决定开放后再给 `allow` 加同一参数。确认后规则会保留到主动执行 `awaconnect-server firewall remove --data /实际数据目录`。更改监听后重新核对，再批准替换。管理口 7450 不在设备端口清单中。容器端口发布、云安全组、反向代理请分别处理，详见[操作说明](wiki/System-service-zh-CN.md)。

## 选择初始化方式

在解压后的顶层目录运行 `./server/awaconnect-server`，打开 [127.0.0.1:7450](http://127.0.0.1:7450/)。当前工作目录下的 `./data` 会保存实例。要自定义可追加 `--data /path/to/data --admin-port 8450`。如果在远程主机部署，请[使用 SSH 转发](center-admin.md#在远程服务器上使用)。

本页的 `init` 命令适合直接创建 SQLite 中心。若要设置站点标题、选择 SQLite、MySQL、MariaDB 或 PostgreSQL 并创建超级管理员，准备好私有目录和程序后，**跳过 `init`**，按[管理后台](center-admin.md)中的 systemd 或 Compose 步骤启用安装向导。向导完成后再核对 `info` 和 `health`。连接外部库时仍须保留私有目录中的身份文件、证书与连接设置。

## 地址和边界

| 配置 | 默认值 | 操作含义 |
| --- | --- | --- |
| `--endpoint` | `https://127.0.0.1:7443` | 写入邀请并作为 HTTPS 证书名称的地址。真实设备请用可达的固定域名或 IP，支持 `https://[IPv6]:端口` |
| `--listen` | `127.0.0.1` | 本机绑定 IP。指定 `0.0.0.0` 或 `::` 前先确认入站防火墙、暴露范围与端口占用 |
| TCP 端口 | 与 `endpoint` 相同 | TLS 1.3，登记、控制、设备续期和自有中继共用此入口。不要在前面终止 TLS，也不要暴露 Docker 管理端口 |
| `--stun-port` | 与 TCP 同号 | 可选 UDP 地址探测，`0` 关闭。复用设备的 QUIC 套接字向自有中心探测。仅能访问 TCP 时仍可使用 HTTP/2 等中继 |
| `--quic-port` | UDP 7444 | 新版内置 Quinn 的中心新建实例且允许中继时启用。`init` 写入设置。`serve` 指定此参数或环境变量 `AWA_QUIC_PORT` 会覆盖保存值并锁定后台设置，`0` 关闭。应与显式配置的主、备用 STUN 端口区分，云安全组、主机和容器都需要放行 |
| `--stun-alt-port` | 0 | `serve` 的可选专用观察端口，也可用 `AWA_STUN_ALT_PORT`。主 STUN 须开启。指定时需使用与主 STUN、QUIC 中继不同的 UDP 端口并单独放行。留空或 0 时，兼容客户端可复用已启用的 QUIC 中继端口 |
| `--lease-seconds` | 120 秒 | 5 至 300 秒，控制在线短许可。默认失联后只使用剩余时长。按共享选择的[离线预授权](personal.md#中心停机时保持连接)另计 |
| `--no-relay` | 未设置 | 初始化时可禁用中继。若 QUIC 与可选的 TCP 直连均不可达，就无法使用本中心转发 |

管理域名和设备地址可以不同。新设备在「个人登录」里使用可受信的 HTTPS 管理网址时会先读取公开的 `GET /api/connect`，实际登录、设备控制和中继走设备地址。若通过反向代理提供网址，请关闭该接口缓存和重定向，检查返回名片中的设备地址，不要把设备端口交给会解密 TLS 的边缘代理。管理入口仅限内网也可以，直接从已登录后台下载中心名片交给新设备。后台初始化、管理登录和设备加入分别使用独立凭据，详见[中心管理](center-admin.md)。

管理可选用本机 CLI 或[内置管理后台](center-admin.md)。直接运行或使用 systemd 时默认监听 `127.0.0.1:7450`。已初始化的中心可加 `--admin-port 0` 关闭后台。容器的默认命令已显式关闭后台，可附加 `admin.yaml` 启用私有套接字。设备入口的 `/healthz` 有效时返回 HTTP 204，未就绪时返回 503。部署在 NAT 后时需要确保两端可达，入口地址及监听端口设置一致。建议用稳定的域名，DNS 变更无需更新所有客户端。域名证书由实例自己的信任根签发。

示例保持入口只在中心本机可用。跨设备部署请在**初始化前**替换下方地址，例如 `https://home.example:7443` 和指定网卡上的实际 IP。`.example` 仅为文档示例。先核对时间同步，中心和设备过大的时钟偏差会使证书或授权检查失败。

## 路径一 · systemd

中心为静态链接的 .NET 11 NativeAOT 单文件，包含 musl、OpenSSL、SQLite 和网页。运行时无需安装 .NET、Node.js、glibc、ICU 或共享库。选择匹配 CPU 的版本，使用允许 [statx](https://www.man7.org/linux/man-pages/man2/statx.2.html) 系统调用的现代 Linux、正常的系统时钟和可写私有状态目录。加密备份与解密恢复另需 `age`。静态库的安全修复需通过更新中心二进制获得。不要把服务放在可由服务账户或普通用户替换的路径中。

以下仅用于新安装。若已有同名账户、目录、服务或链接，停止并按升级流程处理。`/opt/awaconnect` 可以同时容纳客户端。

```bash
set -euo pipefail
umask 077
if [[ -e /opt/awaconnect/server || -L /opt/awaconnect/server ]]; then exit 1; fi
if [[ -e /var/lib/awaconnect || -L /var/lib/awaconnect ]]; then exit 1; fi
sudo useradd --system --user-group --no-create-home --home-dir /var/lib/awaconnect \
    --shell /usr/sbin/nologin awaconnect
sudo install -d -o awaconnect -g awaconnect -m 0700 /var/lib/awaconnect
release=/opt/awaconnect/versions/0.2.0
sudo install -d -o root -g root -m 0755 /opt/awaconnect /opt/awaconnect/versions "$release"
test ! -e "$release/server"
sudo install -d -o root -g root -m 0755 "$release/server"
sudo install -o root -g root -m 0755 server/awaconnect-server "$release/server/"
sudo ln -s "$release/server" /opt/awaconnect/server
sudo install -m 0644 awaconnect-server.service /etc/systemd/system/
sudo systemd-analyze verify /etc/systemd/system/awaconnect-server.service
sudo systemctl daemon-reload
```

管理命令必须以**数据目录的实际所有者**运行。以下定义的 Bash 函数可复用于后续管理命令。`init` 只运行一次。

```bash
awacenter_native() {
    sudo -n -u awaconnect /opt/awaconnect/server/awaconnect-server "$@" --data /var/lib/awaconnect
}
awacenter_native init --endpoint https://127.0.0.1:7443 --listen 127.0.0.1
awacenter_native info
sudo systemctl enable --now awaconnect-server
sudo systemctl status awaconnect-server --no-pager
for attempt in {1..20}; do
    if awacenter_native health >/dev/null 2>&1; then break; fi
    sleep 0.5
done
awacenter_native health
```

`systemctl` 报告进程已启动到监听就绪有短暂间隔。示例会等待健康检查通过。持续失败时检查 `journalctl -u awaconnect-server -n 40 --no-pager`、端口、证书时间、私有目录和磁盘权限。缺状态时不自动生成新实例。`sudo -n` 需要已有的 sudo 会话，必要时先用 `sudo -v` 让管理员完成验证。

## 路径二 · Compose

全新安装可直接在已校验的包根目录执行 `sh start.sh connect.example.org`，用设备直达的域名或 IPv4 代替示例。安装完成后 `admin` 和 `devices` 的密码分别存放在 `.secrets/admin` 与 `.secrets/personal`。管理页只发布到宿主机 `127.0.0.1:7450`。数据保存在项目命名卷。已有实例请勿重复执行，升级时保持原项目名和状态挂载，设置 `AWA_SETUP=false`。

### 手动管理宿主目录并关闭管理页

请保留解包根目录与所有 Compose 文件，使用支持 `!override` 的 Compose 2.24.4 或更高版本。镜像构建使用 BuildKit 设置程序权限。先运行 `docker buildx version`，在 Debian 上可安装 `docker-buildx`，使用 Docker 官方软件源时安装 `docker-buildx-plugin`。镜像从 [scratch](https://docs.docker.com/build/building/base-images/) 构建，只复制匹配架构的中心程序，无需拉取基础镜像。容器内没有 shell，执行命令请直接指定可执行文件。可按[中心后台说明](center-admin.md)选择是否启用管理套接字。

这里以可操作 Docker 的管理员运行。容器内以数值 UID/GID 1654 运行。先确认这个 UID 在主机上不会赋予其他账户访问实例的权限。启用用户命名空间映射或 rootless Docker 时，使用实际映射后的宿主 UID/GID。服务需要新的、可写的 0700 目录。

```bash
set -euo pipefail
export AWA_IMAGE=awaconnect-server:0.2.0
export AWA_STATE_DIR=/var/lib/awacontainer
export AWA_BIND=127.0.0.1
export AWA_PORT=7443
if [[ -e "$AWA_STATE_DIR" || -L "$AWA_STATE_DIR" ]]; then exit 1; fi
sudo install -o 1654 -g 1654 -m 0700 -d "$AWA_STATE_DIR"
docker build --network=none -t "$AWA_IMAGE" .
docker image inspect --format '{{.Id}}' "$AWA_IMAGE"
docker compose config --quiet
docker compose run --rm -T --no-deps center init --data /state \
    --endpoint https://127.0.0.1:7443 --listen 0.0.0.0
export COMPOSE_FILE=compose.yaml:headless.yaml
docker compose up -d --no-build --wait --wait-timeout 90
awacenter_container() {
    docker compose exec -T center /opt/awaconnect/awaconnect-server "$@" --data /state
}
awacenter_container info
awacenter_container health
```

`--listen 0.0.0.0` 位于容器内，宿主绑定仍由 `AWA_BIND` 决定。跨设备时把 `AWA_BIND` 改为宿主有权开放的接口地址。在 `init` 中使用真实外部 HTTPS 地址，端口跟 `AWA_PORT` 一致。示例将同号 TCP 与 UDP 映射到宿主。若禁用 UDP 或更改端口，请同步检查最终发布规则和实际监听。Docker 对发布端口的处理见[官方端口发布说明](https://docs.docker.com/engine/network/port-publishing/)。

保留实际环境变量、镜像 ID 与配置副本。新终端也要使用同一组参数和工作目录。示例的 Compose 项目名是 `awaconnect`，不要与另一套部署复用。运行时不自动拉镜像。只读容器、临时 `/tmp`、无 Linux capabilities、受限进程与文件描述符、轮转日志和私有状态挂载都写在部署文件中。不要挂载 Docker 套接字或服务器私钥以外的其他宿主凭据。

**不要仅凭旧版 Docker 的回环端口映射认定服务已隔离。** [Docker 的端口发布警告](https://docs.docker.com/engine/network/port-publishing/#publishing-ports)说明，28.0.0 以前同一二层网络中的其他主机可能到达此类端口。实际部署请使用仍在维护且已修复的版本，核查宿主发布规则和外部可达性。项目验证用的 Debian 容器引擎运行在隔离虚拟机中。

## 登记、诊断与限额

### 原生中心

以下命令在中心主机执行。临时邀请只交给目标设备。管理员的下载副本也应存入私有目录，不要直接 `cat` 到终端。

```bash
umask 077
recipient_dir=$(mktemp -d)
awacenter_native invite --ttl 600 --out /var/lib/awaconnect/laptop.invite
sudo -u awaconnect cat /var/lib/awaconnect/laptop.invite > "$recipient_dir/laptop.invite"
sudo -u awaconnect unlink /var/lib/awaconnect/laptop.invite
awacenter_native devices
```

通过受保护的通道交付 `$recipient_dir/laptop.invite`。在设备导入后再次查询 `devices`，核对 `pending` 记录与设备本机显示的 64 位十六进制指纹。设好 `DEVICE_ID` 再运行 `awacenter_native approve --id "$DEVICE_ID"`。设备登记后删除交付副本。

### 容器中心

管理接口同上，将函数名换成 `awacenter_container`。容器内路径使用 `/state`，宿主访问用 `$AWA_STATE_DIR`。同一文件名不能重复覆盖。

```bash
umask 077
recipient_dir=$(mktemp -d)
awacenter_container invite --out /state/laptop.invite
sudo cat "$AWA_STATE_DIR/laptop.invite" > "$recipient_dir/laptop.invite"
sudo unlink "$AWA_STATE_DIR/laptop.invite"
awacenter_container devices
```

### 常规处理

| 管理命令 | 影响 |
| --- | --- |
| `admin-code`、`admin-lock` | 安装后签发一次性登录码或作废会话和登录码。须以私有目录所有者身份执行 |
| `devices`、`info`、`audit` | 输出设备、实例和管理事件。包含标识，勿直接公开 |
| `deny --id 完整ID` | 拒绝一台待批准设备。同一密钥不能再次入网 |
| `revoke --id 完整ID` | 吊销已批准设备。不可撤销。还应在被访问端取消信任，检查剩余许可 |
| `cancel-invites` | 一次作废所有尚未兑换的有效邀请。已兑换的申请需单独处理 |
| `health` | 直接连接本机监听并验证当前实例、证书主机名和协调状态。无法代表公网可达或真实业务正常 |
| `renew-https` | 停服后更新中心 HTTPS 叶证书，使用原密钥。泄密时按[事故处理](SECURITY.md)更换身份 |
| `limits` | 停服后修改中继并发数、总速率或单会话总字节数，未指定的项目不变 |

设备目录最多 64 台已批准和待批准的设备。每个 Agent 最多 64 项映射，64 位与 32 位进程分别最多 256 和 64 个业务会话。默认最多 128 个中继会话，每条双向合计上限 64 GiB，总速率未限。速率单位为十进制 Mbps，`0` 不限速。总量统计的是中继转发的内层密文，运营商计费还会包括外层开销、上下行与重传。月度总量需在外部单独管控。部署前核对自己的带宽与流量预算。

```bash
sudo systemctl stop awaconnect-server
awacenter_native limits --max-relays 16 --relay-mbps 80 --relay-bytes 10737418240
sudo systemctl start awaconnect-server
```

容器方式先 `docker compose stop center`，再执行 `docker compose run --rm -T --no-deps center limits --data /state --max-relays 16 --relay-mbps 80`。最后 `docker compose up -d --no-build --wait --wait-timeout 90`。镜像内没有打包 age，请用[恢复手册](recovery.md)的宿主程序做加密备份。

## 升级、回滚、卸载

**SQLite 结构版本 1 → 2**　首次用新程序运行任何打开实例的命令时会自动新增缺少的表。操作前先停服，用旧版做加密快照，妥善保留升级前的状态副本和吊销记录。请勿使用旧程序直接打开升级后的数据库。升级完成后可用 `admin-code` 登录设置站点标题和账号密码。

1. 从[已核验的独立来源](release.md)取得指定架构与版本。核对版本兼容说明。实际运行数据与程序分开。先停服做[加密备份](recovery.md)，记录当前版本、指纹、设备和最新吊销清单。不要把这些存入可发布的构建目录。
2. 原生方式将新文件复制到新的 `/opt/awaconnect/versions/版本/server`。所有者须为 root，保持只读及可执行权限。核对 `awaconnect-server --version` 与服务文件，确认新程序兼容当前数据库。准备临时链接，停服后在同一文件系统内替换。临时链接存在时先核实上次是否中断。
3. Compose 方式保留原镜像 ID 和原配置，以新标签构建或载入可信镜像。设置新的 `AWA_IMAGE`，保持 `AWA_STATE_DIR` 不变，执行 `docker compose up -d --force-recreate --no-build --wait --wait-timeout 90`。不要覆盖旧标签或启动两个共享同一目录的中心。
4. 启动后检查 `health`、`info`、`devices`、实际直连和中继，确认最新吊销仍有效。管理成功后再开放入口。客户端按相同策略逐台更新，保留原状态目录。
5. 回滚只允许在满足安全版本下限且存储格式向后兼容时切回旧程序，**保留最新状态和吊销记录**。若格式不兼容则停止入口，使用隔离恢复和逐台批准。不能为回滚重新开放已撤销的设备。当前只在同一版本的两个构建间演练过此过程。

在前文的符号链接布局下，先将 `NEXT` 设为已准备好的新版本绝对目录。现有 `server` 若是普通目录，请先在维护窗口离线整理布局。

```bash
test -L /opt/awaconnect/server
test -x "$NEXT/server/awaconnect-server"
sudo ln -s "$NEXT/server" /opt/awaconnect/server.next
sudo systemctl stop awaconnect-server
sudo mv -T /opt/awaconnect/server.next /opt/awaconnect/server
sudo systemctl start awaconnect-server
```

卸载前，按需先吊销设备和停用映射。原生中心执行 `sudo systemctl disable --now awaconnect-server`，核实服务文件属于本项目后移走 `/etc/systemd/system/awaconnect-server.service` 并执行 `sudo systemctl daemon-reload`。移走对应程序链接与版本目录。容器方式在原 Compose 工作目录用同一组环境变量执行 `docker compose down`。检查 `ss -lntu`，按实际修改记录回收由自己创建的入站规则与域名解析。保留私有数据目录、独立备份和未复用的服务账户，彻底删除需由所有者单独决定。
