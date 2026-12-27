#!/usr/bin/env bash
# The owner supplies an external APK signing key on the release machine.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ $# -lt 1 || $# -gt 3 ]]; then
    echo "Usage: $0 ABI [--web] [--luci]" >&2
    exit 2
fi
umask 022
abi=$1
shift
web=0
luci=0
for addon in "$@"; do
    case $addon in
        --web) web=1 ;;
        --luci) luci=1 ;;
        *) echo "Unknown component" >&2; exit 2 ;;
    esac
done
case "$abi" in
    mips_24kc|mipsel_24kc|i386_pentium4|x86_64|arm_cortex-a15_neon-vfpv4|aarch64_generic) ;;
    *) echo "Unknown ABI" >&2; exit 2 ;;
esac
apk=${APK:-apk}
revision=${AWA_APK_REVISION:-1}
if [[ ! $revision =~ ^[1-9][0-9]{0,4}$ ]]; then
    echo "Set AWA_APK_REVISION to a decimal integer in 1..99999." >&2
    exit 2
fi
src=scripts/deploy/openwrt
out=${AWA_APK_OUT:-"$PWD/artifacts/openwrt/$abi"}
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
mkdir -p "$out"
install -Dm755 "artifacts/openwrt/$abi/awaconnect" "$stage/usr/bin/awaconnect"
install -Dm755 "$src/awaconnect.init" "$stage/etc/init.d/awaconnect"
install -Dm755 "$src/awactl" "$stage/usr/sbin/awactl"
install -Dm755 "$src/awa-firewall" "$stage/usr/libexec/awa-firewall"
install -Dm755 "$src/awa-network" "$stage/usr/sbin/awa-network"
install -Dm755 "$src/awaconnect-net.init" "$stage/etc/init.d/awaconnect-net"
install -Dm755 "$src/awaconnect-cli" "$stage/usr/libexec/awaconnect-cli"
# APK captures ownership from the source tree. A user namespace makes
# the staging user UID 0 only in this build, without privileged writes.
runner=()
if [[ $EUID != 0 ]]; then runner=(unshare --user --map-root-user); fi
sign=()
if [[ -n ${APK_SIGN_KEY:-} ]]; then
    [[ -f "$APK_SIGN_KEY" ]]
    sign=(--sign-key "$APK_SIGN_KEY")
else
    echo "Unsigned local build. Set APK_SIGN_KEY before installing." >&2
fi
release=$(sed -n 's|.*<Version>\([0-9.]*\)</Version>.*|\1|p' Directory.Build.props)
[[ $release =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
version="$release-r$revision"
package="$out/awaconnect-$version.apk"
"${runner[@]}" "$apk" mkpkg --compat 3.0.0 --files "$stage" --output "$package" \
    -I "name:awaconnect" -I "version:$version" -I "arch:$abi" \
    -I "description:Self-hosted AwaConnect device agent" \
    -I "license:LicenseRef-MITNC-1.0" -I "depends:libc libgcc1 procd" \
    --script "post-install:$src/post-install" --script "pre-deinstall:$src/pre-deinstall" \
    "${sign[@]}"
sha256sum "$package"
if (( web )); then
    addon="$stage/addon"
    "${AWA_PACK_TOOL:-scripts/awa}" pack-web --compact artifacts/web/wwwroot "$addon/usr/share/awaconnect/wwwroot"
    console="$out/awaconnect-web-$version.apk"
    "${runner[@]}" "$apk" mkpkg --compat 3.0.0 --files "$addon" --output "$console" \
        -I "name:awaconnect-web" -I "version:$version" -I "arch:noarch" \
        -I "description:Optional AwaConnect loopback WebAssembly console" \
        -I "license:LicenseRef-MITNC-1.0" -I "depends:awaconnect=$version" \
        "${sign[@]}"
    sha256sum "$console"
fi
if (( luci )); then
    panel="$out/luci-app-awaconnect-$version.apk"
    # Normalize modes even if the signing workstation uses a private umask.
    luci_root="$stage/luci"
    for file in usr/share/{luci/menu.d,rpcd/acl.d}/luci-app-awaconnect.json \
        www/luci-static/resources/view/awaconnect/overview.js; do
        install -Dm644 "$src/luci/$file" "$luci_root/$file"
    done
    install -Dm755 "$src/luci/usr/libexec/rpcd/awaconnect" "$luci_root/usr/libexec/rpcd/awaconnect"
    "${runner[@]}" "$apk" mkpkg --compat 3.0.0 --files "$luci_root" --output "$panel" \
        -I "name:luci-app-awaconnect" -I "version:$version" -I "arch:noarch" \
        -I "description:LuCI service, pairing and share management for AwaConnect" \
        -I "license:LicenseRef-MITNC-1.0" -I "depends:awaconnect=$version luci-base rpcd" \
        "${sign[@]}"
    sha256sum "$panel"
fi
