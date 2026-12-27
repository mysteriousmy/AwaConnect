# 备份、换机与恢复

优先演练一次恢复，再把日常业务切过来。部署方式和 `awacenter_native` 的定义见[部署手册](deployment.md)。指纹、私钥、备份与吊销记录只在自己控制的环境中处理。示例采用受信任的 [age](https://age-encryption.org/) 命令行工具。

从旧版升级前，保存中心和各端的兼容版本与状态。数据通道不跨版本协商。先停止活动网卡，再一起升级中心和通信设备，并检查持久化的局域网入口。导入映射不会自动启动网卡。恢复后的网络要重新核验授权和本机路由。OpenWrt 的 `/etc/awaconnect-net.d` 存放本地批准摘要，更换设备或重新分配 ID 后请重新检查计划。

## 个人网络的恢复边界

包含个人成员的逻辑备份采用 v2 格式。请用支持此格式的版本恢复。已确认的成员需要重新核验，已排队的停止请求随备份保留。未确认的新申请、设备账号密码和管理设备权限不会恢复。仍可读取旧版快照。

恢复后先重新设置超级管理员和设备账号，在个人首页「从备份恢复」对照各设备本机显示的**完整指纹**逐台确认，按需重新指定管理设备。丢失的设备应保持未批准或撤销。核查备份之后的撤销和共享变更，特别是已经发出的离线许可。恢复中心不会抹掉两端已经持有的有效许可。需要立即中止时，在可控的共享端先停用相关共享。

设备私有目录内的 `offline-v1.cache` 属于这台设备，在另一身份上不可用。请勿将整份设备目录复制给其他成员，也不要用旧缓存回滚权限。独立文件配对和辅助节点不依赖中心备份。

用过「切换网络」的设备可能有两套身份。原来的配置和私钥保留原文件名，另一套文件有 `alternate-` 前缀，`networks-v1` 记录两套身份的用途与当前选择。原身份也可能是独立配对。停服备份时需同时保护这些文件，不能按文件名猜测用途、混用两套密钥，或将目录交给不识别双身份的旧服务。Windows 的密钥受当前用户保护，Android 使用应用密钥库。请勿把运行时套接字、IPC 令牌或重置标记 `reset-v1.pending` 当作备份恢复。

「重置本机数据」会同时清除两套网络。它不会删除外部备份、其他设备持有的文件或中心记录。处置旧设备时，还应在中心撤销登记，并在其他独立配对设备上停止相关共享。

## 需要分别保管什么

| 材料 | 内容与用途 | 注意事项 |
| --- | --- | --- |
| 中心逻辑快照 | 控制根和设备签发根的证书及私钥、站点标题、实例设置、设备标识与状态、分组和备注 | 等同于中心身份。加密后离线存放。快照不包含数据库连接设置、管理员账号和密码散列、已签发的邀请、管理登录码和令牌、在线会话、短期许可或完整审计史 |
| 独立恢复记录 | 软件版本、结构版本、实例指纹、域名和端口、快照日期、SHA-256、最新丢失及吊销名单 | 与备份分开，防止整套旧记录覆盖新决定。单看同目录的摘要不能确定来源 |
| age 解密身份 | 解开快照所需的秘密 | 留在独立的离线位置。例行备份只需要公开接收方 |
| 设备映射导出 | 固定目标、接入端口、协议、期限与授权对象引用 | 含内网地址和设备标识，应单独加密。不包含设备私钥、已确认的信任关系或有效会话 |
| 自建发行材料 | 可信源代码、依赖、工具链、发布公钥和版本下限 | 与运行状态隔离。发行私钥另行离线保管 |

设备私钥只在终端上使用。不要把同一设备状态目录复制到多台设备同时运行。失去中心根私钥和所有可解密快照后，只能新建实例并重新登记。怀疑密钥泄露时先按[安全说明](SECURITY.md)处理。

外部库和 SQLite 使用相同的逻辑快照格式。`restore` 总是在新目录创建本地 SQLite，保留原有中心指纹和站点标题。启动后通过 `admin-code` 登录，在[实例设置](center-admin.md)重新创建超级管理员。若还要保留外部库的审计和账号，另行按数据库厂商的方案安全备份数据库及匹配的私有目录。不要仅保存 `database.json` 或仅保存远端库。

## 生成加密备份

在可信的离线环境中首次建立接收方。`age-keygen` 创建的身份文件含私钥，另存妥当。将 `-y` 输出的公开接收方安全传到中心，确认该值的来源。

```bash
umask 077
age-keygen -o /private/offline/center-identity.txt
age-keygen -y /private/offline/center-identity.txt
```

下面的 `RECIPIENT` 为已核验的 `age1…` 公开接收方。先准备由中心服务账户独占的备份父目录。为每次导出建立新子目录。`backup` 单次读取设备目录并导出逻辑快照。演练和升级时停服，避免管理操作、密钥更新和迁移并发。禁止只复制运行中的 SQLite 主文件。

```bash
sudo install -d -o awaconnect -g awaconnect -m 0700 /var/lib/awaconnect-backups
snapshot="/var/lib/awaconnect-backups/$(date -u +%Y%m%dT%H%M%SZ)"
awacenter_native info
awacenter_native devices
sudo systemctl stop awaconnect-server
awacenter_native backup --recipient "$RECIPIENT" --out "$snapshot"
sudo systemctl start awaconnect-server
```

保留输出的 64 位小写 SHA-256。确认生成 `snapshot.age`，再将整个快照目录转移到离线存储。出现异常时检查服务状态，先确认原目录完整再重新启动。`--age` 可指向可信可执行文件的绝对路径，默认 `/usr/bin/age`。只有显式传入 `--plaintext` 才会输出含私钥的 `snapshot.json`，请勿将明文快照用于常规交付。

### Compose 部署

使用同一发行包中宿主可执行的 `server/awaconnect-server` 和宿主安装的 age。不要把解密身份常驻挂载进服务容器。以下假设使用部署手册中的 1654 用户且 UID 没有重映射，`$AWA_STATE_DIR` 为绝对路径。可执行文件及其上级目录需要对该用户可读、可遍历。

```bash
sudo install -d -o 1654 -g 1654 -m 0700 /var/lib/awacontainer-backups
snapshot="/var/lib/awacontainer-backups/$(date -u +%Y%m%dT%H%M%SZ)"
docker compose stop center
sudo setpriv --reuid=1654 --regid=1654 --clear-groups --no-new-privs \
    /opt/awaconnect/server/awaconnect-server backup --data "$AWA_STATE_DIR" \
    --recipient "$RECIPIENT" --out "$snapshot"
docker compose up -d --no-build --wait --wait-timeout 90
```

这里假设已把同版本的 `server/` 安装到 `/opt/awaconnect/server`。也可以使用解包目录中对应程序的绝对路径。升级前确认预期版本。

## 从旧快照恢复

**先隔离，再恢复，最后批准。** 不要同时开放两个持有同一实例私钥的中心。保留原目录和最近吊销记录。旧中心必须停止签发，已有流可能保留原许可，计划切换时应等完原最大有效期，或在两端停用映射并确认连接清空。

1. 在无公网入口的可信主机上准备干净程序和私有目录。将快照、离线保管的摘要和解密身份分别取回，核对来源。目录使用 0700，文件使用 0600，所有者为恢复进程的实际 UID。禁用符号链接和硬链接。解密身份优先由临时内存文件系统提供，恢复后按当地存储策略移除。
2. 下例将备份放在 `/var/lib/awaconnect-recovery/source/snapshot.age`，把恢复密钥临时置于 `/run/awaconnect-recovery/identity.txt`。确认两处上级目录都允许服务用户访问。`DIGEST` 必须来自单独保存的记录。`next` 必须是新目录或完全空的私有目录。

```bash
tool=/opt/awaconnect/server/awaconnect-server
next=/var/lib/awaconnect-recovery/restored
sudo -u awaconnect "$tool" restore --data "$next" \
    --from /var/lib/awaconnect-recovery/source --sha256 "$DIGEST" \
    --identity /run/awaconnect-recovery/identity.txt
sudo -u awaconnect "$tool" info --data "$next"
sudo -u awaconnect "$tool" devices --data "$next"
```

3. 核对完整实例指纹、设备 ID、地址、许可时长与中继限额。恢复会换发 HTTPS 叶证书。原来获准的设备与原来待批准的设备都处于 `pending`，先前已拒绝和已吊销的状态保留。旧邀请没有导入。**快照生成之后丢失的设备可能只显示为待批准**，对照独立记录，使用 `deny --id` 拒绝它们。无法确认的设备保持冻结。
4. 恢复失败时不要在失败目录上反复初始化。留存诊断所需的私有状态，查明原因后用新的空目录重试。确认原服务停机且最新吊销已核对，再把已恢复目录放入服务配置的固定路径，或把 Compose 的 `AWA_STATE_DIR` 改为新目录。Compose 对应操作应由映射到容器服务 UID 的账户执行。
5. 仅向待验证的终端开放入口。启动服务、运行 `health`，检查旧邀请失效和未批准设备访问失败。独立核验每台保留设备的公钥，再逐台批准。先验证一对设备的直连、中继和撤销，确认无遗留访问后再恢复其余业务。迁移结束后保护或销毁所有不再使用的副本。

### 中心地址也变了

域名和端口不变时优先更新 DNS。若入口发生变化，在上述**恢复命令**中同时加上 `--endpoint https://new.example:8443 --listen 实际监听IP`。原本与 TCP 同号的 UDP 端口跟随新端口。原本单独指定或禁用的 UDP 端口保持原样，可用 `--stun-port` 明确覆盖。容器也要调整发布端口和地址。

在每台设备上打开「偏好设置 → 中心迁移 → 更改地址」，与新主机 `info` 输出独立核对完整指纹。也可在已经运行的 Agent 所在主机执行。

```bash
awaconnect relocate --endpoint https://new.example:8443 --fingerprint "$ORIGINAL_FINGERPRINT"
```

此操作仅限本机 IPC。验证端只信任原实例的控制根，检查新地址的主机名与健康响应，拒绝跳转。验证失败保留原配置。成功后会断开旧业务、清空旧授权状态并重新同步，保留设备密钥、本地信任与监听配置。新中心仍须按恢复流程批准设备。实例指纹改变时请停止迁移，核查是否为另一个实例，不能使用这项操作更换信任根。

## 换设备或重装

在旧 Agent 状态仍可读取时导出映射。`routes-export` 读取持久配置，可在服务运行时使用。选择新的文件名。收好输出中的 `data.sha256`，避免文件进入同步目录。

```bash
umask 077
awaconnect routes-export --out "$HOME/private/home.awaroutes"
```

在中心吊销旧设备，在对端移除旧信任。在新机创建自己的身份并登记到同一实例。确认新机尚无本地映射，然后停止新 Agent。以新机服务用户导入私有文件。

```bash
awaconnect routes-import --file "$HOME/private/home.awaroutes" --sha256 "$ROUTES_DIGEST"
```

导入后所有映射都处于停用状态。服务有新的本地 ID，允许列表清空。目标和旧策略引用仍需人工核对。重新启动、逐台互认、启用所需项目，在发布端明确授权，再为访问端导出新共享码。旧码不能恢复旧权限。Android 应用没有对外开放状态目录或本地 shell 管理，换机请在界面中重新登记并按记录建立映射。

### Android 设备密钥不可用

先解锁手机，在「网络概览」点「重试」。刚更新应用时请保留原数据，检查是否安装了支持系统密钥的同签名版本。旧密钥文件损坏、密钥与指纹不符、系统密钥丢失时，服务会停止，保留原配置。它不会用另一把密钥冒充这台设备。

只恢复配置无法恢复 Android Keystore 中的身份。**确认密钥无法找回或设备遗失后，先在中心吊销旧设备，在其他设备上取消对它的信任。** 仍能操作手机时，核实已记下所需映射，再决定是否在系统设置中清除应用数据。此操作会删除本机配置。用全新邀请登记，逐台核对新指纹和访问范围，重新创建所需映射。不要复制其他设备的私钥。

## 日常证书维护

- 用 `info` 检查中心 HTTPS 证书到期时间。提前停服运行 `renew-https`，然后重启检查。该操作保留 HTTPS 密钥。证书或私钥已经泄露时应启动事故处置。
- 设备证书有效期上限为 365 天。在线设备进入最后 30 天会尝试自动续期，也可在「偏好设置」执行或运行 `awaconnect renew`。续期沿用同一设备公钥，仍需有效身份与已获批准状态。
- 控制根和设备签发根初始化时有效期为十年。叶证书有效期受根证书限制。请提前规划新实例与重新登记，当前版本没有自动根密钥滚动。设备证书过期前长期离线或密钥遗失时，先吊销旧身份，再用全新私有目录生成新身份。
