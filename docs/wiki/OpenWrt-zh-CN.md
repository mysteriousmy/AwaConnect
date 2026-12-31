# OpenWrt 路由器上的 LuCI 和独立 Web 控制台

[English](OpenWrt.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

以家中的 NAS 为例。电脑或手机在外面时，只需访问 NAS 的一个应用。路由器一直开着，装好后台并与随身设备配对后，NAS 无需安装 AwaConnect。下文使用路由器 `10.42.0.15`、NAS `10.42.0.20:8080` 和访问端 `Laptop`，请替换为自己的实际地址和名称。**先在家中验证，再换到外网。**

| 需要做什么 | 要安装的包 | 在哪里操作 |
| --- | --- | --- |
| 执行命令、运行后台 | `awaconnect`，选匹配的 ABI | SSH 登录后用 `awactl` |
| 管理自启、扫码、授权服务、核对防火墙 | 再装 `luci-app-awaconnect` | 路由器的「服务 → AwaConnect」 |
| 使用完整设备界面、登录中心账号、精细配置权限 | 再装 `awaconnect-web` | 管理电脑经 SSH 转发后打开浏览器 |

两个界面共用专用用户 `awaconnect` 下的设备服务和 `/etc/awaconnect`。它们可以独立安装。只用 LuCI 管理日常共享，不需要下载 Web 控制台。独立控制台管理这一台路由器，整个中心的账号和审批仍在[中心后台](Self-hosting-zh-CN.md)。

apk 合集和单架构程序归档都带有本页图解。在管理电脑上解压，打开 `docs/wiki/OpenWrt-zh-CN.md` 即可离线阅读。路由器只需安装选中的软件包。

## 1. 选择并安装软件包

下图和命令在 OpenWrt 25.12.7 x86_64 虚拟机上核对。路由器使用纯 Rust 后台，无需安装 .NET。请先保留本地恢复方式。用管理员登录路由器，在终端检查实际 ABI、剩余空间和内存。

```sh
cat /etc/openwrt_release
apk --print-arch
df -k / /tmp
free
```

| `apk --print-arch` 输出 | 平台 |
| --- | --- |
| `mips_24kc` / `mipsel_24kc` | MIPS32 大端 / 小端 |
| `i386_pentium4` / `x86_64` | x86 / x64 |
| `arm_cortex-a15_neon-vfpv4` / `aarch64_generic` | ARMv7 硬浮点 / ARM64 |

如果固件只有 `opkg` 或没有完全匹配的 ABI，请停止。不要强行安装其他架构的包。OpenWrt 使用的 `.apk` 只能在对应路由器上安装。LuCI 需要系统已有 `luci-base` 和 `rpcd`，建议用系统软件包管理器先装好 LuCI。Web 资源额外占约 5.1 MiB，另留出安装和升级空间。

1. 在管理电脑下载并[验签](Updates-zh-CN.md) `AwaConnect-0.2.3-openwrt-apk.tar.gz`，解压。选中匹配 ABI 目录里的 `awaconnect-0.2.3-r1.apk`、`noarch` 下需要的附加包和 `awaconnect-openwrt.pub`。三个包的版本与修订号必须一致。
2. 在路由器终端执行下列命令。保留该终端，将选中的文件放进打印出的临时目录。可以使用支持 SCP 的文件管理器，或在另一终端用 `scp -O 文件名 root@10.42.0.15:/tmp/awa.实际后缀/`。

```sh
umask 077
stage=$(mktemp -d /tmp/awa.XXXXXX) || exit 1
echo "$stage"
```

3. 回到原终端，核对公钥。发布公钥的 SHA-256 是 `75d89543671da310cce3a047cd186d9fa8c1aaa42758c83a982bbfe4143ba065`。请通过独立渠道确认，摘要不符就停止。

```sh
cd "$stage" || exit 1
mkdir -m 700 keys || exit 1
mv awaconnect-openwrt.pub keys/ || exit 1
sha256sum keys/awaconnect-openwrt.pub
```

4. 下例安装全部三个包。只需要其中一部分时，从第一行删去不需要的附加包，保留主包。第一步验证失败时不会安装。`--force-non-repository` 仅允许安装本地文件，验签仍然启用。

```sh
set -- ./awaconnect-0.2.3-r1.apk ./luci-app-awaconnect-0.2.3-r1.apk ./awaconnect-web-0.2.3-r1.apk
apk --keys-dir "$stage/keys" --no-network verify "$@" &&
  apk --keys-dir "$stage/keys" --no-network --force-non-repository add "$@"
```

5. 安装成功后在路由器执行 `/etc/init.d/rpcd restart`，重新登录 LuCI 并强制刷新页面。安装包默认不会启动设备服务。已有服务在运行时新增 Web 包，需停止并重新启动一次，期间连接会短暂中断。

## 2. 进入 LuCI，启动并开启自启

![LuCI 服务菜单、启动、开机自启](images/luci-start-zh.png)

① 登录路由器，打开 **服务 → AwaConnect**。② 点 **启动**，等待指示灯变绿。③ 勾选 **开机自启**，下次路由器开机时会由 procd 启动。取消勾选只影响下次开机。点「停止」会立刻中断当前设备上的连接。无需再点 LuCI 的「保存并应用」。

![查看服务版本、独立配对和开启独立控制台](images/luci-home-zh.png)

① 核对名称、版本和运行状态。② 独立配对适合先试一台设备。已有中心账号或多台设备时，点 ③ 开启控制台并按照第 6 节登录，再使用[个人模式](Personal-mode-zh-CN.md)。已配对的设备不会重复显示创建首个邀请的按钮。

## 3. 用手机扫码配对

![选择配对有效期并生成二维码](images/luci-invite-zh.png)

① 选择配对关系的有效期。② 点 **生成二维码**，让手机和路由器处在同一可信局域网。手机打开「我的设备 → 扫码」，核对名称和指纹。仅 IPv4 时在这个可信局域网内先点「同一 Wi-Fi 或有公网入口？尝试直接发送」，再点「发送配对请求」。邀请二维码只有 10 分钟有效，不要转发给其他人。若要核对完整设备 ID，可在路由器执行 `awactl status | jsonfilter -e '@.data.id'`。

![核对设备和配对码](images/luci-request-zh.png)

收到请求时，二维码界面会切换到确认窗口。关闭了弹窗也可点「核对配对请求」。确认设备名称属于你，① 输入**另一台设备显示的 8 位配对码**，② 点 **确认配对**。来源不明或对不上时点 ③ **拒绝**。只显示「已配对」说明身份已确认，仍需单独创建共享。

## 4. 只有连接受阻时才核对防火墙

![检查 LAN 区域与当前监听端口](images/luci-firewall-zh.png)

如果扫码已经成功，通常可以跳过。先确认 Wi-Fi 没有访客隔离。如果检测到系统正在使用 fw4，且有直连监听，页面会显示入站防火墙。① 在家中扫码先看 **LAN**。② 点对应区域的 **核对端口**。区域本来就允许入站时无需另加规则。截图中的动态端口只适用于这次测试。

![确认端口，人工选择是否永久放行](images/luci-rules-zh.png)

① 检查区域、协议、地址族和端口。② 确认有需要再点 **永久放行**。关闭窗口不会改防火墙。**WAN 仅适用于明确要接受公网直连的路由器**，不要把 LuCI、SSH、独立控制台或 NAS 应用端口开放到 WAN。局域网发现只会加入 LAN。防火墙规则不会替你获得公网地址，也不能保证穿过上游 NAT。

- 保存后可在「网络 → 防火墙 → 通信规则」查看对应的 AwaConnect 项。规则会跨重启和服务停止保留。监听端口改变时重新核对，确认后替换该区域的本应用规则。不使用时或卸载前，点 **移除规则**。
- 如果 LuCI 有其他待应用的防火墙更改，先自行保存或撤销，再重试。CLI 可用 `awactl firewall status`，在 SSH 交互终端用 `awactl firewall allow lan` 或 `awactl firewall remove lan`，核对后输入 `yes`。
- 关闭了二维码页面又要重新扫码时，取消邀请，再生成新码。不会自动批准请求。

## 5. 让外面的电脑访问 NAS

先在家确认浏览器打开 `http://10.42.0.20:8080/` 能返回 NAS 页面。给 NAS 保留固定内网地址，避免换 IP 后转发到别的主机。在 LuCI 点 **共享服务**。

![用 TCP 把 NAS 应用共享给指定设备](images/luci-share-zh.png)

1. ① 选择「自定义 TCP」，服务名称填 `NAS`。如果共享 Sunshine，选择 Moonlight，预设会管理整组端口。
2. ② 填 NAS 内网 IP `10.42.0.20`。这里填实际提供应用的设备。在路由器上填 `127.0.0.1` 指向路由器自身。
3. ③ 端口填 `8080`。④ 选择刚确认的 `Laptop`。⑤ 本例只允许 2 小时。⑥ 点「核对共享」，确认后生效。
4. 访问端收到提示后，在「我的设备 → OpenWrt → 查看共享」选 `NAS`，使用界面显示的**本机入口**。若使用命令行，在访问端执行下列命令，再在这台电脑上打开 `http://127.0.0.1:18080/`。若端口冲突，可改为空闲的高端口。

```sh
awaconnect use OpenWrt NAS --port 18080
```

![直连状态、共享管理和 Web 控制台](images/luci-live-zh.png)

① 显示当前连接及传输协议。空闲通道可能释放，访问时会重新建立。② 可再添加一项共享。③ **取消共享** 会撤销这项授权，已确认撤回的访问端入口会关闭。可以用它验证访问确实已停止。④ 获取独立控制台登录码。⑤ 关闭控制台，已有共享仍运行。

### 用 LuCI 共享多个网段

如果要访问整段设备，先确认 TUN、`ip-full`、nftables 和 IPv4 转发可用，路由器具有到达各段的明确路由。使用 v0.2.3 或更高版本的核心、LuCI 和接收端。普通端口共享无需这些网卡步骤。以下截图使用 LuCI 演示数据。

![在 LuCI 批量添加网段并选择来源策略](images/luci-subnets-zh.png)

1. 在「服务 → AwaConnect」点「共享内网网段」。① 输入多个私有网段或主机，或 ② 从路由器已知的路由里选择。只需单台设备就填 `/32`。
2. 核对授权设备、时长和服务名称。③ 默认内网看到路由器地址。选择保留源 IP 前，按[回程路由图解](Subnet-routing-zh-CN.md)检查客户端虚拟 IP 的返回路径。需要额外协议或内网主动发起时再单独打开。
3. ④ 点「核对共享」，检查摘要后点「保存并核对网卡」。保存授权和启动网卡分两步进行。

![核对每条网关出口、开机恢复和启动网卡](images/luci-route-review-zh.png)

1. ① 核对全部设备、真实目标、出口接口和下一跳。保留来源时核对 `returnRoute`。路由不完整、仅有默认路由或批准后下一跳改变时，请先调整路由再核对。
2. ② 默认只启动本次。需要重启后自动恢复时，先勾选设备服务的「开机自启」，再勾选「开机时启动此次核准的网卡」。这两项分别控制后台和网卡。
3. ③ 点「启动网卡」。接收端点「查看共享」，添加网络后「检查并启动」。用显示的访问 IP 打开目标应用。遇到地址冲突时，先看[地址查询示例](Subnet-routing-zh-CN.md)。
4. 「停止网卡」会移除这项开机批准，仍保留共享。「编辑网段」会中断这条授权并要求重新核对。接收端刷新后重新添加。取消共享会撤销此授权。

## 6. 打开路由器自己的 Web 控制台

安装 `awaconnect-web` 后，在 LuCI 点 **开启控制台**。如果它提示加载资源，先停止再启动设备服务。开启后默认地址为路由器自己的 `127.0.0.1:18562`。这是回环地址，不能直接用路由器 LAN 地址从外面打开。

![转发命令、浏览器地址和登录码所在位置](images/luci-code-zh.png)

① 在**管理电脑**执行下方命令，按实际情况替换最后的路由器地址。首次连接请核对 SSH 主机指纹。终端保持打开，没有输出属于正常情况。本地 18562 已占用时可把第一处端口改为 28562，并在浏览器使用对应端口。

```sh
ssh -N -L 127.0.0.1:18562:127.0.0.1:18562 root@10.42.0.15
```

② 在同一台电脑的浏览器打开 `http://127.0.0.1:18562/`。③ 回到 LuCI 获取 32 位一次性登录码，图中已遮挡。有效期 90 秒。过期时点「换一个码」，原码立即失效。

没有 LuCI 时，可以在路由器 SSH 终端执行以下命令。把 `awactl web-code` 返回的 `data.code` 值复制到浏览器，转发仍按上面的方法进行。

```sh
awactl web-enable --port 18562
awactl web-code
```

![Web 控制台的一次性登录](images/router-web-login.png)

① 输入登录码。② 点击 **安全登录**。浏览器会话保留在内存中，15 分钟后失效。浏览器页面中显示的通用命令在路由器上请换成 `awactl web-code`。

![查看设备、共享和设置](images/router-web-devices.png)

① **共享此设备** 管理路由器能向外提供的内容。② **查看共享** 是相反方向，查看伙伴允许路由器使用的服务。③ **设置** 可以切换模式和退出当前浏览器会话。

![共享设备页各入口](images/router-web-shares.png)

① **应用共享** 用于 Moonlight、远程桌面等预设。② **端口映射** 可只开放 NAS 的一个端口。③ **虚拟组网** 和 ④ **家庭内网** 用于虚拟 IP 或访问网段，需要额外检查内核模块、路由和[网关授权计划](../network.md)。⑤ 点对应服务右端箭头看详细权限。上方「允许远程访问」开关影响多项共享。

两端 LAN 重叠时，在网关仍填真实地址，例如 `10.42.0.20/32`。接收端添加「家庭内网」后，按[点对网图解](Advanced-mode-zh-CN.md)复制访问 IP。路由器作为接收端时，LuCI 的「本机入口」会列出已分配的访问网段。需要修改时先断开对应连接，用 `awactl network alias Servers auto` 调整，替换 `Servers` 为实际条目名，再按 `awa-network show` 重新核准。修改会使旧的启动摘要失效。

![在 Web 控制台创建单端口映射](images/router-web-map.png)

要在 Web 界面完成第 5 节，可直接选「端口映射」。已在 LuCI 创建过时无需重复添加。① 取名 `NAS-HTTP`，② 选 TCP，③ 固定地址输入完整的 `10.42.0.20:8080`，④ 打开 `Laptop`，⑤ 填 `120` 分钟，⑥ 点「创建共享」。访问时使用这次填写的名称。若只显示「保存为私有」，请检查有没有选择授权设备。

![检查并修改访问权限](images/router-web-permissions.png)

① **管理访问权限** 可调整允许的设备。② **停用** 保留配置。③ **删除** 需要重新创建才可再次使用。多个页面同时编辑时若提示配置已更新，请关闭弹窗，重新核对再保存。

![切换个人模式、退出浏览器和切换外观](images/router-web-settings.png)

① 切换个人或[高级模式](Advanced-mode-zh-CN.md)。② 使用完毕先点 **退出登录**。③ 深浅色设置只改变外观。回到 LuCI 点「关闭控制台」，或执行 `awactl web-disable`。在转发窗口按 Ctrl+C 结束 SSH。设备服务重启后也会关闭 Web 控制台。

## 7. 维护和排查

| 表现 | 核对步骤 |
| --- | --- |
| 看不到菜单 | 确认已安装 `luci-app-awaconnect` 和 LuCI，重启 rpcd，再重新登录。只读账号能看状态，修改需要该应用的写权限。 |
| 无法启动 | 运行 `/etc/init.d/awaconnect status`、`awactl status` 和 `logread -e awaconnect`。检查依赖、空间和架构。不要改成 root 运行，贴日志前请去掉隐私信息。 |
| 能连接设备，打不开 NAS | 先检查 NAS 自身监听和防火墙。确认路由器能访问目标，服务没过期，设备已授权，使用的是访问端本机入口。 |
| 可以在家使用，外网失败 | 查看实际网络、上游 NAT 和本地防火墙。没有可达候选地址时，单靠二维码无法保证跨网互通。参考[异地访问](Remote-access-zh-CN.md)。 |
| 想升级或卸载 | 先[备份](../recovery.md)。升级时一起替换主包及已装的附加包，保留身份目录。卸载前先移除不再需要的防火墙规则、停服务、取消自启，再按附加包 → 主包的顺序卸载。详见[平台说明](../platforms.md#openwrt)。 |

只用 SSH 时，`/etc/init.d/awaconnect enable` 设置开机自启，`start` 启动，`stop` 停止，`disable` 取消自启。把[命令行教程](Command-line-zh-CN.md)里的 `awaconnect` 换成 `awactl`，例如 `awactl pair`、`awactl watch` 和 `awactl network ls`。路由器上的网卡仍用管理员终端执行 `awa-network show` 核对完整计划，按[启动与固定批准](../network.md#openwrt-上一次启动和开机恢复)操作。

---

[返回目录](Home-zh-CN.md) · [下一篇](System-service-zh-CN.md)
