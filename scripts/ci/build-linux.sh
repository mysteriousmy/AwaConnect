#!/usr/bin/env bash
# Each hosted job exports an explicit list of files. No directory containing
# debug signatures, toolchains or local runtime state is uploaded.
set -euo pipefail
cd "$(dirname "$0")/../.."
job=$1
out=$PWD/artifacts/drop
mkdir -p "$out"
case "$job" in
  web)
    scripts/setup-dotnet.sh wasm-tools
    scripts/build-web.sh
    install -Dm644 artifacts/web/wwwroot.zip "$out/web/wwwroot.zip"
    ;;
  android-*)
    scripts/setup-dotnet.sh android
    # Install the target into the toolchain used by build-android-core.sh.
    source scripts/build-environment.sh
    awaconnect_cross_rust
    case "$job" in
      android-arm64) api=aarch64-linux-android ;;
      android-x64) api=x86_64-linux-android ;;
      *) exit 2 ;;
    esac
    rustup toolchain install "$RUSTUP_TOOLCHAIN" --profile minimal --target "$api"
    manager=$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager
    if [[ ! -x $manager ]]; then
      manager=$(find "$ANDROID_HOME/cmdline-tools" -name sdkmanager -type f | sort -V | tail -1)
    fi
    packages=()
    if [[ ! -f "$ANDROID_HOME/platforms/android-37.0/android.jar" && ! -f "$ANDROID_HOME/platforms/android-37/android.jar" ]]; then
      packages+=('platforms;android-37.0')
    fi
    [[ -x "$ANDROID_HOME/build-tools/37.0.0/zipalign" ]] || packages+=('build-tools;37.0.0')
    [[ -d "$ANDROID_HOME/ndk/28.2.13676358" ]] || packages+=('ndk;28.2.13676358')
    if (( ${#packages[@]} )); then "$manager" --sdk_root="$ANDROID_HOME" "${packages[@]}"; fi
    export ANDROID_NDK_HOME="$ANDROID_HOME/ndk/28.2.13676358"
    AWA_ANDROID_RELEASE=1 scripts/build-android.sh "$job"
    file="awaconnect-$job-unsigned.apk"
    install -Dm644 "artifacts/android/${job#android-}/$file" "$out/android/$file"
    ;;
  router-*)
    scripts/setup-dotnet.sh
    rustup toolchain install nightly-2026-12-23 --profile minimal --component rust-src
    scripts/build-openwrt.sh "${2:?OpenWrt target required}"
    abi=${job#router-}
    install -Dm755 "artifacts/openwrt/$abi/awaconnect" "$out/openwrt/$abi/awaconnect"
    ;;
  server-*)
    rid=${job#server-}
    scripts/setup-dotnet.sh
    rustup toolchain install nightly-2026-12-23 --profile minimal --component rust-src
    scripts/build-server.sh "$rid"
    name=awaconnect-server
    if [[ $rid == win-* ]]; then name+=.exe; fi
    install -Dm755 "artifacts/$rid/server/$name" "$out/$rid/server/$name"
    ;;
  desktop-*)
    rid=${job#desktop-}
    scripts/setup-dotnet.sh
    case "$rid" in
      linux-arm64) api=aarch64-unknown-linux-gnu ;;
      linux-x64) api=x86_64-unknown-linux-gnu ;;
      osx-x64) api=x86_64-apple-darwin ;;
      osx-arm64) api=aarch64-apple-darwin ;;
      win-arm64) api=aarch64-pc-windows-msvc ;;
      *) exit 2 ;;
    esac
    rustup toolchain install nightly-2026-12-23 --profile minimal --component rust-src --target "$api"
    AWA_WITH_WEB=0 scripts/build-desktop.sh "$rid"
    ext=
    if [[ $rid == win-* ]]; then ext=.exe; fi
    for file in agent/awaconnect desktop/AwaConnect; do
      install -Dm755 "artifacts/$rid/$file$ext" "$out/$rid/$file$ext"
    done
    cp -R "artifacts/$rid/desktop/fonts" "$out/$rid/desktop/"
    ;;
  *) exit 2 ;;
esac
