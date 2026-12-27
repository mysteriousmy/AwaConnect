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
