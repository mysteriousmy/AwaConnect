# Stream from a PC to Android

[简体中文](Android-zh-CN.md) · [Handbook](https://mysteriousmy.github.io/AwaConnect/index.html)

This example uses the CLI on **Desk** and the app on **Android**. The [illustrated pairing guide](https://mysteriousmy.github.io/AwaConnect/first-connection.html) shows the desktop equivalent. Replace the example names and addresses with the ones on your screens. The screenshots show the Chinese app and English Android permission dialogs.

## 1. Find the computer

Get the Android package on the [downloads page](https://mysteriousmy.github.io/AwaConnect/downloads.html). Most phones use arm64. Verify the signing certificate before installing. To keep the existing device identity, update in place.

For the first connection, put both devices on the same trusted LAN. On the computer run the following commands. The second one prints a private invitation QR code valid for ten minutes.

```bash
awaconnect start --name Desk
awaconnect pair
```

![① Allow nearby devices if prompted to discover and contact computers on your LAN](images/android-nearby.png)

![② Tap the QR icon at the top of the phone home screen](images/android-start.png)

Some versions ask for notification permission. Grant it to see service status in your notification shade. Share the invitation only with the device you intend to pair.

## 2. Scan and compare

![③ Scan with the camera or choose 从相册识别 to open a saved image](images/android-album.png)

If the QR does not fit in your terminal, use `awaconnect pair --replace --png invite.png` and send the original image to the phone privately. The image picker works without camera permission. This command replaces the old invitation. Choose a new filename if the image already exists.

Check the computer name and fingerprint and tap **发送配对请求** (send request). Run `awaconnect ls` on Desk. Compare all eight characters on both screens. Only when they match, run `awaconnect accept <code>` with the actual code in place of the brackets and text. Cancel an unexpected request. If delivery times out, see [manual response](https://mysteriousmy.github.io/AwaConnect/first-connection.html).

## 3. Share Moonlight with one phone

Check that a streaming host such as Sunshine works on Desk. Tap **连接** (connect) on the phone and wait for **已连接** (connected). Look up the actual phone name with `awaconnect ls`. Share the streaming ports for two hours.

```bash
awaconnect share moonlight --to Android --for 2h
```

![④ The new offer opens the available services panel. Tap 一键连接 to connect](images/android-new.png)

![⑤ Open the local entry under 本机入口 when its status reads 入口就绪 (ready)](images/android-connected.png)

If you were paired but disconnected, tap **连接** or **查看共享** to fetch current offers. The panel only displays authorized services. You choose whether to open the local ports.

## 4. Switch to Moonlight

![⑥ Copy Moonlight 地址. ⑦ Select 允许后台运行 to request background access](images/android-stream.png)

![⑧ Choose Allow if you need the app in the background. This may use more battery](images/android-power.png)

In Moonlight **on the same phone**, tap **+** to add a host manually. Paste the address shown, here `127.0.0.1:47989`. Follow the host PIN prompt the first time. Application forwarding works without the system VPN. Virtual networking requests VPN permission separately.

Completely minimize AwaConnect and try connecting. If streaming works only with the app in a floating window, open **本地访问 → 应用详情** and check your device's battery settings. Some vendors label this **Allow background activity** or **Unrestricted**. Apply the change only to AwaConnect. Under memory pressure Android can still reclaim the process. Reopen the app and check the local entry before trying again.

## 5. Revoke access

Run `awaconnect unshare moonlight` on Desk. Keep the devices connected until the phone receives the change.

![⑨ The active group has three TCP and four UDP listeners](images/android-ports.png)

![⑩ After the last offer is withdrawn, the entry below the chart disappears. The devices are still connected](images/android-revoked.png)

**Connected** describes the link between devices. **Ready** means a local app can use a forwarded address. The link can stay up after you stop sharing. You can offer a service again while the pairing is valid.

See [Remote Desktop, SSH and NAS](https://mysteriousmy.github.io/AwaConnect/remote-access.html) for more examples or [Advanced networks](https://mysteriousmy.github.io/AwaConnect/advanced-mode.html) to share a subnet.
