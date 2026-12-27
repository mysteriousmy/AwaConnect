#!/usr/bin/env bash
# Build a Rust-only router probe with the firmware's own GCC and musl ABI.
set -euo pipefail
ulimit -c 0
umask 022
src=$(cd -- "$(dirname -- "$0")" && pwd -P)
target=${1:-malta/be}
mode=${2:-loopback}
case "$target" in
  malta/be)    triple=mips-unknown-linux-musl ;;
  malta/le)    triple=mipsel-unknown-linux-musl ;;
  x86/generic) triple=i686-unknown-linux-musl ;;
  x86/64)      triple=x86_64-unknown-linux-musl ;;
  armsr/armv7) triple=armv7-unknown-linux-musleabihf ;;
  armsr/armv8) triple=aarch64-unknown-linux-musl ;;
  *) echo "Unknown OpenWrt target: $target" >&2; exit 2 ;;
esac
case "$mode/$target" in
  loopback/*|peer/malta/be|peer/malta/le) ;;
  *) echo 'Use loopback on any target, or peer on malta/be or malta/le' >&2; exit 2 ;;
esac
export RUSTUP_TOOLCHAIN=${RUSTUP_TOOLCHAIN:-nightly-2026-12-23}
rustc -V
[[ -f "$(rustc --print sysroot)/lib/rustlib/src/rust/library/Cargo.toml" ]] ||
  { echo 'This test needs rust-src for the selected nightly' >&2; exit 1; }
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd "$work"
spec=${target//\//-}
url="https://downloads.openwrt.org/releases/25.12.7/targets/$target"
# Pin and verify all three archives before unpacking or invoking tools.
awk -v id="25.12.7-$spec" 'index($2, id "-") || index($2, id "_")' "$src/SHA256SUMS" > manifest
[[ $(wc -l <manifest) -eq 3 ]]
while read -r _ entry; do
  file=${entry#\*}
  if [[ -n ${OPENWRT_ARCHIVES:-} ]]; then
    cp "$OPENWRT_ARCHIVES/$spec/$file" "$file"
  else
    curl -fsSL --max-time 180 --retry 2 "$url/$file" -o "$file"
  fi
done <manifest
sha256sum --check manifest
mkdir sdk root
tar -xf openwrt-toolchain-*.tar.zst --strip-components=1 --no-same-owner -C sdk
tar -xf *-rootfs.tar.gz --no-same-owner -C root
export AWS_LC_SYS_USE_SYSTEM=0 CARGO_BUILD_JOBS=${CARGO_BUILD_JOBS:-4}
manifest="$src/../native/Cargo.toml"
(
  export STAGING_DIR="$work/sdk" CARGO_PROFILE_RELEASE_PANIC=abort
  compiler=("$STAGING_DIR"/toolchain-*/bin/*-openwrt-linux-musl*-gcc)
  [[ ${#compiler[@]} -eq 1 && -x ${compiler[0]} ]]
  prefix=${compiler[0]%-gcc}
  key=${triple//-/_}
  export "CC_$key=$prefix-gcc" "CXX_$key=$prefix-g++"
  export "AR_$key=$prefix-ar" "RANLIB_$key=$prefix-ranlib"
  export "CARGO_TARGET_${key^^}_LINKER=$prefix-gcc"
  export "CARGO_TARGET_${key^^}_RUSTFLAGS=-C link-self-contained=no -C target-feature=-crt-static"
  cargo build --manifest-path "$manifest" --locked --release --target-dir "$work/build" \
    --no-default-features --features router --bin router-probe --target "$triple" \
    -Z build-std=std,panic_abort
)
bash "$src/../certificates.sh"
mkdir -p root/app/certs
cp "build/$triple/release/router-probe" root/app/probe
stat -c 'ROUTER %s bytes' root/app/probe
readelf -d root/app/probe | grep NEEDED
readelf -l root/app/probe | grep 'program interpreter'
cp "$src/guest-init.sh" root/qi
chmod 755 root/qi
if [[ $mode == loopback ]]; then
  cp certs/*.{der,pk8} root/app/certs/
  bash "$src/boot.sh" "$target" "$mode"
else
  # The router has only the server private key. The PC has only the client key.
  cp certs/{ca.der,server.der,client.der,server.pk8} root/app/certs/
  touch root/app/peer
  mkdir -p host/certs project
  cp certs/{ca.der,server.der,client.der,client.pk8} host/certs/
  cp "$src/../QuicProbe.csproj" project/
  cp "$src/Peer.cs" project/Program.cs
  cargo build --manifest-path "$manifest" --release --lib --features nat --locked \
    --target-dir "$work/host-target"
  DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet publish project/QuicProbe.csproj -c Release -r linux-x64 \
    --disable-build-servers -p:UseSharedCompilation=false -p:RustArchive="$work/host-target/release/libqcheck.a" \
    -o "$work/host"
  unshare --user --map-root-user --net -- bash "$src/boot.sh" "$target" "$mode"
fi
