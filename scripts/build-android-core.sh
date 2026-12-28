#!/usr/bin/env bash
# Build a shared transport library for the private Android foreground service.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
awaconnect_cross_rust
root="$PWD"
case "$1" in
  android-x64) triple=x86_64-linux-android; abi=x86_64 ;;
  android-arm64) triple=aarch64-linux-android; abi=arm64-v8a ;;
  *) echo "Expected android-x64 or android-arm64" >&2; exit 2 ;;
esac
: "${ANDROID_HOME:?Set ANDROID_HOME to the installed Android SDK}"
ndk="${ANDROID_NDK_HOME:-$ANDROID_HOME/ndk/28.2.13676358}"
tools="$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin"
cc="$tools/${triple}26-clang"
[[ -x "$cc" ]] || { echo "Missing NDK compiler $cc" >&2; exit 1; }
key=$(echo "$triple" | tr - _)
upper=$(echo "$key" | tr '[:lower:]' '[:upper:]')
export "CC_$key=$cc" "CXX_$key=$cc++" "AR_$key=$tools/llvm-ar" "RANLIB_$key=$tools/llvm-ranlib"
export "CARGO_TARGET_${upper}_LINKER=$cc"
awaconnect_rust_paths -C link-arg=-Wl,-z,max-page-size=16384
export ANDROID_NDK_HOME="$ndk" ANDROID_NDK_ROOT="$ndk" AWS_LC_SYS_USE_SYSTEM=0
build="${CARGO_TARGET_DIR:-$root/target}"
cargo rustc -p awaconnect-core --target-dir "$build" --target "$triple" --locked --lib --release --crate-type cdylib
out="$root/artifacts/android/libs/$abi"
mkdir -p "$out"
"$tools/llvm-strip" -o "$out/libawaconnect_core.so" "$build/$triple/release/libawaconnect_core.so"
readelf -lW "$out/libawaconnect_core.so" | grep LOAD
readelf -d "$out/libawaconnect_core.so" | grep NEEDED
for symbol in create run stop free android_keys android_web android_vpn network_available network_lost; do
    readelf --dyn-syms -W "$out/libawaconnect_core.so" | grep -E " awa_${symbol}_v1$"
done
sha256sum "$out/libawaconnect_core.so"
