#!/usr/bin/env bash
# No window, cursor or clipboard operations on the user's display.
set -euo pipefail
cd "$(dirname "$0")/../.."
scripts/lab --list >/dev/null
temp=$(mktemp -d)
trap 'rm -rf -- "$temp"' EXIT
cc -Wall -Wextra -Werror tests/ui/close-window.c -o "$temp/close" -lX11
unset WAYLAND_DISPLAY WAYLAND_SOCKET DISPLAY XAUTHORITY SESSION_MANAGER AT_SPI_BUS_ADDRESS
unset NIRI_SOCKET SWAYSOCK XDG_ACTIVATION_TOKEN XDG_CURRENT_DESKTOP DESKTOP_SESSION
unset AWAUI_LINUX_BACKEND AWAUI_DEVTOOLS
# A missing DBUS_SESSION_BUS_ADDRESS alone still triggers an AwAUI fallback
# to /run/user/<uid>/bus. Keep dialogs, preferences and caches off the user desktop.
mkdir -m 700 "$temp/home" "$temp/run"
export HOME="$temp/home" XDG_RUNTIME_DIR="$temp/run" DBUS_SESSION_BUS_ADDRESS="unix:path=$temp/no-session"
export XDG_DATA_HOME="$HOME/.local/share" XDG_CONFIG_HOME="$HOME/.config" XDG_CACHE_HOME="$HOME/.cache"
export XDG_STATE_HOME="$HOME/.local/state" GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1
export XDG_SESSION_TYPE=x11 AWAUI_RENDERER=software
export TMPDIR="$temp" AWA_PRIVATE_DISPLAY="$temp" AWAUI_X11_SHM=0
result=0
xvfb-run -a --server-args="-screen 0 1440x1120x24 -nolisten tcp" \
    scripts/lab desktop_peer "$@" || result=$?
# Allow the private X server to remove its lock before the PID namespace exits.
for _ in {1..60}; do
    pgrep -x Xvfb >/dev/null || break
    sleep .05
done
exit "$result"
