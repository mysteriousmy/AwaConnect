# Pair a computer and phone without a center

[简体中文](First-connection-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

Install the Android client and open AwaConnect on the computer. For a portable desktop, extract the entire archive into a new folder. Open **AwaConnect.exe** on Windows or run **`./AwaConnect`** on Linux from that folder. The app starts its own background service. Leave `agent` and `fonts` next to the executable.

Use a trusted LAN for the first attempt. A wired PC and a Wi-Fi phone can share a LAN. Guest isolation can block them.

With a center account, use [phone approval](Personal-mode.md) instead. This page covers independent peers.

## 1. Start an independent invitation on the PC

![Choice of login, independent pairing, QR recognition and settings](images/start.png)

**① 个人登录** is for a center account. Choose **② 独立配对** on the inviting computer. **③** opens the QR reader on the receiving device. **④ 设置** contains the connection and discovery preferences. If already enrolled, use the network switch in Settings. Switching networks ends current sessions and retains the other profile.

![Create the QR or import a file](images/invitation.png)

Choose a pairing lifetime of 24 hours, 7 days or 30 days. Select **① 生成邀请二维码**. Keep the invitation open. The invitation itself expires after ten minutes. **② 导入邀请或应答** is the manual exchange path. A new invitation invalidates the previous response.

## 2. Send the request from Android

Scan the entire code, including its white margin. If the camera is unavailable, choose the saved PNG on the phone. Check the name and fingerprint on the phone against the computer.

![Return the response or opt into direct delivery](images/pair-ipv4.png)

**IPv4 only, or no common public IPv6 candidate?** Verify the full invitation fingerprint first. Choose **① 生成应答二维码** or save the `.awapair` response file. Return it privately. On the computer choose **导入应答**, compare the full response fingerprint shown on the phone and confirm. Skip to step 4. This path starts no automatic hole punching. On a trusted shared Wi-Fi network or with a reachable public endpoint, **②** lets you try direct delivery.

![Send request or generate a manual response](images/pair-request.png)

With a public IPv6 candidate on both devices or after opting into direct delivery, tap **① 发送配对请求** once. If it cannot reach the computer, use **②** to return the response as a QR code or file.

## 3. Confirm on the computer

![Compare the displayed code before confirming](images/pair-confirm.png)

Compare **①** on the two screens. If they agree and you recognize the device, select **② 核对一致，确认配对** on the computer. Deny unexplained requests. Pairing establishes identity only.

## 4. Share, then connect

On the computer select **共享此设备 → 应用共享**, choose the running app and enable only the phone. See [examples](Remote-access.md). On the phone, a share notification can open the catalog. Tap **一键连接** to accept. Otherwise open the devices list.

![Phone can now connect to the paired computer](images/paired.png)

**① 连接** reads the computer's shared services. If you explicitly selected Connect and there is only one suitable app, the personal view can set up its entry immediately. A passive notification always waits for a choice.

## Add a second phone

On the paired computer open **我的设备 → 添加设备** and create a fresh invitation. Follow the same steps for each phone. Existing peers stay paired. Grant access to the new phone explicitly. Disconnecting ends the current connection only. To remove one pairing, open that device by name. Up to 64 independent peers can be stored.

## When automatic pairing fails

- After changing Wi-Fi, VPN, proxy or mobile networks, close the old invitation and generate a fresh one. Check that the computer firewall permits the agent on the trusted network.
- If automatic delivery is blocked, use option ② on the request screen. Send the encrypted pairing response back by a private channel. The inviter imports it and checks its fingerprint. Keep the original invitation valid until this finishes.
- For remote locations, set up trusted address discovery, a reachable endpoint or a helper. Swapping files cannot force a route through every NAT. [Troubleshooting](Troubleshooting.md) covers alternatives.

See [the equivalent terminal commands](Command-line.md).

---

[Handbook](Home.md) · [Next](Self-hosting.md)
