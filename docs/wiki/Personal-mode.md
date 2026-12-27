# Use one device account

[简体中文](Personal-mode-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

Start from [an initialized center](Self-hosting.md). For two devices without a center see [independent pairing](First-connection.md).

## 1. Enroll a new device

![Center login QR, center card and command-line instructions](images/center-add.png)

On the personal dashboard click **添加设备**. Choose **① 显示二维码**. On the new device scan it, compare the center address and fingerprint, enter the **device password**, and pick a useful name. The login QR carries the center and account details. You still supply the password. Alternatively **②** copies a center card and **③** shows CLI instructions.

![Approval by digits, PNG, manager permission and explicit confirmation](images/center-approve.png)

Use the admin dashboard for the first request. Inspect the device and compare **①** with the eight digits on its screen within ten minutes. **②** reads the new device's confirmation PNG locally. Check the device fingerprint before approving. **③** is optional and empowers this device to approve future requests. Choose **④ 确认加入**. Repeat on the next device. An approved manager can also scan its confirmation QR.

Already have devices in advanced mode? Choose **迁入** for a device you own. The center shows a transfer code and the existing client reads it. This direction is reversed compared with a new-device approval. Leave guest devices in advanced mode.

## 2. Share the host

![Share this device, choose the peer, monitor traffic](images/personal-home.png)

On the home PC choose **① 共享此设备 → 应用共享**. **②** is the other computer on your account. **③** shows the current computer's last 60 seconds of traffic. Running a remote desktop server on the home computer is a prerequisite for this example.

![Choose RDP, a receiver and optional offline access](images/personal-share.png)

Pick **① 远程桌面**. Enable **②** only for your laptop. Leave **③** off unless you want offline access. Select **④ 开始共享**. Other presets include SSH, VNC and Moonlight.

![The receiving computer can accept a new share here](images/shared-device.png)

A new share opens the **可用服务** window on the receiving client. Finish any active dialog first. Choose **① 一键连接**. Then point your RDP client at `127.0.0.1:23389` on that same computer. Use the host's operating-system credentials.

## 3. Remove access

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
