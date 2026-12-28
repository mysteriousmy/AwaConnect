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
    Linux-x86_64) arch=x64; digest=237f02b93ac0abc9e3a1afb4edbf388705018ab7b46ca9c42e5bb76401d90550 ;;
    Linux-aarch64|Linux-arm64) arch=arm64; digest=d106e796809844b7cee1117ef52cd388f32ace951667b5ac68ec46291fae6cb8 ;;
    *) echo "Expected Linux x86_64 or arm64" >&2; exit 1 ;;
esac
docker compose version >/dev/null
archive=AwaConnect-0.2.1-linux-$arch-server.tar.gz
stage=$(mktemp -d ./.awa-install.XXXXXXXX)
trap 'rm -f "$stage/archive"; rmdir "$stage"' EXIT
curl -fSL --proto '=https' --proto-redir '=https' --retry 3 \
    "https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.1/$archive" -o "$stage/archive"
printf '%s  %s\n' "$digest" "$stage/archive" | sha256sum -c -
mkdir -m 700 awaconnect-center
tar -xzf "$stage/archive" --strip-components=1 -C awaconnect-center
sh awaconnect-center/start.sh "$@"
