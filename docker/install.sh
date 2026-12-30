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
    Linux-x86_64) arch=x64; digest=5cea7b371b4bf20eeb670dc657f6249d64b48a83295c377b709a40947f130c36 ;;
    Linux-aarch64|Linux-arm64) arch=arm64; digest=b028294e56aa466aec3f80378e28b15f8dc9cc0ed7772acd2a3bd376b413fc21 ;;
    *) echo "Expected Linux x86_64 or arm64" >&2; exit 1 ;;
esac
docker compose version >/dev/null
archive=AwaConnect-0.2.2-linux-$arch-server.tar.gz
stage=$(mktemp -d ./.awa-install.XXXXXXXX)
trap 'rm -f "$stage/archive"; rmdir "$stage"' EXIT
curl -fSL --proto '=https' --proto-redir '=https' --retry 3 \
    "https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.2/$archive" -o "$stage/archive"
printf '%s  %s\n' "$digest" "$stage/archive" | sha256sum -c -
mkdir -m 700 awaconnect-center
tar -xzf "$stage/archive" --strip-components=1 -C awaconnect-center
sh awaconnect-center/start.sh "$@"
