# 组网和服务目录短验证

本轮使用临时身份和独立的 Linux 网络命名空间。未接入用户的网关或真实业务，也未将规则装入宿主网络。旧版的长稳、吞吐和成功率数据不能外推给本版。

## 验证过的行为

- [短验证](../../tests/AwaConnect.Lab/Mesh.cs) 用 Linux x64 NativeAOT 客户端、Rust Agent 和 .NET 中心。按设备查询只能看到该设备确实获准的条目。Moonlight 同时绑定七个端口，故意占用其中一个时整组失败，重启后仍保持一致。释放后能成组恢复。本机入口和局域网入口可分别停用，来源限制挡住第二个测试地址。更新授权后保留已绑定端口并拒绝旧共享码。
- UDP 回显覆盖空消息、1101、1392、4096、7300、16384 字节，经过直连及自建中继。另用[边界用例](../../tests/AwaConnect.Lab/NetworkChecks.cs)检查超过上限的请求与响应，后续合法消息可继续使用同一会话。重组单元用例覆盖乱序、重复、截断、超时和槽位上限。
- 两个隔离网络空间创建真实 TUN。直连和中继均能收发包含 1392 字节 ICMP 数据的 IPv4 包。网关后另设无客户端、无默认路由的 NAS，使用 nftables 默认拒绝转发的测试链，确认授权网段内的 ping 和 8192 字节 TCP 回显。启动计划与实际路由重叠时拒绝创建，停用后网卡和带标记规则撤除。新版接收端可在启动前选择独立的虚拟网段，见[网段重叠、双网关和无中心配对实测](virtual-networks.md#当前核对范围)。
- 在一侧可达、另一侧 UDP 映射随目的地变化的拓扑里，确认建立反向 QUIC，并校验实际路径为直连。没有测试运营商网络下的整体穿透率。
- 曾将 Rust 节点替换成 OpenWrt x86_64 目标程序，通过固件 musl 加载器在同类 Linux 网络空间执行核心组网用例。OpenWrt 的 shell 和 jsonfilter 使用固定输入检查计划变更拒绝。没有启动真实固件上的 procd、fw4 与物理网卡组合。
- Chromium 通过本机控制台完成登录，查看应用预设、点对网及服务目录，点击「一键连接」并用后台状态确认新监听。[可用服务](../media/catalog.png)、[应用预设](../media/preset.png)和[点对网](../media/network.png)来自临时测试设备。

## 短验证入口

按[构建指南](../build.md)准备 Linux x64 中心、桌面 Agent、Release Rust 程序和 Web。使用普通用户，需 Linux 非特权用户及网络命名空间、iproute2、nftables、ping、util-linux 和可用的 `/dev/net/tun`。浏览器步骤另需[浏览器依赖](README.md#浏览器与桌面)。

```bash
./scripts/verify.sh mesh
AWA_NETWORK_SMOKE=1 ./scripts/verify.sh web
AWA_SUBNET_SMOKE=1 ./scripts/verify.sh web
```

实际设备还需确认 Windows 的 Wintun 与 UAC、macOS 的 utun 与签名、Android VPN 授权和省电行为，以及各具体 OpenWrt ABI 的内核模块、闪存与防火墙配置。尚无 Sunshine 实际视频帧、游戏端到端时延、真实跨运营商或独立安全审计结论。
