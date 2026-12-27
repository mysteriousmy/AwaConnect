#!/usr/bin/env bash
# Build one ABI with the corresponding OpenWrt toolchain. The device runs the Rust binary alone.
set -euo pipefail
ulimit -c 0
root=$(cd "$(dirname "$0")/.." && pwd -P)
cd "$root"
source scripts/build-environment.sh
target=$1
case "$target" in
  malta/be)    triple=mips-unknown-linux-musl; abi=mips_24kc ;;
  malta/le)    triple=mipsel-unknown-linux-musl; abi=mipsel_24kc ;;
  x86/generic) triple=i686-unknown-linux-musl; abi=i386_pentium4 ;;
  x86/64)      triple=x86_64-unknown-linux-musl; abi=x86_64 ;;
  armsr/armv7) triple=armv7-unknown-linux-musleabihf; abi=arm_cortex-a15_neon-vfpv4 ;;
  armsr/armv8) triple=aarch64-unknown-linux-musl; abi=aarch64_generic ;;
  *) echo "Unknown OpenWrt target: $target" >&2; exit 2 ;;
esac
spec=$(echo "$target"|tr / -)
awaconnect_cross_rust
[[ -f "$(rustc --print sysroot)/lib/rustlib/src/rust/library/Cargo.toml" ]] ||
  { echo "This target needs rust-src for $RUSTUP_TOOLCHAIN" >&2; exit 1; }
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
if [[ -n ${OPENWRT_SDK_DIR:-} ]]; then
  sdk="$OPENWRT_SDK_DIR"
else
  sdk="$work/sdk"
  mkdir "$sdk"
  entry=$(awk -v id="toolchain-25.12.7-$spec" 'index($2,id "_")' "$root/docs/experiments/quic/router/SHA256SUMS")
  read -r sha name <<<"$entry"
  name=$(printf %s "$name" |cut -c2-)
  [[ -n $sha && $name == openwrt-toolchain-*.tar.zst ]]
  if [[ -n ${OPENWRT_ARCHIVES:-} ]]; then
    package="$OPENWRT_ARCHIVES/$spec/$name"
  else
    package="$work/$name"
    curl -fsSL --max-time 300 --retry 2 "https://downloads.openwrt.org/releases/25.12.7/targets/$target/$name" -o "$package"
  fi
  echo "$sha  $package" | sha256sum -c -
  tar -xf "$package" --no-same-owner --strip-components=1 -C "$sdk"
fi
STAGING_DIR=$(realpath "$sdk")
export STAGING_DIR AWS_LC_SYS_USE_SYSTEM=0 AWA_RELEASE_TARGET="openwrt-$abi.tar.gz"
cc=("$STAGING_DIR"/toolchain-*/bin/*-openwrt-linux-musl*-gcc)
[[ ${#cc[@]} -eq 1 && -x ${cc[0]} ]]
prefix=${cc[0]%-gcc}
key=$(echo "$triple"|tr - _)
upper=$(echo "$key"|tr '[:lower:]' '[:upper:]')
export "CC_$key=$prefix-gcc" "CXX_$key=$prefix-g++" "AR_$key=$prefix-ar" "RANLIB_$key=$prefix-ranlib"
export "CARGO_TARGET_${upper}_LINKER=$prefix-gcc"
awaconnect_rust_paths -C link-self-contained=no -C target-feature=-crt-static
build="${CARGO_TARGET_DIR:-$root/target}"
cargo build --locked --features router --profile router --target-dir "$build" --bin awaconnect \
  --target "$triple" -Z build-std=std,panic_abort
out="$root/artifacts/openwrt/$abi"
mkdir -p "$out"
install -m 755 "$build/$triple/router/awaconnect" "$out/awaconnect"
readelf -h "$out/awaconnect" | grep -E 'Class:|Data:|Machine:|Flags:'
readelf -l "$out/awaconnect" | grep 'program interpreter'
readelf -d "$out/awaconnect" | grep NEEDED
scripts/awa upx "$out/awaconnect"
sha256sum "$out/awaconnect"
