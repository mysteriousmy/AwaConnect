#!/usr/bin/env bash
# Linux x86-64 host. Invoking with a linux-musl-* RID also boots an isolated VM.
set -euo pipefail
umask 077
ulimit -c 0
src=$(cd -- "$(dirname -- "$0")" && pwd -P)
mode=${1:-linux-x64}
rid=$mode
if [[ $mode == nat ]]; then rid=linux-x64; fi
case "$rid" in
  linux-x64)         triple= ;;
  linux-musl-x64)    triple=x86_64-unknown-linux-musl;    zig_target=x86_64-linux-musl ;;
  linux-musl-arm64)  triple=aarch64-unknown-linux-musl;   zig_target=aarch64-linux-musl ;;
  linux-musl-arm)    triple=armv7-unknown-linux-musleabihf; zig_target=arm-linux-musleabihf ;;
  *) echo "Unsupported RID: $rid" >&2; exit 2 ;;
esac
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/project" "$work/app"
cp "$src/QuicProbe.csproj" "$work/project/"
cd "$work"
export AWS_LC_SYS_USE_SYSTEM=0 DOTNET_CLI_TELEMETRY_OPTOUT=1
export CARGO_BUILD_JOBS=${CARGO_BUILD_JOBS:-4}
project=project/QuicProbe.csproj
args=()
if [[ $mode == nat ]]; then
  args+=(--features nat)
  cp "$src/nat/Peer.cs" project/Program.cs
else
  cp "$src/Program.cs" project/
fi
unwind=
router=false
lib="$work/target/release/libqcheck.a"
if [[ -n $triple ]]; then
  router=true
  args+=(--target "$triple")
  lib="$work/target/$triple/release/libqcheck.a"
  rustroot=$("${RUSTC:-rustc}" --print sysroot)
  unwind="$rustroot/lib/rustlib/$triple/lib/self-contained/libunwind.a"
  [[ -f "$unwind" ]] || { echo "Missing Rust target $triple or libunwind.a" >&2; exit 1; }
  dotnet restore "$project" -r "$rid" -p:UseRouterSdk=true
  # Use the Zig toolset restored by AotAnywhere, or an explicit absolute path.
  ZIG=${ZIG:-${NUGET_PACKAGES:-$HOME/.nuget/packages}/vezel.zig.toolsets.linux-x64/0.17.1.1/tools/zig}
  [[ -x "$ZIG" ]] || { echo 'Set ZIG to the absolute path of Zig 0.17.1' >&2; exit 1; }
  export ZIG zig_target
  cat > cc-zig <<'WRAPPER'
#!/usr/bin/env bash
set -eu
params=()
for arg in "$@"; do
  case "$arg" in --target=*|-target=*) continue ;; esac
  params+=("$arg")
done
exec "$ZIG" cc -target "$zig_target" "${params[@]}"
WRAPPER
  chmod 700 cc-zig
  suffix=${triple//-/_}
  archiver=$(command -v llvm-ar)
  export "CC_$suffix=$work/cc-zig" "AR_$suffix=$archiver"
  export "CFLAGS_$suffix=-fsanitize-trap=undefined"
fi
cargo build --manifest-path "$src/native/Cargo.toml" --release --lib --locked \
  --target-dir "$work/target" "${args[@]}"
dotnet publish "$project" -c Release -r "$rid" -o "$work/app" --disable-build-servers \
  -p:UseSharedCompilation=false -p:UseRouterSdk="$router" \
  -p:RustArchive="$lib" -p:UnwindArchive="$unwind"
stat -c '%n %s bytes' app/QuicProbe
readelf -d app/QuicProbe | grep NEEDED
(cd app && bash "$src/certificates.sh")
if [[ $router == true ]]; then
  bash "$src/openwrt.sh" "$rid"
elif [[ $mode == nat ]]; then
  lab="$src/../../../scripts/lab"
  "$lab" --list >/dev/null
  cd app
  for mapping in preserve rewrite dependent; do
    timeout --kill-after=3s 35s unshare --user --map-root-user --net -- \
      "$lab" quic_probe "$mapping"
  done
else
  cd app
  timeout 75s ./QuicProbe
fi
