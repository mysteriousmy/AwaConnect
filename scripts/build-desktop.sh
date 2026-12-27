#!/usr/bin/env bash
# Linux x64 build host. Pin the linker for x64 as well. A host-native
# link can otherwise import symbols from a newer glibc than target hosts.
# Run scripts/build-web.sh first to include the optional offline UI.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
root=$PWD
rid=${1:-linux-x64}
flags=()
codegen=()
cflags=-fno-sanitize=undefined
lock=true
[[ ${AWA_REFRESH_LOCKS:-0} == 1 ]] && lock=false
case "$rid" in
  linux-x64) triple=x86_64-unknown-linux-gnu; zig_target=x86_64-linux-gnu.2.27 ;;
  linux-arm64) triple=aarch64-unknown-linux-gnu; zig_target=aarch64-linux-gnu.2.27 ;;
  osx-x64) triple=x86_64-apple-darwin; zig_target=x86_64-macos.12.0 ;;
  osx-arm64) triple=aarch64-apple-darwin; zig_target=aarch64-macos.12.0 ;;
  win-x64) triple=x86_64-pc-windows-msvc; zig_target=x86_64-windows-gnu ;;
  win-arm64) triple=aarch64-pc-windows-msvc; zig_target=aarch64-windows-gnu ;;
  *) echo "Unsupported RID $rid" >&2; exit 2 ;;
esac
output="$root/artifacts/$rid"
if [[ ${AWA_WITH_WEB:-1} == 1 && ! -s artifacts/web/wwwroot/index.html ]]; then
    echo "Run scripts/build-web.sh first, or use AWA_WITH_WEB=0" >&2
    exit 1
fi
if [[ $rid != linux-x64 || ${AWA_NATIVE_LINK:-0} != 1 ]]; then
    awaconnect_cross_rust
    flags+=(-p:UseAotAnywhere=true)
fi
if [[ $rid == osx-* ]]; then
    # Pass the same link stubs to the SDK and to AotAnywhere. Otherwise
    # NativeAOT tries to use the error text from xcrun as its SDK path.
    sysroot=${AOTANYWHERE_APPLE_SYSROOT:-"${NUGET_PACKAGES:-$HOME/.nuget/packages}/studev.aotanywhere/1.2.1/build/apple-sysroot"}
    llvm="$(rustc --print sysroot)/lib/rustlib/x86_64-unknown-linux-gnu/bin"
    flags+=("-p:SysRoot=$sysroot" "-p:AotAnywhereAppleSysroot=$sysroot" -p:UseLdClassicXCodeLinker=false
        "-p:AwaAppleLinker=$llvm/rust-lld" -p:_AotAnywhereMacDirectLinkActive=false)
elif [[ $rid == win-* ]]; then
    # LLD otherwise embeds the current time in the PE and debug directory.
    export SOURCE_DATE_EPOCH=${SOURCE_DATE_EPOCH:-946684800}
    flags+=(-p:NativeDebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false)
    # UPX rejects CFG images. Keep the guarded build available, and isolate
    # ILC and native link outputs across profiles on incremental builds.
    case ${AWA_WINDOWS_UPX:-1} in
      1) flags+=(-p:ControlFlowGuard=None -p:AwaWindowsUpx=true
                 "-p:NativeIntermediateOutputPath=obj/Release/$rid/native-upx/"
                 "-p:NativeOutputPath=bin/Release/$rid/native-upx/") ;;
      0) flags+=(-p:ControlFlowGuard=Guard -p:AwaWindowsUpx=false)
         codegen+=("-Ccontrol-flow-guard=yes")
         cflags+=" -mguard=cf" ;;
      *) echo 'AWA_WINDOWS_UPX must be 0 or 1' >&2; exit 2 ;;
    esac
fi
export AWS_LC_SYS_USE_SYSTEM=0
awaconnect_rust_paths "${codegen[@]}"
# "dotnet restore -r" sets RuntimeIdentifiers (plural) and would omit the
# RID-specific Zig package and select the wrong lock. Supply the property.
common=("-p:RuntimeIdentifier=$rid" "-p:RestoreLockedMode=$lock" "${flags[@]}")
rust=()
if [[ $rid != linux-x64 || ${AWA_NATIVE_LINK:-0} != 1 ]]; then
    dotnet restore src/Agent -p:Configuration=Release "${common[@]}"
    # AotAnywhere's own pinned Zig is used to compile the C parts of aws-lc.
    export AWA_ZIG="${NUGET_PACKAGES:-$HOME/.nuget/packages}/vezel.zig.toolsets.linux-x64/0.17.1.1/tools/zig"
    [[ -x "$AWA_ZIG" ]] || { echo "Missing Zig at $AWA_ZIG" >&2; exit 1; }
    export AWA_ZIG_TARGET="$zig_target"
    tools="$root/target/awa-toolchain/$rid"
    mkdir -p "$tools"
    cat >"$tools/cc" <<'TOOLS'
