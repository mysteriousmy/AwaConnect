#!/usr/bin/env bash
# Run either the published directory tree or a freshly unpacked desktop tarball.
set -euo pipefail
folder=$(realpath "$1")
rid=${2:-linux-x64}
case "$rid" in
  linux-x64) arch=amd64; image=ubuntu@sha256:152dc042452c496007f07ca9127571cb9c29697f42acbfad72324b2bb2e43c98 ;;
  linux-arm64) arch=arm64; image=arm64v8/ubuntu@sha256:f97a5103cca28097326814718e711c9c41b54853c26959d73495e40b1dd608f2 ;;
  *) exit 2 ;;
esac
shift "$(( $# > 1 ? 2 : 1 ))"
docker run --rm -i --platform "linux/$arch" -v "$folder:/app:ro" "$@" "$image" \
  bash -se <<'BIONIC'
export DEBIAN_FRONTEND=noninteractive
set -o pipefail
ldd --version | sed -n 1p
/app/agent/awaconnect --version
launcher=/app/AwaConnect
if [[ ! -x $launcher ]]; then launcher=/app/desktop/AwaConnect; fi
"$launcher" --version
apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=15 update -qq
apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=20 install -y --no-install-recommends \
  libssl1.1 libfontconfig1 libx11-6 libx11-xcb1 libxcb1 libxcb-render0 libxcb-shm0 libxcb-randr0 \
  libxcb-xfixes0 libxcb-shape0 libxcb-cursor0 libxcb-xinput0 libxcb-xkb1 libxkbcommon-x11-0 \
  libxrandr2 libxi6 libxcursor1 libgl1 xvfb xauth xdotool fonts-dejavu-core >/tmp/apt.log || {
   tail -20 /tmp/apt.log
   exit 1
}
useradd --create-home appuser
runuser -u appuser -- env GUI="$launcher" AWAUI_LINUX_BACKEND=x11 AWAUI_RENDERER=software AWAUI_X11_SHM=0 \
  xvfb-run -a --server-args="-screen 0 1440x900x24 -nolisten tcp" bash -se <<'TEST'
umask 077
agent=/app/agent/awaconnect
data="$HOME/portable test"
cd "$HOME"
"$GUI" --data "$data" --software &
ui=$!
trap 'kill "$ui" 2>/dev/null || true; "$agent" --data "$data" stop || true' EXIT
timeout 55 xdotool search --sync --onlyvisible --pid "$ui" --name 'AwaConnect'
for n in {1..80}; do
    if [[ -s "$data/ipc.json" ]] && "$agent" --data "$data" --json status >/dev/null 2>&1; then break; fi
    sleep .25
done
kill -0 "$ui"
"$agent" --data "$data" --json status >/dev/null
kill "$ui"
wait "$ui" || true
"$agent" --data "$data" --json status >/dev/null
TEST
BIONIC
