# Use AwaConnect from a terminal

[简体中文](Command-line-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

The standalone `cli-*` archive contains the command-line client and background service. In a desktop package the same executable lives in `agent/`, or in `AwaConnect.app/Contents/Helpers/` on macOS. Add its directory to PATH. On OpenWrt use `awactl` for client commands and procd to manage the service.

## PC terminal to phone UI

Run these commands as the same OS user. `start` reuses an existing service. It sets a name only on first initialization. A desktop with the same data directory can join the running agent later.

```bash
awaconnect start --name Desk
awaconnect pair
```

If the terminal is too narrow use `awaconnect pair --png invite.png --out desk.awapair` **instead**. Keep invitations private. The invitation lasts ten minutes. `pair --days 7` sets the resulting pairing lifetime, with 1, 7 and 30 as choices.

On the phone follow [the illustrated scanner steps](First-connection.md). On IPv4, return the response file privately. Use `awaconnect pair-inspect --file reply.awapair`, compare the full response fingerprint with the phone, then use `awaconnect pair-import --file reply.awapair --fingerprint "$checked_fingerprint"`. This completes manual pairing.

For direct delivery on the same trusted Wi-Fi choose **尝试直接发送**. Send a request. Back on the computer read the current pairing code.

```bash
awaconnect ls
```

Compare all eight hexadecimal characters with the other screen. Run `awaconnect accept <matching-code>` with the actual code. Use `cancel-pair` for an unexpected device. Then share a running application, replacing Phone with the device's real name.

```bash
awaconnect share moonlight --to Phone --for 2h
awaconnect ls
```

The phone's catalog will open. Choose the application, connect, then [add the host in Moonlight](Remote-access.md). Revoke the entire group with `awaconnect unshare Moonlight`. Closing the desktop window is safe. `awaconnect stop` closes the active connections.

## Both sides in a terminal

On the second machine receive the PNG privately. Run `scan` first, then independently compare the **full invitation fingerprint** with the inviting host. Use the checked value in the command below. The inviting user still has to accept the resulting shared pairing code.

```bash
awaconnect start --name Laptop
awaconnect scan invite.png
awaconnect scan invite.png --send --fingerprint "$checked_fingerprint"
```

For an unreachable inviter, use `pair-inspect` on its `.awapair`, verify its fingerprint and `pair-import --file desk.awapair --fingerprint "$checked" --out reply.awapair`. Return the reply. The original inviter inspects and imports that reply with its **own** verified fingerprint. No listener is created by pairing.

```bash
# Desk
awaconnect share ssh --to Laptop --for 30m
awaconnect share tcp://127.0.0.1:8080 --name Notes --to Laptop

# Laptop
awaconnect ls Desk
awaconnect use Desk SSH
ssh -p 24022 alice@127.0.0.1
awaconnect use Desk Notes --port 18080
curl http://127.0.0.1:18080/
awaconnect close Notes
```

Without an app name `use Desk` requires a single unambiguous offer. A name must be unique. Use a device ID prefix of at least eight characters if needed. `close` removes the local entry, `unshare` removes the published grant. Groups are handled together.

## Personal account

Initialize the [center](Self-hosting.md) and create a separate device account. Choose one login method. Verify the fingerprint, type `yes` and enter the hidden password. For scripts use `--password-stdin` and pin a verified `--fingerprint` or provide a verified login card.

```bash
awaconnect auth login.png
# Alternatively
awaconnect auth https://panel.example.org home
```

Approve the first device in the center. A manager may compare that application with `ls` and run `awaconnect approve Phone`, entering the decimal code from the requesting device. Use `deny Phone` for an unfamiliar request. A manager may also preview the PNG with `scan` before deliberately using `--apply`.

**CLI computer and Android manager.** On the new computer run `awaconnect qr approval --png request.png` while login is pending. Display the PNG, then [scan it with your management phone](Personal-mode.md) or read it from Photos. Confirm only after checking the device. Remove the image when finished.

## Advanced controls

| Task | Command |
| --- | --- |
| Limit sharing time | `share ssh --to Laptop --for 2h` or `--expires` with Unix seconds |
| Opt in to offline access | `share ssh --to Laptop --offline-days 1` in center mode. Both peers need to sync. |
| App list | `ssh`, `rdp`, `moonlight`, `http`, `https`, `vnc`, `smb`, `minecraft`, `tcp://IP:port` or `udp://IP:port` |
| Generate a QR | `qr me`, `qr share Moonlight`, `qr login`, `qr approval`, `qr invite FILE`, `qr pair FILE` or `qr helper`. Add `--png FILE`. |
| Automatic IPv4 retries | `awaconnect paths --traversal-retries 2` on the initiating device, for a center or a compatible independent helper. Choose 0–4 retries after the first attempt. Inspect the result with `awaconnect nat --json`. |
| Direct protocol | `paths --transport tcp --punch true` or `paths --transport quic`. Use `paths --transport auto --tcp true` to restore fallback. |
| Relay only | `paths --transport relay --carrier h2`, subject to relay permissions |
| Network | `publish-network`, `publish-mesh`, `network-plan`, `adapter` and `network-down`. Check the complete adapter plan before elevation. |
| Script interface | `ls --json`, `status` or `printf '%s\n' '{"op":"diagnose"}' \| awaconnect request` |
| Updates | `updates` then `download --target linux-x64-cli.tar.gz --out update.tar.gz` |
| Local console | `web-enable --port 0`, `web-code`, `web-disable`. Requires the web assets. |
| Discover every command | `awaconnect -h`, `awaconnect --help`, `awaconnect COMMAND --help` |

Run the pipe example in a shell. The local `request` interface accepts one JSON operation up to 64 KiB, under the normal IPC permissions. Use `--data /absolute/private/path` consistently for a separate profile. Never send your full status, pairing files or login images to a public issue. Use `diagnose` and inspect the result first.

## QR invitations in a terminal

With `no_candidates`, the agent has no address to offer. Check the network using `awaconnect diagnose` and try a trusted LAN. With `active_invite`, use the current invitation or run `awaconnect cancel-pair`. If the QR is clipped, replace it with a PNG using an unused filename. This invalidates the old invitation and response.

```bash
awaconnect pair --replace --png invite.png
```

[Boot service, login items and firewall prompts](System-service.md)

---

[Handbook](Home.md) · [Next](OpenWrt.md)
