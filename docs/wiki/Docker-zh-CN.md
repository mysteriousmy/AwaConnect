# 用 Docker 部署服务中心

[English](Docker.md) · [使用手册](Home-zh-CN.md) · [服务端下载](https://mysteriousmy.github.io/AwaConnect/downloads-zh-CN.html#center)

一台 Linux x64 或 ARM64 主机就能管理家里的电脑和手机。想直接开始，选第一种。已有中心请跳到本页的升级步骤，保留原数据和项目名。

| 需求 | 路径 |
| --- | --- |
| 自己用，先把手机和电脑接进来 | 一键安装，自动生成两套密码 |
| 在 NAS 的 Compose 面板部署，或指定数据库 | 自定义 `.env` 与 `compose.yaml` |
| 主机只有 Docker Engine | 用 `docker build` 和 `docker run` |
| Windows 上直接运行，或喜欢网页向导 | [原生安装](Self-hosting-zh-CN.md) |

## 1. 用一个域名安装

准备 Docker Engine、BuildKit 和 Compose 插件。建议使用仍在维护的 Engine 28 及以上版本，旧版可能允许同一二层网络上的其他机器[访问映射到本机的端口](https://docs.docker.com/engine/network/port-publishing/)。下文的覆盖文件使用 Compose 2.24.4 或更高版本。安装脚本还会用到 `curl`、`sha256sum`、`tar` 和 `od`。

选一个**设备可直达**的域名或 IPv4 地址。下文用 `connect.example.org` 代表你的主机。域名要直接解析到该主机。只做 HTTP 反代的 CDN 无法提供设备需要的 UDP 入口。请在私有目录下载并检查脚本。

```sh
curl -fsSL https://mysteriousmy.github.io/AwaConnect/docker/install.sh -o install.sh
sh install.sh connect.example.org
cd awaconnect-center
docker compose ps
```

脚本按架构下载对应的 GitHub Release，逐字节计算 SHA-256 并与脚本内固定的摘要比对，随后在本机打包镜像。脚本来源本身也需要可信。网络受限时，可另行[校验](Updates-zh-CN.md)并解压 Linux 服务端包，在包的顶层执行 `sh start.sh connect.example.org`。此时镜像构建无需下载基础镜像，后续命令都在解压目录执行。

- 只在本机试用可填 `127.0.0.1`。换用其他端口可执行 `sh install.sh connect.example.org 8443 8450`，前者为设备端口，后者为本机管理端口。以上命令选择一条执行即可。
- 对外部署时会发布所有 IPv4 网卡的 **TCP 7443**、**UDP 7443** 和 **UDP 7444**。在云安全组、宿主机和路由器中按需放行或转发这些端口。管理端口 **7450 只发布到宿主机回环地址**。容器内管理服务监听桥接网卡，不要把不可信的容器加入同一个网络。
- `docker compose ps` 显示 `healthy` 表示容器内通过了设备接口和证书检查。公网是否可达要用手机切到移动网络再试。

## 2. 登录后台，添加手机和电脑

安装脚本已创建 SQLite 数据库和两套账号，直接进入登录页。打开服务器本机的 [127.0.0.1:7450](http://127.0.0.1:7450/)。如果是远程主机，可以从自己的电脑运行 `ssh -N -L 127.0.0.1:7450:127.0.0.1:7450 user@server` 后访问同一个地址，也可以使用下方的独立 HTTPS 管理域名。

| 用途 | 账号 | 随机密码保存在安装目录 |
| --- | --- | --- |
| 管理后台 | `admin` | `.secrets/admin` |
| 手机、电脑等客户端 | `devices` | `.secrets/personal` |

从主机私下读取这两个文件并将密码分开转存到密码管理器。常驻容器不挂载它们，重启也不再需要它们。请勿把密码、二维码或 `.env` 发到群里。

![已自动初始化的中心登录页，标出账号、密码和登录按钮](images/docker-login.png)

① 输入 `admin`，② 填管理员密码，③ 登录。若看到安装向导，先核对当前端口、项目名和所挂载的卷。

![个人网络管理页，标出添加设备、查看连接方式和高级模式](images/docker-devices.png)

① 选择「添加设备」，在电脑或手机上用设备账号登录。② 可再次查看连接方式。核对申请设备和确认码后再批准。③ 需要单独管理邀请、设备准入和中继时进入高级模式。设备地址为 `https://connect.example.org:7443`。接下来按[个人模式](Personal-mode-zh-CN.md)创建共享，或参考[在外连接家中电脑](Remote-access-zh-CN.md)。

## 3. 用 Compose 自定义首次安装

如果选择这条路径，直接从解压目录开始，跳过 `start.sh`。也可以在空目录下载[独立 Compose 文件](https://mysteriousmy.github.io/AwaConnect/docker/compose.yaml)和[环境变量示例](https://mysteriousmy.github.io/AwaConnect/docker/example.env)。独立文件会通过 BuildKit 从 GitHub 下载对应架构的服务端并验证摘要。若面板不支持 `dockerfile_inline` 或 `ADD --unpack`，使用解压包内的离线构建上下文。

```sh
umask 077
cp example.env .env
chmod 600 .env
```

用编辑器修改 `.env`。下面留空的两个密码必须换成各自独立的 15 至 128 字符密码。Compose 中用单引号保留密码中的 `$`。只需管理员时，删掉两行 `AWA_PERSONAL_*`，稍后从后台设置设备账号。

```dotenv
AWA_HOST=connect.example.org
AWA_BIND=0.0.0.0
AWA_PORT=7443
AWA_ADMIN_PORT=7450
AWA_TITLE='我的家庭网络'
AWA_ADMIN_ACCOUNT=admin
AWA_ADMIN_PASSWORD=''
AWA_PERSONAL_ACCOUNT=devices
AWA_PERSONAL_PASSWORD=''
AWA_DB_DRIVER=sqlite
AWA_MAX_RELAYS=8
AWA_RELAY_MBPS=50
```

```sh
docker compose config --quiet
docker compose up -d --build --wait
docker compose ps
```

直接用环境变量传密码时，能管理 Docker 的人可以在容器配置中看到它们。确认登录后，从 `.env` 移除初始化密码，添加 `AWA_SETUP=false`，再执行 `docker compose up -d --force-recreate --wait`。不要把展开后的 Compose 配置、`inspect` 输出或完整日志公开。

**用密码文件初始化**时，主配置中不写密码。可参考包内的 `secrets.yaml`，把两个独立密码分别保存为 `.secrets/admin` 和 `.secrets/personal`，各一行 UTF-8 文本。外层目录设为 `0700`，临时确保挂载的单个文件能被容器 UID 1654 读取。运行以下命令，常驻容器只用基础配置。

```sh
docker compose build center
docker compose -f compose.yaml -f secrets.yaml run --rm -T --no-deps center bootstrap
chmod 600 .secrets/admin .secrets/personal
docker compose up -d --no-build --wait
```

## 4. 参数与生效时间

命令行参数优先于同名运行环境变量。原生程序默认使用本机安装向导，设置 `AWA_SETUP=true` 后才在空目录自动安装。镜像默认开启自动安装。`bootstrap` 只初始化一次然后退出。已有中心启动时会读取保存的配置，无需再次提供初始化密码。更改初始化变量不会改密或迁库。

| 首次初始化 | 含义与默认值 |
| --- | --- |
| `AWA_HOST` 或 `AWA_ENDPOINT` | 二选一，主机名或完整 HTTPS 根地址。地址中的端口须与 `AWA_PORT` 一致 |
| `AWA_PORT`、`AWA_LISTEN` | 设备端口默认 7443。容器内监听 `0.0.0.0`，原生程序默认 `127.0.0.1` |
| `AWA_TITLE`、`AWA_ADMIN_ACCOUNT` | 默认 `AwaConnect`、`admin` |
| `AWA_ADMIN_PASSWORD`、`AWA_PERSONAL_ACCOUNT`、`AWA_PERSONAL_PASSWORD` | 管理密码必填。设备账号和密码成对填写，须与管理员不同 |
| `AWA_STUN_PORT` | 默认跟随设备 TCP 端口，使用 UDP。关闭请使用 `no-stun.yaml` 同步移除端口发布 |
| `AWA_RELAY`、`AWA_LEASE_SECONDS` | 允许中继默认为 `true`。在线租约默认 120 秒，范围 5 至 300 秒 |
| `AWA_MAX_RELAYS`、`AWA_RELAY_MBPS`、`AWA_RELAY_BYTES` | 并发默认 128，带宽默认 0 表示不限，单次中继默认双向共 68719476736 字节 |
| `AWA_DB_DRIVER` 与 `AWA_DB_*` | 默认 `sqlite`。外部数据库见下节 |

| 每次运行或 Compose 部署 | 含义 |
| --- | --- |
| `AWA_BIND` | 宿主机发布设备端口的 IPv4 地址。手工 Compose 默认 `127.0.0.1`，跨设备时改成指定接口 IP 或 `0.0.0.0` |
| `AWA_IMAGE`、`AWA_STATE_DIR` | 镜像名和宿主机数据目录。后者留空使用项目命名卷。手动绑定目录时先创建 0700 目录并让映射后的 UID 1654 拥有 |
| `AWA_DATA`、`AWA_SETUP` | 镜像内数据路径固定使用 `/state`。原生程序可改 `./data`。关闭自动安装能避免挂错空卷后生成新中心 |
| `AWA_ADMIN_PORT`、`AWA_ADMIN_ORIGIN` | 默认 Compose 管理端口 7450。使用独立管理域名时填 `https://panel.example.org`，由同机 HTTPS 代理转发到回环并保留 Host 与 Origin |
| `AWA_ADMIN_BRIDGE`、`AWA_ADMIN_UNIX` | 由部署文件设置。容器桥接只接受已初始化的管理站点。Unix 套接字与桥接互斥 |
| `AWA_QUIC_PORT` | 新版新装允许中继时默认 UDP 7444。留空可由后台管理。显式设置会固定监听并同步 Compose 映射，不能与两个 UDP 探测端口重合。关闭请用 `no-quic.yaml` |
| `AWA_STUN_ALT_PORT` | 专用端口默认关闭。新版 `stun-alt.yaml` 默认使用 7445/UDP，主 STUN 须开启，两个观察点和 QUIC 中继的 UDP 端口需各不相同 |
| `AWA_DATABASE_CA` | 外部数据库的 PEM 信任链在容器内的绝对路径，重启时仍要保留 |

以 `_PASSWORD` 结尾的三个密码变量均可改为同名加 `_FILE`，例如 `AWA_DB_PASSWORD_FILE=/run/secrets/database`，两种方式只能选一种。文件必须单独挂载到容器内。自定义端口范围为 1024 至 65535，TCP 管理与设备端口必须不同。Compose 会按环境变量发布端口，已有实例的参数要与实际监听保持一致。

## 5. 连接外部数据库

先建一个独立空库，给专用账号授予建表和读写权限。将下列内容合并进 `.env`，填好数据库密码。`mysql` 与 `mariadb` 默认用 3306，`postgresql` 默认用 5432。SQLite 请省略所有外部数据库参数。

```dotenv
AWA_DB_DRIVER=postgresql
AWA_DB_HOST=db.example.org
AWA_DB_PORT=5432
AWA_DB_NAME=awaconnect
AWA_DB_USER=awaconnect
AWA_DB_PASSWORD=''
AWA_DB_TLS=true
AWA_DATABASE_CA=/run/db/ca.crt
```

极简镜像没有系统 CA 包。将数据库的 CA 证书保存为 `db-ca.crt`，让容器内的服务账号可读，用 `database.yaml` 只读挂载。数据库主机名要与证书匹配。仅连接进程所在网络命名空间的回环 IP 时可显式关闭 TLS。另一个数据库容器的服务名不属于回环地址。

```yaml
services:
  center:
    volumes:
      - ./db-ca.crt:/run/db/ca.crt:ro
```

```sh
docker compose -f compose.yaml -f database.yaml up -d --build --wait
```

以后重建时也要带上 `database.yaml`。外部数据库连接配置保存在私有状态目录中。备份要同时保护数据库和中心的证书、私钥及配置。

## 6. 可选功能和日常管理

在解压目录执行，选用需要的覆盖文件。每次 `up` 保持相同的文件组合。如果使用多个带 `!override` 的文件，请先核对最终端口表，后一个文件会替换前一个。

包含 `no-quic.yaml` 的新版安装包默认发布 UDP 7444。旧实例升级后保留原设置。可在「实例设置 → QUIC 中继 → 设置端口」启用，再放行云安全组和主机防火墙。容器外部端口必须与监听端口一致，后台不会替你修改 Docker 映射。首次安装要改用 8444，可运行 `sh start.sh connect.example.org 7443 7450 8444`。已有部署可在 `.env` 设置 `AWA_QUIC_PORT=8444`，再用 `docker compose up -d --wait` 重建容器。

若不需要 QUIC 中继，可以同时移除监听和端口映射。其他中继仍可用。

```sh
docker compose -f compose.yaml -f no-quic.yaml up -d --build --wait
docker compose exec -T center /opt/awaconnect/awaconnect-server health
docker compose exec -T center /opt/awaconnect/awaconnect-server info
docker compose logs --tail 50 center
```

- `headless.yaml` 关闭后台及其端口，`admin.yaml` 用私有 Unix 套接字提供向导和后台。操作见[管理入口与反向代理](../center-admin.md)。
- `no-stun.yaml` 在首次安装时关闭 UDP 地址探测，可能降低打洞成功率。`quic.yaml` 供旧实例显式指定 QUIC 端口，新装无需叠加。不要在基础 Compose 的 `.env` 填端口 0。
- 只有站点标题可见、登录失败时，先核对用的是管理员密码。忘记密码可在可信主机执行 `docker compose exec -T center /opt/awaconnect/awaconnect-server admin-code` 生成一次性登录码，登录后改密。

若主 STUN 和 QUIC 中继都可用，新版客户端会自动利用这两个已发布的 UDP 端口对照 IPv4 映射。默认部署无需再添加端口，直连流量仍走设备之间。只能收到一处结果时会继续用单点信息尝试连接。

如果关闭了 QUIC 中继或想隔离两个服务，可以加上 `stun-alt.yaml`。它会优先启用专用观察端口，默认 UDP 7445。两类部署都只用自己的中心，只能检验目标端口变化的影响，不能推断换目标 IP 后的情况。

```sh
docker compose -f compose.yaml -f stun-alt.yaml up -d --build --wait
```

启用时也要在主机和云防火墙允许所选 UDP 端口，外网端口与监听端口应相同。若同时使用其他覆盖文件，保留原有的 `-f` 参数。停用时移除 `-f stun-alt.yaml`，重建容器并撤销相应的防火墙规则。

## 7. 只用 Docker Engine

从已验证的 Linux 包顶层执行。第一条容器命令使用临时环境变量初始化，按提示填入密码并在命令结束后清除。示例使用 Bash。无需设备账号时可在登录后台后再创建。

```bash
docker build --network=none -t awaconnect-server:0.2.3 .
docker volume create awa-state
read -rsp 'Admin password (15-128 characters) ' AWA_ADMIN_PASSWORD
echo
export AWA_ADMIN_PASSWORD
docker run --rm --network none -v awa-state:/state \
  -e AWA_HOST=connect.example.org -e AWA_ADMIN_PASSWORD \
  awaconnect-server:0.2.3 bootstrap
unset AWA_ADMIN_PASSWORD
```

看到初始化成功后再执行以下命令。单独运行镜像时管理后台默认关闭，示例显式开启本机管理端口。

```sh
docker run -d --name awa-center --restart unless-stopped \
  --read-only --tmpfs /tmp:rw,nosuid,nodev,noexec,size=16m,mode=1777 \
  --cap-drop ALL --security-opt no-new-privileges=true \
  -v awa-state:/state -e AWA_SETUP=false \
  -p 7443:7443/tcp -p 7443:7443/udp -p 7444:7444/udp \
  -p 127.0.0.1:7450:7450/tcp \
  -e AWA_ADMIN_BRIDGE=true -e AWA_ADMIN_PORT=7450 \
  awaconnect-server:0.2.3
docker exec awa-center /opt/awaconnect/awaconnect-server health
```

## 8. 升级、停机和排错

1. 记录 `info` 中的指纹、Compose 项目名、实际卷名或 `AWA_STATE_DIR`、端口和覆盖文件。在维护时间停止旧中心，备份私有状态和外部数据库。
2. 解压新版 Linux 包。沿用原 `.env`、项目名和状态挂载，设 `AWA_SETUP=false`。若原配置固定了 `AWA_IMAGE`，换成新的版本标签。旧版仅设备服务可继续加 `-f headless.yaml`。
3. 执行 `docker compose up -d --build --wait`，带上原来用的覆盖文件。核对指纹、设备列表和手机连接。发现意外向导或指纹变化立即停止，核对挂载。回滚时使用匹配的旧程序和备份。

默认项目名为 `awaconnect`，命名卷通常是 `awaconnect_center-data`。`docker compose stop` 会停机并保留数据。**不要使用 `down -v` 升级**，它会删除项目命名卷。切勿让两个中心同时写同一份状态。发现端口冲突时，先检查宿主机已有进程和其他容器。看到数据库或目录权限错误时，核对 UID、目录模式、证书路径及是否误用了非空数据库。

---

[使用手册](Home-zh-CN.md) · [下一步，添加个人设备](Personal-mode-zh-CN.md)
