# Moonlight, Remote Desktop, SSH and a NAS

[简体中文](Remote-access-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

Here **Desk** is the computer running the target app. **Phone** or **Laptop** is where you want to use it. Complete [pairing](First-connection.md) or [account enrollment](Personal-mode.md) first. AwaConnect forwards traffic. Your own applications still perform authentication.

## Stream from a home computer to Android

1. On Desk start Sunshine or another compatible host. Verify that it works locally. In AwaConnect choose **共享此设备 → 应用共享 → 串流**. Allow only Phone, then start sharing.
2. On Phone, look for the following catalog. If you do not see it, select **连接** or **查看共享** next to Desk.

![The incoming Moonlight offer and its one-click connection button](images/incoming.png)

3. Select **① 一键连接**. Check that the device has created the entire group. No system VPN is needed for application forwarding.

![Remote services button and local Moonlight entry](images/stream.png)

4. **①** opens the remote catalog. **② 本机入口** lists the local entry. Tap it to check three TCP ports (47984, 47989, 48010) and four UDP ports (47998, 47999, 48000, 48010). Both protocols use port 48010.
5. Switch to Moonlight **on Phone**. Add `127.0.0.1:47989` manually. Complete the separate Moonlight PIN prompt on Sunshine. The loopback address belongs to the phone running the client. Entering it on a different machine reaches that machine instead.
6. Try Wi-Fi first. Repeat on cellular data. Check the actual path and live traffic during streaming. If discovery works but video does not, check all four UDP listeners, background policy, host firewall and target service.

**Accessing from a second computer?** On that computer, run `awaconnect use Desk Moonlight`. Check the local listeners and Sunshine HTTP response separately. Use `awaconnect watch Desk` to inspect the active route and rates. [See the annotated terminal output](Command-line.md).

### If it works only with a floating window

Open **设置 → 后台运行 → 允许后台运行** on Android. Review the system prompt. If the manufacturer still suspends the service, use **应用详情** to allow background activity for AwaConnect alone. A visible notification is insufficient evidence that the listeners survived. Switching back to Moonlight is the practical test. Background access may use more battery.

## Other examples

| Goal | Share on Desk | Connect on Laptop |
| --- | --- | --- |
| RDP | **远程桌面** on a host that accepts remote desktop connections | Enter `127.0.0.1:23389` in the RDP client |
| SSH | **SSH** or `awaconnect share ssh --to Laptop --for 2h` | `awaconnect use Desk ssh`, then `ssh -p 24022 alice@127.0.0.1` |
| Local web service | `awaconnect share tcp://127.0.0.1:8080 --to Laptop --name Notes` | `awaconnect use Desk Notes --port 18080` and open `http://127.0.0.1:18080/` |
| NAS | A single app targeting `192.168.10.20`, or a [single-host route](Advanced-mode.md) | Use the local entry for an app or the IP shown on the receiving subnet entry. For overlapping LANs choose **查询虚拟 IP**. Preserve TLS hostname checks. |

Replace names, usernames and IPs. Do not expose RDP, SMB, SSH or Sunshine directly to the Internet for these examples. When finished, remove the share on Desk.

---

[Handbook](Home.md) · [Next](Advanced-mode.md)
