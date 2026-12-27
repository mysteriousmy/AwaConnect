#!/usr/bin/env bash
# One ephemeral AVD, test-only data, no host adb socket, USB, desktop or IP network.
set -euo pipefail
cd "$(dirname "$0")/../.."
umask 077
ulimit -c 0
if (( EUID == 0 || $# < 2 || $# > 3 )); then
  echo "Usage as a regular user: $0 {36|37} NEW-LAB.apk [LEGACY-LAB.apk]" >&2
  exit 2
fi
case $1 in
  36) system=android-36/google_apis/x86_64; page=4096 ;;
  37) system=android-37.1/google_apis_playstore_ps16k/x86_64; page=16384 ;;
  *) echo "Unsupported test image" >&2; exit 2 ;;
esac
sdk=${AWA_EMULATOR_SDK:-${ANDROID_HOME:?Set ANDROID_HOME}}
jdk=${JAVA_HOME:?Set JAVA_HOME}
normal=artifacts/android/x64/org.awaconnect.mobile-Signed.apk
host=artifacts/linux-x64
ram=${AWA_EMULATOR_MEMORY_MIB:-4096}
[[ $ram =~ ^(3072|4096|6144)$ ]] || { echo "Use 3072, 4096 or 6144 MiB." >&2; exit 2; }
for f in "$sdk/emulator/emulator" "$sdk/cmdline-tools/latest/bin/avdmanager" \
  "$sdk/platform-tools/adb" "$sdk/system-images/$system/system.img" \
  "$host/server/awaconnect-server" "$host/agent/awaconnect" "$jdk/bin/java" \
  "$normal" "$2" "${3:-$2}"; do
  [[ -f "$f" ]] || { echo "Missing test dependency $f" >&2; exit 2; }
done
[[ -r /dev/kvm && -w /dev/kvm ]] || { echo "Requires KVM access" >&2; exit 2; }
source scripts/build-environment.sh
scripts/lab --list >/dev/null
runtime=$(dirname "$(readlink -f "$(type -P dotnet)")")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
printf 'root:x:0:0:Lab:/work:/bin/bash\n' >"$work/passwd"
printf 'root:x:0:\n' >"$work/group"
printf '127.0.0.1 localhost\n::1 localhost\n' >"$work/hosts"
flags=(--unshare-all --uid 0 --gid 0 --cap-add CAP_NET_ADMIN --die-with-parent --new-session --clearenv
  --hostname awa-test --dev /dev --dev-bind /dev/kvm /dev/kvm --proc /proc --tmpfs /tmp
  --bind "$work" /work --chdir /work --ro-bind "$jdk" /jdk
  --ro-bind "$host/server" /server --ro-bind "$host/agent/awaconnect" /agent/awaconnect
  --ro-bind "$normal" /apk/normal.apk --ro-bind "$2" /apk/new.apk
  --ro-bind "$runtime/dotnet" /dotnet/dotnet --ro-bind "$runtime/host" /dotnet/host
  --ro-bind "$runtime/shared" /dotnet/shared --setenv DOTNET_ROOT /dotnet
  --ro-bind tests/AwaConnect.Lab/bin/Release/net11.0 /lab
  --ro-bind "$sdk/system-images/$system" "/sdk/system-images/$system"
  --setenv PATH /jdk/bin:/sdk/platform-tools:/sdk/cmdline-tools/latest/bin:/sdk/emulator:/usr/bin:/bin
  --setenv HOME /work --setenv LANG C.UTF-8 --setenv JAVA_HOME /jdk --setenv ANDROID_HOME /sdk
  --setenv ANDROID_USER_HOME /work/android --setenv ANDROID_AVD_HOME /work/devices
  --setenv ANDROID_EMULATOR_HOME /work/android --setenv ANDROID_EMULATOR_USE_SYSTEM_LIBS 1
  --setenv ANDROID_ADB_SERVER_PORT 5043 --setenv ANDROID_SERIAL emulator-5596
  --setenv AWA_AGENT /agent/awaconnect --setenv AWA_SERVER_EXE /server/awaconnect-server)
