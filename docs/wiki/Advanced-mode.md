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

![Read the available services from the device details sheet](images/advanced-peer.png)

On the receiving client choose **① 连接此设备** or **查看共享**.

![Create a local entry for the chosen offer](images/advanced-catalog.png)

**① 一键连接** creates the local entry. Confirm the displayed address. If the client is already listening on that port, pick another free one for a single service or RDP. Use a virtual network when a multi-port app needs fixed ports that are already taken.

## 3. Connect three peers

In personal mode on Desk choose **共享此设备 → 虚拟组网**. Select Laptop and Phone. On each receiver add the offered network. Inspect the adapter plan and start it locally on each device. A node can have one adapter with different peer routes. Granting both devices access to Desk does not grant Laptop access to Phone. Test each intended direction with a service bound to the virtual IP.

Use OS approval for TUN on Linux, Wintun with UAC on Windows, utun on macOS, or the system VPN dialog on Android. Stop a conflicting VPN first. Check routes and firewall rules before testing. A working network alone cannot open an application that is listening only on loopback.

## 4. Reach just the NAS

![Choose a narrowly scoped home LAN destination](images/advanced-network.png)

On a Linux or OpenWrt gateway directly attached to the private LAN, choose **点对网访问**. Enter **①** `192.168.50.20/32` for the one NAS at that address. This grant also reaches the gateway's virtual address. A whole `/24` would include other hosts. Check the client has no overlapping route. The gateway needs TUN, IPv4 forwarding and nftables. Review and start the local adapter plan. The final hop from the gateway to the NAS depends on the application's encryption.

To withdraw access, remove the affected peer or grant and verify the route disappears while other peers continue to work. [Detailed adapter commands and rollback](../network.md).

## 5. Local preview only

See the [virtual networking preview](../verification/virtual-networks.en.md) for dual stack, UDP discovery, the isolated Linux bridge and public IPv4 exits. These controls are absent from v0.1.2. Personal mode keeps the same steps.

---

[Handbook](Home.md) · [Next](Command-line.md)
