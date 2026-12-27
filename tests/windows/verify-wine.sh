#!/usr/bin/env bash
# Wine is an interoperability check only. Never use a user prefix, desktop or network.
set -euo pipefail
cd "$(dirname "$0")/../.."
umask 077
ulimit -c 0
if (( EUID == 0 || $# != 0 )); then
    echo 'Run tests/windows/verify-wine.sh as an ordinary user.' >&2
    exit 2
fi
host=artifacts/linux-x64
win=${AWA_WINDOWS_BUILD:-artifacts/win-x64}
for file in "$host/server/awaconnect-server" "$host/agent/awaconnect" \
    "$win/agent/awaconnect.exe" "$win/desktop/AwaConnect.exe"; do
    [[ -f $file ]] || { echo "Missing $file" >&2; exit 2; }
done
source scripts/build-environment.sh
scripts/lab --list >/dev/null
runtime=$(dirname "$(readlink -f "$(type -P dotnet)")")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
printf 'root:x:0:0:Lab:/work:/bin/bash\n' >"$work/passwd"
printf 'root:x:0:\n' >"$work/group"
printf '127.0.0.1 localhost\n::1 localhost\n' >"$work/hosts"
flags=(--unshare-all --uid 0 --gid 0 --cap-add CAP_NET_ADMIN --die-with-parent --new-session --clearenv
    --hostname awa-test --dev /dev --proc /proc --tmpfs /tmp --bind "$work" /work --chdir /work
    --ro-bind "$host/server" /server --ro-bind "$host/agent/awaconnect" /agent/awaconnect
    --ro-bind "$win/agent/awaconnect.exe" /win/agent/awaconnect.exe
    --ro-bind "$win/desktop/AwaConnect.exe" /win/AwaConnect.exe --ro-bind "$win/desktop/fonts" /win/fonts
    --ro-bind "$runtime/dotnet" /dotnet/dotnet --ro-bind "$runtime/host" /dotnet/host
    --ro-bind "$runtime/shared" /dotnet/shared --setenv DOTNET_ROOT /dotnet
    --ro-bind tests/AwaConnect.Lab/bin/Release/net11.0 /lab
    --ro-bind tests/ui/close-window.c /tests/close-window.c
    --setenv PATH /usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin --setenv LANG C.UTF-8
    --setenv HOME /work --setenv USER root --setenv WINEPREFIX /work/test-prefix --setenv WINEDEBUG -all
    # NativeAOT does not depend on Wine Mono or Gecko. Don't invoke their installers.
    --setenv WINEDLLOVERRIDES 'mscoree,mshtml,winemenubuilder.exe='
    --setenv XDG_RUNTIME_DIR /work/runtime --setenv DBUS_SESSION_BUS_ADDRESS unix:path=/nonexistent
    --setenv AWA_AGENT /agent/awaconnect --setenv AWA_SERVER_EXE /server/awaconnect-server
    --setenv AWA_WINDOWS_AGENT /win/agent/awaconnect.exe --setenv LIBGL_ALWAYS_SOFTWARE 1
    --setenv AWA_WINDOWS_DESKTOP /win/AwaConnect.exe --setenv AWA_PRIVATE_DISPLAY /work)
for dir in /usr /bin /sbin /lib /lib64 /etc/ld.so.cache /etc/fonts /sys/devices/system/cpu; do
    if [[ -e $dir ]]; then flags+=(--ro-bind "$dir" "$dir"); fi
done
for file in passwd group hosts; do flags+=(--ro-bind "$work/$file" "/etc/$file"); done
cat >"$work/check.sh" <<'INNER'
set -euo pipefail
mkdir -m 700 "$XDG_RUNTIME_DIR" "$WINEPREFIX"
ip link set lo up
cc -Wall -Wextra -Werror /tests/close-window.c -o /work/close -lX11
wine --version
wineserver -p120
trap 'wineserver -k || true' EXIT
timeout 60 wine cmd /c exit 0
/dotnet/dotnet /lab/AwaConnect.Lab.dll wine_peer
INNER
timeout 180 bwrap "${flags[@]}" -- xvfb-run -a --server-args="-screen 0 1440x980x24 -nolisten tcp" bash /work/check.sh </dev/null
