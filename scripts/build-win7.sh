#!/usr/bin/env bash
# MSVC ABI on a Linux host with an existing Windows SDK/CRT xwin layout.
# Use the same NativeAOT, Windows 7 Rust standard library and thunks as CI.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
awaconnect_cross_rust
root=$PWD
: "${AWA_WINDOWS_SDK:?Set AWA_WINDOWS_SDK to the installed xwin directory}"
sdk=$(realpath "$AWA_WINDOWS_SDK")
for f in crt/lib/x86_64/libcmt.lib sdk/lib/ucrt/x86_64/ucrt.lib sdk/lib/um/x86_64/synchronization.lib; do
    [[ -f "$sdk/$f" ]] || { echo "Missing SDK file: $f" >&2; exit 2; }
done
triple=x86_64-win7-windows-msvc
tools="$root/target/awa-toolchain/win7"
mkdir -p "$tools"
export AWA_WINDOWS_SDK="$sdk"
cat > "$tools/clang-cl" <<'COMPILER'
#!/usr/bin/env bash
set -eu
sdk=$AWA_WINDOWS_SDK
exec clang-cl --target=x86_64-pc-windows-msvc \
    -imsvc"$sdk/crt/include" -imsvc"$sdk/sdk/include/ucrt" \
    -imsvc"$sdk/sdk/include/um" -imsvc"$sdk/sdk/include/shared" \
    -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 "$@"
COMPILER
chmod +x "$tools/clang-cl"
for name in Synchronization Gdi32 PowrProf Dnsapi DXGI; do
    ln -sf "$sdk/sdk/lib/um/x86_64/${name,,}.lib" "$tools/$name.lib"
done
export LIB="$tools;$sdk/crt/lib/x86_64;$sdk/sdk/lib/ucrt/x86_64;$sdk/sdk/lib/um/x86_64"
export CC_x86_64_win7_windows_msvc="$tools/clang-cl" CXX_x86_64_win7_windows_msvc="$tools/clang-cl"
export AR_x86_64_win7_windows_msvc=llvm-lib CARGO_TARGET_X86_64_WIN7_WINDOWS_MSVC_LINKER=lld-link
# AWS-LC's generated bindings have the same x64 MSVC calling convention.
export AWS_LC_SYS_EFFECTIVE_TARGET=x86_64-pc-windows-msvc AWS_LC_SYS_USE_SYSTEM=0 CARGO_PROFILE_RELEASE_PANIC=abort
awaconnect_rust_paths -Ctarget-feature=+crt-static
cargo build --locked --release --lib -Z build-std=std,panic_abort --target "$triple"
archive="${CARGO_TARGET_DIR:-$root/target}/$triple/release/awaconnect_core.lib"
locked=true
[[ ${AWA_REFRESH_LOCKS:-0} == 1 ]] && locked=false
options=(-c Release -p:RuntimeIdentifier=win-x64 -p:UseAotAnywhere=false -p:UseAwaWin7=true
    -p:DisableUnsupportedError=true -p:IlcUseEnvironmentalTools=true -p:CppLinker=lld-link
    -p:EnableSourceLink=false -p:NativeDebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false
    -p:ControlFlowGuard=None -p:AwaWindowsUpx=true -p:RestoreLockedMode="$locked"
    -p:NativeIntermediateOutputPath=obj/Release/win-x64/native-win7/ -p:NativeOutputPath=bin/Release/win-x64/native-win7/)
out="$root/artifacts/win-x64"
dotnet publish src/Agent "${options[@]}" -p:RustArchive="$archive" -o "$out/agent"
scripts/awa wintun win-x64
dotnet publish src/Desktop "${options[@]}" -o "$out/desktop"
scripts/awa stage-web win-x64 "${AWA_WITH_WEB:-1}"
