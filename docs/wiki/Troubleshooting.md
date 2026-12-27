# Troubleshoot the path in order

[简体中文](Troubleshooting-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

Start with one real request, for example a connection from your SSH client. Find the first step below that fails. Reinstalling or resetting the device erases useful evidence and can discard its identity.

## What does the status mean?

| Screen | Check next |
| --- | --- |
| 已配对 · 待连接 | Identity is known. Choose a running app on the host and grant access to this device. |
| 正在打洞 / 正在连接 | The agents are looking for a path. Wait for the progress window. A direct attempt can run for 30 seconds. |
| 已连接 · QUIC 直连 / TCP 直连 | An authenticated peer channel exists. A recent catalog request can keep a channel warm even if the app is idle. |
| 中继 | The encrypted connection passes through the indicated relay. Check quotas and availability. |
| 未连接 · 上次… | A previous session ended or an idle channel was released. Visiting a ready local entry triggers another connection attempt. |
| 入口就绪 | The local listener has bound its port. Check the remote service separately. |

![Device connection progress, current retry round and Cancel](images/punching.png)

Use **① 取消连接** to cancel the current attempt. Changing networks can invalidate an address or NAT mapping. A second attempt may reuse a fresh address. There is no permanent hole guaranteed by one successful attempt.

## Independent pairs after a network change

Select the peer's name, then **网络诊断** (network diagnostics). A website can show the IPv4 address used to access that website. QUIC also needs a reachable UDP port. A router or carrier may allocate different ports for different destinations.

![Update an existing pairing's address or open discovery settings](images/ipv4-path.png)

| Result | Next step |
| --- | --- |
| No public IPv4 for the peer | While a direct IPv6 or LAN path still works, choose **② 独立寻址设置** to prepare a backup. |
| Local address found but both devices have lost contact | On each new network use **① 更新连接地址**. Privately exchange and import both signed address codes. A valid pairing keeps its original identity and grants. |
| STUN unavailable, DNS failed or private address only | Check proxy and UDP rules. Try a trusted custom server or a helper. QR codes can still carry local and IPv6 addresses. |
| 曾验证可达 | A path was verified within the last 24 hours. A network change or expired mapping can invalidate it. Check **当前路径** during an application transfer for the current path. |

### Prepare a backup while connected

![Select automatic discovery and save on each device, or create a helper command](images/ipv4-options.png)

Update both clients and allow direct QUIC. Under **设置 → 独立寻址**, choose **① 自动** and **② 保存探测设置** on both devices. Discovery is off by default. Automatic mode uses [Cloudflare STUN](https://developers.cloudflare.com/realtime/turn/), which can see your public IP and UDP port. To use a server you trust instead, choose **自建**, enter its IPv4 endpoint and enable automatic probing.

Open the peer's shared services and leave the connection open for a few seconds. The devices use their existing encrypted QUIC channel to exchange candidates and verify a backup. STUN alone cannot introduce two disconnected devices.

### Use a shared helper when both endpoints move

Choose **③ 生成辅助节点部署命令** in the preceding screenshot. If you already have a trusted helper card, scan or paste it on both devices.

![Enter the host address, select a paired peer and copy the helper command](images/ipv4-helper.png)

1. Enter **① the public IPv4 address** of a reachable Linux host. The address shown is an example. Put the `awaconnect` client binary on that machine and allow TCP and UDP on port 7460.
2. Select **② paired devices** to include. The current device is included automatically. The command contains public device IDs. Keep all required IDs when updating the list.
3. Choose **③ 复制部署命令** and run it in the binary's directory on the server. Keep the process running and reuse the same `awa-helper` directory on restart. Scan or paste the same helper card on both endpoints and verify its fingerprint over a trusted channel.

The helper coordinates mutually authorized peers. Application data stays off the helper by default. A restricted endpoint can try a reverse QUIC connection to a reachable initiator. If both networks strictly filter incoming traffic or block UDP, a relay may still be necessary. Helper relay requires the server's `--relay` flag, both devices' consent and a transport policy permitting relay.

### Does the helper carry my stream?

While the application is sending traffic, check **网络诊断 → 当前路径** (current path). Both examples use a helper for discovery. Only the session on the right sends application traffic through it. These screenshots show isolated lab networks, so the displayed latency does not predict mobile performance.

| Direct path, helper for discovery | Relay path, helper for discovery and traffic |
| --- | --- |
| ![Helper address with a direct IPv4 QUIC session](images/ipv4-reverse.png) | ![Helper address with an independent relay session](images/ipv4-relay.png) |

## Both devices allow TCP but there is no TCP address

**Allowing TCP makes the peer listen. The other device still needs the correct reachable IP and TCP port.** A working UDP address is insufficient. Update both agents and restart the background services. A paired client can exchange listener information over an existing or temporary authenticated QUIC control channel. Pinning TCP keeps the application's data on TCP. If both peers allow simultaneous open, they can also try dialing each other.

1. On the same trusted LAN allow LAN rediscovery on both sides. Reopen the catalog. Check for guest isolation and host firewall restrictions.
2. If UDP is blocked before either side learns the address, exchange a current address update using **独立配对** or `awaconnect pair --peer Phone`. A helper or a public endpoint can assist. Even correct addresses can be unreachable behind restrictive NATs.
3. To prefer availability, choose **自动选择** on both ends, permit TCP and allow an approved relay where appropriate. A pinned protocol refuses alternative data paths. A relay-only setting needs a relay both ends can use.

## Other frequent issues

| Symptom | Action |
| --- | --- |
| Phone never receives pairing confirmation | Keep the invitation open, regenerate after switching networks and compare the code on the PC. Use [manual response](First-connection.md) when necessary. |
| Share notification arrived but no entry | Accept the application explicitly. If it was withdrawn, the agent removes the listener once it verifies the complete catalog. Check that both background versions are current. |
| Moonlight works only in split-screen | Allow background activity and check the [seven ports](Remote-access.md). Do not enable a VPN just to use this preset. |
| Can't start an Android network adapter | Accept the system VPN prompt, check for another always-on VPN, then retry. Single-app forwarding requires no virtual adapter. |
| No center after an update | Verify the service working directory, instance fingerprint and data path. If a new wizard appears unexpectedly, stop before initializing. |
| Lost the admin password | Run `./awaconnect-server admin-code --data ./data` as the owner of the same data directory. Use the code locally within 90 seconds. Change the password and store it safely. |

When asking for help include versions, OS, mode, recent network changes and the error text. Review `awaconnect diagnose` before sharing. Exclude full status, raw logs, endpoint addresses, QR images and any credentials.

## QR invitations in a terminal

With `no_candidates`, the agent has no address to offer. Check the network using `awaconnect diagnose` and try a trusted LAN. With `active_invite`, use the current invitation or run `awaconnect cancel-pair`. If the QR is clipped, replace it with a PNG using an unused filename. This invalidates the old invitation and response.

```bash
awaconnect pair --replace --png invite.png
```

[Boot service, login items and firewall prompts](System-service.md)

---

[Handbook](Home.md) · [Next](Home.md)
