# Use LuCI and the local web console on OpenWrt

[简体中文](OpenWrt-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

You can share one application on a home NAS through the router. The NAS does not need AwaConnect. This walkthrough uses a router at `10.42.0.15`, a NAS listening on `10.42.0.20:8080` and a remote client named `Laptop`. Substitute your own addresses and names. **Test at home before switching to an outside network.**

| Task | Package | Where to work |
| --- | --- | --- |
| Run the background service and CLI | `awaconnect` for your exact ABI | SSH into the router and use `awactl` |
| Set autostart, pair, share services and review firewall rules | Add `luci-app-awaconnect` | Router administration → Services → AwaConnect |
| Use the device dashboard, sign into a center or edit access lists | Add `awaconnect-web` | Browser on your computer through SSH forwarding |

The optional interfaces share the same service, running as `awaconnect` with data in `/etc/awaconnect`. You can install either or both. The web console manages this router. Use the [center dashboard](Self-hosting.md) to manage accounts and approvals across devices.

Both the apk bundle and the standalone agent archive include this guide with screenshots. Extract the archive on your computer and open `docs/wiki/OpenWrt.md`. Only install the packages you need on the router.

## 1. Pick and install packages

The screenshots and commands below were checked in an OpenWrt 25.12.7 x86_64 virtual machine. The agent runs in Rust without a .NET runtime. Keep a local recovery path available. As an administrator, check the exact package architecture, writable storage and memory on the router.

```sh
cat /etc/openwrt_release
apk --print-arch
df -k / /tmp
free
```

| `apk --print-arch` output | Platform |
| --- | --- |
| `mips_24kc` / `mipsel_24kc` | MIPS32 big endian / little endian |
| `i386_pentium4` / `x86_64` | x86 / x64 |
| `arm_cortex-a15_neon-vfpv4` / `aarch64_generic` | ARMv7 hard float / ARM64 |

Stop if the firmware only has `opkg` or there is no exact match. Do not override the architecture. The APK files in the OpenWrt bundle are for routers. Install LuCI from your firmware feed first if needed. The add-on requires `luci-base` and `rpcd`. Web assets take about 5.1 MiB before filesystem overhead. Allow extra space for installation and upgrades.

1. [Verify](Updates.md) `AwaConnect-0.2.3-openwrt-apk.tar.gz` and extract it on your computer. Pick `awaconnect-0.2.3-r1.apk` from the matching ABI directory, the desired add-ons from `noarch`, and `awaconnect-openwrt.pub`. All packages must share the same version and revision.
2. Run these commands on the router. Keep this shell open. Transfer your selection into the printed directory, for example with an SCP client or `scp -O filename root@10.42.0.15:/tmp/awa.actualsuffix/` in another terminal.

```sh
umask 077
stage=$(mktemp -d /tmp/awa.XXXXXX) || exit 1
echo "$stage"
```

3. In the original shell, check the public key. Its SHA-256 is `75d89543671da310cce3a047cd186d9fa8c1aaa42758c83a982bbfe4143ba065`. Confirm it through an independent channel. Stop on mismatch.

```sh
cd "$stage" || exit 1
mkdir -m 700 keys || exit 1
mv awaconnect-openwrt.pub keys/ || exit 1
sha256sum keys/awaconnect-openwrt.pub
```

4. This installs all three components. Omit unwanted add-on filenames on the first line. The core package is required. Installation proceeds only after verification succeeds. The local package flag retains signature checking.

```sh
set -- ./awaconnect-0.2.3-r1.apk ./luci-app-awaconnect-0.2.3-r1.apk ./awaconnect-web-0.2.3-r1.apk
apk --keys-dir "$stage/keys" --no-network verify "$@" &&
  apk --keys-dir "$stage/keys" --no-network --force-non-repository add "$@"
```

5. After successful installation, run `/etc/init.d/rpcd restart`, sign back into LuCI and hard-refresh the page. Installing does not start the device service. If you added the web package to a running service, stop and start the device service once to load it. This briefly interrupts active sessions.

## 2. Start the device service

![LuCI Services menu, Start button and Start on boot](images/luci-start.png)

① In the router dashboard choose **Services → AwaConnect**. ② Click **Start** and wait for the green light. ③ Check **Start on boot** to let procd launch the service after a reboot. Unchecking affects the next boot. **Stop** immediately disconnects sessions. No separate Save & Apply step is required.

![Service version, pairing button and local web console](images/luci-home.png)

① Check the name, version and running state. ② Use **Pair a device** for a two-device setup. For an existing account or several devices, ③ enable the console and follow section 6 and [Personal mode](Personal-mode.md). The initial invitation button disappears after pairing.

## 3. Pair with a phone

![Set the lifetime and generate a QR invitation](images/luci-invite.png)

① Choose how long the pairing should last. ② Generate the QR code. On the same trusted LAN, open Devices on the phone, scan, verify the device name and fingerprint and send a request. If the IPv4 screen offers a QR response first, use **同一 Wi-Fi 或有公网入口？尝试直接发送** on that trusted LAN. The private invitation expires in ten minutes. You can read the full router ID with `awactl status | jsonfilter -e '@.data.id'`.

![Confirm only the request you initiated](images/luci-request.png)

The QR dialog switches to a confirmation prompt. If you closed it, select **Review request**. Check the device name. ① Type the **eight characters shown on the other device** and ② click **Pair device**. Choose ③ **Reject** for an unfamiliar request or mismatched code. Pairing authenticates the device. Each service still needs a separate grant.

## 4. Review the firewall only if connections are blocked

![The LAN row and the port review action](images/luci-firewall.png)

Skip this if the connection works. Check guest isolation first. When fw4 is active and direct sockets are listening, the panel shows the inbound firewall. ① For pairing at home, review **LAN**. ② Click **Review ports** for that zone. A zone that already accepts input needs no extra rule. The port numbers in these screenshots are specific to the test.

![Review the exact listener and choose whether to save a permanent rule](images/luci-rules.png)

① Check zone, protocol, IP family and actual port. ② Choose **Allow permanently** only when necessary. Closing the dialog leaves the firewall unchanged. **WAN permits public inbound traffic**. Use it only if you intend to accept direct internet connections. Keep LuCI, SSH, the console and NAS application ports private. LAN discovery stays in LAN. A firewall rule cannot provide a public address or guarantee traversal of upstream NAT.

- Inspect saved entries in **Network → Firewall → Traffic Rules**. Rules persist after a service stop or router reboot. Review port changes and confirm before replacing this application's rules in that zone. Click **Remove rules** when no longer needed and before uninstalling.
- Resolve pending firewall changes before trying again. In an interactive SSH session run `awactl firewall status`, then `awactl firewall allow lan` or `awactl firewall remove lan`. Review and answer `yes` to proceed.
- To scan again after closing the QR dialog, cancel the outstanding invitation and create a fresh one. You must still approve the requesting device.

## 5. Open the NAS from another computer

Check that `http://10.42.0.20:8080/` works at home first. Reserve the NAS address so a future DHCP lease cannot redirect traffic to a different device. In LuCI select **Share a service**.

![Share one TCP service with a specific device](images/luci-share.png)

1. ① Select **Custom TCP** and name it `NAS`. For Sunshine choose the Moonlight preset to manage its complete group of ports.
2. ② Enter `10.42.0.20`, the LAN IP of the machine hosting the app. On the router, `127.0.0.1` refers to the router itself.
3. ③ Enter `8080`. ④ Choose the verified `Laptop`. ⑤ Limit the grant to two hours for this example. ⑥ Review and confirm.
4. When the recipient gets a notification, open **Devices → OpenWrt → View shares**, choose `NAS` and use the **local entry point** displayed on the recipient. Alternatively, run this on the laptop and open `http://127.0.0.1:18080/` on that same computer. Substitute an unused high port if necessary.

```sh
awaconnect use OpenWrt NAS --port 18080
```

![Current connection, share controls and web login actions](images/luci-live.png)

① Check the live state and transport. Idle connections may be released and reopened on demand. ② Add another application. ③ **Remove share** revokes the grant. Once the recipient confirms withdrawal its local entry point closes. Try the address again to check. ④ Get a web login code. ⑤ Turn off the web console while keeping your shares available.

### Share subnets in LuCI

For a routed LAN, check TUN, `ip-full`, nftables, IPv4 forwarding and a specific route to each destination. Use v0.2.3 or later on the router, LuCI and the receiver. Single-port shares do not need these adapter steps. The LuCI screenshots below use demonstration data.

![Add private destinations in LuCI and select a source policy](images/luci-subnets.png)

1. In **Services → AwaConnect** select **Share subnets**. ① Enter private subnets or individual addresses or ② select known routes. Use `/32` for a single host.
2. Check the recipient, duration and share name. ③ The LAN normally sees the router address. Before preserving the source, [check the return path](Subnet-routing.md) to the client's virtual IP. Select extra protocols and LAN initiation separately if needed.
3. ④ Choose **Review**, verify the summary and select **Save and review adapter**. Saving a grant and starting its adapter are separate steps.

![Check interfaces and next hops, optionally restore at boot and start the adapter](images/luci-route-review.png)

1. ① Check all devices, real destinations, outgoing interfaces and next hops. For native source addresses, verify `returnRoute`. A missing route, a default route alone or a changed next hop requires a new review after correcting the route.
2. ② For a one-time start leave the box clear. To restore it after reboot, first enable **Start on boot** for the device service, then **Start this approved adapter on boot**. Each has its own approval.
3. ③ Select **Start adapter**. On the client, open the router's shares, add this network and start its adapter. Open the service at the displayed address. For conflicts see [address lookup](Subnet-routing.md).
4. **Stop adapter** removes this startup approval and keeps the share. **Edit subnets** disconnects this grant and requires another review. Refresh the client and add the revised network again. Remove the share to revoke access.

## 6. Use the router's web console

Install `awaconnect-web` and select **Enable console** in LuCI. If prompted, stop and start the device service to load the assets. By default the console listens on the router's loopback address `127.0.0.1:18562`. Browsing to the LAN address on that port will not work.

![SSH command, computer-side URL and masked login code](images/luci-code.png)

① Run the following on your **administration computer**. Substitute the router IP and verify the SSH host fingerprint on first connection. Leave the terminal open. A quiet terminal is expected. If local port 18562 is busy, replace only the first port with 28562 and use that local port in the browser.

```sh
ssh -N -L 127.0.0.1:18562:127.0.0.1:18562 root@10.42.0.15
```

② On that computer browse to `http://127.0.0.1:18562/`. ③ Return to LuCI for a 32-character single-use code, masked here. The code expires in 90 seconds. Generating a new code invalidates the previous one.

Without LuCI, run these commands in a router shell. Copy the returned `data.code` value to the browser. Use the same SSH tunnel as above.

```sh
awactl web-enable --port 18562
awactl web-code
```

![Web console sign-in](images/router-web-login.png)

① Enter the one-time code and ② click **安全登录** (sign in). The browser session stays in memory for 15 minutes. For the generic CLI command shown in the app, use `awactl web-code` on OpenWrt. The following screenshots show the Chinese device UI.

![The device page, inbound shares and settings](images/router-web-devices.png)

① **共享此设备** controls services offered by this router. ② **查看共享** shows the opposite direction, services the partner allows this router to access. ③ **设置** lets you change mode and sign out of the browser.

![Share presets, individual ports and routed networks](images/router-web-shares.png)

① **应用共享** has Moonlight and Remote Desktop presets. ② **端口映射** shares an individual TCP or UDP port. ③ **虚拟组网** and ④ **家庭内网** are for virtual IPs and routed subnets. Check required kernel modules, route conflicts and the [gateway authorization plan](../network.md) before enabling them. ⑤ The arrow beside a service opens its permissions. The remote access switch at the top affects multiple shares.

If both LANs overlap, share the real destination, for example `10.42.0.20/32`. The receiver can copy its access IP using the [illustrated subnet guide](Advanced-mode.md). When OpenWrt is the receiver, LuCI lists an assigned alias under **Local entry points**. Stop the link before changing it with `awactl network alias Servers auto`. Replace `Servers` with the entry name and review the new plan with `awa-network show`. Changing an alias invalidates the previous boot approval.

![Create one port mapping in the browser](images/router-web-map.png)

For a browser version of section 5, select **端口映射**. Skip this if you already created the mapping in LuCI. ① Name it `NAS-HTTP`. ② Choose TCP. ③ Enter the full target `10.42.0.20:8080`. ④ Select `Laptop`. ⑤ Enter `120` minutes. ⑥ Select **创建共享** (create share). Use this new service name on the recipient. If only **保存为私有** (save privately) appears, check that a recipient is selected.

![Manage, pause or delete a share](images/router-web-permissions.png)

① **管理访问权限** edits the recipient list. ② **停用** pauses the mapping while retaining its settings. ③ **删除** removes it. If another page changed the configuration, close and reopen the dialog to review before saving.

![Switch modes, sign out and change appearance](images/router-web-settings.png)

① Switch between Personal and [Advanced](Advanced-mode.md). ② Click **退出登录** to sign out. ③ Dark mode only affects appearance. Turn off the console in LuCI or run `awactl web-disable`. Press Ctrl+C in the forwarding terminal. Restarting the device service also closes the console.

## 7. Maintenance and troubleshooting

| Symptom or task | Checks |
| --- | --- |
| No menu entry | Check LuCI and `luci-app-awaconnect` installation. Restart rpcd and sign in again. A read-only user can see status. Changes require the application's write ACL. |
| Service will not start | Check `/etc/init.d/awaconnect status`, `awactl status`, `logread -e awaconnect`, storage, dependencies and ABI. Keep the dedicated user. Remove private data before sharing logs. |
| Device connects but the NAS is unreachable | Check that the router can reach the NAS, the application is listening, the grant is valid and the recipient is using its local entry point. |
| Only works at home | Check the actual network, NAT and firewalls. The QR code cannot guarantee a usable route across networks. See [Remote access](Remote-access.md). |
| Upgrade or remove | [Back up](../recovery.md) first. Upgrade core and installed add-ons together. Preserve the identity directory. Before removal, remove unwanted rules, stop the service, disable autostart, uninstall add-ons and then core. See [platform notes](../platforms.md#openwrt). |

For an SSH-only setup run `/etc/init.d/awaconnect enable` to enable autostart. Substitute `start`, `stop` or `disable` to start now, stop now or disable autostart. In the [CLI recipes](Command-line.md) replace `awaconnect` with `awactl`, for example `awactl pair`, `awactl watch` and `awactl network ls`. For a router adapter use the administrator's `awa-network show` review and [OpenWrt approval steps](../network.md#openwrt-上一次启动和开机恢复).

---

[Handbook](Home.md) · [Next](System-service.md)
