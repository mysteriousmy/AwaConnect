#!/usr/bin/env bash
# Runs only in scripts/awa offline's fresh build root.
set -euo pipefail
[[ $PWD == /work && $HOME == /work/.home && -d /inputs/nuget && ! -e NuGet.Config ]]
[[ $(awk -F: 'NR>2 { gsub(/ /, "", $1); print $1 }' /proc/net/dev) == lo ]]
umask 022
export DOTNET_GENERATE_ASPNET_CERTIFICATE=0 NUGET_CERT_REVOCATION_MODE=offline NuGetAudit=false
# The disconnected rebuild has no advisory source. Do live SDK and package
# checks on the connected preparation host, before archiving the inputs.
export DOTNET_SDK_VULNERABILITY_CHECK_DISABLE=true
export AWA_RUST_ARCHIVES=/inputs/rust AWA_WORKLOAD_FEED=/inputs/nuget
export AWA_SDK_ARCHIVE=/inputs/dotnet/dotnet-sdk-11.0.101-linux-x64.tar.gz
export OPENWRT_ARCHIVES=/inputs/openwrt
export AWA_UPX_ARCHIVE=/inputs/upx/upx.tar.xz
export AWA_WINTUN_ARCHIVE=/inputs/wintun/wintun-0.14.1.zip
mkdir -p "$HOME/.cargo"
cat >"$HOME/.cargo/config.toml" <<'CONFIG'
[source.crates-io]
replace-with = "vendored-sources"
[source.vendored-sources]
directory = "/inputs/vendor"
[net]
offline = true
CONFIG
scripts/setup-rust.sh
workloads=(wasm-tools)
if [[ $1 == server ]]; then workloads=(); fi
if [[ $1 == android ]]; then
    workloads+=(android)
    mkdir /work/.combined
    ln -s /inputs/nuget/*.nupkg /inputs/nuget-android/*.nupkg /work/.combined/
    export AWA_WORKLOAD_FEED=/work/.combined
    export JAVA_HOME=/jdk ANDROID_HOME=/sdk ANDROID_NDK_HOME=/sdk/ndk/28.2.13676358
    export ANDROID_USER_HOME=$HOME/.android
fi
cat >NuGet.Config <<CONFIG
<configuration>
  <packageSources>
    <clear />
    <add key="verified" value="$AWA_WORKLOAD_FEED" />
  </packageSources>
</configuration>
CONFIG
scripts/setup-dotnet.sh "${workloads[@]}"
source scripts/build-environment.sh
awaconnect_cross_rust
scripts/awa inventory --archive-feed /inputs/nuget
if [[ $1 != android && $1 != openwrt ]]; then
    export AWA_SERVER_ARCHIVES=/inputs/server AWA_PNPM_STORE=/work/.pnpm-store
    mkdir -p "$HOME/bin"
    tar -xOzf /inputs/admin/exe.linux-x64-12.30.1.tgz package/pnpm >"$HOME/bin/pnpm"
    chmod 755 "$HOME/bin/pnpm"
    export PATH="$HOME/bin:$PATH"
    (cd src/Admin && pnpm --store-dir "$AWA_PNPM_STORE" store add /inputs/admin/*.tgz --offline --ignore-scripts)
fi
if [[ $1 == server ]]; then
    for rid in linux-x64 linux-arm64 win-x64 win-arm64; do
        scripts/build-server.sh "$rid"
        scripts/awa package server "$rid"
    done
    exit 0
fi
if [[ $1 != openwrt ]]; then
    scripts/build-web.sh
    scripts/awa package web
    if [[ $1 == android ]]; then
        for rid in android-x64 android-arm64; do
            AWA_ANDROID_RELEASE=1 scripts/build-android.sh "$rid"
            cp "artifacts/android/${rid#android-}/awaconnect-$rid-unsigned.apk" artifacts/packages/
        done
        exit 0
    fi
    server=(linux-x64)
    clients=(linux-x64)
    if [[ $1 == all || $1 == desktop ]]; then
        server+=(linux-arm64 win-x64 win-arm64)
        clients+=(linux-arm64 win-x64 win-arm64 osx-x64 osx-arm64)
    fi
    for rid in "${server[@]}"; do
        scripts/build-server.sh "$rid"
        scripts/awa package server "$rid"
    done
    for rid in "${clients[@]}"; do
        scripts/build-desktop.sh "$rid"
        scripts/awa package desktop "$rid"
    done
fi
if [[ $1 == all || $1 == openwrt ]]; then
    for target in malta/be malta/le x86/generic x86/64 armsr/armv7 armsr/armv8; do
        scripts/build-openwrt.sh "$target"
    done
    scripts/awa package openwrt
fi
