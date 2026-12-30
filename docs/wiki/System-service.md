# Boot service, sign-in startup and permanent firewall rules

[简体中文](System-service-zh-CN.md) · [Handbook](Home.md) · [Download](https://mysteriousmy.github.io/AwaConnect/downloads.html)

**Install a system service if you need to reach a computer after it reboots, before anyone signs in.** To open a window when you sign in, choose a login item. Closing the desktop window leaves the agent running. A sleeping computer or a disk waiting for an unlock password can still prevent access.

![Settings with separate boot service, sign-in and firewall controls](images/startup-settings.png)

On Windows, Linux or macOS open **设置** or **偏好设置 → 启动与防火墙**. Choose ① for the boot service, ② for sign-in startup and ③ to manage inbound rules. In a terminal, run `awaconnect system` to see all three. Installing the desktop package leaves these choices to you.

## Install in a stable location

[Verify the download](Updates.md) first. Use the same OS account and data directory as the desktop. If you use `--data`, supply that directory to every management command, for example `awaconnect --data /home/me/awa service status`. Run the command as your usual AwaConnect user and let the OS prompt for administrator approval.

| System | Installation |
| --- | --- |
| Windows | Run the installer for your processor or extract the entire ZIP. The CLI is `agent\awaconnect.exe`. |
| macOS | Copy AwaConnect from the DMG to Applications. The CLI is `/Applications/AwaConnect.app/Contents/Helpers/awaconnect`. |
| Debian / Ubuntu | In the download directory run `sudo apt install ./AwaConnect-0.2.2-linux-x64.deb`. |
| Arch Linux | Run `sudo pacman -U ./awaconnect-bin-0.2.2-1-x86_64.pkg.tar.zst`. |
| AppImage | Run `chmod +x AwaConnect-0.2.2-linux-x64.AppImage` then `./AwaConnect-0.2.2-linux-x64.AppImage`. Append `cli system` to inspect the agent. |

These Linux examples assume x86_64. On ARM64, choose `arm64` packages or `aarch64` for pacman. Both deb and pacman packages provide `awaconnect-ui` and `awaconnect`. AppImage stores the application components under your user data directory on first launch so the agent can keep running. For a portable archive, keep the extracted directory together.

## Start a home computer before login

1. [Pair and connect](First-connection.md) once while you are there. Disable a previous agent-only login item before installing the service. Retire duplicate startup scripts, scheduled tasks or manual user units.
2. Select **系统服务 → 安装**. When an agent is running, ④ registers the service for the next boot and keeps this session up. Choose ⑤ to switch now if a short interruption is acceptable. When the agent is off, choose **安装并启动** to install and start.
3. Approve the OS prompt. Use **重新检查** in settings. If you deferred the switch, check again after reboot. Connect from your phone and verify your existing pairings and shares.

![Choose handover at the next boot or switch immediately](images/startup-service.png)

In a terminal, run the following commands. To transfer control immediately use `awaconnect service install --now` in place of the second command.

```bash
awaconnect service status
awaconnect service install
awaconnect system
```

On Windows, enter your account password in the system credential dialog. A Windows Hello PIN will not work. The Service Control Manager stores service credentials. Installation grants the account **Log on as a service**. Reinstall the service after a password change. Removal preserves this account-wide right. Check for other services before revoking it. Linux uses systemd and macOS uses a LaunchDaemon, both running as the profile owner. Choose sign-in startup if the home directory or executable is unavailable before login.

## Start only when you sign in

![Open the desktop, run the agent alone or disable sign-in startup](images/startup-login.png)

Choose **登录自启 → 设置**. Option ⑥ opens the window when you log in and can coexist with a boot service. Option ⑦ runs the agent alone when no boot service is installed. Disabling a login item leaves the current process running. Pick one of the following.

| Goal | Command |
| --- | --- |
| Open the desktop on sign-in | `awaconnect autostart enable --desktop` |
| Start only the agent on sign-in | `awaconnect autostart enable` |
| Disable sign-in startup | `awaconnect autostart disable` |

A CLI-only archive has no window to open. Prefer the system service on a headless computer. On Linux the login item requires a desktop with XDG Autostart support.

## Allow only the inbound connections you need

When you invite a device or start a new direct listener, AwaConnect checks the local firewall. **Approved rules are permanent and survive service stops and reboots.** It leaves disabled firewalls disabled and skips prompts when there are no relevant listeners. Using Moonlight or the local Web console through `127.0.0.1` does not require exposing those application ports.

![UFW showing private sources, the actual UDP listener and the permanent approval button](images/startup-review.png)

1. Try ⑧ **仅私网** for a private network first. Windows limits that choice to private addresses on private and domain profiles. Select **包含公网** only if you need inbound direct traffic from the internet. Discovery and source-restricted LAN entries keep their limits.
2. At ⑨ check the protocol, address family and actual port. The UDP port shown is specific to this example. Review again after switching to TCP or changing a port or scope. Approval replaces the rules owned by this profile.
3. Choose ⑩ **永久放行** and approve the system prompt, or **暂不放行** to keep the current policy. A matching saved rule is shown as allowed. Upstream NAT, routers and cloud security groups have their own settings.
4. To undo the change, return to **入站防火墙 → 管理**, choose ⑪ **移除本机规则** and confirm. Remove unnecessary rules before resetting a device, changing profile directories or uninstalling.

![The removal action is separate from stopping the service](images/startup-management.png)

```bash
awaconnect firewall status
awaconnect firewall allow
awaconnect firewall status
```

Review the proposal and type `yes` to apply. To include public sources inspect `awaconnect firewall status --public` first, then use `awaconnect firewall allow --public` if appropriate. To withdraw the rules run `awaconnect firewall remove`. Scripts can read `data.firewall.allowId` or `removeId` from `firewall status --json` and pass the reviewed ID to `--approve` on the corresponding operation. If the proposal changes, inspect it again.

Linux supports UFW, firewalld and compatible nftables configurations. Check the OS directly if multiple managers are active or existing rules conflict. The macOS Application Firewall allows the agent as a whole, including all its listeners. Decline and manage your own policy if you need finer control. Android skips this step.

## Center, router and removal

For a native Linux or Windows center, check its listeners in the admin panel. On the **center host**, point these commands at its real data directory. Private sources are the default. For a public center, inspect `status --public` first, then add `--public` to `allow` if appropriate. The local admin listener is excluded. Review container port publishing, reverse proxies and cloud policies separately.

```bash
awaconnect-server firewall status --data ./data
awaconnect-server firewall allow --data ./data
```

Run `awaconnect-server firewall remove --data ./data` to remove the center rules. On a router, follow the [LuCI and Web console walkthrough](OpenWrt.md) for the boot checkbox, permanent LAN/WAN rules and removal.

After upgrading the desktop check `awaconnect service status`. Reinstall the service if the path or version changed. Stop and start it with `awaconnect service stop` and `awaconnect service start`. To uninstall, disable any login item, remove unwanted rules and run `awaconnect service uninstall`. This interrupts sessions held by the service and preserves the local identity and pairings.

---

[Handbook](Home.md) · [Next](Updates.md)
