# shellcheck shell=bash
# Sourced only by the build scripts, after switching to the repository root.
# Workload lookup and managed build tools must agree on the same .NET root.
if [[ -x "$PWD/.dotnet/dotnet" ]]; then
    export DOTNET_ROOT="$PWD/.dotnet"
    export PATH="$DOTNET_ROOT:$PATH"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1

awaconnect_cross_rust() {
    export RUSTUP_TOOLCHAIN=${AWA_NIGHTLY:-nightly-2026-12-23}
    if [[ $RUSTUP_TOOLCHAIN == nightly-2026-12-23 && -x .rust-nightly/bin/rustc ]]; then
        cmp -s scripts/rust-dist.sha256 .rust-nightly/sources.sha256 || {
            echo "Rust archive list changed. Install the pinned toolchain first." >&2
            return 1
        }
        export PATH="$PWD/.rust-nightly/bin:$PATH"
    fi
}

# Use Cargo's unit separator so source roots containing spaces are one flag.
# Include caller-supplied rustflags, and the linker flags for this ABI.
awaconnect_rust_paths() {
    local flags=() original=() sysroot cargo sep=$'\x1f'
    if [[ -n ${CARGO_ENCODED_RUSTFLAGS:-} ]]; then
        IFS=$sep read -ra original <<<"$CARGO_ENCODED_RUSTFLAGS"
    elif [[ -n ${RUSTFLAGS:-} ]]; then
        read -ra original <<<"$RUSTFLAGS"
    fi
    sysroot=$(rustc --print sysroot)
    cargo=${CARGO_HOME:-"$HOME/.cargo"}
    flags=("${original[@]}" "$@"
        "--remap-path-prefix=$HOME=/_/home"
        "--remap-path-prefix=$cargo=/_/cargo"
        "--remap-path-prefix=$PWD=/_/src"
        "--remap-path-prefix=$sysroot/lib/rustlib=/_/rustlib")
    local IFS=$sep
    export CARGO_ENCODED_RUSTFLAGS="${flags[*]}"
}
