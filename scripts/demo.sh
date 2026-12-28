#!/usr/bin/env bash
# One isolated Linux example. The PID namespace also cleans up child services
# after an abnormal exit. Never modify the real host's routes or profiles.
set -euo pipefail
cd "$(dirname "$0")/.."
case $(uname -m) in
    x86_64) rid=linux-x64 ;;
    aarch64) rid=linux-arm64 ;;
    *) echo "需要 Linux x64 或 ARM64" >&2; exit 1 ;;
esac
if [[ $(id -u) == 0 ]]; then
    echo "请在普通用户下运行，不需要 sudo。" >&2
    exit 1
fi
export AWA_SERVER_EXE="$PWD/artifacts/$rid/server/awaconnect-server"
export AWA_AGENT="$PWD/artifacts/$rid/agent/awaconnect"
export AWA_RUST_AGENT="$AWA_AGENT"
export AWA_DESKTOP="$PWD/artifacts/$rid/desktop/AwaConnect"
if [[ ! -x $AWA_DESKTOP && -x $PWD/artifacts/$rid/AwaConnect ]]; then
    export AWA_DESKTOP="$PWD/artifacts/$rid/AwaConnect"
fi
for file in "$AWA_SERVER_EXE" "$AWA_AGENT" "$AWA_DESKTOP"; do
    if [[ ! -x $file ]]; then
        echo "缺少 $file。请先构建或解包客户端和中心，详见 docs/quickstart.md。" >&2
        exit 1
    fi
done
umask 077
export AWAUI_X11_SHM=0
scripts/lab --list >/dev/null
exec unshare --user --map-root-user --net --pid --fork --kill-child --mount-proc \
    scripts/lab demo "$@"
