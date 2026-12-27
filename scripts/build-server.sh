#!/usr/bin/env bash
# Build a self-contained Linux or Windows center on a Linux build host.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
rid=${1:-linux-x64}
case "$rid" in
  linux-x64) export AWA_CPU=x86_64 ;;
  linux-arm64) export AWA_CPU=aarch64 ;;
  win-x64|win-arm64) ;;
  *) echo 'Expected linux-x64, linux-arm64, win-x64 or win-arm64' >&2; exit 2 ;;
esac
lock=true
[[ ${AWA_REFRESH_LOCKS:-0} == 1 ]] && lock=false
mkdir -p "artifacts/$rid"
# Keep simultaneous x64 and arm64 invocations from replacing Vite inputs.
# Close fd 9 in children so a persistent compiler cannot retain the lock.
exec 9>artifacts/.server-build.lock
flock 9
scripts/build-admin.sh 9>&-
if [[ $rid == win-* ]]; then
    scripts/build-windows-server.sh "$rid" 9>&-
    exit
fi
AWA_SYSROOT=$(scripts/awa server-native "$rid" 9>&-)
export AWA_SYSROOT CMAKE_TOOLCHAIN_FILE="$PWD/scripts/server-toolchain.cmake"
target=linux-musl-${rid#linux-}
# The opt-in QUIC relay uses a narrow, linked Quinn front end. No runtime
# .so, sidecar or system-installed MsQuic is needed in the static image.
triple="${AWA_CPU}-unknown-linux-musl"
archive="${CARGO_TARGET_DIR:-$PWD/target}/$triple/router/libawaconnect_quic_relay.a"
(
    awaconnect_cross_rust
    key=${triple//-/_}
    export "CC_$key=clang" "CXX_$key=clang++" "AR_$key=llvm-ar" "RANLIB_$key=llvm-ranlib"
    export "CFLAGS_$key=--target=$AWA_CPU-linux-musl --sysroot=$AWA_SYSROOT -fPIC"
    export AWS_LC_SYS_USE_SYSTEM=0
    awaconnect_rust_paths -C link-self-contained=no -C target-feature=-crt-static
    cargo build --locked -p awaconnect-quic-relay --lib --target "$triple" --profile router -Z build-std=std,panic_abort
) 9>&-
# The toolchain and its path are cached in CMakeCache.txt by the SDK.
libs="src/Server/obj/Release/net11.0/$target/libs"
out="$PWD/artifacts/$rid/server"
stage=$(mktemp -d "$PWD/artifacts/$rid/.server.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
if [[ -d $libs ]]; then mv "$libs" "$stage/old-libs"; fi
dotnet publish src/Server -c Release -r "$target" -p:SysRoot="$AWA_SYSROOT" \
  -p:AwaQuicArchive="$(realpath "$archive")" -p:RestoreLockedMode="$lock" -o "$stage/published" 9>&-
exe=awaconnect-server
test -s "$stage/published/$exe"
mkdir "$stage/new"
install -m 755 "$stage/published/$exe" "$stage/new/$exe"
scripts/awa server-elf "$stage/new/$exe" "$rid"
# Users can start the program from this directory and keep ./data beside it.
# Replace just the executable. Never move or delete an instance on rebuild.
[[ ! -L $out ]] || { echo "Refusing a symlinked server output directory" >&2; exit 1; }
mkdir -p "$out"
mv -fT "$stage/new/$exe" "$out/$exe"
echo "$out/$exe"
