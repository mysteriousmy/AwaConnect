#!/usr/bin/env bash
# Assemble immutable binary inputs. No release secrets or write permission.
set -euo pipefail
cd "$(dirname "$0")/../.."
export LC_ALL=C.UTF-8
mkdir -p artifacts/packages
unzip -q -o artifacts/web/wwwroot.zip -d artifacts/web/wwwroot
for rid in linux-x64 linux-arm64 osx-x64 osx-arm64 win-arm64 win-x64; do
    ext=
    if [[ $rid == win-* ]]; then
        ext=.exe
        scripts/awa wintun "$rid"
    fi
    for file in agent/awaconnect desktop/AwaConnect; do
        bin="artifacts/$rid/$file$ext"
        chmod 755 "$bin"
        if [[ $rid == win-x64 ]]; then
            scripts/awa upx --rid "$rid" "$bin"
        fi
    done
    if [[ $rid != osx-* ]]; then scripts/awa check-compat "$rid"; fi
    scripts/awa stage-web "$rid" 1
    scripts/awa package desktop "$rid"
    scripts/awa package desktop "$rid" --no-web
    scripts/awa package cli "$rid"
done
chmod +x artifacts/linux-*/server/awaconnect-server artifacts/win-*/server/awaconnect-server.exe artifacts/openwrt/*/awaconnect
for category in source server openwrt web; do scripts/awa package "$category"; done
scripts/awa corresponding

# The external signing step must receive exactly the APKs from the Android jobs.
for abi in arm64 x64; do
    cp "artifacts/android/awaconnect-android-$abi-unsigned.apk" artifacts/packages/
done
cp artifacts/inventory/{dependencies.cdx.json,THIRD-PARTY-NOTICES.txt} artifacts/packages/
export AWA_SERVER_EXE="$PWD/artifacts/linux-x64/server/awaconnect-server"
export AWA_RUST_AGENT="$PWD/artifacts/linux-x64/agent/awaconnect" AWA_AGENT="$PWD/artifacts/linux-x64/agent/awaconnect"
scripts/lab --list >/dev/null
"$AWA_AGENT" --version
artifacts/linux-x64/desktop/AwaConnect --version
if [[ ${GITHUB_ACTIONS:-} == true ]]; then
    # One isolated, loopback-only network namespace for this runner.
    sudo --preserve-env=AWA_AGENT,AWA_RUST_AGENT,AWA_SERVER_EXE \
        unshare --net --pid --fork --mount-proc bash -ec \
        'ip link set lo up; exec setpriv --reuid="$SUDO_UID" --regid="$SUDO_GID" --clear-groups scripts/lab console'
fi
