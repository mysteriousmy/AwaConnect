# Use one device account

[简体中文](Personal-mode-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

[Initialize the center and set a device account](Self-hosting.md) first. Make your usual Android phone the **manager**. When you sign in on another computer, scan its confirmation QR on the phone and tap **Confirm**. That saves typing an eight-digit code each time. For a setup without a center, use [independent pairing](First-connection.md).

## 1. Make the phone your manager

### Starting with an empty device list

![Show the center login QR, copy a center card or follow CLI instructions](images/center-add.png)

1. Open **添加设备 → ① 显示二维码** on the personal dashboard. Scan the login QR from the upper right of the AwaConnect home screen on your phone. Verify the center, fingerprint and account, enter the **device password**, name your phone and sign in. This QR fills the center and account only. You can also copy a card at **②** or expand the CLI instructions at **③**.
2. Open **确认设备** in the dashboard. Compare the pending request with the name and full device key fingerprint shown on the phone under **核对完整指纹**. Keep your administrator password for dashboard sign-in only.

![Confirm the phone and allow it to approve future applications](images/center-approve.png)

3. In **①**, enter the eight digits shown on the phone. Alternatively, use **②** to read its confirmation QR from a PNG. **Check ③ 允许这台设备确认以后的加入申请** to let this device approve future requests, then click **④ 确认加入**. Look for **管理设备** on the phone.

### If your phone has already joined

![Open the existing phone on the dashboard and choose Set as manager](images/manager-change.png)

In the center's personal dashboard open **我的设备**, select your phone, click **① 设为管理设备**, then **确认变更**. You can keep the same identity and settings. Only one device can approve requests. The former manager loses that role. If you lose your phone, revoke the old phone in the dashboard and choose a replacement.

## 2. Scan a new computer with your phone

![On the new laptop, show the confirmation QR and check the full fingerprint](images/center-confirm-code.png)

**New computer.** Open **个人登录**, enter the trusted center URL or card, the same device account and its password. Give the computer a recognizable name. After signing in, click **① 显示确认二维码** on the pending card. **② 核对完整指纹** shows its full device key fingerprint.

![Open the new request, scan the laptop screen or choose the image in Photos](images/manager-scan.png)

**Manager phone.** Under **我的设备 → 新设备申请**, tap **①** for your new computer. Choose **② 扫一扫** and point the camera at the computer screen. The scanner on the home screen works too. If the computer is elsewhere, send the image privately and select **③ 从相册识别**.

![Check the fingerprint and confirm, then find the online computer in the device list](images/manager-done.png)

The phone fills the code for you. Compare the name and **① device key fingerprint**, then tap **② 确认加入**. The computer appears online at **③**. Choose which apps to share with it next. **Approval alone grants no access to remote desktop or LAN services.**

| Purpose | Show the QR on | Scan it with |
| --- | --- | --- |
| Fill the center and account | Dashboard or an existing personal device | New device, then enter the device password |
| Approve a new device | The new computer under 显示确认二维码 | Manager phone, then explicitly confirm |

A confirmation code lasts ten minutes. Sign in again on the new device if it expires. For a missing request, check the center and account on both devices. The phone must be online and show **管理设备**. Dashboard approval remains available. Approve only your own requests and keep QR images private. The examples show expired codes from an isolated test.

To move an existing personal machine from advanced mode, choose **迁入已登记的设备** on the dashboard. Show the transfer code there and scan it on the old device. Keep guests in advanced mode.

## 3. Share the host

![Share this device, choose the peer, monitor traffic](images/personal-home.png)

On the home PC choose **① 共享此设备 → 应用共享**. **②** is the other computer on your account. **③** shows the current computer's last 60 seconds of traffic. Running a remote desktop server on the home computer is a prerequisite for this example.

![Traffic by peer](images/traffic-peers.png)

The top chart combines application traffic. ① Android and ② Windows show separate download ↓ and upload ↑ rates from this device’s perspective. Select a device name for its own 60-second history. This example uses independent pairing. Center accounts use the same display.

![Choose RDP, a receiver and optional offline access](images/personal-share.png)

Pick **① 远程桌面**. Enable **②** only for your laptop. Leave **③** off unless you want offline access. Select **④ 开始共享**. Other presets include SSH, VNC and Moonlight.

![The receiving computer can accept a new share here](images/shared-device.png)

A new share opens the **可用服务** window on the receiving client. Finish any active dialog first. Choose **① 一键连接**. Then point your RDP client at `127.0.0.1:23389` on that same computer. Use the host's operating-system credentials.

### Reach your home NAS while away

1. On the home Linux or OpenWrt gateway choose **共享此设备 → 家庭内网**. Share the actual NAS address `192.168.1.20/32` or the subnet you need. Select the receiver, review and start.
2. On the client, choose **查看共享** on the gateway, add the network and open its entry under **本机入口**. Review and start the adapter. On Android allow the VPN.
3. For a single host, use the access IP in the details. If both LANs use the same range, new receivers automatically pick another local prefix. For a subnet, choose **查询虚拟 IP**, enter the home device's real IP and copy the result. Keep the original port. See [overlapping networks with annotated examples](Advanced-mode.md).

For several destinations, enter a comma-separated list or choose from the gateway's routes. Add the share once and use the displayed address for each subnet. The default uses the gateway as source and permits client-initiated traffic with replies. See [multiple subnets in one share](Subnet-routing.md).

## 4. Remove access

![Add devices, manage advanced settings or stop one share](images/center-devices.png)

**①** starts another enrollment. **②** opens the advanced dashboard. **③ 停止共享** ends that grant. You can also disable or delete a share at the host. After the receiver retrieves a verified, complete catalog, it removes withdrawn entries and stops listening. A disconnected device can lag until it reconnects. To stop an entry only on the receiving device, remove the local entry there.

## When the center is offline

Select **离线访问** on the host for one share and one device. Choose 24 hours, 7 days or 30 days. Bring both devices online and wait for **可离线至** with an actual time. A pending sync does not grant offline use.

- Direct sessions can continue or reconnect within the existing grant until the earliest applicable expiry. Cached addresses, LAN discovery and a configured helper can assist. A grant does not reserve a public address.
- Without this permission, an established session has only its remaining short authorization, normally up to 120 seconds by default. New permissions, new devices and refreshed grants require the center.
- Losing the relay ends sessions over that relay. Applications may need to reconnect. When the center returns, the peers synchronize changes.
- During an outage a remote revocation may be delayed. Disable sharing at the resource host for an immediate local stop. Limit offline access to individual apps when possible.

---

[Handbook](Home.md) · [Next](Remote-access.md)