for dir in /usr /bin /sbin /lib /lib64 /etc/ld.so.cache /sys/devices/system/cpu; do
  if [[ -e $dir ]]; then flags+=(--ro-bind "$dir" "$dir"); fi
done
# Some distributions put the selected JDK's configuration outside JAVA_HOME.
if [[ -L "$jdk/conf" ]]; then
  config=$(realpath "$jdk/conf")
  if [[ "$config" =~ ^/etc/java[-0-9.a-zA-Z_]+$ ]]; then
    flags+=(--ro-bind "$config" "$config")
  fi
fi
for file in passwd group hosts; do flags+=(--ro-bind "$work/$file" "/etc/$file"); done
for dir in cmdline-tools emulator platform-tools; do flags+=(--ro-bind "$sdk/$dir" "/sdk/$dir"); done
if (( $# == 3 )); then flags+=(--ro-bind "$3" /apk/legacy.apk); fi
# adb can consume a shell's stdin. Keep the script on disk and require
# completion of the last APK check before reporting success.
cat >"$work/verify.sh" <<'LAB'
mkdir -p /work/{devices,android,config,cache,run}
export XDG_CONFIG_HOME=/work/config XDG_CACHE_HOME=/work/cache XDG_RUNTIME_DIR=/work/run
lab=(/dotnet/dotnet /lab/AwaConnect.Lab.dll)
"${lab[@]}" android_sandbox
avdmanager create avd -n AwaPrivate -d pixel_6 -k "system-images;${1//\//;}" <<<no >avd.log 2>&1 ||
  { tail -15 avd.log >&2; exit 1; }
adb -P 5043 start-server
emulator -avd AwaPrivate -port 5596 -no-window -no-snapshot -no-audio -no-boot-anim -no-metrics \
  -gpu swiftshader_indirect -camera-back none -camera-front none -accel on -memory "$4" -cores 4 \
  >emulator.log 2>&1 </dev/null &
emu=$!
cleanup() {
  if [[ ! -f /work/verified ]]; then
    # Give ActivityManager time to publish ApplicationExitInfo.
    sleep 1
    timeout 20 "${lab[@]}" android_peer --health || true
  fi
  timeout 8 adb -P 5043 -s emulator-5596 emu kill >/dev/null 2>&1 || true
  timeout 8 adb -P 5043 kill-server >/dev/null 2>&1 || true
}
trap cleanup EXIT
for ((i=0;i<180;i++)); do
  if ! kill -0 "$emu" 2>/dev/null; then tail -16 emulator.log >&2; exit 1; fi
  if [[ $(timeout 4 adb -P 5043 -s emulator-5596 shell getprop sys.boot_completed 2>/dev/null) == 1 ]]; then break; fi
  sleep 1
done
(( i < 180 )) || { tail -16 emulator.log >&2; exit 1; }
[[ $(adb -P 5043 -s emulator-5596 shell getconf PAGE_SIZE) == "$2" ]]
adb -P 5043 -s emulator-5596 shell wm dismiss-keyguard
echo "$1 ready, $2 byte pages, $4 MiB requested"
adb -P 5043 -s emulator-5596 shell cat /proc/meminfo | grep -E '^(MemTotal|MemAvailable|SwapTotal|SwapFree):'
extra=()
if [[ -f /apk/legacy.apk ]]; then extra+=(--legacy /apk/legacy.apk); fi
"${lab[@]}" android_keystore /apk/new.apk "${extra[@]}"
"${lab[@]}" android_peer --seconds "$3" --shortcut 10
"${lab[@]}" android_restart /apk/new.apk
"${lab[@]}" android_network /apk/new.apk
"${lab[@]}" android_visibility /apk/new.apk
"${lab[@]}" android_notification /apk/new.apk
"${lab[@]}" android_package /apk/normal.apk
touch /work/verified
LAB
bwrap "${flags[@]}" -- /bin/bash -eu -o pipefail /work/verify.sh "$system" "$page" "${AWA_ANDROID_TEST_SECONDS:-80}" "$ram" </dev/null
[[ -f "$work/verified" ]] || { echo "Incomplete Android verification" >&2; exit 1; }
