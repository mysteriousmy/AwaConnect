#!/bin/sh
# Generated from the verified AwaConnect manifest. Downloads a versioned Linux
# release. The container image is built offline, using only its server binary.
set -eu
umask 077
[ "$#" -ge 1 ] && [ "$#" -le 4 ] || {
    echo "Usage: sh install.sh DEVICE_DNS_OR_IPV4 [DEVICE_PORT [ADMIN_PORT [QUIC_PORT]]]" >&2
    exit 1
}
[ ! -e awaconnect-center ] && [ ! -L awaconnect-center ] || {
    echo "awaconnect-center already exists. Use the upgrade procedure." >&2
    exit 1
}
case "$(uname -s)-$(uname -m)" in
    Linux-x86_64) arch=x64; digest=f74fa71e829e2e3d28a95d09553b7336deddfe99c0561b369bbf54354f55cf5b ;;
    Linux-aarch64|Linux-arm64) arch=arm64; digest=f41f9e8c3eb820cdb2d983218fffe85c15bdde343a421bc31fe0d8e05bf298c0 ;;
    *) echo "Expected Linux x86_64 or arm64" >&2; exit 1 ;;
esac
docker compose version >/dev/null
archive=AwaConnect-0.2.0-linux-$arch-server.tar.gz
stage=$(mktemp -d ./.awa-install.XXXXXXXX)
trap 'rm -f "$stage/archive"; rmdir "$stage"' EXIT
curl -fSL --proto '=https' --proto-redir '=https' --retry 3 \
    "https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.0/$archive" -o "$stage/archive"
printf '%s  %s\n' "$digest" "$stage/archive" | sha256sum -c -
mkdir -m 700 awaconnect-center
tar -xzf "$stage/archive" --strip-components=1 -C awaconnect-center
sh awaconnect-center/start.sh "$@"
