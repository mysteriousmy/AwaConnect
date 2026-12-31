# Themes, package verification and upgrades

[简体中文](Updates-zh-CN.md) · [Handbook](Home.md) · [Download](https://github.com/mysteriousmy/AwaConnect/releases/latest)

## Appearance

![Dark mode, accent palette and reduced motion](images/appearance.png)

Open **设置** or **偏好设置**. In **外观** use **① 深色模式** for light or dark, **②** for the accent color and **③ 减少动效** to skip effects such as the network transition. Preferences are stored on the device. They do not alter your connections or grants.

![Light theme in the same client](images/daylight.png)

## Find a release

In **应用更新** select **检查更新**. When enabled, the UI checks GitHub for stable versions daily while open. Choose the download link or select a different package from the release page. It won't silently replace the running agent. Turn off automatic checks if you prefer no update requests.

From a terminal, `awaconnect update --check` displays the installed version, latest stable release and changes. `awaconnect update` offers a download if there is a newer release. Save the current platform's CLI package to a new file with `awaconnect update --out update.tar.gz` on Linux or `awaconnect update --out update.zip` on Windows and macOS. Desktop users can select the full package, for example `--target win-x64.zip`. It checks length and GitHub's SHA-256 digest. Verify the publisher separately before installation.

The [terminal menu and live monitor](Command-line.md) respect the same automatic check preference and daily limit. `awaconnect preferences --auto-update false` disables automatic checks. Explicit `update`, `updates` and `download` commands still work. The CLI does not install files or restart the service.

On Arch, set `--target linux-x64.pkg.tar.zst` or `--target linux-arm64.pkg.tar.zst`. When upgrading from a version that uses the old filenames, use the [download page](https://mysteriousmy.github.io/AwaConnect/downloads.html) if the app has no matching link.

## Verify a package

Verify the signing key through a second trusted channel. A public key and digest obtained together from a compromised site cannot authenticate each other. The release public key file for v0.2.3 has SHA-256 `8c1ea96b28e5ddbd5919090c16ea06a7909f8b0a6343bcaa9d41492fa0ac50f6`. Download the archive, its matching `.minisig` and the verified `awaconnect.pub`.

Use Minisign 2 with SLH-DSA support (tested with 2.0.1). Pass the downloaded signature explicitly with `-x`.

```bash
sha256sum awaconnect.pub
file=AwaConnect-0.2.3-linux-x64-cli.tar.gz
minisign -V -H -p awaconnect.pub -m "$file" -x "$file.minisig"
```

Check the trusted comment, exact filename and intended version. Use the [stateful verifier](../release.md) for rollback protection. The stable manifest uses serial 102 and is valid for 90 days from signing. Check for a newer authenticated release if the manifest has expired. The SHA-256 digest of the Android signing certificate is `7f0cef0ac24f618c576f2f327c75702f5ba5f192792a413a1e3dd12e0ef6d040`. Inspect an APK with `apksigner verify --print-certs FILE.apk`.

## Upgrade without losing your identity

1. Choose an idle time. Note the full device and center fingerprints and the data paths. [Back up](../recovery.md) both active and alternate profiles. For an external database include a consistent database backup.
2. Stop the agent using `awaconnect stop` or the relevant service manager. Closing only the desktop window leaves the background process running. Stop the center before replacing its executable.
3. Install into a separate directory. Keep the old files until verification. Restart with the **original** data directory and service user. Reopen the UI, check the version and fingerprints, then use a real application.
4. If startup fails, stop the new service and restore a matching pair of executable and backup. Never start two copies of the same device identity at once. A reset erases both local identities and does not revoke the old registration at the center.

### Upgrading a subnet gateway to v0.2.3

Upgrade the gateway agent, any installed LuCI or web add-ons, and the receiver before sharing several subnets or enabling source preservation. Review the gateway's interfaces and next hops again, including saved startup approvals. Existing ordinary single-subnet grants remain usable. Before downgrading restore a matching backup. See [the illustrated gateway checklist](Subnet-routing.md).

## Compatibility

- **Linux** desktop and CLI target glibc 2.27. Ubuntu 18.04 launch checks cover the UI and service, with emulation used for some ARM64 tests. Graphical applications need working display libraries, fonts and a compatible CPU. The Linux center uses a static musl build.
- **Windows center** requires Windows 11 or Windows Server 2022 or later for TLS 1.3. See [server setup](Self-hosting.md).
- **Windows client** x64 targets Windows 7 SP1 APIs with compatibility libraries. To use the virtual adapter on Windows 7, [apply system updates](Troubleshooting.md#other-frequent-issues) and keep the matching Wintun DLL. Testing in Windows 7 SP1 and Windows 10 x64 VMs and Wine cannot guarantee every driver, GPU, TLS endpoint or physical machine works. The ARM64 package targets modern Windows. UPX builds disable CFG. Windows packages lack a commercial Authenticode signature.
- **macOS** universal assets use an ad hoc signature. Apple Developer ID and notarization aren't included. Inspect the source and verify the release before deciding to run it.
- **Android** uses `org.awaconnect.client`. Verify the certificate and install over the existing app. If Android reports a signature mismatch, stop and check the download. Uninstalling erases the device identity.
- Use maintained OS and firmware versions where possible. A compatibility build cannot supply missing OS security fixes.

---

[Handbook](Home.md) · [Next](Troubleshooting.md)
