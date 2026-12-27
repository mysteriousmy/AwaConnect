#!/usr/bin/env bash
# Optional Linux x64 local tooling. Does not call rustup or install system-wide.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname -s)-$(uname -m) == Linux-x86_64 ]] || { echo "Requires Linux x64" >&2; exit 2; }
version=2026-12-23
prefix="$PWD/.rust-nightly"
if [[ -e $prefix || -L $prefix ]]; then
    [[ ! -L $prefix && -x $prefix/bin/rustc ]] && cmp -s scripts/rust-dist.sha256 "$prefix/sources.sha256" ||
        { echo "Another local Rust toolchain exists. Move it before installing." >&2; exit 1; }
else
    stage=$(mktemp -d "$PWD/.rust-stage.XXXXXXXX")
    trap 'rm -rf -- "$stage"' EXIT
    cache=${AWA_RUST_ARCHIVES:-"$stage"}
    while read -r sha file; do
        [[ $sha =~ ^[a-f0-9]{64}$ && $file =~ ^[A-Za-z0-9_-]+\.tar\.xz$ ]]
        archive="$cache/$file"
        if [[ -z ${AWA_RUST_ARCHIVES:-} ]]; then
            curl --fail --silent --show-error --location --proto '=https' --retry 2 --max-time 480 \
                "https://static.rust-lang.org/dist/$version/$file" -o "$archive"
        fi
        [[ $(sha256sum < "$archive" | cut -d' ' -f1) == "$sha" ]] || { echo "Invalid archive for $file" >&2; exit 1; }
        tar -xJf "$archive" --no-same-owner -C "$stage"
        bash "$stage/${file%.tar.xz}/install.sh" --prefix="$stage/install" --disable-ldconfig </dev/null
    done < scripts/rust-dist.sha256
    cp scripts/rust-dist.sha256 "$stage/install/sources.sha256"
    mv -T "$stage/install" "$prefix"
fi
"$prefix/bin/rustc" --version
"$prefix/bin/cargo" --version
[[ $("$prefix/bin/rustc" --print sysroot) == "$prefix" ]]