#!/usr/bin/env bash
args=()
for arg; do
    case "$arg" in --target=*) ;; *) args+=("$arg") ;; esac
done
exec "$AWA_ZIG" "${0##*/}" -target "$AWA_ZIG_TARGET" "${args[@]}"
TOOLS
    chmod +x "$tools/cc"
    cp "$tools/cc" "$tools/c++"
    key=${triple//-/_}
    export "CC_$key=$tools/cc" "CXX_$key=$tools/c++" "AR_$key=llvm-ar" "RANLIB_$key=llvm-ranlib"
    export "CFLAGS_$key=$cflags" "CXXFLAGS_$key=$cflags"
    export "CARGO_TARGET_${key^^}_LINKER=$tools/cc"
    archive=libawaconnect_core.a
    buildstd=()
    if [[ $rid == win-* ]]; then
        export CARGO_PROFILE_RELEASE_PANIC=abort
        buildstd=(-Z "build-std=std,panic_abort")
        archive=awaconnect_core.lib
    fi
    cargo build "${buildstd[@]}" --target "$triple" --locked --lib --release
    library="${CARGO_TARGET_DIR:-$root/target}/$triple/release/$archive"
    if [[ $rid == osx-* ]]; then
        # Rust ThinLTO has already finished. Avoid copying its embedded
        # bitcode to the final Mach-O, without changing the signed output
        # or the hard-linked Cargo cache.
        "$llvm/rust-objcopy" --remove-section=__LLVM,__bitcode --remove-section=__LLVM,__cmdline \
            "$library" "$tools/$archive"
        library="$tools/$archive"
    fi
    rust=("-p:RustArchive=$library")
    if [[ $rid == win-* ]]; then
        # Zig creates a PDB by default even without the SDK's /DEBUG.
        # Its machine-specific ID changes the executable's CodeView record.
        # Omit debug output at link time, retaining AotAnywhere's optimized
        # lld-link pass and the x64 CET compatibility flag.
        cat >"$tools/zig" <<'LINKER'
#!/usr/bin/env bash
set -euo pipefail
if [[ $1 == cc ]]; then
    shift
    exec "$AWA_ZIG" cc -s "$@"
fi
exec "$AWA_ZIG" "$@"
LINKER
        chmod +x "$tools/zig"
        common+=("-p:AwaZigLinker=$tools/zig")
    elif [[ $rid == linux-* ]]; then
        # Anonymous compiler-rt symbol names can depend on Zig worker
        # scheduling. Keep the cross-link deterministic, including the
        # debug link CRC. Cargo and ILC still compile in parallel.
        cat >"$tools/zig" <<'LINKER'
#!/usr/bin/env bash
set -euo pipefail
export ZIG_GLOBAL_CACHE_DIR="$(dirname "$0")/link-cache"
# taskset understands cgroup-restricted CPU lists and preserves signal handling.
allowed=$(awk '/^Cpus_allowed_list:/ {print $2}' /proc/self/status)
exec taskset -c "${allowed%%[-,]*}" "$AWA_ZIG" "$@"
LINKER
        chmod +x "$tools/zig"
        common+=("-p:AwaZigLinker=$tools/zig")
    fi
elif [[ -n ${CARGO_TARGET_DIR:-} ]]; then
    cargo build --locked --lib --release
    rust=("-p:RustArchive=$(realpath "$CARGO_TARGET_DIR")/release/libawaconnect_core.a")
fi
dotnet publish src/Agent -c Release "${common[@]}" "${rust[@]}" -o "$output/agent"
if [[ $rid == win-* ]]; then scripts/awa wintun "$rid"; fi
dotnet publish src/Desktop -c Release "${common[@]}" -o "$output/desktop"
# Replace the generated asset directory as a unit. A lean build must not
# inherit a stale web console from a previous full publish.
scripts/awa stage-web "$rid" "${AWA_WITH_WEB:-1}"
