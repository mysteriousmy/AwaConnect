#!/usr/bin/env bash
# Invoked by build-server.sh after the embedded administration page is built.
# Linux host, NativeAOT with AotAnywhere's pinned Zig, no Windows DLL sidecars.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
awaconnect_cross_rust
rid=${1:?win-x64 or win-arm64}
case "$rid" in
  win-x64) cpu=x86_64 ;;
  win-arm64) cpu=aarch64 ;;
  *) exit 2 ;;
esac
triple=$cpu-pc-windows-msvc
tools="$PWD/target/awa-toolchain/server-$rid"
mkdir -p "$tools"
export SOURCE_DATE_EPOCH=${SOURCE_DATE_EPOCH:-946684800}
export AWA_ZIG="${NUGET_PACKAGES:-$HOME/.nuget/packages}/vezel.zig.toolsets.linux-x64/0.17.1.1/tools/zig"
export AWA_ZIG_TARGET="$cpu-windows-gnu"
common=(-p:NativeDebugSymbols=false -p:UseAotAnywhere=true "-p:RuntimeIdentifier=$rid" -p:CopyOutputSymbolsToPublishDirectory=false)
lock=true
[[ ${AWA_REFRESH_LOCKS:-0} == 1 ]] && lock=false
common+=("-p:RestoreLockedMode=$lock")
dotnet restore src/Server -p:Configuration=Release "${common[@]}"
[[ -x "$AWA_ZIG" ]]
# Cargo injects --target=*-msvc, replace it for Zig's C/Win32 headers.
cat >"$tools/cc" <<'CC'
#!/usr/bin/env bash
args=()
for arg; do case "$arg" in --target=*) ;; *) args+=("$arg") ;; esac; done
exec "$AWA_ZIG" "${0##*/}" -target "$AWA_ZIG_TARGET" "${args[@]}"
CC
cat >"$tools/zig" <<'LD'
#!/usr/bin/env bash
set -eu
if [[ $1 == cc ]]; then shift; exec "$AWA_ZIG" cc -s "$@"; fi
exec "$AWA_ZIG" "$@"
LD
chmod +x "$tools/cc" "$tools/zig"
cp "$tools/cc" "$tools/c++"
key=${triple//-/_}
export "CC_$key=$tools/cc" "CXX_$key=$tools/c++" "AR_$key=llvm-ar" "RANLIB_$key=llvm-ranlib"
export "CARGO_TARGET_${key^^}_LINKER=$tools/cc"
export AWS_LC_SYS_USE_SYSTEM=0 CARGO_PROFILE_RELEASE_PANIC=abort
cflags=(-fno-sanitize=undefined)
case ${AWA_WINDOWS_UPX:-1} in
  1) common+=(-p:ControlFlowGuard=None -p:AwaWindowsUpx=true
         "-p:NativeIntermediateOutputPath=obj/Release/$rid/native-upx/"
         "-p:NativeOutputPath=bin/Release/$rid/native-upx/")
     awaconnect_rust_paths ;;
  0) common+=(-p:ControlFlowGuard=Guard -p:AwaWindowsUpx=false)
     awaconnect_rust_paths -Ccontrol-flow-guard=yes
     cflags+=(-mguard=cf) ;;
  *) echo "Expected AWA_WINDOWS_UPX=1 or 0" >&2; exit 2 ;;
esac
export "CFLAGS_$key=${cflags[*]}" "CXXFLAGS_$key=${cflags[*]}"
cargo build -p awaconnect-quic-relay --locked --target "$triple" --lib --release -Z build-std=std,panic_abort
archive="${CARGO_TARGET_DIR:-$PWD/target}/$triple/release/awaconnect_quic_relay.lib"

# SQLite 3.55.0 public-domain amalgamation. Fail closed on any cache mismatch.
source_dir=${AWA_SERVER_ARCHIVES:-$tools}
zip="$source_dir/sqlite-amalgamation-3550000.zip"
if [[ ! -f "$zip" && -z ${AWA_SERVER_ARCHIVES:-} ]]; then
    curl -fsSL --proto '=https' --proto-redir '=https' --retry 3 \
        https://sqlite.org/2026/sqlite-amalgamation-3550000.zip -o "$zip.part"
    mv "$zip.part" "$zip"
fi
pin="$PWD/scripts/windows-sqlite.sha256"
(cd "$source_dir" && sha256sum --check --strict "$pin")
unzip -p "$zip" sqlite-amalgamation-3550000/sqlite3.c > "$tools/sqlite3.c"
"$tools/cc" "${cflags[@]}" -Os -DNDEBUG -DSQLITE_THREADSAFE=1 -DSQLITE_ENABLE_COLUMN_METADATA \
    -DSQLITE_ENABLE_FTS5 -DSQLITE_ENABLE_RTREE -DSQLITE_TEMP_STORE=2 \
    -c "$tools/sqlite3.c" -o "$tools/sqlite3.obj"
llvm-ar rcs "$tools/sqlite3.lib" "$tools/sqlite3.obj"
out="$PWD/artifacts/$rid/server"
stage=$(mktemp -d "$tools/publish.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
dotnet publish src/Server -c Release "${common[@]}" -p:AwaZigLinker="$tools/zig" \
    -p:AwaQuicArchive="$archive" -p:AwaSQLiteArchive="$tools/sqlite3.lib" --no-restore -o "$stage"
[[ ! -L $out ]]
mkdir -p "$out"
install -m755 "$stage/awaconnect-server.exe" "$out/awaconnect-server.exe"
echo "$out/awaconnect-server.exe"
