<p align="center"><img src="assets/awaconnect.svg" width="78" alt=""></p>
<h1 align="center">AwaConnect</h1>
<p align="center"><strong>English</strong> · <a href="README.zh-CN.md">简体中文</a></p>
<p align="center"><strong>Reach your own devices from a phone, a laptop or a terminal.</strong></p>
<p align="center">
  <a href="https://mysteriousmy.github.io/AwaConnect/">Website</a> ·
  <a href="https://mysteriousmy.github.io/AwaConnect/downloads.html">Download</a> ·
  <a href="https://mysteriousmy.github.io/AwaConnect/guide.html">Illustrated Wiki</a> ·
  <a href="https://github.com/mysteriousmy/AwaConnect/archive/refs/heads/gh-pages.zip">Offline guide ZIP</a> ·
  <a href="docs/wiki/First-connection.md">Pair two devices</a> ·
  <a href="docs/wiki/Remote-access.md">Stream with Moonlight</a> ·
  <a href="docs/wiki/Command-line.md">CLI</a> ·
  <a href="docs/wiki/Troubleshooting.md">Troubleshooting</a>
</p>
<p align="center">
  <a href="https://github.com/mysteriousmy/AwaConnect/actions/workflows/ci.yml"><img alt="Tests" src="https://github.com/mysteriousmy/AwaConnect/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/mysteriousmy/AwaConnect/releases/latest"><img alt="Latest stable version" src="https://img.shields.io/github/v/release/mysteriousmy/AwaConnect?color=139889"></a>
  <a href="LICENSE"><img alt="MITNC 1.0" src="https://img.shields.io/badge/license-MITNC--1.0-315c86"></a>
</p>

AwaConnect is a self-hosted remote access and virtual networking tool. Share a single application, connect several devices on a private network, or reach a NAS behind your home gateway. Pair two devices directly, or run a small center for accounts, device approval and relay. **You choose which device can use each service.** The receiving application connects to a local address.

![AwaConnect dashboard with the live traffic graph, devices and active application connections](docs/wiki/images/dashboard.png)

The current UI is in Simplified Chinese. The English Wiki pairs the labels you'll see with numbered screenshots. The short CLI help is bilingual. To read offline, extract the guide ZIP and open `guide.html`. Search and image zoom work offline. The [Markdown guide](docs/wiki/Home.md) is also available in this repository.

## Choose a starting point

