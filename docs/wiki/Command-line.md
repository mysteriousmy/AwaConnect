# Pair, stream and manage networks from a terminal

[简体中文](Command-line-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

You can use a headless computer with an Android phone, or run the CLI on both computers. This guide calls the home computer `Alpha` and the device accessing it `Bravo`. The screenshots use temporary profiles. The multi-subnet menu shows v0.2.3. Use your own device names, pairing codes and fingerprints.

## ① Open the menu

[Download the CLI archive](https://mysteriousmy.github.io/AwaConnect/downloads.html) for the OS and CPU. Extract to a permanent directory. Run `./awaconnect` on Linux and macOS, or `.\awaconnect.exe` in Windows PowerShell. Desktop archives include the executable in `agent/` or `AwaConnect.app/Contents/Helpers/` on macOS. The examples assume its directory is on PATH. On [OpenWrt](OpenWrt.md), use `awactl` and let procd manage the service.

```bash
awaconnect start --name Alpha
awaconnect
```

In Windows PowerShell, run this from the directory containing `awaconnect.exe` to start the agent and print its version. The agent keeps running when the command returns.

```powershell
$agent = .\awaconnect.exe start --json | ConvertFrom-Json
$agent.data.version
```

![① Select Pair & sign in with the arrow keys, then press Enter](images/cli-menu.png)

You can also open the menu first and accept the prompt to start the service. `--name` applies on first initialization. Use ↑ and ↓ to move, Enter to select, and Esc or `q` to go back. Leaving the menu or closing the desktop window keeps the service running. `awaconnect stop` interrupts connections. Use the same OS account and data directory to mix CLI and desktop.

The arrow keys work in both of Alacritty's cursor modes. Use `j` / `k` or Tab / Shift+Tab to move down or up, Home / End to jump to the first or last entry, and Page Up / Page Down to move a page. Digits select a row. Press `0` for the tenth item.

- **Have a center account?** Skip to “Approve a computer from a phone” below.
- **Pairing independently?** Choose **配对与账号 → 生成邀请二维码** or leave the menu and run `awaconnect pair`. Follow either ② or ③ to finish pairing.

## ② Send a request directly

An invitation lasts ten minutes. The pairing lasts seven days by default. Use `pair --days 1` or `pair --days 30` to change the lifetime. If the full QR will not fit, enter a new PNG path, or enlarge the window and press Enter. On Windows 7 or a console with limited font support, save the PNG and scan it in an image viewer. The following commands export both files and resume waiting.

```bash
awaconnect pair --png invite.png --out invite.awapair
awaconnect pair-wait
```

On your phone, [scan the terminal or open the saved image](First-connection.md). If both ends have reachable public IPv6, choose **发送配对请求**. On the same trusted Wi-Fi you can also choose **尝试直接发送**. If Bravo is another computer, run `awaconnect scan invite.png` to preview, then `awaconnect scan invite.png --send`. Enter the full fingerprint after comparing it independently with Alpha.

![② The matching code is shown in two groups of four characters for Bravo's request](images/cli-pair.png)

An interactive `pair` waits automatically. Check the device and compare the **eight hexadecimal characters** on both screens. Only if they match, enter the code shown on Bravo and press Enter. Type `n` to reject or press Enter alone to defer. Ctrl+C leaves the waiting screen. Resume with `awaconnect pair-wait` while the invitation is valid. Scripts can use `pair --no-wait`, `ls` and `accept` separately.

## ③ Return a reply QR on IPv4

Across networks without shared public IPv6 reachability, start with the return path. On Android, [create a reply](First-connection.md) and pass it privately to Alpha. On a second computer, preview Alpha's invitation, check its full fingerprint with Alpha and create a reply on Bravo.

```bash
awaconnect scan invite.png
awaconnect reply invite.png --png reply.png
```

![③ Bravo creates a reply after the IPv4 hint. The $fp variable holds the independently checked invitation fingerprint](images/cli-reply.png)

When prompted, enter Alpha's full fingerprint. In scripts supply `--fingerprint "$fp"` as illustrated. Add `--out reply.awapair` for a copy of the signed document. If a direct request has already timed out and is still pending, run `awaconnect reply --png reply.png`. Check the pending device before accepting locally.

**Back on Alpha**, leave the waiting screen with Ctrl+C. Save the received image as `reply.png`, preview it and compare the **reply fingerprint** with Bravo through another trusted channel. In Bash, run these steps individually. At `read`, enter the full 64-character fingerprint from Bravo.

```bash
awaconnect scan reply.png
read -r reply_fp
awaconnect pair-import --file reply.png --fingerprint "$reply_fp"
awaconnect ls
```

The same process works with `reply.awapair`. You can also choose **Pair & sign in → Import** in the menu. The invitation and reply have different fingerprints. Remove exchange files afterwards. Pairing establishes trust. You still need a reachable path and an app grant. Generating a replacement invitation invalidates the previous reply.

## ④ Grant Moonlight access only to Bravo

Start Sunshine on Alpha. Check Bravo's device name, then grant access for two hours.

```bash
awaconnect ls
awaconnect share moonlight --to Bravo --for 2h
```

On Android tap **一键连接** in the shared services window. Add `127.0.0.1` manually in Moonlight **on the phone** and [pair Moonlight with Sunshine](Remote-access.md). If Bravo is a computer, run these commands on Bravo.

```bash
awaconnect ls Alpha
awaconnect use Alpha Moonlight
```

![④ Check the seven listeners, then the HTTP 200 result at the bottom. The isolated demo uses a test responder](images/cli-moonlight.png)

- **Ready** or **Reused** confirms local listeners. **Sunshine HTTP 200** means the request to `/serverinfo` via local port 47989 got a successful response. Test video, sound and input inside Moonlight. A failed HTTP check leaves the listeners in place.
- **Reconnect** with `use`. If the host disables and re-enables the same grant, previously enabled ports can recover automatically. A listener you paused requires confirmation or `awaconnect use Alpha Moonlight --resume`. Review any replacement grant separately.
- **Withdraw access** on Alpha with `awaconnect unshare Moonlight`. To remove just the local entry, use `awaconnect close Moonlight` on Bravo.

### Prefer the same port for a custom TCP or UDP service

Select **Share an app → TCP / UDP → Prefer same port** or run `awaconnect share tcp://127.0.0.1:8123 --to Bravo --name Lab --same-port` on Alpha. On Bravo, run `awaconnect use Alpha Lab`. Bravo tries port 8123 first. If the port is busy, use the listening address printed by Bravo.

## ⑤ See which device is using the link

**Connect to a device** and `awaconnect ls Alpha` show the route used for the catalog request. If an app is already sending data, **Active streams** shows its route separately. For example, a fresh catalog request can use direct QUIC while an existing stream continues over an HTTP/2 relay.

```bash
awaconnect watch
awaconnect watch Alpha
awaconnect watch Alpha --interval 2 --count 6 --json
```

![⑤ Agent totals at the top, a new share in yellow, and Alpha's active path, round-trip time and rates below](images/cli-watch.png)

Pick one command. Press Enter to leave an interactive monitor. Filtering narrows the device list while totals still cover the whole agent. The first sample sets a baseline. Rates appear on the next sample. After a new share notification, run `awaconnect ls Alpha`. Video queue drops describe local queuing. They cannot establish a network loss rate by themselves. Rates and latency in the screenshot are from an isolated local demo.

The last command emits one JSON object every two seconds, six records including the baseline. Rates such as `data.totals.downBps` and `data.devices[].traffic.upBps` are bytes per second. Changes appear in `data.events`.

## ⑥ Start an existing virtual network

**Skip this step for app forwarding.** First [share and add a network](Advanced-mode.md). You can add a shared network on Bravo with `awaconnect use Alpha Home`. On each end review the local addresses, every peer, routes and MTU before allowing elevation.

```bash
awaconnect network ls
awaconnect network plan Home
awaconnect network up Home
awaconnect network ls
```

![⑥ Type y after reviewing the plan. Look for Adapter ready, then confirm up in network ls](images/cli-network.png)

Test with the peer's virtual IP. Use `awaconnect network down Home` to disconnect while keeping the configuration. For ambiguous names use a unique ID prefix. On OpenWrt use [the router's separate administrator review](../network.md#openwrt-上一次启动和开机恢复).

### Use a remote LAN that overlaps your own

**From the menu**

1. On a Linux or OpenWrt gateway, choose **Virtual networks → Share a LAN host or subnet**. Pick a trusted device, enter an address and name, choose a duration and confirm. Entering `192.168.1.20` grants access to one NAS. Entering `192.168.1.0/24` grants access to the entire subnet.
2. On the receiver, use **Connect to a device** to add the shared network. Open **Virtual networks**, select it and choose **Look up IP**. A single-host grant shows the local IP immediately. For a subnet, enter the remote host's real IP.
3. Review and start the adapter at each end. To switch prefixes later, disconnect that network on the receiver, choose **Change prefix**, then review and start it again.

**From the command line**

For a single-host grant named `NAS`, run `awaconnect network lookup NAS` without an address.

If `Gateway` already shares a subnet called `Servers`, run these commands on the receiver. The initial import avoids detected conflicts. Use v0.2.2 or later on the receiver.

```sh
awaconnect use Gateway Servers
awaconnect network lookup Servers 192.168.1.20
awaconnect network plan Servers
awaconnect network up Servers
```

If `lookup` prints `10.230.1.20`, use it for the home device. The local device still uses `192.168.1.20`. Lookup is a local calculation and cannot confirm reachability. To pin a prefix, stop this link, run `awaconnect network alias Servers 10.240.1.0/24`, review and start again. Replace the prefix with `auto` to choose or keep a usable alias, `next` to pick another one or `off` to restore the original when free. See the [illustrated subnet guide](Advanced-mode.md).

### Share multiple subnets

Run `awaconnect` on the Linux or OpenWrt gateway. Choose **Virtual networks → Share a LAN host or subnet**, select the receiver and choose **Pick local routes**.

![⑦ Toggle each required route. ⑧ Check the count and finish.](images/cli-subnets.png)

1. ⑦ Move with ↑ and ↓. Press Enter to toggle a row. Both `[x]` marks here grant access to entire `/24` ranges. For a single host, choose **Enter addresses** and enter just its IP.
2. ⑧ Press `1` to highlight **Done**. Check the count in parentheses, press Enter, give the network a name and set its expiry. Leave SNAT selected for everyday use. Review the device and destinations, then confirm.
3. Add the share once under **Connect to a device** on the receiver. Review and start the network on both ends. Choose **Look up IP** and pick an original range. To change the grant on the gateway, select **Edit LAN access**. Add the updated network again on the receiver.

On the gateway, use `awaconnect lan-routes` to list candidates and `publish-mesh --routes` to grant a list in one step. On the receiver use `network lookup` for each host. To change just one alias specify `network alias NAME next --subnet ORIGINAL_CIDR` while stopped. [Full commands, source preservation and editing a grant](Subnet-routing.md).

## Approve a computer from a phone

Run `awaconnect auth login.png` on the new computer. Verify the center, type `yes` and enter the device account password. An administrator approves the first device and can make it a manager. For subsequent computers, run `awaconnect qr approval --png request.png` after sign-in and [scan the approval QR on the managing phone](Personal-mode.md). Alternatively, run `awaconnect approve Bravo` on a managing computer and enter the eight decimal digits shown on the new device. App permissions are separate.

## Updates and troubleshooting

- `awaconnect update --check` shows the latest stable changes. With a newer version, `awaconnect update` offers a download. [Verify the signature](Updates.md) before replacing files.
- If `awaconnect start` fails with a long custom `--data` path on Linux or macOS, run `awaconnect run` in the foreground with the same path to read the error. Leave room for `control.sock` under the system’s Unix socket path limit. For a new profile, choose a short, private directory.
- `active_invite` means an invitation is still valid. Use `pair-wait` or revoke it with `cancel-pair`. For `no_candidates`, run `awaconnect diagnose` and try a shared trusted LAN.
- With a center or coordination-capable helper, `awaconnect paths --traversal-retries 2` sets the extra attempts from 0 to 4. Inspect the latest traversal with `awaconnect nat --json`.
- `awaconnect -h` lists shortcuts, `awaconnect --help` shows everything. See [advanced commands and scripting](../cli.md) and [startup, services and firewall](System-service.md).

---

[Home](Home.md) · [Next](OpenWrt.md)
