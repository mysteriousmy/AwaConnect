# Advanced mode, virtual networks and subnet routes

[简体中文](Advanced-mode-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

Use this mode for guests, separate trust decisions, custom ports or virtual network rules. Switching the **个人模式** display setting changes the interface and preserves permissions. Switching the **network** changes the active identity and closes existing sessions.

## 1. Invite and verify a guest

![Issue an invitation, monitor relay and manage the center](images/admin-advanced.png)

In the center use **①** to create a one-time invitation for this device. **②** opens relay information and **③** opens center settings.

![Reveal the invite QR or download the invitation](images/admin-invite.png)

Use **①** for an invitation QR or **②** to download a private invitation file. Deliver it directly to the person operating the device. Ask them to check your center fingerprint by an independent channel, then redeem the invitation.

![Confirm that you compared the device fingerprint](images/admin-approve.png)

On the requesting device open **本机身份**. Read its full public fingerprint. Find that exact request in the center, confirm the match at **①** and approve with **②**. On both clients open the peer details, compare the other device's fingerprint and confirm trust. Device names can be reused. A shared service still needs a specific allow list.

![Relay session limits and save button](images/admin-quotas.png)

For a guest that needs relay, review **①** connection limits, bandwidth and monthly budget before using **②** to save. Revoking a device and editing its relay budget are separate actions.

## 2. Publish or connect to an application

![Add a mapping, select devices or edit preferences](images/advanced-home.png)

Open **③ 偏好设置** to change the interface, **① 添加映射** on the host to publish a mapping, or **② 我的设备** on the receiver to view an approved peer.

![Choose a preset such as RDP or Moonlight, then name it](images/advanced-preset.png)

Use **①** to choose the app and **②** to give it a recognizable name. Review the target IP and ports, turn on only the intended device, then create the share. For a single custom port select TCP or UDP and give the exact host-side IP and port. Keep the client listener on loopback unless you have separately reviewed the LAN exposure.

![The same-port switch below the target address of a custom TCP share](images/same-port.png)

Turn on **两端端口一致** to request the same port on the receiver. For example, if you share `127.0.0.1:8123`, a one-click connection or a blank local port tries `127.0.0.1:8123` first. If the port is busy or unavailable, the system assigns a free port. Check **本机入口** on the receiver for the actual address. An explicitly chosen local port always takes priority.

This option is off by default and applies to custom single-port TCP and UDP shares. For an existing share, open **管理访问权限** to change it. Update both peers to use this preference. Older receivers can still connect from the device's shared services list with their usual port selection.

![Read the available services from the device details sheet](images/advanced-peer.png)

On the receiving client choose **① 连接此设备** or **查看共享**.

![Create a local entry for the chosen offer](images/advanced-catalog.png)

**① 一键连接** creates the local entry. Confirm the displayed address. If the client is already listening on that port, pick another free one for a single service or RDP. Use a virtual network when a multi-port app needs fixed ports that are already taken.

## 3. Who can reach whom in a three-device network?

![Enable a laptop and phone with member access initially off](images/family-isolation.png)

On the home PC in personal mode choose **共享此设备 → 虚拟组网**. Select **①** the laptop and **②** the phone. Two phones work the same way. **③ 允许成员互访** appears once you select at least two peers.

![Member forwarding on, optional direct paths under advanced settings, and adapter review](images/family-forward.png)

| Goal | On the home PC | Path |
| --- | --- | --- |
| Both devices can reach only the home PC | Leave **① 允许成员互访** off | Each talks to the PC separately |
| All three devices can reach each other | Enable **①** and keep other defaults | The PC forwards unicast between members |
| Prefer a direct connection between members | Enable **①**, expand **高级选项**, then turn on **② 优先直连** | The PC coordinates QUIC and forwards traffic if that path fails |

1. Choose **③ 保存并检查网卡**. Review the plan and start the adapter. Select only mutually trusted members since services on virtual addresses may become reachable.
2. On both receivers, connect to the PC and add the network. Each device reviews its own routes and starts its adapter or system VPN. Members need no separate pairing or approval of each other.
3. Find the **virtual IPs** in the network details. On the phone open a service on the laptop using its virtual IP. The IP stays the same across direct and forwarded paths. Keep the PC online. Direct mode discloses connection addresses to the peers.

Linux uses TUN, Windows uses Wintun with UAC, macOS uses utun and Android uses the system VPN. Stop a conflicting VPN first. For a service listening only on loopback, or for Moonlight alone, see [app forwarding](Remote-access.md).

## 4. Reach one NAS or another private subnet

![Specify a single address or a narrowly scoped destination network](images/advanced-network.png)

On a Linux or OpenWrt gateway choose **共享此设备 → 家庭内网** in personal mode or **添加映射 → 点对网访问** in advanced mode. The gateway needs TUN, IPv4 forwarding, nftables and a working route to the destination.

- **One NAS.** Enter `192.168.5.20/32` at **①**, allowing only the phone. Review and start both adapters. Use the IP shown on the receiver. It remains `192.168.5.20` when free. Use application encryption on the final hop.
- **Another subnet.** If the PC has address `192.168.10.20`, first verify a specific route via `192.168.10.1` to `192.168.5.0/24`. Then share that subnet. A default route alone is insufficient. Destination firewalls still apply.
- **Scope.** The personal LAN grant excludes services on the gateway itself. A two-device subnet grant in advanced mode also reaches the gateway's virtual address. On withdrawal, check that the route disappears.

### More than one subnet or a different source policy

Select one or more private destinations, including individual `/32` addresses. Check each egress interface and next hop on the gateway. To log virtual client IPs, prepare an explicit return route and select **保留源 IP**. Custom IPv4 protocols and inbound initiation have separate controls. See [subnet routing and return paths](Subnet-routing.md) before enabling them.

### When both LANs use 192.168.1.0/24

Update the receiving client to v0.2.2 or later to use **查询虚拟 IP** (look up a virtual IP). A gateway that already shares a subnet can stay on its existing version. The NAS and other LAN hosts need no AwaConnect installation. Back up the receiver's configuration before upgrading. Older clients may reject a saved alias.

1. On the home gateway share the **real** LAN, `192.168.1.0/24`. Authorize only your computer or phone and start the gateway adapter. Use `192.168.1.20/32` if the NAS is the only destination you need.
2. On the receiving device, open the gateway's **查看共享** and add the network. On first import AwaConnect checks local routes and saved local access prefixes. It keeps the real addresses when they are free and selects an unused local prefix when they overlap.
3. Open the entry under **本机入口** in personal mode or **服务映射** in advanced mode. Check **① 本机访问网段** for the local prefix. Choose **查询虚拟 IP**, enter the real LAN address at **② 对方内网 IP** and copy the result at **③**. For a single-host grant, copy **本机访问 IP** directly.
4. Choose **检查并启动**, review the routes and start the adapter or Android VPN. Enter the copied IP in your browser, file manager or remote desktop client. Keep the original port. The Web console provides adapter arguments for local execution on the receiving device.

![Find and copy the local IP for one remote host](images/subnet-lookup.png)

If this device shows `10.230.1.0/24`, all three destinations below can be used at once. Check the actual prefix on each receiving device.

| Destination | Real address | Enter on the client |
| --- | --- | --- |
| Local device | `192.168.1.20:8080` | `192.168.1.20:8080` |
| Home NAS | `192.168.1.20:8080` | `10.230.1.20:8080` |
| Another home computer | `192.168.1.21:8080` | `10.230.1.21:8080` |

**本机虚拟 IP** identifies the receiving device itself. Use the translated addresses for hosts behind the gateway. Lookup calculates an address locally without checking whether the host is online. Reserve your NAS address in DHCP so it keeps pointing to the same device.

### Switching Wi-Fi or choosing a prefix

Stop this connection and choose **检查并启动**. If the saved route now overlaps, select **自动换用虚拟网段**. To choose a prefix manually, open **改用虚拟网段** or **设置访问网段**.

![Change or remove a local subnet alias before starting the adapter](images/subnet-alias.png)

- **① 换一个虚拟网段** picks another free prefix. Keep distinct prefixes for two gateways sharing identical networks.
- At **② 自选虚拟网段**, enter a free private network with the same prefix length, such as `10.240.1.0/24`. Choose **③ 使用此网段**, review and start. This preference is saved on this receiver.
- **④ 恢复原内网地址** restores the original addresses once they are free. Update any saved bookmarks after changing the prefix.

The mapping covers IPv4 TCP, UDP and ping. DNS, embedded links and certificate names are unchanged. If an application requires a hostname, resolve it to the translated IP on this device and keep certificate checks enabled.

## 5. Dual stack, discovery and exits

![Dual stack, discovery and the optional MTU field in the advanced network dialog](images/advanced-stack.png)

Upgrade both peers. In advanced mode choose **添加映射 → 家庭网络** or **双机组网**, then expand **高级选项**. Leave IPv4 selected for a regular network.

| Option | Use it for |
| --- | --- |
| **① 双栈** | An additional IPv6 host route per authorized peer. The underlying transport can independently use IPv6 |
| **② 双栈与发现** | Limited UDP broadcast, mDNS and selected multicast. If discovery fails, enter the virtual IP manually |
| **③ MTU** | 1420 by default, adjustable from 1280 to 1500. A shared adapter uses the smallest value |
| 隔离网桥 | A dedicated TAP bridge between two Linux or OpenWrt hosts. Carries restricted traffic only. Keep it off physical LANs |
| 公网出口 | A Linux or OpenWrt gateway provides public IPv4 egress to Android or one separate non-root Linux UID, with explicit local approval |

IPv6 and DNS settings remain unchanged. There is no kill switch. Disconnecting restores the original route. See the [route limits and commands](../verification/virtual-networks.en.md) and [adapter guide](../network.md).

---

[Handbook](Home.md) · [Next](Command-line.md)
