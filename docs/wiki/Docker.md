# Run the center in Docker

[简体中文](Docker-zh-CN.md) · [Handbook](Home.md) · [Server downloads](https://mysteriousmy.github.io/AwaConnect/downloads.html#center)

One Linux x64 or ARM64 host can coordinate your home computer and phone. For a new installation, choose one path below. If you already have a center, skip to **Upgrades** and keep its original state.

| Goal | Start here |
| --- | --- |
| Get a PC and phone online quickly | One-step install with generated passwords |
| Pick accounts, an external database or limits in a NAS panel | Custom Compose settings |
| Run without the Compose plugin | Docker Engine only |
| Run natively on Windows or use a local setup wizard | [Native center](Self-hosting.md) |

## 1. Install with a hostname

Use a maintained Docker Engine release, BuildKit and the Compose plugin. We recommend Engine 28 or newer because [older versions could expose loopback-published ports to other hosts on the same network](https://docs.docker.com/engine/network/port-publishing/). Use Compose 2.24.4 or newer for the optional override files. The script uses `curl`, `sha256sum`, `tar` and `od`.

Replace `connect.example.org` with a **directly reachable** DNS name or IPv4 address. Point device DNS at the host. An HTTP-only CDN cannot handle the UDP path. Download and review the installer in a private working directory.

```sh
curl -fsSL https://mysteriousmy.github.io/AwaConnect/docker/install.sh -o install.sh
sh install.sh connect.example.org
cd awaconnect-center
docker compose ps
```

The installer selects the Linux archive for this CPU, checks it against a SHA-256 digest embedded in the installer, then builds locally. Trust the script's source before running it. For offline installation [verify](Updates.md) and extract a Linux server archive yourself. Run `sh start.sh connect.example.org` from its top directory and stay in that directory for the following commands. This build requires no base image download.

- For a local trial, substitute `127.0.0.1`. To change ports on a fresh install use `sh install.sh connect.example.org 8443 8450`. The last two arguments are the device and local admin ports respectively.
- For remote access the updated script publishes **TCP 7443**, **UDP 7443** and **UDP 7444** on all IPv4 interfaces. Allow or forward those ports at your host, cloud firewall and router as needed. **TCP 7450** is published on the host's loopback interface only. The admin service listens on the container bridge. Keep untrusted containers off that network.
- `healthy` in `docker compose ps` means the center passed its local TLS and device API check. Test a second connection over mobile data to confirm the external path.

## 2. Sign in and add devices

Setup created SQLite storage and two accounts. Go directly to [127.0.0.1:7450](http://127.0.0.1:7450/) on the host. For remote administration, forward the port from your laptop with `ssh -N -L 127.0.0.1:7450:127.0.0.1:7450 user@server` or use a separate protected HTTPS origin as described below.

| Where to sign in | Account | Random password file |
| --- | --- | --- |
| Admin console | `admin` | `.secrets/admin` |
| Phone and computer | `devices` | `.secrets/personal` |

Read these files privately on the host and store both passwords in a password manager. The long-running container has neither file mounted. It does not require them on restart. Keep passwords, QR codes and `.env` private.

![Console login showing account, password and sign in](images/docker-login.png)

Enter **①** `admin` and **②** the admin password. Select **③** to sign in. An unexpected setup wizard is a reason to check the port, Compose project and data mount before proceeding.

![Personal network showing add device, connection details and advanced mode](images/docker-devices.png)

Choose **① 添加设备** to add a device. Sign in on the phone or PC using the device account. **② 查看连接方式** shows connection details again. Compare the device and confirmation code before approving. **③ 高级模式** opens advanced controls for invitations, device approval and relay. The device endpoint is `https://connect.example.org:7443`. Continue to [personal mode](Personal-mode.md) or [access your home computer](Remote-access.md).

## 3. Custom Compose settings

On a fresh install skip `start.sh` and start in the extracted directory. Alternatively save the [standalone Compose file](https://mysteriousmy.github.io/AwaConnect/docker/compose.yaml) and [example.env](https://mysteriousmy.github.io/AwaConnect/docker/example.env) to an empty directory. The standalone file uses BuildKit to download and verify the correct GitHub archive. If your panel lacks `dockerfile_inline` or `ADD --unpack`, use the extracted server archive instead.

```sh
umask 077
cp example.env .env
chmod 600 .env
```

Edit `.env`. Fill in both blank passwords using **different** values of 15–128 characters. Single quotes preserve `$` in Compose values. Omit both `AWA_PERSONAL_*` lines to create the device account later.

```dotenv
AWA_HOST=connect.example.org
AWA_BIND=0.0.0.0
AWA_PORT=7443
AWA_ADMIN_PORT=7450
AWA_TITLE='Home network'
AWA_ADMIN_ACCOUNT=admin
AWA_ADMIN_PASSWORD=''
AWA_PERSONAL_ACCOUNT=devices
AWA_PERSONAL_PASSWORD=''
AWA_DB_DRIVER=sqlite
AWA_MAX_RELAYS=8
AWA_RELAY_MBPS=50
```

```sh
docker compose config --quiet
docker compose up -d --build --wait
docker compose ps
```

Anyone who can inspect containers can see plain environment values. Once you have signed in, remove bootstrap passwords from `.env`, set `AWA_SETUP=false` and run `docker compose up -d --force-recreate --wait`. Avoid sharing expanded Compose configuration, `inspect` output or raw logs.

**To use password files**, omit the password values. With the included `secrets.yaml`, put separate single-line UTF-8 passwords in `.secrets/admin` and `.secrets/personal`. Restrict the parent directory to mode 0700 and temporarily allow container UID 1654 to read the individual mounts. Use the secrets overlay only for the initializer.

```sh
docker compose build center
docker compose -f compose.yaml -f secrets.yaml run --rm -T --no-deps center bootstrap
chmod 600 .secrets/admin .secrets/personal
docker compose up -d --no-build --wait
```

## 4. Configuration and timing

Command-line options override their runtime environment counterparts. A native installation starts the local wizard unless you opt into `AWA_SETUP=true`. The container image enables automatic setup by default. `bootstrap` initializes once and exits. An existing center starts from saved state without needing the original passwords. Changing setup variables cannot reset an account or migrate the database.

| First installation | Meaning and default |
| --- | --- |
| `AWA_HOST` or `AWA_ENDPOINT` | Choose one hostname or full HTTPS origin. Match the port in the URL to `AWA_PORT` |
| `AWA_PORT`, `AWA_LISTEN` | Device port 7443. Listen on `0.0.0.0` in Docker or `127.0.0.1` by default on a native host |
| `AWA_TITLE`, `AWA_ADMIN_ACCOUNT` | `AwaConnect` and `admin` |
| `AWA_ADMIN_PASSWORD`, `AWA_PERSONAL_ACCOUNT`, `AWA_PERSONAL_PASSWORD` | The admin password is required. Supply device credentials as a pair, distinct from the owner's |
| `AWA_STUN_PORT` | UDP discovery defaults to the device TCP port number. Use `no-stun.yaml` to disable discovery and its port mapping together |
| `AWA_RELAY`, `AWA_LEASE_SECONDS` | Relay defaults to `true`. Online lease defaults to 120 seconds, range 5–300 |
| `AWA_MAX_RELAYS`, `AWA_RELAY_MBPS`, `AWA_RELAY_BYTES` | 128 concurrent relays, 0 for unlimited aggregate rate and 68719476736 bytes per relay across both directions |
| `AWA_DB_DRIVER` and `AWA_DB_*` | `sqlite` by default. External databases below |

| Runtime or Compose | Meaning |
| --- | --- |
| `AWA_BIND` | Host IPv4 address for published device ports. Manual Compose defaults to `127.0.0.1`. Change to a specific host IP or `0.0.0.0` for remote devices |
| `AWA_IMAGE`, `AWA_STATE_DIR` | Image name and host data directory. Omit the latter for a named volume. Pre-create any bind directory with mode 0700 and the host identity mapped to UID 1654 |
| `AWA_DATA`, `AWA_SETUP` | The image uses `/state`. Native programs can override `./data`. Disable auto-setup to avoid creating a new center on an empty mount |
| `AWA_ADMIN_PORT`, `AWA_ADMIN_ORIGIN` | Compose defaults to 7450. For a separate HTTPS admin site set `https://panel.example.org` and forward via a local TLS proxy preserving Host and Origin |
| `AWA_ADMIN_BRIDGE`, `AWA_ADMIN_UNIX` | Supplied by the templates. Bridge mode requires a configured center. Unix sockets and bridge mode are mutually exclusive |
| `AWA_QUIC_PORT` | UDP 7444 for fresh installs with relay enabled. Leave unset for console control. A value pins the listener and matching Compose mapping. Keep it separate from both UDP discovery ports. Use `no-quic.yaml` to disable it. |
| `AWA_STUN_ALT_PORT` | Dedicated port off by default. `stun-alt.yaml` uses UDP 7445. Enable the primary STUN listener and choose a port distinct from both STUN and QUIC relay |
| `AWA_DATABASE_CA` | Absolute in-container path to the database PEM trust chain. Keep it mounted on restart |

Each of the three `_PASSWORD` variables accepts a matching `_PASSWORD_FILE` alternative such as `AWA_DB_PASSWORD_FILE=/run/secrets/database`. Mount that file separately. Use one source per password. Listener ports must be 1024–65535. Use distinct TCP ports for admin and devices. Compose publishes ports from the environment, so keep these aligned with the listeners saved in an existing instance.

## 5. External database

Use an empty, dedicated database and a user with schema and read/write permissions. Merge these settings into `.env` and provide the database password. The default port is 5432 for `postgresql` and 3306 for `mysql` or `mariadb`. Omit all external DB parameters for SQLite.

```dotenv
AWA_DB_DRIVER=postgresql
AWA_DB_HOST=db.example.org
AWA_DB_PORT=5432
AWA_DB_NAME=awaconnect
AWA_DB_USER=awaconnect
AWA_DB_PASSWORD=''
AWA_DB_TLS=true
AWA_DATABASE_CA=/run/db/ca.crt
```

The minimal image has no system CA bundle. Save your CA as `db-ca.crt`, make it readable by the service account, and mount it read-only with `database.yaml`. The database hostname must match the certificate. Plaintext is allowed only on a loopback IP in the same network namespace. A separate container's service name does not qualify.

```yaml
services:
  center:
    volumes:
      - ./db-ca.crt:/run/db/ca.crt:ro
```

```sh
docker compose -f compose.yaml -f database.yaml up -d --build --wait
```

Include the same file on every recreation. Database connection settings persist in the private state directory. Back up the external database along with the center's keys, certificates and configuration.

## 6. Options and daily operations

Use the overlays you need from the extracted directory and keep the same combination on each `up`. With multiple `!override` lists the last one replaces earlier port lists. Review the resulting mappings before starting.

Packages with `no-quic.yaml` publish UDP 7444 by default. Upgrades retain existing settings. Enable **实例设置 → QUIC 中继 → 设置端口** and allow that UDP port through host and cloud firewalls. Match the published port to the listener. Console changes cannot edit Docker mappings. For a new install on UDP 8444 run `sh start.sh connect.example.org 7443 7450 8444`. For an existing deployment set `AWA_QUIC_PORT=8444` in `.env` and recreate with `docker compose up -d --wait`.

To remove the QUIC listener and mapping while keeping the other relay transports, use this overlay.

```sh
docker compose -f compose.yaml -f no-quic.yaml up -d --build --wait
docker compose exec -T center /opt/awaconnect/awaconnect-server health
docker compose exec -T center /opt/awaconnect/awaconnect-server info
docker compose logs --tail 50 center
```

- `headless.yaml` disables admin access and its port. `admin.yaml` offers local setup and admin via a private Unix socket. See [admin access and reverse proxy](../center-admin.md).
- `no-stun.yaml` disables UDP discovery on first installation, which may reduce direct connectivity. `quic.yaml` remains available to pin the port for an older instance. Omit it on a new install. Avoid port 0 in the base Compose `.env`.
- If login fails check that you used the administrator password. To recover access run `docker compose exec -T center /opt/awaconnect/awaconnect-server admin-code` privately on the host, then change your password.

With primary STUN and QUIC relay enabled, updated clients can compare IPv4 mappings on the two UDP ports already published. No extra port or third-party service is required. Direct traffic still travels between devices. If only one observation arrives, clients continue with the information they have.

To run without QUIC relay or separate the two services, add `stun-alt.yaml`. The dedicated observer takes precedence and defaults to UDP 7445. In either setup, these observations show what happens when the destination port changes on the same IP. They cannot predict the result for a different destination IP.

```sh
docker compose -f compose.yaml -f stun-alt.yaml up -d --build --wait
```

Keep any other overlays you already use. Allow the selected UDP port in your host and cloud firewalls and keep the external and internal port numbers identical. To disable it, remove the overlay, recreate the container and remove the corresponding firewall rule.

## 7. Docker Engine only

From the extracted Linux archive use Bash to supply a temporary password for initialization. Create a separate device account after signing in.

```bash
docker build --network=none -t awaconnect-server:0.2.1 .
docker volume create awa-state
read -rsp 'Admin password (15-128 characters) ' AWA_ADMIN_PASSWORD
echo
export AWA_ADMIN_PASSWORD
docker run --rm --network none -v awa-state:/state \
  -e AWA_HOST=connect.example.org -e AWA_ADMIN_PASSWORD \
  awaconnect-server:0.2.1 bootstrap
unset AWA_ADMIN_PASSWORD
```

After successful initialization, start the service. Standalone Docker defaults to no admin listener. These flags explicitly publish the console to loopback.

```sh
docker run -d --name awa-center --restart unless-stopped \
  --read-only --tmpfs /tmp:rw,nosuid,nodev,noexec,size=16m,mode=1777 \
  --cap-drop ALL --security-opt no-new-privileges=true \
  -v awa-state:/state -e AWA_SETUP=false \
  -p 7443:7443/tcp -p 7443:7443/udp -p 7444:7444/udp \
  -p 127.0.0.1:7450:7450/tcp \
  -e AWA_ADMIN_BRIDGE=true -e AWA_ADMIN_PORT=7450 \
  awaconnect-server:0.2.1
docker exec awa-center /opt/awaconnect/awaconnect-server health
```

## 8. Upgrades and troubleshooting

1. Record the `info` fingerprint, project name, existing volume or `AWA_STATE_DIR`, ports and overlays. At a quiet time stop the old center and back up both the private state and any external database.
2. Extract the new Linux archive. Reuse the project name, state mount and `.env`. Set `AWA_SETUP=false`. Update any pinned `AWA_IMAGE` tag. A previously headless deployment can keep using `-f headless.yaml` alongside the base file.
3. Run `docker compose up -d --build --wait` including your overlays. Check the fingerprint, device list and a phone connection. Stop and check mounts if the wizard reappears or the fingerprint changes. Roll back with a matching binary and backup.

The default Compose project is `awaconnect` and its named volume is normally `awaconnect_center-data`. `docker compose stop` preserves data. **Never upgrade with `down -v`**, which deletes named volumes. Never point two running instances at the same data. For a port conflict, check host services and other containers. For setup errors check the mapped UID, permissions, CA path and whether the database is empty.

---

[Handbook](Home.md) · [Next, personal devices](Personal-mode.md)