| I want to… | Start here |
| --- | --- |
| Try two devices without a server | [Scan an invitation and complete the reply](docs/wiki/First-connection.md) |
| Reach a home PC while away | [Personal mode](docs/wiki/Personal-mode.md) and [Sunshine / Moonlight, RDP or SSH](docs/wiki/Remote-access.md) |
| Host a private center | [One-step Docker Compose setup](docs/wiki/Docker.md) or [the Windows and Linux setup wizard](docs/wiki/Self-hosting.md) |
| Use a headless Linux PC or router with an Android phone | [CLI recipes](docs/wiki/Command-line.md), [Android walkthrough](https://mysteriousmy.github.io/AwaConnect/android.html) and [OpenWrt installation](docs/wiki/OpenWrt.md) |
| Share a home NAS or connect several peers | [Virtual networks, restricted subnets and separate grants](docs/wiki/Advanced-mode.md) |
| Reach multiple routed networks through one gateway | [Choose subnets, preserve client IPs and restrict protocols](docs/wiki/Subnet-routing.md) |
| Keep working during a center outage | [Set offline permissions before leaving home](docs/wiki/Personal-mode.md#when-the-center-is-offline) |

## Installation

Download a matching file from [Releases](https://github.com/mysteriousmy/AwaConnect/releases/latest). Except for pacman packages, the table shows the suffix after `AwaConnect-<version>-`. Files ending in `.minisig` are detached signatures. See [verification and upgrades](docs/wiki/Updates.md) before installation.

| System | File to choose | Launch |
| --- | --- | --- |
| Windows x64 / ARM64 | `win-x64-setup.exe` or `win-arm64-setup.exe`, also portable ZIP | Install and launch AwaConnect, or extract the entire ZIP into a folder and double-click **AwaConnect.exe** there. |
| Linux x64 / ARM64 | `linux-x64.AppImage`, `.deb`, `.tar.gz`, also `arm64` | Make the AppImage executable, use the application menu after installing, or extract the tarball into its own folder and run **`./AwaConnect`**. |
| Arch Linux x64 / ARM64 | `awaconnect-bin-<version>-1-x86_64.pkg.tar.zst` or `aarch64` | Install the downloaded file with `sudo pacman -U ./<filename>`. |
| macOS Intel / Apple silicon | `osx-universal.dmg` or universal ZIP | Copy AwaConnect.app into Applications. The universal build is ad hoc signed, without Apple notarization. |
| Android | `android-arm64.apk` for most phones, `android-x64.apk` for x86-64 | Check the signing certificate. Install in place to keep pairings. |
| Headless | `linux-x64-cli.tar.gz`, `win-x64-cli.zip` or `osx-arm64-cli.zip`, both CPUs on all three systems | Run `awaconnect -h`. No desktop or web server is required. |
| Linux center · x64 / ARM64 | `linux-*-server.tar.gz` | Run `sh start.sh connect.example.org` for Docker Compose or `./server/awaconnect-server` for the native wizard. |
| Windows center · x64 / ARM64 | `win-*-server.zip` | On Windows 11 or Server 2022 and later, run `server\awaconnect-server.exe`. No separate .NET runtime or Wintun is needed. |
| OpenWrt | `openwrt-apk.tar.gz` for signed packages or one of six ABI archives | Choose the exact package ABI. [LuCI and Web console](docs/wiki/OpenWrt.md) |

The desktop app starts the bundled agent automatically and reuses it when you reopen the window. Closing the window leaves connections running. Keep the `agent` and `fonts` folders beside the launcher. If you deliberately stopped an installed system service, you can start it again from the app. The `help` folder contains guides and licenses.

The full desktop archive includes an optional loopback WebAssembly console. The `*-lean.*` archive omits those assets. Both include the background service and CLI. The center has its own embedded React administration page.

Linux desktop and CLI target glibc 2.27, including Ubuntu 18.04. We tested the x64 installer, direct connections, Wintun, boot service and persistent firewall rules in a Windows 7 SP1 VM. Wintun requires system updates on Windows 7. Native Windows 7 hardware, old GPUs, and individual router models vary. Read the [platform notes](docs/wiki/Updates.md#compatibility) before relying on an older system. Windows builds use UPX with CFG disabled. You can build uncompressed binaries with CFG enabled.

## Highlights in v0.2

- **[v0.2.3](docs/releases/v0.2.3.md) · Add several LANs in one step.** Select routes on a Linux or OpenWrt gateway or paste a list such as `172.24.10.0/24, 172.24.30.25/32`. The client adds one network. Keep SNAT for everyday use, or preserve the client's virtual IP with a return route and choose IPv4 protocols and direction. Both peers need v0.2.3 for the new options. [Illustrated steps](docs/wiki/Subnet-routing.md) · [LuCI](docs/wiki/OpenWrt.md) · [Test results](docs/verification/virtual-networks.en.md)
- **Use the terminal in v0.2.3.** Alacritty arrow keys work in both cursor modes. Pick and edit multiple routes, look up a host or change one alias from the [keyboard menu](docs/wiki/Command-line.md). For a custom TCP or UDP share, try `--same-port`. The CLI also shows the path used by running applications separately from the path used to fetch shares.
- **[v0.2.2](docs/releases/v0.2.2.md) · Reach a home NAS even when both LANs use the same addresses.** If both networks have a host at `192.168.1.20`, keep that address for the local device and use an address such as `10.230.1.20` for the NAS. One Linux or OpenWrt gateway can share several hosts. [Look up a host](docs/wiki/Advanced-mode.md#when-both-lans-use-1921681024)
- **Reconnect and share ports.** Automatic mode checks for a direct QUIC path on reconnect and follows the initiating device’s retry setting. Custom TCP and UDP shares can try the same port on both ends and fall back to a free port. [Connection details](docs/wiki/Troubleshooting.md)
- **[v0.2.1](docs/releases/v0.2.1.md) · Work from a terminal.** Start `awaconnect` for a keyboard menu or use one-shot commands. Pair with a phone, check Sunshine, watch traffic by device and start a saved virtual network by name. [Illustrated CLI guide](docs/wiki/Command-line.md)
- **Direct connections through changing IPv4 mappings.** In an [isolated test with two NAT layers on each side](docs/verification/ipv4-resilient.md), 597 of 640 center-coordinated trials connected directly with a 16,384-port pool per side. The other 43 used a relay. The test required TCP and UDP echo over authenticated QUIC. Public network results vary.
- **Streaming and visibility.** The center can relay via QUIC or HTTP/2. The home page shows aggregate and per-device traffic. Check the path and the actual Moonlight listener before connecting.
- **One PC and several phones.** Add independent peers without removing the previous phone. [Enable member access](docs/wiki/Advanced-mode.md) only for devices you want to reach each other. Forwarding and direct paths use the same virtual IPs.

## First connection

**Have a center?** [Make your phone the manager](docs/wiki/Personal-mode.md). Sign in on a new computer, open **显示确认二维码** and scan it with your phone. Check the name and fingerprint, then tap **确认加入**. Skip to step 3.

1. **Without a center**, generate a QR under **独立配对** on the host. Keep the invitation open and scan it on Android.
2. On a reachable network, send the request and compare the codes before confirming on the host. For IPv4 across networks, return the reply QR or file privately. Import it on the host and check the full fingerprint. Invitations last ten minutes. Pairings last one, seven or thirty days.
3. Select **共享此设备** (share this device), choose an app and enable only the intended peer. For a first test, share SSH on a machine already running an SSH server.
4. On the other device, accept **一键连接** (connect) in the available services window. Use the displayed loopback address, for example `ssh -p 24022 alice@127.0.0.1`. Your application's own login still applies.

If you switch between Wi-Fi and mobile data, you can enable **设置 → 独立寻址 → 自动** on both devices. While a direct IPv6 or LAN QUIC connection still works, they can verify a backup IPv4 address. Public probing is off by default.

If both devices move and all old addresses expire, [exchange address codes or use a self-hosted helper](docs/wiki/Troubleshooting.md#independent-pairs-after-a-network-change). Pairing again is unnecessary while trust is valid. Restrictive networks may still require [a center with relay](docs/wiki/Self-hosting.md) or an explicitly authorized helper relay.

## A terminal on one side, a phone on the other

Run `awaconnect` for the interactive menu. You can also run each step directly on your home computer.

```bash
awaconnect start --name Desk
awaconnect pair
# Scan with Android. On a direct request, compare both screens and enter the matching code.
awaconnect ls
awaconnect share moonlight --to Phone --for 2h
awaconnect watch Phone
```

Use the phone's actual name from `ls`. If the QR will not fit, enter a new PNG path when prompted. On IPv4 across networks [return the reply QR or file](docs/wiki/Command-line.md) and verify its fingerprint. On Android open the share and add `127.0.0.1` in Moonlight.

On another computer use `awaconnect use Desk Moonlight` to open or reuse the listeners and check Sunshine. `awaconnect watch --json` produces a stream of snapshots for scripts. For a saved network, review the routes with `awaconnect network up Home`. Use `awaconnect update --check` to see release notes.

![CLI live rates, new share notification and per-device latency on an isolated demo network](docs/wiki/images/cli-watch.png)

## Run at boot

On the desktop open **设置 → 启动与防火墙**. Install the boot service to keep the computer reachable before sign-in. The separate login item can open the window when you sign in. On a headless machine check `awaconnect system` and run `awaconnect service install` as the existing profile owner.

When the local firewall is active, review the actual inbound listeners and scope. Approved rules persist across restarts. See [installation, sign-in startup and firewall rules](docs/wiki/System-service.md) for commands and removal.

## Host a center

### Docker Compose on Linux

For a **new** center, replace `connect.example.org` with a DNS name or IPv4 address your devices can reach. On an x64 or ARM64 Docker host with the Compose plugin, download and inspect the [installer](https://mysteriousmy.github.io/AwaConnect/docker/install.sh), then run it once.

```sh
curl -fsSL https://mysteriousmy.github.io/AwaConnect/docker/install.sh -o install.sh
sh install.sh connect.example.org
cd awaconnect-center
docker compose ps
```

Already have the verified Linux server archive? From its extracted root just run `sh start.sh connect.example.org`. Both paths build the image locally and initialize SQLite. Device ports **TCP 7443, UDP 7443 and UDP 7444** are published on all IPv4 interfaces for a remote host. The console stays on [127.0.0.1:7450](http://127.0.0.1:7450/). Save the **admin** password from `.secrets/admin` and the separate **devices** password from `.secrets/personal` in a password manager. Approve each device in the console.

To choose the site name, accounts, storage and limits yourself, copy `example.env` to `.env`, set permissions to `600`, fill in the host, bind address and passwords, then run `docker compose up -d --build --wait`. See the [illustrated Docker guide](docs/wiki/Docker.md) for password files, external databases, plain Docker, QUIC relay settings and upgrades. Existing instances keep their configuration.

### Windows or Linux without Docker

Run `.\server\awaconnect-server.exe` on Windows or `./server/awaconnect-server` on Linux from a private working directory. Both use `./data`. Open [127.0.0.1:7450](http://127.0.0.1:7450/). **The first person with access can create the administrator.** For a remote host use an SSH tunnel or a protected management network during setup.

The wizard defaults to SQLite. Advanced setup supports MySQL, MariaDB and PostgreSQL. Set a client-reachable device address and listener. Fresh installs of the updated center use TCP 7443 for control and fallback relays, UDP 7443 for discovery and UDP 7444 for QUIC relay. Updated clients can also use that UDP port to compare IPv4 mappings without a third-party service. On existing instances, enable it under **实例设置 → QUIC 中继** and allow the UDP port. Keep these separate from the management website. [Full setup with screenshots](docs/wiki/Self-hosting.md).

![Self-hosted center with three example devices and two shares](docs/wiki/images/center-hero.png)

## How connections work

- **Control and data.** The desktop can close while its agent keeps listening. The UI and CLI use the same local identity. On Android, allow background operation when switching apps.
- **Paths.** Direct QUIC is preferred. Allow authenticated TCP, pin a direct transport, or use a relay. Network changes can require fresh address discovery. A ready local port doesn't guarantee that the target app is running.
- **Access.** Adding a device doesn't publish a service. A new share opens a preview. The receiving user chooses whether to bind local ports. A verified withdrawal releases those ports.
- **Outages.** A synchronized offline grant lets already authorized peers reconnect directly until it expires. Revocations can also be delayed until sync or expiry. A relay connection depends on its relay.

## Build from source

Open [AwaConnect.slnx](AwaConnect.slnx) for the C# projects targeting .NET 11. Run Cargo commands from the repository root using the [Rust workspace](Cargo.toml).

| Component | Source |
| --- | --- |
| Device service and CLI | [NativeAOT host](src/Agent) · [Rust transport, CLI and OpenWrt agent](src/Core) · [Protocol](src/Protocol) |
| Clients | [Shared AwAUI views](src/UI) · [Desktop](src/Desktop) · [Android](src/Android) · [Browser console](src/Browser) · [Local IPC](src/Native) |
| Self-hosted center | [ASP.NET Core](src/Server) · [QUIC relay](src/ServerQuic) · [React admin console](src/Admin) |
| Build and test | [Build scripts](scripts) · [Packaging and signing](scripts/AwaConnect.Build) · [Deployment files and LuCI](scripts/deploy) · [Tests](tests) |

On a prepared Linux x64 host with the locked Rust toolchains, Node.js 24, pnpm 12, Clang, LLVM and .NET 11, start with the following. See the [toolchain list and cross-build instructions](docs/build.md) and the [release workflow](.github/workflows/release.yml) for exact inputs.

```bash
scripts/setup-dotnet.sh
bash scripts/build-admin.sh
bash scripts/verify.sh unit
scripts/build-server.sh linux-x64
scripts/build-server.sh win-x64
AWA_WITH_WEB=0 scripts/build-desktop.sh linux-x64
```

[Architecture and protocol](src/Protocol/README.md) · [Release notes](docs/CHANGELOG.md) · [Security](docs/SECURITY.md) · [Contributing](docs/CONTRIBUTING.md) · [Third-party notices](THIRD_PARTY.md)

## License

[MIT + NO CLAUDE 1.0](LICENSE) ([upstream text](https://github.com/the-shop/mitnc)). This source-available license includes an exclusion and redistribution conditions. Review the full terms before using or redistributing the project. Third-party components retain their own licenses.
