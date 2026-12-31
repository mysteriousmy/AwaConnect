# AwaConnect handbook

[简体中文](Home-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

**Start with one app on two devices.** In this guide the home computer is `Desk` and the second device is `Phone` or `Laptop`. Test on your own Wi-Fi first. Turn off Wi-Fi on the phone and repeat the test over mobile data before relying on it away from home.

![Personal mode on an enrolled home computer](images/home-hero.png)

## Which mode should I use?

| Situation | First guide | What you need |
| --- | --- | --- |
| Just a computer and a phone | [Independent pairing](First-connection.md) | A reachable path and access to both screens, at least during approval |
| Several personal devices | [Windows or Linux](Self-hosting.md), then [Personal mode](Personal-mode.md) | An administrator and a separate device account |
| Approve a computer without typing a confirmation code | [Use a phone as manager](Personal-mode.md) | A center account and a phone you control |
| A new Docker host or NAS | [Docker and Compose](Docker.md) | Linux x64 or ARM64 and a reachable DNS name or IP |
| A friend's device, separate trust policies or custom ports | [Advanced mode](Advanced-mode.md) | Device approval, verified identities and explicit grants |
| Reach multiple private subnets through one gateway | [Subnet routing and client IPs](Subnet-routing.md) | Linux or OpenWrt with routes to those destinations |
| A headless computer or a terminal paired with a phone | [CLI menu, QR exchange, live traffic and networks](Command-line.md) | The CLI archive or the agent in your desktop package |
| A home router | [OpenWrt](OpenWrt.md) | An exact ABI match and a way to recover the router |

## By task

- [Install Linux packages, run before login and manage permanent firewall rules](System-service.md)

- [Use Moonlight, Remote Desktop, SSH or a NAS](Remote-access.md)
- [Understand direct, relay, ready and connected states](Troubleshooting.md)
- [Virtual networks, home gateways and overlapping LANs](Advanced-mode.md)
- [Choose a theme, update, verify packages or restore access](Updates.md)

Gold numbers point to the controls discussed below each image. The screenshots come from separate demonstration profiles. Device names, invitations, fingerprints, ports and dates on them are examples. The labels are in Simplified Chinese. A narrow screen places navigation along the bottom.

## How to tell the steps apart

A **paired** device has a known identity. A **shared** service grants access to that application. A **ready** entry is listening on this device. **Connected** means a channel is available between the agents. Test the actual application to verify the complete path.

---

[Handbook](Home.md) · [Next](First-connection.md)
