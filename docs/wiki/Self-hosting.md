# Set up your own center

[简体中文](Self-hosting-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

Use the center for repeat logins, approving devices, sharing with multiple computers and relaying difficult paths. A center is optional for independent pairing. For automatic setup see [Docker and Compose](Docker.md). For native setup, download and [verify](Updates.md) the **server** archive matching the host.

## 1. Launch in a persistent, private directory

### Windows 11 or Windows Server 2022 and later

Choose `win-x64-server.zip` for Intel or AMD, `win-arm64-server.zip` for ARM64. The center relies on [Schannel TLS 1.3](https://learn.microsoft.com/en-us/windows/win32/secauthn/protocols-in-tls-ssl--schannel-ssp-). The Windows 7 compatibility build applies to the x64 **client**. The center includes the admin page, SQLite and Quinn. No .NET installation or virtual adapter is required.

Extract the ZIP into a private local folder. Open `server`, then double-click `awaconnect-server.exe`. Keep the console open. If you prefer PowerShell, run this from the extracted package root. Use the same data path every time.

```powershell
.\server\awaconnect-server.exe --data "$env:LOCALAPPDATA\AwaConnect-Center\data"
```

Let the program create the final data directory on NTFS. It restricts access to the current account and rejects broad permissions or links. In a second PowerShell window, use the same account and path after setup.

```powershell
$state = "$env:LOCALAPPDATA\AwaConnect-Center\data"
.\server\awaconnect-server.exe health --data $state
.\server\awaconnect-server.exe firewall status --data $state
```

For a double-click launch, use the absolute path of the resulting `server\data` instead. Check the required scope before approving [permanent firewall rules](System-service.md). If needed, run the firewall command as the same user in an elevated terminal. For startup use a Task Scheduler task under the data owner's account with an absolute executable path and `--data` path. Stop the interactive process before starting the task. Keep a private backup before upgrading.

### Linux

The following example assumes the extracted server binary is in `./server/`. Run it as the ordinary account that will own the data. Use an absolute data path or always start it from the same directory.

```bash
umask 077
mkdir -p "$HOME/awa-center"
install -m 755 ./server/awaconnect-server "$HOME/awa-center/"
cd "$HOME/awa-center"
./awaconnect-server
```

This is equivalent to `./awaconnect-server serve --data ./data --admin-port 7450`. Opening a different empty directory starts another setup wizard. Stop and check your working directory if you expected an existing instance.

### Open the wizard on either system

Open [the local setup page](http://127.0.0.1:7450/). **Keep the uninitialized wizard private.** On a remote host you can use an authenticated management network, or run this temporary tunnel on your laptop and browse to the same address.

```bash
ssh -N -L 127.0.0.1:7450:127.0.0.1:7450 user@your-server
```

## 2. Choose the endpoints

![Title, device endpoint, optional advanced settings and Next](images/center-setup.png)

1. **① 站点标题** names the instance.
2. **② 设备连接地址** must be reachable from the devices. Replace the loopback example with your own endpoint, e.g. `https://connect.example.org:7443`. Check **允许其他设备连接中心** for a normal cross-device deployment. The simple setting binds the device service to all IPv4 interfaces.
3. Use **③ 自定义监听地址、中继与数据库** only for a specific bind address, custom UDP discovery port, relay policy or external database.
4. Press **④ 下一步**. Simple setup skips the database screen.

| Default | Purpose | Exposure |
| --- | --- | --- |
| TCP 7443 | Authenticated device control and supported relay paths | Reachable by enrolled devices |
| UDP 7443 | Address discovery | Allow when enabled. Keep it separate from QUIC relay. |
| UDP 7444 | QUIC relay | On for new installations of the updated release with relay enabled. Publish this UDP port through the host, cloud firewall and container. |
| TCP 7450 | Browser admin and center login information | Loopback. Use an authenticated and protected administration endpoint if publishing it. |

Use **实例设置** or **中继服务 → QUIC 中继 → 设置端口** to enable QUIC for an existing instance, retry a failed bind or choose another port. Wait until active QUIC relays finish first. An explicit `--quic-port` or `AWA_QUIC_PORT` locks the control until you change the startup configuration and restart. Update [container mappings](Docker.md) to match.

![Enable QUIC relay, check the UDP port and save](images/admin-quic.png)

Check **①** to enable QUIC relay, enter its UDP port at **②** and save with **③**. Publish that same port on your host. If UDP is unavailable, automatic mode can fall back to HTTP/2 over the device TCP port.

A TLS reverse proxy for the management page is an option after setup. Use a separate hostname, valid origin certificate, and the documented host and origin handling. Keep all device connections on the actual device endpoint. An HTTP proxy alone cannot forward UDP. See [deployment options](../deployment.md) and [admin access](../center-admin.md).

## 3. Pick storage if needed

![SQLite or PostgreSQL and the continue action](images/center-storage.png)

**① SQLite** stores everything locally and is suitable for one household. **② PostgreSQL**, MySQL and MariaDB need a dedicated empty database and a separate account with schema permissions. For remote databases, verify the server certificate and hostname. **③** tests the connection for an external database before moving on. Back up the private data directory along with the database. It includes credentials and instance identity.

## 4. Create the owner

![Owner account, password and completion button](images/center-owner.png)

Use **①** for the administrator name and **②** for a unique password of 15–128 characters. Save it in a password manager, fill in the confirmation and choose **③ 完成初始化**. You can optionally create a separate device account here. Devices never need the administrator password.

## 5. Add the first device

![Create the device account from personal mode](images/center-empty.png)

Log in and select **① 设置设备账号** to create separate device credentials. **② 高级模式** opens administrative controls. Continue to [device approval](Personal-mode.md). For a permanent service use the [systemd or container instructions](../deployment.md), pointing at this same initialized data directory.

---

[Handbook](Home.md) · [Next](Personal-mode.md)
