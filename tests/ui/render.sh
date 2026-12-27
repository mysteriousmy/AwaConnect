#!/usr/bin/env bash
# Pixel-level regression. The desktop, nested Wayland compositor, cursor
# and clipboard all belong to a private X server, with no host session bus.
set -euo pipefail
cd "$(dirname "$0")/../.."
scripts/lab --list >/dev/null
temp=$(mktemp -d)
trap 'rm -rf -- "$temp"' EXIT
umask 077
unset DISPLAY XAUTHORITY WAYLAND_DISPLAY WAYLAND_SOCKET NIRI_SOCKET XDG_ACTIVATION_TOKEN
unset SESSION_MANAGER AT_SPI_BUS_ADDRESS XDG_CURRENT_DESKTOP DESKTOP_SESSION SWAYSOCK
unset AWAUI_RENDERER AWAUI_LINUX_BACKEND AWAUI_DEVTOOLS
unset VK_DRIVER_FILES VK_ICD_FILENAMES VK_ADD_DRIVER_FILES
export HOME="$temp/home" XDG_RUNTIME_DIR="$temp/run" TMPDIR="$temp" AWA_PRIVATE_DISPLAY="$temp"
export XDG_CONFIG_HOME="$temp/config" XDG_CACHE_HOME="$temp/cache" XDG_DATA_HOME="$temp/data"
export XDG_STATE_HOME="$temp/state" XDG_SESSION_TYPE=x11 DBUS_SESSION_BUS_ADDRESS="unix:path=$temp/no-session"
export AWAUI_X11_SHM=0 LIBGL_ALWAYS_SOFTWARE=1 WINIT_UNIX_BACKEND=x11 GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1
mkdir -m 700 "$HOME" "$XDG_RUNTIME_DIR" "$XDG_CONFIG_HOME"
cc -Wall -Wextra -Werror tests/ui/close-window.c -o "$temp/close" -lX11
export AWA_RENDER_TEST=render
if [[ ${1:-} == --titlebar ]]; then
    export AWA_RENDER_TEST=titlebar
    shift
fi
unshare --user --map-root-user --net --pid --fork --kill-child --mount-proc bash -euc '
    ip link set lo up
    result=0
    xvfb-run -a -e "$TMPDIR/xvfb.log" --server-args="-screen 0 1480x1160x24 -nolisten tcp" \
        scripts/lab "$AWA_RENDER_TEST" "$@" || result=$?
    # xvfb-run signals Xvfb without necessarily reaping it. Let Xvfb
    # unlink its socket and display lock before the PID namespace exits.
    for _ in {1..60}; do
        pgrep -x Xvfb >/dev/null || break
        sleep .05
    done
    exit "$result"
' render "$@"
